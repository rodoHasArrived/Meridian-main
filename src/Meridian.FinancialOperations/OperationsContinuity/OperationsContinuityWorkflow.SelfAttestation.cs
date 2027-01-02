using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.OperationsContinuity;

/// <summary>A close that one person both submitted and approved, in a book set to single-person operation.</summary>
public sealed partial class OperationsContinuityWorkflow
{
    /// <summary>Only an accounting close may be self-attested. A Security Master revision always needs another person.</summary>
    private bool AllowsSelfAttestation(bool singlePerson) => singlePerson && Purpose == OperationsWorkflowPurposeDto.Close;

    private static bool SamePerson(string? first, string? second) => SelfAttestedStep.SamePerson(first, second);

    /// <summary>The label comes from the retained decision. A caller cannot add or remove it.</summary>
    private OperationsChecklistControlApprovalDto[] LabelRetainedDecision(
        IReadOnlyList<OperationsChecklistControlApprovalDto>? approvals)
        => (approvals ?? []).Select(approval => approval with { SelfAttested = IsSelfAttestedDecision(approval) }).ToArray();

    private static string? AttestationFor(IEnumerable<OperationsChecklistControlApprovalDto> approvals)
        => approvals.Any(static approval => approval.SelfAttested) ? SelfAttestedStep.Label : null;

    /// <summary>A self-attested close keeps the submission and the decision as two steps by one person.</summary>
    private string ControlApprovalStep(OperationsGateKeyDto gate, OperationsChecklistControlApprovalDto approval)
        => gate == OperationsGateKeyDto.Approval && Approvals.LastOrDefault()?.SelfAttested == true
            ? $"{approval.ApprovedBy.Trim()}|{approval.ApprovedAtUtc.UtcTicks}"
            : approval.ApprovedBy.Trim();

    private bool IsSelfAttestedDecision(OperationsChecklistControlApprovalDto approval) =>
        Approvals.LastOrDefault() is { SelfAttested: true, DecidedAtUtc: { } decidedAt } decision &&
        string.Equals(approval.TaskId?.Trim(), CloseChecklistTaskId(OperationsGateKeyDto.Approval), StringComparison.OrdinalIgnoreCase) &&
        approval.ApprovedAtUtc == decidedAt && SelfAttestedStep.SamePerson(approval.ApprovedBy, decision.Reviewer);
}
