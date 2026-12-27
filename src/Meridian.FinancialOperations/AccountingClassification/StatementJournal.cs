using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>A single controlled draft. Preview and intake must use the same ownership, evidence and journal identity.</summary>
public sealed record StatementDraftRequest(ClassificationSubject Subject, Guid PeriodId, string Currency,
    AccountingBasisKindDto AccountingBasis, AutomatedJournalDraft Draft, string Actor,
    IReadOnlyDictionary<string, AutomatedJournalEvidenceAssessmentDto>? EvidenceAssessments);

public sealed record StatementDividendEvents(IReadOnlyList<AutomatedJournalEvent> Events,
    IReadOnlyDictionary<string, AutomatedJournalEvidenceAssessmentDto> EvidenceAssessments);

/// <summary>Read-only journal projection and authoritative event evidence for simulation and validation.</summary>
public interface IStatementJournalPreview
{
    ManualJournalEntryDraftDto Preview(StatementDraftRequest request, IReadOnlyList<ChartOfAccountsNodeDto> chart);

    Task<StatementDividendEvents> ResolveDividendAsync(ClassificationPopulation population, ClassificationDecision decision,
        string actor, DateTimeOffset at, Guid? validating, CancellationToken ct);
}

public sealed record StatementDraftReceipt(ManualJournalEntryDraftDto? Created, string? SkipReason);

/// <summary>Admit a reserved draft to the workbench. This operation cannot approve or post.</summary>
public interface IStatementDraftIntake
{
    Task<StatementDraftReceipt> AdmitAsync(StatementDraftRequest request, CancellationToken ct);
}
