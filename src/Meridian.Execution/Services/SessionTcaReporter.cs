using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>
/// Generates a Transaction Cost Analysis (TCA) report from a paper/live session fill tape.
/// Computes commission attribution, per-symbol cost breakdowns, outlier detection, and
/// execution-quality statistics (time-to-fill, limit-price improvement). This is a
/// post-processing pass over the session's persisted <see cref="ExecutionReport"/> history;
/// it requires no market data beyond the fills and orders already recorded by the session.
/// </summary>
public static class SessionTcaReporter
{
    // Fills whose commission rate exceeds this multiplier × the median per-fill rate are flagged.
    // The median (not the aggregate mean) is used so that a single outlier fill cannot inflate
    // the baseline threshold enough to avoid detection.
    private const double OutlierThresholdMultiplier = 3.0;

    // Suppress outlier flagging for fills below this minimum rate (bps) to avoid noise on
    // zero- or near-zero-commission fills.
    private const double OutlierMinimumRateBps = 1.0;

    /// <summary>
    /// Generates a <see cref="SessionTcaReport"/> for <paramref name="sessionId"/> from the
    /// session's fill history. Only reports of type <see cref="ExecutionReportType.Fill"/> or
    /// <see cref="ExecutionReportType.PartialFill"/> with a fill price and positive filled
    /// quantity contribute. Report sequences whose per-order quantities are cumulative (as
    /// emitted by brokers that report running totals, e.g. the IB gateway) are converted to
    /// incremental quantities before aggregation. <paramref name="orders"/> is optional and
    /// enriches the report with time-to-fill and limit-price-improvement statistics.
    /// Returns a zero-valued report when no usable fills exist.
    /// </summary>
    public static SessionTcaReport Generate(
        string sessionId,
        string strategyId,
        IReadOnlyList<ExecutionReport> fills,
        IReadOnlyList<OrderState>? orders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(fills);

        var history = (orders ?? []).ToLookup(order => order.OrderId, StringComparer.Ordinal);
        var normalized = NormalizeFills(fills, history);

        if (normalized.Count == 0)
        {
            return new SessionTcaReport(
                sessionId,
                strategyId,
                DateTimeOffset.UtcNow,
                new SessionTcaCostSummary(0m, 0m, 0m, 0m, 0.0, 0, 0, 0),
                Array.Empty<SessionSymbolTcaSummary>(),
                Array.Empty<SessionTcaFillOutlier>(),
                SessionTcaExecutionQuality.Empty);
        }

        var costSummary = BuildCostSummary(normalized);
        var symbolSummaries = BuildSymbolSummaries(normalized);
        var outliers = DetectOutliers(normalized);
        var executionQuality = BuildExecutionQuality(normalized);

        return new SessionTcaReport(
            sessionId,
            strategyId,
            DateTimeOffset.UtcNow,
            costSummary,
            symbolSummaries,
            outliers,
            executionQuality);
    }

    /// <summary>Keep the retained report intact. Only Quantity here is guaranteed incremental.</summary>
    private sealed record TcaFill(
        ExecutionReport Report,
        decimal Quantity,
        decimal Notional,
        decimal? LimitAtFill,
        DateTimeOffset? CreatedAt)
    {
        public decimal Price => Report.FillPrice!.Value;
    }

