using System.Globalization;
using Meridian.Backtesting.Sdk;

namespace Meridian.Strategies.Promotions;

/// <summary>Where the figures of an <see cref="ExpectedBehaviourEnvelope"/> were read.</summary>
public static class ExpectedBehaviourEnvelopeBasis
{
    /// <summary>The test windows of a retained walk-forward report, each read on its own and pooled.</summary>
    public const string WalkForwardOutOfSample = "walk-forward-out-of-sample";

    /// <summary>
    /// The backtest itself, because no retained walk-forward report resolved. Its figures were seen
    /// when the strategy was chosen, so they describe what was fitted, not what was predicted.
    /// </summary>
    public const string InSampleBacktest = "in-sample-backtest";

    /// <summary>
    /// The research run retained only summary figures: its fills and day-end snapshots were trimmed
    /// when it was recorded, or it was imported as a summary. Nothing was read, so the envelope holds
    /// no distributions and is never compared; its counts are zero because nothing was observed,
    /// not because nothing traded.
    /// </summary>
    public const string DetailNotRetained = "detail-not-retained";
}

/// <summary>Five points of a distribution: the 5th, 25th, 50th, 75th and 95th percentiles.</summary>
public sealed record BehaviourQuantiles(decimal P5, decimal P25, decimal P50, decimal P75, decimal P95);

/// <summary>
/// How a strategy behaved in the research it was promoted on, recorded with the promotion so a
/// paper or live run can later be read against it. Descriptive only: it gates nothing.
/// </summary>
/// <param name="Basis">One of <see cref="ExpectedBehaviourEnvelopeBasis"/>.</param>
/// <param name="IsInSample">True when the figures are read on the backtest the strategy was chosen on.</param>
/// <param name="SourceRunIds">The retained backtests the figures were read on.</param>
/// <param name="WalkForwardReportId">The retained report whose test windows were read; null for an in-sample basis.</param>
/// <param name="TradeCount">Closed trades (FIFO lots matched per account and symbol).</param>
/// <param name="FillCount">Fills read, including those that opened a lot still open at the end.</param>
/// <param name="TradeReturnBps">Per-trade return net of commissions, in basis points of entry notional.</param>
/// <param name="HitRate">Fraction of closed trades with a positive net return; null with no trades.</param>
/// <param name="MeanHoldingPeriodHours">Mean time from entry fill to exit fill; null with no trades.</param>
/// <param name="DayCount">Day-end observations with a prior day to return against.</param>
/// <param name="DailyReturnBps">Day-on-day change of total equity, in basis points of the prior day.</param>
/// <param name="MeanDailyTurnover">Mean of traded notional over day-end equity per observed day, as a fraction.</param>
/// <param name="CommissionCostBps">Commissions over traded notional, in basis points; null when nothing traded.</param>
/// <param name="SlippageAssumptionBps">The slippage the research assumed for every fill.</param>
public sealed record ExpectedBehaviourEnvelope(
    string Basis,
    bool IsInSample,
    IReadOnlyList<string> SourceRunIds,
    string? WalkForwardReportId,
    int TradeCount,
    int FillCount,
    BehaviourQuantiles? TradeReturnBps,
    decimal? HitRate,
    decimal? MeanHoldingPeriodHours,
    int DayCount,
    BehaviourQuantiles? DailyReturnBps,
    decimal? MeanDailyTurnover,
    decimal? CommissionCostBps,
    decimal SlippageAssumptionBps,
    DateTimeOffset RecordedAt)
{
    public const string Method =
        "Closed trades are matched first-in first-out per account and symbol; a trade's return is its gross gain less " +
        "the commissions of both legs, over entry notional, in basis points. Daily returns are day-on-day changes of " +
        "total equity. Turnover is traded notional (|quantity| x price, no contract multiplier) over day-end equity. " +
        "Walk-forward test windows are read one at a time, so positions never carry across a window, and pooled. " +
        "Percentiles interpolate linearly between ranked values.";
}

/// <summary>Stable tokens for an envelope comparison.</summary>
public static class ExpectedBehaviourTokens
{
    public const string MeasureTradeReturnBps = "trade-return-bps";
    public const string MeasureHitRate = "hit-rate";
    public const string MeasureMeanHoldingPeriodHours = "mean-holding-period-hours";
    public const string MeasureDailyReturnBps = "daily-return-bps";
    public const string MeasureMeanDailyTurnover = "mean-daily-turnover";
    public const string MeasureCommissionCostBps = "commission-cost-bps";

