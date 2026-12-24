using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>A comparison request; source snapshots and owner identities are resolved by the server.</summary>
public sealed record ThreeWayReconciliationRequestDto(
    Guid LedgerBookId,
    Guid AccountingPeriodId,
    string OperationId,
    DateTimeOffset? CutoffUtc = null);

public sealed record ThreeWayReconciliationScopeDto(
    string TenantId,
    string CompanyId,
    string FundProfileId,
    Guid EntityId,
    Guid FinancialAccountId,
    Guid LedgerBookId,
    Guid AccountingPeriodId,
    string Currency,
    string ProviderId = "unlinked",
    string ExternalAccountId = "unlinked");

public sealed record ThreeWayPositionDto(Guid SecurityId, string Symbol,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? CostBasis);

/// <summary>Retained independent source operands, including coverage failures rather than invented zeroes.</summary>
public sealed record ThreeWaySourceSnapshotDto(
    string Source,
    DateTimeOffset AsOfUtc,
    string EvidenceReference,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? Cash,
    IReadOnlyList<ThreeWayPositionDto> Positions,
    string CostBasisConvention,
    IReadOnlyList<string> CoverageFailures,
    string DataProvenanceToken = "real")
{
    public IReadOnlyList<ThreeWayCashActivityDto> CashActivities { get; init; } = [];
    public IReadOnlyList<string> PostedExternalTransactionIds { get; init; } = [];
    public bool TransactionIdentityCoverageComplete { get; init; }
    public long? AccountingPeriodVersion { get; init; }

    /// <summary>First day of the ledger's accounting period. Null for other sources and older receipts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AccountingPeriodStart { get; init; }

    /// <summary>
    /// When the account's opening balances were declared. Cash activity stamped at or before this is
    /// listed only when the broker gave it a date without a time, so it may already be in the opening cash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OpeningDeclaredAtUtc { get; init; }

    /// <summary>
    /// Fill-level operands within the comparison period. Empty with
    /// <see cref="FillCoverageComplete"/> false means fill evidence is unavailable, never "no fills".
    /// </summary>
    public IReadOnlyList<ThreeWayFillDto> Fills { get; init; } = [];
    public bool FillCoverageComplete { get; init; }

    /// <summary>
    /// Corporate-action operands within the comparison period. Null means the source captured no
    /// corporate-action evidence, never "no corporate actions". Omitted when null so receipts and
    /// source files retained before this field existed keep their content hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ThreeWayCorporateActionDto>? CorporateActions { get; init; }

    /// <summary>
    /// Why this source does not exist for the account, so it is left out of the comparison instead of
    /// blocking it. Null for a source that is expected, including one that could not be read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NotApplicableReason { get; init; }
}

public sealed record ThreeWayReconciliationCheckDto(
    string CheckId,
    string Measure,
    Guid? SecurityId,
    string? Symbol,
    string LeftSource,
    string RightSource,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? LeftAmount,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? RightAmount,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Tolerance,
    string Status,
    string Explanation)
{
    /// <summary>Operator-facing difference type, for example MissingFillInLedger or FeeMismatch.</summary>
    public string? Classification { get; init; }

    /// <summary>
    /// Prefixed trace ids for the operands of this check: <c>broker-activity:</c>, <c>broker-order:</c>,
    /// <c>order:</c> (client order id), <c>fill:</c> (Meridian fill id) and <c>journal-entry:</c>.
    /// </summary>
    public IReadOnlyList<string> EvidenceIds { get; init; } = [];
}

/// <summary>
/// One execution as one source recorded it. Broker fills carry the provider activity id; ledger
/// fills carry Meridian's fill id, the client order id and the posted journal entry ids.
/// </summary>
public sealed record ThreeWayFillDto(
    string FillKey,
    string Symbol,
    string Side,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Price,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? Commission,
    DateTimeOffset ExecutedAtUtc,
    string EvidenceReference)
{
    public string? BrokerActivityId { get; init; }
    public string? BrokerOrderId { get; init; }
    public string? ClientOrderId { get; init; }
    public IReadOnlyList<string> JournalEntryIds { get; init; } = [];
}

/// <summary>
/// One corporate action as one source recorded it. A broker row carries the provider activity id; a
/// ledger row is a posted journal that can evidence one, with its cash effect on the account.
/// </summary>
public sealed record ThreeWayCorporateActionDto(
    string ActionKey,
    string ActionType,
    string? Symbol,
    DateOnly EffectiveDate,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? CashAmount,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? ShareQuantity,
    string Currency,
    string EvidenceReference)
{
    public string? BrokerActivityId { get; init; }
    public IReadOnlyList<string> JournalEntryIds { get; init; } = [];
}

public sealed record ThreeWayReconciliationResultDto(
    string RunId,
    string OperationId,
    ThreeWayReconciliationScopeDto Scope,
    DateTimeOffset CutoffUtc,
    DateTimeOffset RecordedAtUtc,
    string Status,
    IReadOnlyList<ThreeWaySourceSnapshotDto> Sources,
    IReadOnlyList<ThreeWayReconciliationCheckDto> Checks,
    IReadOnlyList<string> BreakIds,
    string DataProvenanceToken = "real")
{
    public IReadOnlyList<ThreeWayAdjustmentProposalDto> AdjustmentProposals { get; init; } = [];
    public long? AccountingPeriodVersion { get; init; }
}

public sealed record ThreeWayCashActivityDto(string TransactionId, string TransactionType,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Amount,
    string Currency, DateTimeOffset PostedAtUtc, string EvidenceReference);

/// <summary>
/// A suggested correction. <c>Ready</c> can prepare an unposted draft; <c>ManualReview</c> names the
/// evidence and amount for a person to book; <c>InsufficientEvidence</c> explains why neither applies.
/// </summary>
public sealed record ThreeWayAdjustmentProposalDto(string CheckId, string Status, string Description,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal? Amount,
    string Currency, IReadOnlyList<string> EvidenceIds, string EvidenceHash);

public sealed record PrepareThreeWayAdjustmentRequestDto(Guid LedgerBookId, Guid AccountingPeriodId,
    string OperationId, string CheckId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long ExpectedPeriodVersion,
    string EvidenceHash);

/// <summary>Retained economic identity; copies cannot create a second effect for one broker fee.</summary>
public sealed record ThreeWayFeeCorrectionEvidenceDto(string EconomicKey, string TenantId, string CompanyId,
    string ProviderId, string ExternalAccountId, string FeeTransactionId, Guid FinancialAccountId, Guid LedgerBookId,
    string SourceRunId, string SourceEvidenceHash,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] decimal Amount,
    string Currency, DateTimeOffset FeePostedAtUtc)
{
    /// <summary>
    /// The day the correction posts when the fee belongs to an earlier period than the one it is
    /// corrected in. Null means it posts on the fee's own date.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? LaterPeriodPostingDate { get; init; }
}
