using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;

namespace Meridian.Ui.Shared.Services;

/// <summary>Project only the durable, admitted population. Monitoring counters never filter this set.</summary>
public static class StrategyAccountingInvestigation
{
    public static IEnumerable<JournalOrder> Admitted(StrategyRunEntry run, ExecutionAttemptSnapshot snapshot,
        CancellationToken ct)
    {
        foreach (var order in snapshot.Attempts)
        {
            ct.ThrowIfCancellationRequested();
            if (run.FundAccountId != order.AccountId || order.AccountId == Guid.Empty
                || string.IsNullOrWhiteSpace(run.StrategyId) || run.StrategyId != order.StrategyId
                || string.IsNullOrWhiteSpace(run.RunId) || string.IsNullOrWhiteSpace(order.OrderId)
                || !Guid.TryParseExact(order.AttemptId, "N", out var attempt) || attempt == Guid.Empty
                || order.Scope.Split(':', 2) is not [var environment, var identity] || string.IsNullOrWhiteSpace(identity)
                || !(run.RunType == RunType.Paper && environment is "local-paper" or "paper"
                    || run.RunType == RunType.Live && environment == "live"))
                continue;

            var admitted = false;
            var conflict = false;
            foreach (var e in order.Events)
            {
                if (e.Scope != order.Scope || e.AccountId != order.AccountId || e.OrderId != order.OrderId
                    || e.AttemptId != attempt || e.Report is { } r && (r.OrderId != order.OrderId
                        || r.Symbol != order.Symbol || r.Side.ToString() != order.Side
                        || r.AccountingRunId is not null && r.AccountingRunId != run.RunId))
                    conflict = true;
                if (e.State is not { } state)
                    continue;
                if (state.AccountingRunId != run.RunId || state.StrategyId != run.StrategyId
                    || state.FundAccountId != run.FundAccountId || state.JournalAttemptId != attempt
                    || state.OrderId != order.OrderId || state.Symbol != order.Symbol || state.Side.ToString() != order.Side
                    || state.StrategyArtifactId != run.StrategyArtifactId)
                    conflict = true;
                else
                    admitted = true;
            }
            if (admitted && !conflict)
                yield return order;
        }
    }

    public static StrategyAttemptEvidence Project(JournalOrder order)
    {
        var admission = order.Events.First(e => e.State is not null);
        var flags = new List<string>();
        var fills = new List<StrategyExecutionEvidence>();
        var reports = order.Events.Where(e => e.Report?.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill)
            .Take(OrderBookingProjection.MaxFills + 1).ToArray();
        var conflict = order.Events.Any(e => e.State?.RoutedNotional is not null) || order.Quantity <= 0 || order.FilledQuantity < 0 || order.FilledQuantity > order.Quantity;
        var limited = reports.Length > OrderBookingProjection.MaxFills;
        if (!limited)
        {
            var increments = OrderBookingProjection.RetainedFills(order);
            var seen = new HashSet<Guid>();
            var index = 0;
            foreach (var group in reports.GroupBy(e => e.Report!.FilledQuantity).OrderBy(g => g.Key))
            {
                var e = group.First();
                var r = e.Report!;
                if (group.Key <= 0 || group.Skip(1).Any(item => PaperSessionFillRecord.ComputeCanonicalHash(item.Report!) != PaperSessionFillRecord.ComputeCanonicalHash(r)) || index >= increments.Count)
                {
                    conflict = true;
                    break;
                }
                var increment = increments[index++];
                if (increment.FillId is { } id && !seen.Add(id)
                    || r.LastFillQuantity is { } last && last != increment.Quantity
                    || r.AccountingSecurityId is { } security && security != admission.State!.AccountingSecurityId)
                    conflict = true;
                var price = r.FillPriceIsCumulativeAverage && index > 1 ? null : r.FillPrice;
                fills.Add(new(increment.FillId, e.EventId, e.RecordedAt, r.Timestamp, Exact(increment.Quantity)!,
                    r.LotUnitKind?.ToString(), Exact(price), Exact(r.BookedMoneyMultiplier),
                    Exact(r.Commission), Exact(r.Fees), r.AccountingSecurityId, "NotChecked"));
            }
            if (increments.Sum(i => i.Quantity) != order.FilledQuantity)
                conflict = true;
        }
        if (conflict || limited)
        {
            fills.Clear();
            flags.Add(limited ? "Fill limit exceeded" : "Conflicting or incomplete execution history");
        }
        if (fills.Any(f => f.FillId is null))
            flags.Add("Fill identity unavailable");
        if (fills.Any(f => f.Commission is null || f.Fees is null))
            flags.Add("Charge evidence incomplete");
        if (order.FilledQuantity > 0)
            flags.Add("Posting, acknowledgement and statement allocation unverified");

        var terminal = order.Events.LastOrDefault(e => e.Report is not null)?.Report;
        var cancelled = terminal is { OrderStatus: OrderStatus.Cancelled, ReportType: ExecutionReportType.Cancelled } && order.Status == "Cancelled"
            && terminal.FilledQuantity == order.FilledQuantity;
        var known = !limited && !conflict && fills.All(f => f.FillId.HasValue);
        decimal? remaining = known && !order.Events.Any(e => e.Modification is not null)
            ? order.Quantity - order.FilledQuantity : null;
        if (remaining is null || order.Status is "Rejected" or "Expired" || order.Status == "Filled" && remaining != 0)
            remaining = null;
        if (!cancelled && remaining != 0m)
            flags.Add("Working or uncertain order");
        if (!cancelled && (order.Status == "PendingCancel" || order.Events.Any(e => e.Kind is "CancelIntent" or "CancelOutcomeUnconfirmed")))
            flags.Add("Verify cancellation");
        if (order.Events.Any(e => e.Modification is not null || e.Kind is "ReplaceIntent" or "ReplaceOutcomeUnconfirmed"))
            flags.Add("Verify replacement");
        if (order.Status == "PendingNew" || order.Events.Any(e => e.Kind == "Dispatch") && terminal is null)
            flags.Add("Verify submission");
        return new(order.OrderId, order.AttemptId!, order.Scope.Split(':')[0], order.Symbol, order.Side, order.Status,
            admission.State!.RoutedNotional is null ? Exact(order.Quantity)! : "unknown", known ? Exact(order.FilledQuantity) : null, Exact(cancelled && remaining.HasValue ? 0m : remaining),
            cancelled ? Exact(remaining) : null, admission.EventId, admission.RecordedAt, fills, flags);
    }

    private static string? Exact(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);
}
