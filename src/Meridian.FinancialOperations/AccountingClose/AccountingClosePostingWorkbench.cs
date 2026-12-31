using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.AccountingClose;

/// <summary>Ledger/workbench scope for the final period-close posting control.</summary>
public sealed record AccountingClosePostingContext(
    Guid WorkflowId,
    Guid FundAccountId,
    Guid LedgerBookId,
    string PeriodId,
    string Currency,
    string? TenantId = null,
    string? CompanyId = null);

/// <summary>Human-governed command evidence used when the gate mutates workbench or period state.</summary>
public sealed record AccountingClosePostingCommand(
    string Actor,
    string Reason,
    IReadOnlyList<string> EvidenceLinks,
    OperationsActionOriginDto ActionOrigin,
    string? Role = null,
    string? ApprovalReference = null,
    string? CorrelationId = null)
{
    /// <summary>
    /// Set only by the Financial Operations close coordinator after it acquires the durable
    /// accounting-period mutation fence. Other callers cannot assert this state.
    /// </summary>
    public bool ConsistencyLeaseHeld { get; internal init; }

    /// <summary>
    /// Set only by the close coordinator when one person reopens a single-person book with a written reason.
    /// </summary>
    public bool SelfAttestedReopen { get; internal init; }

    /// <summary>Server-bound check after obtaining the queue lease, before committing the ledger.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<CancellationToken, Task<bool>>? RecheckFinancialEvidenceAsync { get; internal init; }
}

/// <summary>
/// Resolves and acquires the durable accounting-period fence shared by governed hard close,
/// reopen, and final reporting release.
/// </summary>
public interface IAccountingCloseMutationGate
{
    ValueTask<IAsyncDisposable> AcquireAsync(
        AccountingClosePostingContext context,
        CancellationToken ct = default);
}

/// <summary>
/// Boundary between Financial Operations close orchestration and the shared governed journal
/// workbench. Implementations project/queue drafts but never approve or post for the operator.
/// </summary>
public interface IAccountingClosePostingWorkbench
{
    Task<ClosePostingGateDto> EvaluateAsync(
        AccountingClosePostingContext context,
        CancellationToken ct = default);

    Task<ClosePostingGateDto> EnsureClosingDraftQueuedAsync(
        AccountingClosePostingContext context,
        AccountingClosePostingCommand command,
        CancellationToken ct = default);

    Task<LedgerPeriodDto> FinalizeHardCloseAsync(
        AccountingClosePostingContext context,
        AccountingClosePostingCommand command,
        CancellationToken ct = default);

    Task<ClosePostingGateDto> ReopenAndQueueClosingReversalsAsync(
        AccountingClosePostingContext context,
        AccountingClosePostingCommand command,
        CancellationToken ct = default);
}

/// <summary>
/// Signals that the ledger hard close is durable but the separately durable reporting-evidence
/// handoff has not completed. Repeating the close command reuses the deterministic completion key.
/// </summary>
public sealed class ReportingCloseEvidenceHandoffException : InvalidOperationException
{
    public ReportingCloseEvidenceHandoffException(
        LedgerPeriodDto hardClosedPeriod,
        string completionCheckpointId,
        string message,
        Exception innerException)
        : base(message, innerException)
    {
        HardClosedPeriod = hardClosedPeriod ?? throw new ArgumentNullException(nameof(hardClosedPeriod));
        CompletionCheckpointId = string.IsNullOrWhiteSpace(completionCheckpointId)
            ? throw new ArgumentException("A completion checkpoint id is required.", nameof(completionCheckpointId))
            : completionCheckpointId;
    }

    public LedgerPeriodDto HardClosedPeriod { get; }

    public string CompletionCheckpointId { get; }
}
