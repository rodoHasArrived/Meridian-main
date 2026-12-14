using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>Whether an order's fill prices could be measured against its dispatch reference.</summary>
public static class JournalExecutionQualityCoverage
{
    /// <summary>Every retained fill is priced and a reference price was retained at dispatch.</summary>
    public const string Measured = "measured";

    /// <summary>The order has no retained fill.</summary>
    public const string Unfilled = "unfilled";

    /// <summary>No reference price was retained when the order was dispatched.</summary>
    public const string NoReference = "no-reference";

    /// <summary>The retained fills are unpriced or fall short of the quantity known to have filled.</summary>
    public const string FillsIncomplete = "fills-incomplete";

    /// <summary>
    /// The retained quote was observed more than <see cref="ExecutionJournal.MaxReferenceAgeSeconds"/>
    /// seconds before the order was dispatched, or after it, so it does not describe the market the order met.
    /// </summary>
    public const string StaleReference = "stale-reference";

    /// <summary>The order was not recorded as a US-dollar US equity, so price times quantity is not known to be its value.</summary>
    public const string UnsupportedInstrument = "unsupported-instrument";
}

/// <summary>One order's fills measured against the quote retained when it was dispatched.</summary>
/// <param name="OrderId">The order.</param>
/// <param name="AttemptId">The routed attempt, where the journal distinguishes several.</param>
/// <param name="Quantity">Quantity ordered.</param>
/// <param name="FilledQuantity">Quantity known to have filled.</param>
/// <param name="UnfilledQuantity">Quantity ordered and not filled. Its cost is not estimated.</param>
/// <param name="AverageFillPrice">Quantity-weighted price of the retained fills; null when they are incomplete.</param>
/// <param name="ReferencePrice">The quote retained at dispatch.</param>
/// <param name="ReferenceObservedAt">When that quote was observed.</param>
/// <param name="ReferenceSource">Where it came from.</param>
/// <param name="ReferenceAgeSeconds">How old the quote already was when the order was dispatched; null without a dispatch record.</param>
/// <param name="PriceShortfall">
/// What the fills cost against the reference, in the account's currency: positive when a buy
/// filled above it or a sell below it, negative when the fills were better. Null unless
/// <paramref name="Coverage"/> is <see cref="JournalExecutionQualityCoverage.Measured"/>.
/// </param>
/// <param name="PriceShortfallBasisPoints"><paramref name="PriceShortfall"/> over the filled quantity valued at the reference.</param>
/// <param name="Commissions">Commissions on the retained fills; null when any fill does not report one.</param>
/// <param name="Fees">Fees on the retained fills; null when any fill does not report them.</param>
/// <param name="SecondsToFirstFill">From the dispatch record to the first fill.</param>
/// <param name="SecondsToLastFill">From the dispatch record to the last retained fill.</param>
/// <param name="Coverage">One of <see cref="JournalExecutionQualityCoverage"/>.</param>
public sealed record JournalExecutionQualityOrder(
    string OrderId, string? AttemptId, string Symbol, string Side, string Status,
    string? StrategyId, string? RunId, string? Tag,
    decimal Quantity, decimal FilledQuantity, decimal UnfilledQuantity, decimal? AverageFillPrice,
    decimal? ReferencePrice, DateTimeOffset? ReferenceObservedAt, string? ReferenceSource, double? ReferenceAgeSeconds,
    decimal? PriceShortfall, decimal? PriceShortfallBasisPoints, decimal? Commissions, decimal? Fees,
    double? SecondsToFirstFill, double? SecondsToLastFill, DateTimeOffset UpdatedAt, string Coverage)
{
    /// <summary>Separate cash charge. Price impact embedded in a fill is never added here.</summary>
    public decimal? SlippageCost { get; init; }

    /// <summary>Signed fill consideration less explicit charges, independent of the quote. No settlement or posting is implied.</summary>
    public decimal? NetFillCashFlow { get; init; }

    /// <summary>Price coverage, or charges-incomplete when prices but not all charges are measured.</summary>
    public string CostCoverage { get; init; } = Coverage;

    /// <summary>Present only with both price and explicit charge evidence.</summary>
    public JournalExecutionCost? Cost { get; init; }
}

