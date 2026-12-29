using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed record DataIntegrationIngestionRequest(
    string SourceKind,
    string SourcePath,
    string? MappingProfileId);

public sealed record StatementReconciliationValidationRequest(
    string SourceKind,
    string SourcePath,
    string? MappingProfileId);

/// <summary>
/// Validates a statement source before it enters the reconciliation workflow.
/// </summary>
public interface IStatementReconciliationValidationService
{
    Task<string> ValidateAsync(
        StatementReconciliationValidationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record DataIntegrationIngestionResult(
    string ImportId,
    string SourceKind,
    string SourcePath,
    int ImportedRowCount);

/// <summary>
/// Ingests source data into normalized reconciliation input.
/// </summary>
public interface IDataIntegrationIngestionService
{
    Task<DataIntegrationIngestionResult> IngestAsync(
        DataIntegrationIngestionRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record ReconciliationCaseIntakeRequest(
    string SourceKind,
    string SourcePath,
    string? MappingProfileId);

public sealed record ReconciliationCaseIntakeResult(
    string ImportId,
    string SourceKind,
    string SourcePath,
    int RowCount,
    int MatchCount,
    IReadOnlyList<ReconciliationCase> Cases);

/// <summary>
/// Creates reconciliation casework from normalized intake requests and evidence.
/// </summary>
public interface IReconciliationCaseIntakeService
{
    Task<ReconciliationCaseIntakeResult> IntakeAsync(
        ReconciliationCaseIntakeRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record StatementRunWorkflowResult(
    CanonicalStatementImport Import,
    IReadOnlyList<ReconciliationBreakRecord> Breaks,
    IReadOnlyList<ReconciliationCase> Cases)
{
    public ExecutedStatementTolerancePolicy? ExecutedTolerancePolicy { get; init; }
    public string? MatchArtifactSha256 { get; init; }
    public BankReconciliationReview? BankReview { get; init; }
    public string? BankEvidenceDigest => BankReview?.Digest;
    public Guid? BankStatementReceiptId => BankReview?.ReceiptId;
    public bool? BankActivityCurrent => BankReview?.Current;
    public int? AutoMatchedStatementCount { get; init; }

    /// <summary>What the run accepted inside tolerance (reconciliation-008); null when no match evidence is retained.</summary>
    public StatementToleranceAbsorptionSummary? ToleranceAbsorbed { get; init; }
    public IReadOnlyDictionary<string, RetainedStatementMatchEvidence>? CaseMatchEvidence { get; init; }

    /// <summary>The run stopped before its comparison was finished, so having no breaks proves nothing.</summary>
    public bool IsIncomplete { get; init; }
}

/// <summary>
/// Defines statement-run creation, inspection, open breaks, and reconciliation casework operations.
/// </summary>
public interface IStatementRunWorkflowService
{
    Task<BankReconciliationReview?> GetBankReviewAsync(CanonicalStatementImport import, CancellationToken ct = default)
        => Task.FromResult<BankReconciliationReview?>(null);

    /// <summary>Retain a fresh comparison for an authorized report resume, only when its bank or ledger evidence changed.</summary>
    Task<StatementImportCommitResultDto?> RenewBankComparisonAsync(StatementImportCommitResultDto prior,
        StatementAccountingScope scope, string workflowId, CancellationToken ct = default)
        => Task.FromResult<StatementImportCommitResultDto?>(null);

    /// <summary>Recompute against current populations without replacing certified evidence or casework.</summary>
    Task<StatementMatchingPreviewDto?> PreviewMatchingAsync(StatementRunWorkflowResult retained, CancellationToken ct = default)
        => Task.FromResult<StatementMatchingPreviewDto?>(null);

    /// <summary>Whether the run stopped before its comparison was finished. Creating it again, or <see cref="ResumeAsync"/>, finishes it.</summary>
    Task<bool> IsIncompleteAsync(string runId, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Finishes a run that stopped, from the statement and the request it retained. Use it when the caller
    /// identified the run by its content and cannot repeat the original request.
    /// </summary>
    Task<StatementRunWorkflowResult> ResumeAsync(string runId, CancellationToken ct = default)
        => throw new NotSupportedException("This statement run workflow cannot resume a stopped run.");

    Task<IReadOnlyList<CanonicalStatementImport>> ListImportsAsync(CancellationToken cancellationToken = default);
    Task<StatementRunWorkflowResult> CreateAsync(StatementRunRequest request, CancellationToken cancellationToken = default);
    Task<StatementRunWorkflowResult?> GetAsync(string runId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReconciliationBreakRecord>> ListOpenBreaksAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ReconciliationCase>> ListCasesAsync(CancellationToken cancellationToken = default);
}