    /// <summary>Both sides have enough observations and the realized figure is placed.</summary>
    public const string StatusPlaced = "placed";

    /// <summary>Either side has fewer observations than the minimum. Nothing is placed.</summary>
    public const string StatusInsufficientSample = "insufficient-sample";

    /// <summary>A figure could not be read on one side (for example, nothing traded).</summary>
    public const string StatusUnavailable = "unavailable";

    public const string BandBelowP5 = "below-p5";
    public const string BandP5ToP25 = "p5-p25";
    public const string BandP25ToP75 = "p25-p75";
    public const string BandP75ToP95 = "p75-p95";
    public const string BandAboveP95 = "above-p95";
}

/// <summary>
/// One measure read on a realized run beside the envelope.
/// </summary>
/// <param name="Realized">The realized figure; for a distribution measure, the realized median.</param>
/// <param name="Expected">The envelope figure; for a distribution measure, its median.</param>
/// <param name="Envelope">The envelope percentiles of a distribution measure; null for a single figure.</param>
/// <param name="Band">Which envelope band the realized median falls in; null unless placed and distributional.</param>
/// <param name="RealizedBelowP5Fraction">Share of realized observations below the envelope 5th percentile.</param>
/// <param name="RealizedAboveP95Fraction">Share of realized observations above the envelope 95th percentile.</param>
public sealed record ExpectedBehaviourMeasureReading(
    string Measure,
    string Status,
    int RealizedSampleSize,
    int EnvelopeSampleSize,
    decimal? Realized,
    decimal? Expected,
    BehaviourQuantiles? Envelope,
    string? Band,
    decimal? RealizedBelowP5Fraction,
    decimal? RealizedAboveP95Fraction,
    string Detail);

/// <summary>Where a realized run falls against the envelope recorded at its promotion.</summary>
public sealed record ExpectedBehaviourComparison(
    string Basis,
    bool EnvelopeIsInSample,
    int MinimumTrades,
    int MinimumDays,
    IReadOnlyList<ExpectedBehaviourMeasureReading> Measures,
    string Method)
{
    public const string ComparisonMethod =
        "Each realized figure is read the same way as the envelope. A distribution measure is placed by its realized " +
        "median against the envelope percentiles, and the shares of realized observations beyond the 5th and 95th " +
        "percentiles are stated. A measure is not placed when either side has fewer observations than the minimum. " +
        "Placement describes where the figures fall; it is not a statistical test and claims no significance.";
}

/// <summary>Pure arithmetic that builds an envelope from retained results and reads realized results against it.</summary>
public static class ExpectedBehaviourCalculator
{
    /// <summary>Closed trades below which per-trade measures are not placed.</summary>
    public const int DefaultMinimumTrades = 20;

    /// <summary>Day-end observations below which daily measures are not placed.</summary>
    public const int DefaultMinimumDays = 20;

    /// <summary>Builds an envelope from one or more retained results, each read on its own and pooled.</summary>
    public static ExpectedBehaviourEnvelope Build(
        string basis,
        IReadOnlyList<string> sourceRunIds,
        string? walkForwardReportId,
        IReadOnlyList<BacktestResult> results,
        DateTimeOffset recordedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basis);
        ArgumentNullException.ThrowIfNull(sourceRunIds);
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
            throw new ArgumentException("An envelope needs at least one retained result.", nameof(results));

