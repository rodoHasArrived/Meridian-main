using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.FinancialOperations.AccountingClose;

public sealed partial class AccountingCloseManagementService
{
    private readonly ILedgerBookOperationReader? _bookOperations;

    /// <summary>True in a single-person book. Otherwise refuses a sign-off by the person who acknowledged the task.</summary>
    private async Task<bool> AllowsCloseTaskSignOffAsync(
        Guid? ledgerBookId, OperationsCloseChecklistTaskDto task, string actor, CancellationToken ct)
    {
        if (await _bookOperations.IsAllowedAsync(ledgerBookId, ct).ConfigureAwait(false))
            return true;
        EnsureIndependentCloseTaskSignOffActor(task, actor);
        return false;
    }

    /// <summary>One labeled decision stands for a role that asks for more people than a single-person book has.</summary>
    private static bool IsSelfAttestedSignOff(ManualJournalEntryStatusDto decision, OperationsCloseChecklistTaskDto task,
        string actor, int requiredApprovalCount, IReadOnlyList<WorkflowCloseTaskSignOffRecord> retained)
        => decision == ManualJournalEntryStatusDto.Approved
            && (SelfAttestedStep.SamePerson(task.AcknowledgedBy, actor)
                || (requiredApprovalCount > 1 && retained.All(row => SelfAttestedStep.SamePerson(row.SignOff.Actor, actor))));

    /// <summary>
    /// In a single-person book one written reason reopens a closed period. The approval fields a second
    /// person would supply are filled from the retained close, so an exact retry names the same reopen.
    /// Returns null when the request must carry its own approval.
    /// </summary>
    private async Task<ReopenClosePeriodRequestDto?> CompleteSelfAttestedReopenAsync(
        ReopenClosePeriodRequestDto request, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(request.ApprovalReference) ||
            await _workflowService.GetAsync(request.WorkflowId, ct).ConfigureAwait(false) is not { } workflow ||
            !await _bookOperations.IsAllowedAsync(workflow.LedgerBookId, ct).ConfigureAwait(false))
        {
            return null;
        }

        var reason = RequireText(request.Rationale, "Rationale");
        var close = workflow.ClosePackage?.EvidenceHash is { Length: >= 16 } hash ? hash[..16] : $"v{workflow.Version}";
        var reference = $"self-attested-reopen-{workflow.WorkflowId:N}-{close}";
        return request with
        {
            ApprovalReference = reference,
            IncidentId = NormalizeOptional(request.IncidentId) ?? reference,
            CorrelationId = NormalizeOptional(request.CorrelationId) ?? reference,
            Justification = $"{SelfAttestedStep.Label}: {reason}",
            ImpactSummary = NormalizeOptional(request.ImpactSummary)
                ?? $"Reopens {workflow.PeriodId} and queues reversals of its closing entries.",
            EvidenceLinks =
            [
                .. request.EvidenceLinks,
                $"/api/workstation/evidence/subjects/accounting-close/reopen/{reference}/workflow/{workflow.WorkflowId:D}"
            ]
        };
    }
}
