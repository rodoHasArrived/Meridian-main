namespace Meridian.Domain.Reconciliation;

/// <summary>
/// Exact accounting authority bound to a retained statement import. The source account remains on
/// the statement request; this scope identifies the reporting fund profile, ledger book, ledger
/// period, and as-of date that may consume the statement during close and certified reporting.
/// </summary>
public sealed record StatementAccountingScope(
    string FundProfileId,
    Guid LedgerBookId,
    Guid AccountingPeriodId,
    DateOnly AsOfDate);

/// <summary>A ledger period a statement can be fetched for. Its last day is the scope's as-of date.</summary>
public sealed record StatementAccountingPeriod(DateOnly PeriodStart, StatementAccountingScope Scope);

/// <summary>What follows a ledger period in the same book, up to its first open period.</summary>
/// <param name="Open">The first open period, or null when a gap, an ambiguous start or the end of the calendar comes first.</param>
/// <param name="ClosedPeriodEnds">The last day of each closed period passed on the way, oldest first.</param>
/// <param name="AmbiguousStart">The day more than one period starts on, where the search stopped; otherwise null.</param>
public sealed record StatementPeriodSearch(
    StatementAccountingPeriod? Open, IReadOnlyList<DateOnly> ClosedPeriodEnds, DateOnly? AmbiguousStart = null);

public sealed record CanonicalStatementImport(
    string ImportId,
    string Broker,
    DateOnly StatementDate,
    DateTimeOffset ImportedAtUtc,
    string SourcePath,
    string SourceChecksum,
    int RawRowCount,
    int NormalizedRowCount)
{
    public string SourceInstitution { get; init; } = string.Empty;
    public string FundAccountId { get; init; } = string.Empty;
    public string ExternalAccountId { get; init; } = string.Empty;
    public DateOnly StatementPeriodStart { get; init; } = StatementDate;
    public DateOnly StatementPeriodEnd { get; init; } = StatementDate;
    public string OriginalFileName { get; init; } = string.Empty;
    public string MappingProfileId { get; init; } = string.Empty;
    public string ToleranceProfileId { get; init; } = string.Empty;
    public string ImportedBy { get; init; } = "system";
    public string SourceFileHash { get; init; } = SourceChecksum;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutedMappingFingerprint { get; init; }

    public string CanonicalArtifactHash { get; init; } = SourceChecksum;
    public string DuplicateKey { get; init; } = string.Empty;
    public StatementAccountingScope? AccountingScope { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedBankStatementReceiptId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PriorBankRunId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BankReportWorkflowId { get; init; }
}

public sealed record StatementSourceRowReference(
    string StatementRunId,
    int SourceRowNumber,
    string SourceRowHash,
    IReadOnlyDictionary<string, string> RawSnapshot);

public sealed record StatementSecurityReference(
    string StatementRunId,
    int SourceRowNumber,
    string SourceRowHash,
    IReadOnlyDictionary<string, string> RawSnapshot,
    string? SecurityId,
    string? UnresolvedIdentifier,
    string Currency);

public sealed record StatementPosition(
    string StatementRunId,
    int SourceRowNumber,
    string SourceRowHash,
    IReadOnlyDictionary<string, string> RawSnapshot,
    string AccountId,
    string ExternalAccountId,
    string? SecurityId,
    string? UnresolvedIdentifier,
    string Currency,
    decimal Quantity,
    decimal Price,
    decimal MarketValue,
    DateOnly TradeDate,
    DateOnly? SettlementDate);

public sealed record StatementCashBalance(
    string StatementRunId,
    int SourceRowNumber,
    string SourceRowHash,
    IReadOnlyDictionary<string, string> RawSnapshot,
    string AccountId,
    string ExternalAccountId,
    string Currency,
    decimal Amount,
    DateOnly TradeDate,
    DateOnly? SettlementDate);

public sealed record StatementTransaction(
    string StatementRunId,
    int SourceRowNumber,
    string SourceRowHash,
    IReadOnlyDictionary<string, string> RawSnapshot,
    string AccountId,
    string ExternalAccountId,
    string? SecurityId,
    string? UnresolvedIdentifier,
    string Currency,
    decimal Quantity,
    decimal Price,
    decimal MarketValue,
    DateOnly TradeDate,
    DateOnly? SettlementDate,
    decimal Amount,
    decimal FeesCommission,
    string TransactionType,
    string? ExternalReference);

public sealed record NormalizedStatementImportResult(
    string ImportId,
    string SourceKind,
    string SourcePath,
    int RowCount,
    IReadOnlyList<StatementPosition> Positions,
    IReadOnlyList<StatementCashBalance> CashBalances,
    IReadOnlyList<StatementTransaction> Transactions,
    IReadOnlyList<StatementSecurityReference> Securities,
    IReadOnlyList<StatementSourceRowReference> SourceRows);

public sealed record CanonicalStatementRow(
    string ImportId,
    int SourceRowNumber,
    string Account,
    string Symbol,
    decimal Quantity,
    decimal Price,
    decimal CashAmount,
    string ActivityType,
    DateOnly TradeDate,
    string RawChecksum)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Meridian.Contracts.Ledger.ActivityComponent>? Components { get; init; }

    /// <summary>ISO 4217 currency of the row's monetary amounts. Defaults to USD when unmapped.</summary>
    public string Currency { get; init; } = "USD";

    /// <summary>Settlement date when the source provides one; otherwise null.</summary>
    public DateOnly? SettlementDate { get; init; }

    /// <summary>Broker-reported net realized gain after acquisition and selling costs, in statement currency.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ReportedRealizedGain { get; init; }

    /// <summary>Fees or commission carried on the row, when present.</summary>
    public decimal? FeesCommission { get; init; }

    /// <summary>The broker/custodian transaction identifier, used for exact transaction matching.</summary>
    public string? ExternalTransactionId { get; init; }

    /// <summary>
    /// Custodian-stated market value of a holding, when the source states it. Required for bonds,
    /// whose quantity is face and whose price is quoted per 100 face, so quantity x price is not
    /// value. Omitted from serialized rows when absent so retained imports keep their content.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MarketValue { get; init; }

    /// <summary>
    /// Custodian-stated accrued interest on a holding (absolute amount in <see cref="Currency"/>),
    /// reconciled against Meridian's accrued interest receivable. Null when the source states none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AccruedInterest { get; init; }

    /// <summary>The source payment identity linked by a retained reversal.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RelatedTransactionId { get; init; }

    /// <summary>Explicit canonical instrument identity supplied by the source mapping.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SecurityId { get; init; }

    /// <summary>Source allocation JSON; every positive leg identifies one obligation or projected flow.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReceiptAllocations { get; init; }

    /// <summary>Source identity for a payment allocated to one obligation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ObligationKey { get; init; }

    /// <summary>Accepted projected flow identity for a payment allocated to one obligation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ProjectedCashFlowId { get; init; }
}

