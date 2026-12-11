namespace Meridian.Contracts.Ledger;

/// <summary>
/// Read-only decomposition of one exact posted comparison row. Arithmetic and retained activity
/// classification do not certify the economic explanation or independently verify source evidence.
/// Unavailable/stale outcomes carry no numeric explanation, never a substituted zero.
/// </summary>
public sealed record PostedBalanceExplanationDto(
    string Status,
    string? Reason,
    string EngineVersion,
    string AccountKey,
    string PopulationHash,
    string? ExplanationHash,
    PostedComparisonMeasureDto Measure,
    decimal? PriorBalance,
    decimal? CurrentBalance,
    decimal? Change,
    decimal? ClassifiedChange,
    decimal? UnclassifiedChange,
    decimal? ReconciliationResidual,
    bool ArithmeticReconciled,
    string EvidenceVerification,
    int MissingEvidenceCount,
    int UnclassifiedEntryCount,
    int CancelledInheritedEntryCount,
    int TotalEntryCount,
    IReadOnlyList<PostedBalanceExplanationDriverDto> Drivers,
    IReadOnlyList<PostedBalanceExplanationEntryDto> Entries,
    IReadOnlyList<string> Limitations);

/// <summary>Signed prior/current normal-balance contributions grouped by the recorded activity type.</summary>
public sealed record PostedBalanceExplanationDriverDto(
    string Key,
    string Label,
    string? ActivityType,
    bool IsClassified,
    decimal PriorAmount,
    decimal CurrentAmount,
    decimal Change,
    int EntryCount,
    int MissingEvidenceCount);

/// <summary>
/// A contributing immutable journal line. Distinct offsetting entries remain separate even when
/// their driver nets to zero. The same unchanged line inherited by both closes cancels once.
/// </summary>
public sealed record PostedBalanceExplanationEntryDto(
    string DriverKey,
    Guid JournalEntryId,
    Guid EntryId,
    Guid PeriodId,
    long GlobalSequence,
    DateTimeOffset RecordedAtUtc,
    DateOnly EffectiveDate,
    string Description,
    string? ActivityType,
    LedgerPostingKindDto PostingKind,
    string? RuleId,
    string? RuleVersion,
    Guid? SourceEventId,
    Guid? SourceJournalEntryId,
    Guid? SecurityId,
    string? Symbol,
    string? FinancialAccountId,
    decimal PriorAmount,
    decimal CurrentAmount,
    decimal Change,
    IReadOnlyList<PostedBalanceExplanationEvidenceDto> EvidenceReferences);

/// <summary>Metadata exactly retained by the journal; presence and review text are not verification.</summary>
public sealed record PostedBalanceExplanationEvidenceDto(
    string EvidenceId,
    string Uri,
    string Kind,
    string SourceSystem,
    string? SourceReference,
    string? ContentHash,
    DateTimeOffset RetainedAtUtc,
    string RetainedBy,
    string? ReviewStatus,
    string? ReviewedBy,
    DateTimeOffset? ReviewedAtUtc,
    DateOnly? EffectiveDate,
    long? EvidenceVersion,
    string? SubjectType,
    string? SubjectId);