    /// <summary>
    /// Filters the raw report tape down to usable fills and converts cumulative per-order
    /// quantity sequences into incremental ones. A per-order sequence is treated as cumulative
    /// when it contains multiple reports whose quantities never decrease and whose sum exceeds
    /// the executed quantity known for the order — either the order quantity (a 40-share
    /// partial followed by a 100-share final report on a 100-share order describes 100 executed
    /// shares, not 140) or, for orders still working, the executed quantity recorded in order
    /// history after the final report or at a matching final quantity advance (10 then 20 describe 20
    /// executed shares, not 30). Incremental tapes (e.g. the paper gateway) sum exactly to the
    /// executed quantity and are unaffected. When neither signal is available the sequence is
    /// left as-is because the two encodings cannot be distinguished.
    /// </summary>
    private static List<TcaFill> NormalizeFills(
        IReadOnlyList<ExecutionReport> fills,
        ILookup<string, OrderState> history)
    {
        var usable = fills.Where(static fill =>
            fill.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill
            && fill.FillPrice is > 0m
            && fill.FilledQuantity > 0m);
        var result = new List<TcaFill>(fills.Count);
        foreach (var orderGroup in usable.GroupBy(static f => f.OrderId, StringComparer.Ordinal))
        {
            var sequence = orderGroup.OrderBy(static f => f.Timestamp).ToArray();
            var orderHistory = history[orderGroup.Key];
            var snapshots = orderHistory.GroupBy(o => o.LastUpdatedAt ?? o.CreatedAt)
                .OrderBy(group => group.Key)
                .Select(group =>
                {
                    var first = group.First();
                    return new
                    {
                        At = group.Key,
                        Limit = group.All(o => o.LimitPrice == first.LimitPrice) ? first.LimitPrice : null,
                        Filled = group.All(o => o.FilledQuantity == first.FilledQuantity) ? (decimal?)first.FilledQuantity : null
                    };
                })
                .ToArray();
            var latest = snapshots.LastOrDefault();
            // Recovery stamps a snapshot with the fill time itself. Accept that timestamp only
            // for a distinct quantity advance that the earlier increments cannot already explain.
            var last = sequence[^1];
            var matchingAdvance = latest is not null && latest.At == last.Timestamp &&
                latest.Filled == last.FilledQuantity && sequence.Length > 1 &&
                sequence[^2].Timestamp < last.Timestamp &&
                sequence.Take(sequence.Length - 1).Sum(fill => fill.FilledQuantity) < last.FilledQuantity;
            var retainedFilled = latest is not null && (latest.At > last.Timestamp || matchingAdvance)
                ? latest.Filled : null;
            var isCumulative = IsCumulativeSequence(sequence, retainedFilled);
            var creationTimes = orderHistory.Select(o => o.CreatedAt).Distinct().Take(2).ToArray();
            DateTimeOffset? createdAt = creationTimes.Length == 1 ? creationTimes[0] : null;
            var snapshotIndex = 0;
            decimal? retainedLimit = null;
            decimal? simultaneousLimit = null;
            decimal previousCumulative = 0m;
            foreach (var report in sequence)
            {
                var quantity = isCumulative
                    ? report.FilledQuantity - previousCumulative
                    : report.FilledQuantity;
                previousCumulative = report.FilledQuantity;

                if (quantity <= 0m)
                    continue;

                while (snapshotIndex < snapshots.Length)
                {
                    var snapshot = snapshots[snapshotIndex];
                    if (snapshot.At > report.Timestamp)
                        break;
                    // An amendment stamped at the fill time has no reliable ordering
                    // against that fill. A later fill can use its agreed terms.
                    simultaneousLimit = snapshot.At == createdAt || retainedLimit == snapshot.Limit
                        ? snapshot.Limit : null;
                    retainedLimit = snapshot.Limit;
                    snapshotIndex++;
                }

                var limitAtFill = snapshotIndex > 0 && snapshots[snapshotIndex - 1].At == report.Timestamp
                    ? simultaneousLimit : retainedLimit;
                // Percentage-of-par quotes use clean principal. Other quotes retain the
                // session's quantity × price × multiplier order of decimal operations.
                var price = report.FillPrice!.Value;
                var notional = report.UsesFaceValuePercentageOfPar
                    ? quantity * (price / 100m)
                    : quantity * price * ContractSizing.MultiplierOrOne(report.LotMultiplier ?? 0m);
                result.Add(new TcaFill(report, quantity, notional,
                    report.HasOrderTerms ? report.OrderLimitPrice : limitAtFill, createdAt));
            }
        }

        result.Sort(static (a, b) => a.Report.Timestamp.CompareTo(b.Report.Timestamp));
        return result;
    }

    private static bool IsCumulativeSequence(ExecutionReport[] sequence, decimal? retainedFilledQuantity)
    {
        if (sequence.Length < 2)
            return false;

        decimal sum = 0m;
        decimal previous = 0m;
        foreach (var report in sequence)
        {
            if (report.FilledQuantity < previous)
                return false;
            previous = report.FilledQuantity;
            sum += report.FilledQuantity;
        }

        var orderQuantity = sequence[^1].OrderQuantity;
        if (orderQuantity > 0m && sum > orderQuantity)
            return true;

        // Order still working: compare against the executed quantity the order history knows
        // about. A cumulative tape always sums past it; an incremental tape sums exactly to it.
        return retainedFilledQuantity is > 0m && sum > retainedFilledQuantity.Value;
    }

    private static double RateBps(decimal commission, decimal notional) =>
        notional > 0m ? (double)(commission / notional) * 10_000.0 : 0.0;

    /// <summary>The same commission evidence and side totals apply at both reporting levels.</summary>
    private sealed class CostTotals
    {
        private decimal _reportedNotional;
        private int _reportedFills;
        public decimal Commissions { get; private set; }
        public decimal BuyNotional { get; private set; }
        public decimal SellNotional { get; private set; }
        public int BuyFills { get; private set; }
        public int SellFills { get; private set; }
        public int FillCount => BuyFills + SellFills;
        public decimal Notional => BuyNotional + SellNotional;
        public double CommissionRateBps => Math.Round(RateBps(Commissions, Notional), 2);
        public SessionCommissionCoverage Coverage => new(_reportedFills, _reportedNotional, Commissions);