/// <summary>Measured orders added up under one key. Money figures cover the measured orders only.</summary>
/// <param name="Key">The strategy or symbol; null for orders that carry none.</param>
/// <param name="FilledOrders">Orders with a retained fill.</param>
/// <param name="MeasuredOrders">Of those, orders whose shortfall could be measured.</param>
/// <param name="ReferenceValue">The measured orders' filled quantity valued at their references.</param>
/// <param name="PriceShortfall">Their combined shortfall; null when none was measured.</param>
/// <param name="PriceShortfallBasisPoints"><paramref name="PriceShortfall"/> over <paramref name="ReferenceValue"/>.</param>
/// <param name="Commissions">Commissions on the measured orders; null when any of them has an unreported commission.</param>
/// <param name="Fees">Fees on the measured orders; null when any of them has unreported fees.</param>
public sealed record JournalExecutionQualityGroup(
    string? Key, int FilledOrders, int MeasuredOrders, decimal ReferenceValue,
    decimal? PriceShortfall, decimal? PriceShortfallBasisPoints, decimal? Commissions, decimal? Fees)
{
    /// <summary>Totals for the strictly covered subset. Its denominator can differ from ReferenceValue above.</summary>
    public JournalExecutionCost? Cost { get; init; }
}

/// <summary>
/// Comparison on filled USD equity units with a fresh dispatch quote and complete explicit charges.
/// Positive excess means over the user-supplied allowance. These figures never post to a book.
/// </summary>
public sealed record JournalExecutionCost(
    int CoveredOrders, decimal ReferenceValue, decimal PriceShortfall, decimal Commissions,
    decimal Fees, decimal SlippageCost, decimal? BudgetAmount)
{
    public decimal TotalCost => PriceShortfall + Commissions + Fees + SlippageCost;
    public decimal TotalCostBasisPoints => Math.Round(TotalCost / ReferenceValue * 10_000m, 2);
    public decimal? ExcessCost => TotalCost - BudgetAmount;
}

/// <summary>Execution quality for one account's retained orders.</summary>
/// <param name="Orders">Every order dispatched in the window, newest first. An order belongs to one window however long it took to fill.</param>
/// <param name="Total">All of them added up.</param>
/// <param name="ByStrategy">Added up by originating strategy.</param>
/// <param name="BySymbol">Added up by symbol.</param>
/// <param name="Method">How the figures were made, in words.</param>
public sealed record JournalExecutionQuality(
    IReadOnlyList<JournalExecutionQualityOrder> Orders,
    JournalExecutionQualityGroup Total,
    IReadOnlyList<JournalExecutionQualityGroup> ByStrategy,
    IReadOnlyList<JournalExecutionQualityGroup> BySymbol,
    string Method = JournalExecutionQuality.DispatchReferenceMethod)
{
    public Guid AccountId { get; init; }
    public string? RunId { get; init; }
    public decimal? BudgetBasisPoints { get; init; }

    /// <summary>The one method this report uses.</summary>
    public const string DispatchReferenceMethod =
        "Each order's retained fills against the quote retained when it was dispatched. " +
        "The time between a strategy's decision and dispatch, and quantity left unfilled, are not priced.";
}

public sealed partial class ExecutionJournal
{
    /// <summary>
    /// The oldest a dispatch quote may be and still be measured against: the same 30 seconds
    /// order admission accepts a quote for.
    /// </summary>
    public const int MaxReferenceAgeSeconds = 30;

    /// <summary>An analytical allowance between zero and the entire reference value.</summary>
    public const decimal MaxBudgetBasisPoints = 10_000m;

    /// <summary>
    /// Measures each retained order's fills against the quote retained when it was dispatched,
    /// and adds the measured orders up by strategy and by symbol. <paramref name="from"/> and
    /// <paramref name="to"/> select orders by when they were dispatched. An order that cannot be
    /// measured is listed with the reason and left out of the money totals, which say how many
    /// orders they cover. This reads retained evidence only: it posts nothing and changes no order.
    /// </summary>
    public async Task<JournalExecutionQuality> ExecutionQualityAsync(Guid accountId, CancellationToken ct = default,
        string? scope = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
        decimal? budgetBasisPoints = null, string? runId = null)
    {
        if (budgetBasisPoints is < 0m or > MaxBudgetBasisPoints)
            throw new ArgumentOutOfRangeException(nameof(budgetBasisPoints));
        if (runId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var orders = await OrdersAsync(accountId, take: int.MaxValue, ct: ct, scope: scope).ConfigureAwait(false);
        bool InWindow(DateTimeOffset at) => (from is null || at >= from) && (to is null || at < to);
        // An order is placed in the window it was dispatched in and measured over all its fills,
        // so adjacent windows never count the same order twice.
        var rows = orders
            .Where(order => runId is null || string.Equals(order.RunId, runId, StringComparison.Ordinal))
            .Where(order => order.Events.Any(entry => entry.Kind is "Dispatch" or "LegacyOrder") || order.FilledQuantity > 0m)
            .Where(order => InWindow(order.Events.FirstOrDefault(entry => entry.Kind == "Dispatch")?.RecordedAt ?? order.CreatedAt))
            .Select(order =>
            {
                ct.ThrowIfCancellationRequested();
                return Measure(order, budgetBasisPoints);
            })
            .OrderByDescending(row => row.UpdatedAt).ThenBy(row => row.OrderId, StringComparer.Ordinal)
            .ToArray();
        return new(rows, Group(null, rows, budgetBasisPoints),
            [.. rows.GroupBy(row => row.StrategyId).Select(group => Group(group.Key, group, budgetBasisPoints)).OrderBy(group => group.Key, StringComparer.Ordinal)],
            [.. rows.GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase).Select(group => Group(group.Key, group, budgetBasisPoints)).OrderBy(group => group.Key, StringComparer.Ordinal)])
        { AccountId = accountId, RunId = runId, BudgetBasisPoints = budgetBasisPoints };
    }

