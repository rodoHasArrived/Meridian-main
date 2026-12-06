using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;

namespace Meridian.Ui.Shared.Services;

public sealed partial class TradingOperatorReadinessService
{
    // The readiness payload carries the oldest issues; the counts always cover the full backlog.
    private const int MaximumAccountingHandoffIssues = 25;

    /// <summary>
    /// Projects the fill-to-ledger handoff onto the shared readiness model and raises an operator
    /// work item when fills are not being booked. Hosts that compose no status source are unchanged.
    /// </summary>
    private async Task<TradingAccountingHandoffReadinessDto?> ResolveAccountingHandoffAsync(
        ICollection<OperatorWorkItemDto> workItems,
        CancellationToken ct)
    {
        var source = Resolve<ITradeFillAccountingHandoffStatusSource>();
        if (source is null)
            return null;

        var status = await source.GetStatusAsync(ct).ConfigureAwait(false);
        var (label, tone) = status.State switch
        {
            TradeFillAccountingHandoffState.NotConnected => ("Accounting not connected", (OperatorWorkItemToneDto?)OperatorWorkItemToneDto.Info),
            TradeFillAccountingHandoffState.Degraded => ("Fills not booked to the ledger", OperatorWorkItemToneDto.Warning),
            TradeFillAccountingHandoffState.Stopped => ("Fill posting stopped", OperatorWorkItemToneDto.Critical),
            TradeFillAccountingHandoffState.Unavailable => ("Fill posting status unavailable", OperatorWorkItemToneDto.Warning),
            _ => (string.Empty, null)
        };
        if (tone is { } workItemTone)
        {
            AddWorkItem(
                workItems,
                OperatorWorkItemKindDto.ExecutionControl,
                label,
                status.Detail,
                workItemTone,
                workItemId: $"accounting-handoff-{status.State.ToString().ToLowerInvariant()}",
                scope: status.PostingScope);
        }

        return new TradingAccountingHandoffReadinessDto(
            status.State.ToString(),
            status.Detail,
            status.PostingScope,
            status.PendingPostingCount,
            status.FailedPostingCount,
            status.RetainedHandoffFailureCount,
            status.Issues
                .Take(MaximumAccountingHandoffIssues)
                .Select(static issue => new TradingAccountingHandoffIssueDto(
                    issue.FillId,
                    issue.OrderId,
                    issue.Symbol,
                    issue.Stage.ToString(),
                    issue.RetainedAtUtc,
                    issue.FailureCount,
                    issue.LastFailure,
                    issue.LastAttemptAtUtc))
                .ToArray());
    }
}