        var observed = Observe(results.Select(static result => (result.Fills, result.Snapshots)));
        return new ExpectedBehaviourEnvelope(
            basis,
            IsInSample: !string.Equals(basis, ExpectedBehaviourEnvelopeBasis.WalkForwardOutOfSample, StringComparison.Ordinal),
            sourceRunIds.ToArray(),
            walkForwardReportId,
            observed.Trades.Count,
            observed.FillCount,
            Quantiles(observed.Trades.Select(static trade => trade.ReturnBps).ToArray()),
            observed.HitRate,
            observed.MeanHoldingHours,
            observed.DailyReturnsBps.Count,
            Quantiles(observed.DailyReturnsBps),
            observed.MeanTurnover,
            observed.CommissionBps,
            results[0].Request.SlippageBasisPoints,
            recordedAt);
    }

    /// <summary>
    /// The envelope recorded when the research retained no per-fill or day-end detail. It names the
    /// runs that were looked at and the slippage they assumed, and holds no figures.
    /// </summary>
    public static ExpectedBehaviourEnvelope DetailNotRetained(
        IReadOnlyList<string> sourceRunIds,
        decimal slippageAssumptionBps,
        DateTimeOffset recordedAt)
    {
        ArgumentNullException.ThrowIfNull(sourceRunIds);
        return new ExpectedBehaviourEnvelope(
            ExpectedBehaviourEnvelopeBasis.DetailNotRetained,
            IsInSample: true,
            sourceRunIds.ToArray(),
            WalkForwardReportId: null,
            TradeCount: 0,
            FillCount: 0,
            TradeReturnBps: null,
            HitRate: null,
            MeanHoldingPeriodHours: null,
            DayCount: 0,
            DailyReturnBps: null,
            MeanDailyTurnover: null,
            CommissionCostBps: null,
            slippageAssumptionBps,
            recordedAt);
    }

    /// <summary>
    /// Reads realized fills and day-end snapshots against <paramref name="envelope"/>. A measure
    /// with fewer observations than the minimum on either side is reported as an insufficient sample.
    /// </summary>
    public static ExpectedBehaviourComparison Compare(
        ExpectedBehaviourEnvelope envelope,
        IReadOnlyList<FillEvent> realizedFills,
        IReadOnlyList<PortfolioSnapshot> realizedSnapshots,
        int minimumTrades = DefaultMinimumTrades,
        int minimumDays = DefaultMinimumDays)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(realizedFills);
        ArgumentNullException.ThrowIfNull(realizedSnapshots);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumTrades, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumDays, 1);

        var observed = Observe([(realizedFills, realizedSnapshots)]);
        var tradeReturns = observed.Trades.Select(static trade => trade.ReturnBps).ToArray();
        var measures = new[]
        {
            Distribution(ExpectedBehaviourTokens.MeasureTradeReturnBps, tradeReturns, envelope.TradeReturnBps,
                envelope.TradeCount, minimumTrades, "closed trades"),
            Single(ExpectedBehaviourTokens.MeasureHitRate, observed.HitRate, envelope.HitRate,
                observed.Trades.Count, envelope.TradeCount, minimumTrades, "closed trades"),
            Single(ExpectedBehaviourTokens.MeasureMeanHoldingPeriodHours, observed.MeanHoldingHours, envelope.MeanHoldingPeriodHours,
                observed.Trades.Count, envelope.TradeCount, minimumTrades, "closed trades"),
            Distribution(ExpectedBehaviourTokens.MeasureDailyReturnBps, observed.DailyReturnsBps, envelope.DailyReturnBps,
                envelope.DayCount, minimumDays, "day-end observations"),
            Single(ExpectedBehaviourTokens.MeasureMeanDailyTurnover, observed.MeanTurnover, envelope.MeanDailyTurnover,
                observed.TurnoverDays, envelope.DayCount, minimumDays, "day-end observations"),
            Single(ExpectedBehaviourTokens.MeasureCommissionCostBps, observed.CommissionBps, envelope.CommissionCostBps,
                observed.FillCount, envelope.FillCount, minimumTrades, "fills")
        };

        return new ExpectedBehaviourComparison(
            envelope.Basis, envelope.IsInSample, minimumTrades, minimumDays, measures,
            ExpectedBehaviourComparison.ComparisonMethod);
    }

    /// <summary>The band of <paramref name="value"/> among the envelope percentiles. A value on a boundary falls in the inner band.</summary>
    public static string Place(decimal value, BehaviourQuantiles envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (value < envelope.P5)
            return ExpectedBehaviourTokens.BandBelowP5;
        if (value < envelope.P25)
            return ExpectedBehaviourTokens.BandP5ToP25;
        if (value <= envelope.P75)
            return ExpectedBehaviourTokens.BandP25ToP75;
        if (value <= envelope.P95)
            return ExpectedBehaviourTokens.BandP75ToP95;
        return ExpectedBehaviourTokens.BandAboveP95;
    }

    /// <summary>Linearly interpolated percentiles; null for an empty sample.</summary>
    public static BehaviourQuantiles? Quantiles(IReadOnlyList<decimal> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
            return null;
        var sorted = values.Order().ToArray();
        return new BehaviourQuantiles(
            Percentile(sorted, 0.05m), Percentile(sorted, 0.25m), Percentile(sorted, 0.50m),
            Percentile(sorted, 0.75m), Percentile(sorted, 0.95m));
    }

    /// <summary>
    /// Matches fills first-in first-out per account and symbol into closed trades. A fill that
    /// reverses a position closes the open lots and opens the remainder on the other side.
    /// </summary>
    internal static IReadOnlyList<ClosedTrade> ReconstructTrades(IEnumerable<FillEvent> fills)
    {
        var open = new Dictionary<string, Queue<OpenLot>>(StringComparer.OrdinalIgnoreCase);
        var trades = new List<ClosedTrade>();
        foreach (var fill in fills.OrderBy(static fill => fill.FilledAt))
        {
            if (fill.FilledQuantity == 0 || fill.FillPrice <= 0m)
                continue;
            var key = $"{fill.AccountId}|{fill.Symbol}";
            if (!open.TryGetValue(key, out var lots))
                open[key] = lots = new Queue<OpenLot>();

            var commissionPerUnit = fill.Commission / Math.Abs(fill.FilledQuantity);
            var remaining = fill.FilledQuantity;
            while (remaining != 0 && lots.Count > 0 && Math.Sign(lots.Peek().Quantity) != Math.Sign(remaining))
            {
                var lot = lots.Peek();
                var direction = Math.Sign(lot.Quantity);
                var closed = Math.Min(Math.Abs(lot.Quantity), Math.Abs(remaining));
                var gross = direction * (fill.FillPrice - lot.Price) * closed;
                var costs = (lot.CommissionPerUnit + commissionPerUnit) * closed;
                var entryNotional = lot.Price * closed;
                trades.Add(new ClosedTrade(
                    fill.Symbol,
                    (gross - costs) / entryNotional * 10_000m,
                    fill.FilledAt - lot.OpenedAt));
                lot.Quantity -= direction * closed;
                remaining += direction * closed;
                if (lot.Quantity == 0)
                    lots.Dequeue();
            }

            if (remaining != 0)
                lots.Enqueue(new OpenLot(remaining, fill.FillPrice, commissionPerUnit, fill.FilledAt));
        }

        return trades;
    }

    private static Observation Observe(IEnumerable<(IReadOnlyList<FillEvent> Fills, IReadOnlyList<PortfolioSnapshot> Snapshots)> samples)
    {
        var trades = new List<ClosedTrade>();
        var dailyReturns = new List<decimal>();
        var turnovers = new List<decimal>();
        var commissions = 0m;
        var notional = 0m;
        var fillCount = 0;
        foreach (var (fills, snapshots) in samples)
        {
            var usable = (fills ?? []).Where(static fill => fill.FilledQuantity != 0 && fill.FillPrice > 0m).ToArray();
            trades.AddRange(ReconstructTrades(usable));
            fillCount += usable.Length;
            foreach (var fill in usable)
            {
                commissions += fill.Commission;
                notional += Math.Abs(fill.FilledQuantity) * fill.FillPrice;
            }

            var days = (snapshots ?? []).OrderBy(static snapshot => snapshot.Date).ToArray();
            var notionalByDay = usable
                .GroupBy(static fill => DateOnly.FromDateTime(fill.FilledAt.UtcDateTime))
                .ToDictionary(static group => group.Key, static group => group.Sum(static fill => Math.Abs(fill.FilledQuantity) * fill.FillPrice));
            for (var index = 0; index < days.Length; index++)
            {
                if (days[index].TotalEquity > 0m)
                    turnovers.Add(notionalByDay.GetValueOrDefault(days[index].Date) / days[index].TotalEquity);
                if (index > 0 && days[index - 1].TotalEquity > 0m)
                    dailyReturns.Add((days[index].TotalEquity - days[index - 1].TotalEquity) / days[index - 1].TotalEquity * 10_000m);
            }
        }

        return new Observation(
            trades,
            dailyReturns,
            turnovers.Count,
            fillCount,
            trades.Count == 0 ? null : (decimal)trades.Count(static trade => trade.ReturnBps > 0m) / trades.Count,
            trades.Count == 0 ? null : (decimal)trades.Average(static trade => trade.Holding.TotalHours),
            turnovers.Count == 0 ? null : turnovers.Average(),
            notional > 0m ? commissions / notional * 10_000m : null);
    }

    private static ExpectedBehaviourMeasureReading Distribution(
        string measure, IReadOnlyList<decimal> realized, BehaviourQuantiles? envelope, int envelopeCount, int minimum, string unit)
    {
        if (envelope is null || realized.Count == 0)
        {
            return new(measure, ExpectedBehaviourTokens.StatusUnavailable, realized.Count, envelopeCount,
                Realized: Quantiles(realized)?.P50, Expected: envelope?.P50, envelope, Band: null, null, null,
                envelope is null ? $"The envelope recorded no {unit}." : $"The realized run has no {unit} yet.");
        }

        var median = Quantiles(realized)!.P50;
        if (realized.Count < minimum || envelopeCount < minimum)
        {
            return new(measure, ExpectedBehaviourTokens.StatusInsufficientSample, realized.Count, envelopeCount,
                median, envelope.P50, envelope, Band: null, null, null,
                Insufficient(realized.Count, envelopeCount, minimum, unit));
        }

        var below = (decimal)realized.Count(value => value < envelope.P5) / realized.Count;
        var above = (decimal)realized.Count(value => value > envelope.P95) / realized.Count;
        var band = Place(median, envelope);
        return new(measure, ExpectedBehaviourTokens.StatusPlaced, realized.Count, envelopeCount,
            median, envelope.P50, envelope, band, below, above,
            string.Create(CultureInfo.InvariantCulture,
                $"The realized median of {realized.Count} {unit} falls in the {band} band of the envelope."));
    }

    private static ExpectedBehaviourMeasureReading Single(
        string measure, decimal? realized, decimal? expected, int realizedCount, int envelopeCount, int minimum, string unit)
    {
        if (realized is null || expected is null)
        {
            return new(measure, ExpectedBehaviourTokens.StatusUnavailable, realizedCount, envelopeCount,
                realized, expected, Envelope: null, Band: null, null, null,
                expected is null ? "The envelope recorded no figure for this measure." : "The realized run has no figure for this measure yet.");
        }

        if (realizedCount < minimum || envelopeCount < minimum)
        {
            return new(measure, ExpectedBehaviourTokens.StatusInsufficientSample, realizedCount, envelopeCount,
                realized, expected, Envelope: null, Band: null, null, null,
                Insufficient(realizedCount, envelopeCount, minimum, unit));
        }

        return new(measure, ExpectedBehaviourTokens.StatusPlaced, realizedCount, envelopeCount,
            realized, expected, Envelope: null, Band: null, null, null,
            "The realized and envelope figures are stated side by side; no band applies to a single figure.");
    }

    private static string Insufficient(int realized, int envelope, int minimum, string unit) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Insufficient sample: {realized} realized and {envelope} envelope {unit}; at least {minimum} are needed on each side before a figure is placed.");

    private static decimal Percentile(decimal[] sorted, decimal fraction)
    {
        if (sorted.Length == 1)
            return sorted[0];
        var position = fraction * (sorted.Length - 1);
        var lower = (int)decimal.Floor(position);
        var upper = Math.Min(lower + 1, sorted.Length - 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    internal readonly record struct ClosedTrade(string Symbol, decimal ReturnBps, TimeSpan Holding);

    private sealed class OpenLot(long quantity, decimal price, decimal commissionPerUnit, DateTimeOffset openedAt)
    {
        public long Quantity { get; set; } = quantity;
        public decimal Price { get; } = price;
        public decimal CommissionPerUnit { get; } = commissionPerUnit;
        public DateTimeOffset OpenedAt { get; } = openedAt;
    }

    private sealed record Observation(
        IReadOnlyList<ClosedTrade> Trades,
        IReadOnlyList<decimal> DailyReturnsBps,
        int TurnoverDays,
        int FillCount,
        decimal? HitRate,
        decimal? MeanHoldingHours,
        decimal? MeanTurnover,
        decimal? CommissionBps);
}