    private static JournalExecutionQualityOrder Measure(JournalOrder order, decimal? budgetBasisPoints)
    {
        var fills = new List<JournalFill>();
        var complete = CollectFills(order, fills);
        var dispatch = order.Events.FirstOrDefault(entry => entry.Kind == "Dispatch");
        var reference = dispatch?.Reference;
        var quantity = fills.Sum(fill => fill.Quantity);
        var supported = SupportsUsdEquity(order);
        var buy = string.Equals(order.Side, nameof(OrderSide.Buy), StringComparison.Ordinal);
        var coverage =
            order.FilledQuantity <= 0m ? JournalExecutionQualityCoverage.Unfilled
            : !complete || quantity <= 0m || !(buy || string.Equals(order.Side, nameof(OrderSide.Sell), StringComparison.Ordinal))
                ? JournalExecutionQualityCoverage.FillsIncomplete
            : !supported ? JournalExecutionQualityCoverage.UnsupportedInstrument
            : ReferenceCoverage(dispatch);
        var priced = complete && quantity > 0m;
        decimal? average = priced ? fills.Sum(fill => fill.Quantity * fill.Price) / quantity : null;
        decimal? shortfall = null, basisPoints = null;
        if (coverage == JournalExecutionQualityCoverage.Measured)
        {
            shortfall = fills.Sum(fill => (fill.Price - reference!.Price) * fill.Quantity) * (buy ? 1m : -1m);
            basisPoints = Math.Round(shortfall.Value / (reference!.Price * quantity) * 10_000m, 2);
        }

        decimal? commissions = priced && fills.All(fill => fill.Report.Commission.HasValue) ? fills.Sum(fill => fill.Report.Commission!.Value) : null;
        decimal? fees = priced && fills.All(fill => fill.Report.Fees.HasValue) ? fills.Sum(fill => fill.Report.Fees!.Value) : null;
        decimal? slippage = priced && fills.All(fill => fill.Report.SlippageCost is >= 0m)
            ? fills.Sum(fill => fill.Report.SlippageCost!.Value) : null;
        var cash = priced && supported
            ? NetFillCashFlow(fills) : null;
        JournalExecutionCost? cost = null;
        if (shortfall is { } impact && cash.HasValue)
        {
            var referenceValue = reference!.Price * quantity;
            cost = new(1, referenceValue, impact, commissions!.Value, fees!.Value, slippage!.Value,
                Allowance(referenceValue, budgetBasisPoints));
        }

        double? Since(DateTimeOffset? at) => dispatch is not null && at is { } value ? (value - dispatch.RecordedAt).TotalSeconds : null;
        return new(order.OrderId, order.AttemptId, order.Symbol, order.Side, order.Status, order.StrategyId, order.RunId, order.Tag,
            order.Quantity, order.FilledQuantity, Math.Max(order.Quantity - order.FilledQuantity, 0m), average,
            reference?.Price, reference?.ObservedAt, reference?.Source,
            dispatch is not null && reference is not null ? (dispatch.RecordedAt - reference.ObservedAt).TotalSeconds : null,
            shortfall, basisPoints, commissions, fees,
            Since(fills.Count > 0 ? fills.Min(fill => fill.Report.Timestamp) : null),
            Since(fills.Count > 0 ? fills.Max(fill => fill.Report.Timestamp) : null),
            order.UpdatedAt, coverage)
        {
            SlippageCost = slippage,
            NetFillCashFlow = cash,
            CostCoverage = coverage == JournalExecutionQualityCoverage.Measured && cost is null ? "charges-incomplete" : coverage,
            Cost = cost
        };
    }