        public void Add(TcaFill fill)
        {
            if (fill.Report.Commission is { } fee)
            {
                Commissions += fee;
                _reportedNotional += fill.Notional;
                _reportedFills++;
            }

            if (fill.Report.Side == OrderSide.Buy)
            {
                BuyNotional += fill.Notional;
                BuyFills++;
            }
            else
            {
                SellNotional += fill.Notional;
                SellFills++;
            }
        }
    }

    private sealed class SymbolTotals
    {
        private readonly CostTotals _costs = new();
        private decimal _buyQuantity, _sellQuantity;
        private decimal _buyWeighted, _sellWeighted;

        public void Add(TcaFill fill)
        {
            _costs.Add(fill);
            // VWAP stays in quoted price units even for bonds and multiplied contracts.
            if (fill.Report.Side == OrderSide.Buy)
            {
                _buyQuantity += fill.Quantity;
                _buyWeighted += fill.Quantity * fill.Price;
            }
            else
            {
                _sellQuantity += fill.Quantity;
                _sellWeighted += fill.Quantity * fill.Price;
            }
        }

        public SessionSymbolTcaSummary ToSummary(string symbol) =>
            new(symbol, _costs.BuyNotional, _costs.SellNotional,
                Math.Round(_buyQuantity > 0m ? _buyWeighted / _buyQuantity : 0m, 4),
                Math.Round(_sellQuantity > 0m ? _sellWeighted / _sellQuantity : 0m, 4),
                _costs.Commissions, _costs.CommissionRateBps, _costs.FillCount)
            {
                CommissionCoverage = _costs.Coverage
            };
    }

    private static SessionTcaCostSummary BuildCostSummary(List<TcaFill> fills)
    {
        // Summing by symbol first would reorder decimal additions for signed fees.
        var session = new CostTotals();
        foreach (var fill in fills)
            session.Add(fill);

        return new SessionTcaCostSummary(
            session.Commissions, session.BuyNotional, session.SellNotional, session.Notional,
            session.CommissionRateBps, session.FillCount, session.BuyFills, session.SellFills)
        {
            CommissionCoverage = session.Coverage
        };
    }

    private static IReadOnlyList<SessionSymbolTcaSummary> BuildSymbolSummaries(List<TcaFill> fills)
    {
        // Preserve the failure order for malformed tapes. Session arithmetic completes
        // first, then all symbol keys are checked before any quoted weights are computed.
        var bySymbol = new Dictionary<string, SymbolTotals>(StringComparer.Ordinal);
        foreach (var fill in fills)
        {
            var symbol = fill.Report.Symbol;
            if (!bySymbol.ContainsKey(symbol))
                bySymbol.Add(symbol, new SymbolTotals());
        }

        foreach (var fill in fills)
            bySymbol[fill.Report.Symbol].Add(fill);

        var summaries = new List<SessionSymbolTcaSummary>(bySymbol.Count);
        foreach (var (symbol, totals) in bySymbol)
            summaries.Add(totals.ToSummary(symbol));
        summaries.Sort(static (a, b) => b.TotalCommission.CompareTo(a.TotalCommission));
        return summaries;
    }

    private static double MedianInPlace(List<double> values)
    {
        if (values.Count == 0)
            return 0.0;

        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 0 ? (values[mid - 1] + values[mid]) / 2.0 : values[mid];
    }

    private static IReadOnlyList<SessionTcaFillOutlier> DetectOutliers(List<TcaFill> fills)
    {
        // A missing fee supplies no rate. An explicit zero or a rebate does.
        var rated = new List<(TcaFill Fill, double Rate)>(fills.Count);
        foreach (var fill in fills)
        {
            if (fill.Notional > 0m && fill.Report.Commission is { } fee)
                rated.Add((fill, RateBps(fee, fill.Notional)));
        }

        // Sort only the sample. Compare unrounded rates in tape order before display rounding.
        var threshold = MedianInPlace(rated.ConvertAll(static item => item.Rate)) * OutlierThresholdMultiplier;
        var outliers = new List<SessionTcaFillOutlier>();
        foreach (var (fill, rate) in rated)
        {
            if (rate > threshold && rate > OutlierMinimumRateBps)
            {
                outliers.Add(new SessionTcaFillOutlier(
                    fill.Report.OrderId,
                    fill.Report.Symbol,
                    fill.Notional,
                    fill.Report.Commission!.Value,
                    Math.Round(rate, 2),
                    fill.Report.Timestamp));
            }
        }

        outliers.Sort(static (a, b) => b.CommissionRateBps.CompareTo(a.CommissionRateBps));
        return outliers;
    }