public sealed record ReconciliationCase(
    string CaseId,
    string ImportId,
    string Status,
    string Reason,
    decimal Confidence,
    string Rationale,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<ReconciliationCaseHistoryEntry> History)
{
    public string Owner { get; init; } = "unassigned";
    public string Priority { get; init; } = "Normal";
    public DateTimeOffset? DueAtUtc { get; init; }
    public DateTimeOffset? SlaBreachedAtUtc { get; init; }
    public IReadOnlyList<ReconciliationCaseCommentThread> CommentThreads { get; init; } = [];
    public IReadOnlyList<ReconciliationCaseAuditEvent> AuditEvents { get; init; } = [];
    public ReconciliationResolutionMetadata? Resolution { get; init; }
    public IReadOnlyList<string> EvidenceReferences { get; init; } = [];
    public IReadOnlyList<ReconciliationCaseDecisionNote> DecisionNotes { get; init; } = [];
    public DateTimeOffset LastUpdatedAtUtc { get; init; } = CreatedAtUtc;
    public string LastUpdatedBy { get; init; } = "system";
    public string Disposition { get; init; } = "Open";
    public int AgingDays { get; init; } = 0;
    public IReadOnlyList<ReconciliationCaseAttachment> Attachments { get; init; } = [];
    public ReconciliationBreakExplanation? BreakExplanation { get; init; }
}

public sealed record ReconciliationCaseCommentThread(string ThreadId, string Subject, IReadOnlyList<ReconciliationCaseComment> Comments);