    private static JournalExecutionQualityGroup Group(string? key, IEnumerable<JournalExecutionQualityOrder> rows, decimal? budgetBasisPoints)
    {
        var filled = rows.Where(row => row.FilledQuantity > 0m).ToArray();
        var measured = filled.Where(row => row.Coverage == JournalExecutionQualityCoverage.Measured).ToArray();
        // A measured order's filled quantity at its reference is its shortfall's own denominator.
        var referenceValue = measured.Sum(row => row.ReferencePrice!.Value * row.FilledQuantity);
        decimal? shortfall = measured.Length > 0 ? measured.Sum(row => row.PriceShortfall!.Value) : null;
        var costs = measured.Select(row => row.Cost).OfType<JournalExecutionCost>().ToArray();
        var coveredValue = costs.Sum(cost => cost.ReferenceValue);
        return new(key, filled.Length, measured.Length, referenceValue, shortfall,
            shortfall is { } value && referenceValue > 0m ? Math.Round(value / referenceValue * 10_000m, 2) : null,
            measured.Length > 0 && measured.All(row => row.Commissions.HasValue) ? measured.Sum(row => row.Commissions!.Value) : null,
            measured.Length > 0 && measured.All(row => row.Fees.HasValue) ? measured.Sum(row => row.Fees!.Value) : null)
        {
            Cost = costs.Length == 0 ? null : new(costs.Length, coveredValue, costs.Sum(cost => cost.PriceShortfall),
                costs.Sum(cost => cost.Commissions), costs.Sum(cost => cost.Fees), costs.Sum(cost => cost.SlippageCost),
                Allowance(coveredValue, budgetBasisPoints))
        };
    }

    private static decimal? Allowance(decimal referenceValue, decimal? budgetBasisPoints) =>
        referenceValue * (budgetBasisPoints / 10_000m);

    // Dispatch identifies the permitted reporting basis. Later evidence can contradict it,
    // but cannot upgrade a missing classification or supply a different money multiplier.
    private static bool SupportsUsdEquity(JournalOrder order)
    {
        var dispatch = order.Events.FirstOrDefault(entry => entry.Kind == "Dispatch");
        if (dispatch?.ReportingAssetClass != ExecutionReportingAssetClasses.UsdUsEquity
            || dispatch.Request?.OptionContract is not null || dispatch.Request?.Legs is { Count: > 0 })
            return false;
        var security = dispatch.Request?.SecurityId;
        foreach (var entry in order.Events)
        {
            if (entry.State is { } state && (state.ContractMultiplier != 1m || state.UsesFaceValuePercentageOfPar
                || state.OptionContract is not null || state.Legs is { Count: > 0 }))
                return false;
            if (entry.Report is { } report && (report.OptionContract is not null || report.UsesFaceValuePercentageOfPar
                || report.BookedVariationMargin == true || report.BookedMoneyMultiplier is not (null or 1m)
                || report.LotMultiplier is not (null or 1m) || report.LotUnitKind is not (null or SecurityLotUnitKind.Shares)
                || report.AccruedInterestPer100 is not null || report.Legs is { Count: > 0 }
                || report.AssetClass is { Length: > 0 } asset
                    && !ProviderAssetClassCodeCatalog.IsCodeIgnoreCase(asset, SecurityAssetClassNames.Equity,
                        ProviderAssetClassCodeProviders.Alpaca, ProviderAssetClassCodeProviders.Meridian)
                    && !asset.Equals(ExecutionReportingAssetClasses.UsdUsEquity, StringComparison.OrdinalIgnoreCase)))
                return false;
            var id = entry.Report?.SecurityId ?? entry.State?.SecurityId;
            if (id.HasValue && security.HasValue && id != security)
                return false;
            security ??= id;
        }
        return true;
    }

    // Summary and execution quality use different windows, but the same dispatch-time evidence.
    private static string ReferenceCoverage(ExecutionJournalEntry? dispatch) =>
        dispatch?.ReportingAssetClass != ExecutionReportingAssetClasses.UsdUsEquity
            ? JournalExecutionQualityCoverage.UnsupportedInstrument
            : dispatch.Reference is not { Price: > 0m } reference ? JournalExecutionQualityCoverage.NoReference
            : (dispatch.RecordedAt - reference.ObservedAt).TotalSeconds is < 0d or > MaxReferenceAgeSeconds
                ? JournalExecutionQualityCoverage.StaleReference
                : JournalExecutionQualityCoverage.Measured;
}
