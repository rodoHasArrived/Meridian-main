using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Execution;

public sealed partial class OrderManagementSystem
{
    private const string PaperInterruption =
        "The local paper simulator restarted and interrupted this order. Its unfilled quantity is no longer working. No order was resubmitted.";

    private async Task RecoverPaperInterruptionsAsync(ExecutionJournal journal, CancellationToken ct)
    {
        var prior = await journal.ReadRestoredAttemptsAsync(JournalScope, ct).ConfigureAwait(false);
        var settled = new Dictionary<(Guid? Account, string Order, Guid? Attempt), OrderState>();
        foreach (var attempt in prior.GroupBy(e => (e.AccountId, e.OrderId, e.AttemptId)))
        {
            ct.ThrowIfCancellationRequested();
            if (RecoveredPaperState(attempt) is not { } state)
                continue;

            // The simulator can stop between a report, its state checkpoint and its session
            // history append. Repair those projections in order, without routing or booking.
            if (!attempt.Any(e => e.State == state))
            {
                if (state.Status == OrderStatus.Interrupted)
                    await journal.AppendAsync(new(1, $"paper-interrupted:{state.OrderId}:{state.JournalAttemptId:N}",
                        JournalScope, state.FundAccountId, state.OrderId, "PaperOrderInterrupted", DateTimeOffset.UtcNow,
                        State: state, Detail: PaperInterruption, AttemptId: state.JournalAttemptId), ct).ConfigureAwait(false);
                else
                    await RecordJournalStateAsync(state, ct).ConfigureAwait(false);
            }
            if (_sessionPersistence is not null)
                settled.Add(attempt.Key, state);
        }

        if (_sessionPersistence is not null && settled.Count > 0)
            await _sessionPersistence.RecoverOrderHistoryAsync(settled, ct).ConfigureAwait(false);
    }

    private static OrderState? RecoveredPaperState(IEnumerable<ExecutionJournalEntry> entries)
    {
        var dispatch = entries.FirstOrDefault(e => e.Kind == "Dispatch");
        if (dispatch?.Request is not { } request || dispatch.AccountId != request.FundAccountId ||
            entries.Any(e => e.ActivityFill is not null || e.State?.BrokerAccountId is not null))
            return null;

        // A dispatch alone can precede a local refusal. Require the simulator's acknowledgement
        // of a working order. A broker's sandbox or a coincident client ID is insufficient.
        var reports = entries.Where(e => e.Report is not null).Select(e => e.Report!).ToArray();
        if (reports.Any(r => r.BrokerAccountId is not null || r.OrderId != dispatch.OrderId ||
                r.ClientOrderId is not null && r.ClientOrderId != dispatch.OrderId)
            || !reports.Any(r => r.GatewayOrderId?.StartsWith("PAPER-", StringComparison.Ordinal) == true &&
                r.OrderStatus is OrderStatus.Accepted or OrderStatus.PartiallyFilled))
            return null;

        var checkpoint = ExecutionJournal.LatestOrderState(entries);
        var state = checkpoint ?? new OrderState
        {
            OrderId = dispatch.OrderId,
            JournalAttemptId = dispatch.AttemptId,
            FundAccountId = dispatch.AccountId,
            Origin = dispatch.Authority?.Origin,
            CreatedAt = entries.First().RecordedAt,
            Symbol = request.Symbol,
            Side = request.Side,
            Type = request.Type,
            Quantity = request.Quantity,
            LimitPrice = request.LimitPrice,
            StopPrice = request.StopPrice,
            StrategyId = request.StrategyId,
            IntentId = request.IntentId,
            SessionIntent = request.SessionIntent,
            RunId = dispatch.Authority?.RunId,
            StrategyArtifactId = dispatch.Authority?.StrategyArtifactId,
            SecurityId = request.SecurityId,
            OptionContract = request.OptionContract,
            ContractMultiplier = OrderRiskSizingPolicy.ResolveContractMultiplier(request),
            Status = OrderStatus.PendingNew
        };
        if (state.JournalAttemptId != dispatch.AttemptId || state.FundAccountId != dispatch.AccountId ||
            state.OrderId != dispatch.OrderId)
            return null;
        if (OrderStatusFacts.IsTerminal(state.Status))
            return state;
        if (!OrderStatusFacts.IsWorking(state.Status))
            return null;

        var progressTime = state.LastUpdatedAt ?? state.CreatedAt;
        var afterCheckpoint = checkpoint is null;
        OrderModification? change = null;
        foreach (var entry in entries)
        {
            if (entry.Kind == "ReplaceIntent")
                change = entry.Modification;
            if (entry.State is not null && ReferenceEquals(entry.State, checkpoint))
                afterCheckpoint = true;
            if (entry.Report is not { } report)
                continue;
            if (report.ReportType is ExecutionReportType.CancelRejected or ExecutionReportType.ModificationRejected)
            {
                if (report.ReportType == ExecutionReportType.ModificationRejected)
                    change = null;
                continue;
            }

            // A larger balance needs both the submitted terms and their matching confirmation.
            // An intent on its own never authorizes a new quantity.
            if (report.ReportType == ExecutionReportType.Modified)
            {
                if (afterCheckpoint && change is not null && report.OrderStatus != OrderStatus.Rejected &&
                    (change.NewQuantity is null || change.NewQuantity == report.OrderQuantity))
                {
                    state = ApplyReport(state, ResolveIncrementPrice(state, report), change.NewQuantity) with
                    {
                        LimitPrice = change.NewLimitPrice ?? state.LimitPrice,
                        StopPrice = change.NewStopPrice ?? state.StopPrice
                    };
                }
                change = null;
            }
            else if (report.FilledQuantity > state.FilledQuantity || OrderStatusFacts.IsTerminal(report.OrderStatus))
                state = ApplyReport(state, ResolveIncrementPrice(state, report));
        }

        // Preserve the original age and progress. Only the interruption event dates detection.
        if (state.LastUpdatedAt < progressTime)
            state = state with { LastUpdatedAt = progressTime };
        if (OrderStatusFacts.IsTerminal(state.Status))
            return state;
        return state.FilledQuantity < state.Quantity ? state with { Status = OrderStatus.Interrupted } : null;
    }
}
