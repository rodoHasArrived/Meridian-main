using Meridian.Execution.Sdk;
using Meridian.Ledger;

namespace Meridian.Execution.Services;

public sealed partial class ExecutionJournal
{
    public async Task<JournalSummary> SummaryAsync(Guid accountId, CancellationToken ct = default, string? scope = null,
        DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        // One snapshot for both the lots and their opening/gap evidence.
        var retained = (await ReadAsync(accountId, ct).ConfigureAwait(false)).Where(entry => scope is null || entry.Scope == scope).ToArray();
        var orders = GroupAttempts(retained, scope).Select(attempt => ProjectOrder(accountId, attempt)).ToArray();
        var fills = new List<JournalFill>();
        var economicsComplete = orders.Length > 0;
        foreach (var order in orders)
            economicsComplete &= CollectFills(order, fills);
        // Report only evidence-backed costs. Null is distinct from a broker-reported zero.
        bool InWindow(DateTimeOffset at) => (from is null || at >= from) && (to is null || at < to);
        var windowFills = fills.Where(fill => InWindow(fill.Report.Timestamp)).ToArray();
        decimal? commissions = windowFills.All(fill => fill.Report.Commission.HasValue) ? windowFills.Sum(fill => fill.Report.Commission!.Value) : null;
        decimal? fees = windowFills.All(fill => fill.Report.Fees.HasValue) ? windowFills.Sum(fill => fill.Report.Fees!.Value) : null;
        decimal? slippage = windowFills.Length > 0 && windowFills.All(fill => fill.Reference is not null)
            ? windowFills.Sum(fill => (fill.Price - fill.Reference!.Price) * fill.Quantity * (fill.Report.Side == OrderSide.Buy ? 1m : -1m)) : null;
        var economicOrders = orders.Where(order => order.FilledQuantity > 0m).ToArray();
        economicsComplete &= windowFills.Length > 0;
        var supportedEconomics = economicOrders.All(SupportsUsdEquity);
        if (!supportedEconomics)
            slippage = null;
        // An initial holding or unknown history cannot be reconstructed from executions alone.
        var lots = new Dictionary<string, List<ReportingLot>>(StringComparer.OrdinalIgnoreCase);
        var realized = 0m;
        var opening = retained.Where(entry => entry.Opening is not null).ToArray();
        var complete = economicsComplete && supportedEconomics && !retained.Any(entry => entry.Kind == "EconomicCoverageGap")
            && economicOrders.All(order => opening.Any(entry => entry.Scope == order.Scope && entry.Opening is { IsComplete: true, IsFlat: true }));
        if (!economicsComplete)
        { commissions = null; fees = null; slippage = null; }
        var cash = economicsComplete && supportedEconomics ? NetFillCashFlow(windowFills) : null;
        decimal? explicitSlippage = economicsComplete && supportedEconomics && windowFills.Length > 0
            && windowFills.All(fill => fill.Report.SlippageCost is >= 0m)
            ? windowFills.Sum(fill => fill.Report.SlippageCost!.Value) : null;
        var attributed = new List<JournalAttribution>();
        (decimal Basis, decimal Charges)? beginning = null;
        var allChargesKnown = true;
        (decimal Basis, decimal Charges) Inventory()
        {
            var openLots = lots.Values.SelectMany(book => book).ToArray();
            return (openLots.Sum(lot => lot.Basis), openLots.Sum(lot => lot.Costs!.Value));
        }
        // At equal timestamps use retained fill order across attempts, never dispatch order.
        // Within one attempt the cumulative quantities already determine increment order.
        var sequence = new Dictionary<ExecutionJournalEntry, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < retained.Length; index++)
            sequence[retained[index]] = index;
        foreach (var tied in fills.GroupBy(fill => (fill.Order.AttemptId, fill.Order.OrderId, fill.Order.Scope, fill.Report.Timestamp)))
        {
            if (tied.Count() < 2)
                continue;
            var slots = tied.Select(fill => sequence[fill.Source]).Order().ToArray();
            var i = 0;
            foreach (var fill in tied)
                sequence[fill.Source] = slots[i++];
        }
        foreach (var fill in fills.OrderBy(fill => fill.Report.Timestamp).ThenBy(fill => sequence[fill.Source]))
        {
            ct.ThrowIfCancellationRequested();
            if (to is { } until && fill.Report.Timestamp >= until)
                break;
            if (beginning is null && allChargesKnown && InWindow(fill.Report.Timestamp))
                beginning = Inventory();
            var symbolScope = $"{fill.Order.Scope}\0{fill.Order.Symbol}";
            if (!lots.TryGetValue(symbolScope, out var book))
                lots[symbolScope] = book = [];
            var costs = ExplicitCharges(fill);
            allChargesKnown &= costs.HasValue;
            // Legacy/broker FIFO historically used reported commissions and fees. Preserve that
            // basis outside local paper, but never use it to claim complete cash or budget coverage.
            if (fill.Report.SlippageCost is null && !fill.Order.Scope.StartsWith("local-paper:", StringComparison.Ordinal))
                costs = fill.Report.Commission + fill.Report.Fees;
            if (fill.Report.Side == OrderSide.Buy)
            { book.Add(new(fill.Quantity, fill.Quantity * fill.Price, costs, fill.Order.StrategyId, fill.Order.RunId, fill.Order.Tag)); continue; }
            var consumption = LotConsumption.Consume(book, fill.Quantity, lot => lot.Quantity);
            var relief = LotBasisRelief.Allocate(consumption.Slices, lot => lot.Quantity, lot => lot.Basis);
            var remainingExitCost = costs;
            var remainingQuantity = fill.Quantity;
            foreach (var slice in relief)
            {
                var lot = slice.Lot;
                var gross = slice.Quantity * fill.Price - slice.CostBasis;
                if (InWindow(fill.Report.Timestamp))
                    realized += gross;
                // Assign any decimal division residue to the last slice of each side.
                var entryCost = slice.ClosesLot ? lot.Costs : lot.Costs * slice.Quantity / lot.Quantity;
                var exitCost = slice.Quantity == remainingQuantity ? remainingExitCost : costs * slice.Quantity / fill.Quantity;
                remainingExitCost -= exitCost;
                remainingQuantity -= slice.Quantity;
                var allocated = entryCost + exitCost;
                if (InWindow(fill.Report.Timestamp))
                    attributed.Add(new(lot.StrategyId, lot.RunId, lot.Tag, gross, allocated.HasValue ? gross - allocated.Value : null));
                if (slice.ClosesLot)
                    book.Remove(lot);
                else
                    book[book.IndexOf(lot)] = lot with
                    {
                        Quantity = lot.Quantity - slice.Quantity,
                        Basis = lot.Basis - slice.CostBasis,
                        Costs = lot.Costs - entryCost
                    };
            }
            if (consumption.Shortfall > 0m)
                complete = false;
        }
        var attribution = attributed.GroupBy(row => (row.StrategyId, row.RunId, row.Tag)).Select(group => new JournalAttribution(
            group.Key.StrategyId, group.Key.RunId, group.Key.Tag, group.Sum(row => row.GrossRealizedPnl),
            complete && group.All(row => row.NetRealizedPnl.HasValue) ? group.Sum(row => row.NetRealizedPnl!.Value) : null)).ToArray();
        decimal? net = complete && attributed.All(row => row.NetRealizedPnl.HasValue) ? attributed.Sum(row => row.NetRealizedPnl!.Value) : null;
        JournalCashReconciliation? reconciliation = null;
        if (beginning is { } start && allChargesKnown && cash is { } flow && net is { } closed
            && economicOrders.Select(order => order.Scope).Distinct(StringComparer.Ordinal).Count() == 1)
        {
            var end = Inventory();
            reconciliation = new(start.Basis, end.Basis, start.Charges, end.Charges,
                flow + (end.Basis - start.Basis) + (end.Charges - start.Charges) - closed);
        }
        return new(orders.Count(order => order.Events.Any(entry => InWindow(entry.Report?.Timestamp ?? entry.ActivityFill?.FilledAt ?? entry.RecordedAt))),
            windowFills.Length, complete ? realized : null, commissions, fees, slippage,
            complete && commissions.HasValue && fees.HasValue && net.HasValue
                && windowFills.All(fill => !fill.Order.Scope.StartsWith("local-paper:", StringComparison.Ordinal) || ExplicitCharges(fill).HasValue)
                ? "retained-window" : "incomplete",
            NetRealizedPnl: net, Attributions: complete ? attribution : [])
        {
            ExplicitSlippageCost = explicitSlippage,
            NetFillCashFlow = cash,
            CashReconciliation = reconciliation
        };
    }

    private static decimal? ExplicitCharges(JournalFill fill) =>
        fill.Report is { Commission: >= 0m, Fees: >= 0m, SlippageCost: >= 0m }
            ? fill.Report.Commission + fill.Report.Fees + fill.Report.SlippageCost : null;

    // Do not add the analytical price shortfall. The traded prices already contain that effect.
    private static decimal? NetFillCashFlow(IReadOnlyList<JournalFill> fills)
    {
        if (fills.Count == 0)
            return null;
        var cash = 0m;
        foreach (var fill in fills)
        {
            if (ExplicitCharges(fill) is not { } charges)
                return null;
            cash += (fill.Report.Side == OrderSide.Buy ? -1m : 1m) * fill.Quantity * fill.Price - charges;
        }
        return cash;
    }
}
