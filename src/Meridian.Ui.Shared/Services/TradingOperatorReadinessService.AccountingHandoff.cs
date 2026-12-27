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
        bool workstationRead,
        CancellationToken ct)
    {
        var source = Resolve<ITradeFillAccountingHandoffStatusSource>();
        if (source is null)
            return null;

        var status = await source.GetStatusAsync(ct).ConfigureAwait(false);
        // The host backlog carries no account identity. Both the detail and the issue list can
        // identify a fill, so publish only the host status and counts to the workstation.
        var detail = workstationRead
            ? $"Host fill posting status: {status.State}. Account-specific details unavailable."
            : status.Detail;
        var postingScope = workstationRead ? null : status.PostingScope;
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
                detail,
                workItemTone,
                workItemId: $"accounting-handoff-{status.State.ToString().ToLowerInvariant()}",
                scope: postingScope);
        }

        return new TradingAccountingHandoffReadinessDto(
            status.State.ToString(),
            detail,
            postingScope,
            status.PendingPostingCount,
            status.FailedPostingCount,
            status.RetainedHandoffFailureCount,
            workstationRead ? [] : status.Issues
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