public sealed record ReconciliationCaseComment(string CommentId, string Body, string Actor, DateTimeOffset CreatedAtUtc, string? ParentCommentId = null);

public sealed record ReconciliationCaseAuditEvent(string EventId, string EventType, DateTimeOffset OccurredAtUtc, string Actor, string Detail);

public sealed record ReconciliationResolutionMetadata(string ResolutionCode, string Summary, string ResolvedBy, DateTimeOffset ResolvedAtUtc, string? SignedOffBy = null, DateTimeOffset? SignedOffAtUtc = null);

public sealed record ReconciliationCaseAttachment(
    string AttachmentId,
    string EvidenceKind,
    string SourceSystem,
    string SourceReference,
    string ContentHash,
    string? Route,
    DateTimeOffset AttachedAtUtc);

public sealed record ReconciliationBreakExplanation(
    string Summary,
    IReadOnlyList<string> SourceSystems,
    string ProbableCause,
    string LedgerImpact,
    string SuggestedNextAction,
    string RequiredSignoffRole,
    IReadOnlyList<string> EvidenceLinks);

public sealed record ReconciliationCaseDecisionNote(
    string DecisionNoteId,
    string Actor,
    DateTimeOffset CreatedAtUtc,
    string Note,
    IReadOnlyList<string> EvidenceReferences);

public sealed record ReconciliationCaseHistoryEntry(
    DateTimeOffset TimestampUtc,
    string FromStatus,
    string ToStatus,
    string Note)
{
    public string Actor { get; init; } = "system";
    public string? EvidenceId { get; init; }
}


public sealed record StatementReconciliationRun(
    string RunId,
    string ImportId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    int PositionMatches,
    int CashMatches,
    int TransactionMatches,
    int OpenExceptionCount)
{
    public string ToleranceProfileId { get; init; } = string.Empty;
    public int ToleranceProfileVersion { get; init; }
}

public sealed record ReconciliationBreakRecord(
    string BreakId,
    string RunId,
    string ImportId,
    string SourceReference,
    string BreakCode,
    string Category,
    decimal Delta,
    decimal Tolerance,
    bool ToleranceBreached,
    DateTimeOffset CreatedAtUtc,
    string Status)
{
    public string? EvidenceLink { get; init; }

    /// <summary>
    /// Optional machine-readable classification qualifying how the break should be governed.
    /// <see langword="null"/> for an ordinary break. See <see cref="ReconciliationBreakClassifications"/>.
    /// </summary>
    public string? Classification { get; init; }
}

/// <summary>
/// One matched group retained on a statement run's immutable match artifact: the statement-side and
/// internal-side evidence members that reconciled together, with the rule, tier, and variance that
/// formed the group. Pair matches carry one member per side; split matches carry several on one
/// side. Membership is part of the run's durable identity — two runs that match the same number of
/// rows through different pair or split assignments must retain different artifacts, or the
/// matcher's determinism and idempotency cannot be evidenced from retained state.
/// </summary>
public sealed record StatementRunMatchGroupRecord(
    string MatchGroupId,
    string Kind,
    string MatchTier,
    IReadOnlyList<string> RuleIds,
    IReadOnlyList<string> StatementEvidenceReferences,
    IReadOnlyList<string> InternalEvidenceReferences,
    decimal Confidence)
{
    public decimal? QuantityVariance { get; init; }
    public decimal? MarketValueVariance { get; init; }
    public decimal? AmountVariance { get; init; }
}

/// <summary>
/// Machine-readable break classifications carried on <see cref="ReconciliationBreakRecord.Classification"/>.
/// </summary>
public static class ReconciliationBreakClassifications
{
    /// <summary>
    /// Statement transaction matching ran against an empty internal ledger-transaction population, so
    /// every statement movement is structurally unmatched. Breaks carrying this classification are
    /// informational only: they stay visible for operator review but must not block close outputs.
    /// </summary>
    public const string InternalTransactionPopulationUnavailable =
        "internal-transaction-population-unavailable";

    /// <summary>
    /// The unmatched record's identifier is ambiguous or unknown in the Security Master, so the likely
    /// fix is a security mapping. The break blocks close outputs like any other.
    /// </summary>
    public const string SecurityMapping = "security-mapping";
}