    private static SessionTcaExecutionQuality BuildExecutionQuality(List<TcaFill> fills)
    {
        var timesToFillSeconds = new List<double>();
        var benchmarkedFillCount = 0;
        decimal improvementWeightedBps = 0m;
        decimal improvementNotional = 0m;
        var limitOrderIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var fill in fills)
        {
            if (fill.CreatedAt is { } createdAt)
            {
                var elapsed = (fill.Report.Timestamp - createdAt).TotalSeconds;
                if (elapsed >= 0)
                    timesToFillSeconds.Add(elapsed);
            }

            if (fill.LimitAtFill is > 0m and var limit)
            {
                benchmarkedFillCount++;
                limitOrderIds.Add(fill.Report.OrderId);

                // Positive = filled better than the limit (price improvement).
                var improvementBps = fill.Report.Side == OrderSide.Buy
                    ? (limit - fill.Price) / limit * 10_000m
                    : (fill.Price - limit) / limit * 10_000m;

                improvementWeightedBps += improvementBps * fill.Notional;
                improvementNotional += fill.Notional;
            }
        }

        var avgImprovementBps = improvementNotional > 0m
            ? (double)(improvementWeightedBps / improvementNotional)
            : 0.0;

        return new SessionTcaExecutionQuality(
            limitOrderIds.Count,
            Math.Round(avgImprovementBps, 2),
            Math.Round(MedianInPlace(timesToFillSeconds), 3),
            timesToFillSeconds.Count)
        {
            BenchmarkedFillCount = benchmarkedFillCount
        };
    }
}

/// <summary>TCA report over a paper/live session fill tape.</summary>
public sealed record SessionTcaReport(
    string SessionId,
    string StrategyId,
    DateTimeOffset GeneratedAtUtc,
    SessionTcaCostSummary CostSummary,
    IReadOnlyList<SessionSymbolTcaSummary> SymbolSummaries,
    IReadOnlyList<SessionTcaFillOutlier> Outliers,
    SessionTcaExecutionQuality ExecutionQuality);

/// <summary>Aggregate session-level cost summary.</summary>
public sealed record SessionTcaCostSummary(
    decimal TotalCommissions,
    decimal TotalBuyNotional,
    decimal TotalSellNotional,
    decimal TotalNotional,
    double CommissionRateBps,
    int TotalFills,
    int BuyFills,
    int SellFills)
{
    public SessionCommissionCoverage CommissionCoverage { get; init; } = new(0, 0m, 0m);
}

/// <summary>Per-symbol cost breakdown, sorted by total commission descending.</summary>
public sealed record SessionSymbolTcaSummary(
    string Symbol,
    decimal TotalBuyNotional,
    decimal TotalSellNotional,
    decimal AvgBuyPrice,
    decimal AvgSellPrice,
    decimal TotalCommission,
    double CommissionRateBps,
    int TotalFills)
{
    public SessionCommissionCoverage CommissionCoverage { get; init; } = new(0, 0m, 0m);
}

/// <summary>Commission evidence over normalized fills carrying an explicit amount, including zero and rebates.</summary>
public sealed record SessionCommissionCoverage(int ReportedFills, decimal ReportedNotional, decimal ReportedCommission)
{
    public decimal? ReportedRateBps => ReportedNotional > 0m
        ? Math.Round(ReportedCommission / ReportedNotional * 10_000m, 2)
        : null;
}

/// <summary>A fill whose commission rate significantly exceeds the session median.</summary>
public sealed record SessionTcaFillOutlier(
    string OrderId,
    string Symbol,
    decimal Notional,
    decimal Commission,
    double CommissionRateBps,
    DateTimeOffset FilledAt);

/// <summary>
/// Execution-quality statistics derived by joining fills to their originating orders.
/// <see cref="AvgLimitPriceImprovementBps"/> is notional-weighted; positive values mean fills
/// executed better than their limit price.
/// </summary>
public sealed record SessionTcaExecutionQuality(
    int OrdersWithLimitPrice,
    double AvgLimitPriceImprovementBps,
    double MedianTimeToFillSeconds,
    int TimedFillCount)
{
    /// <summary>Normalized fills included in the limit improvement average. Compare with CostSummary.TotalFills.</summary>
    public int BenchmarkedFillCount { get; init; }

    public static SessionTcaExecutionQuality Empty { get; } = new(0, 0.0, 0.0, 0);
}
