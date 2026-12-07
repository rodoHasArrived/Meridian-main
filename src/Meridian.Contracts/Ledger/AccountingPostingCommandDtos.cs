using System.Text.Json.Serialization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.Ledger;

[JsonConverter(typeof(JsonStringEnumConverter<AccountingPostingIntentDto>))]
public enum AccountingPostingIntentDto
{
    Originating = 0,
    Adjustment = 1,
    Reversal = 2,
    Rebook = 3,
    Restatement = 4,
    AutomatedDraft = 5
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountingPostingApprovalStateDto>))]
public enum AccountingPostingApprovalStateDto
{
    NotRequired = 0,
    Pending = 1,
    Approved = 2,
    Rejected = 3,
    PreparerAttested = 4
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountingPostingEvidenceKindDto>))]
public enum AccountingPostingEvidenceKindDto
{
    Source = 0,
    Approval = 1,
    Reconciliation = 2,
    Settlement = 3,
    PeriodLock = 4,
    OperatorRationale = 5,
    Correction = 6,
    ReportOutput = 7,
    AuditSupport = 8
}

public sealed record AccountingPostingEvidenceReferenceDto(
    string EvidenceId,
    string Uri,
    AccountingPostingEvidenceKindDto Kind,
    string SourceSystem,
    DateTimeOffset RetainedAtUtc,
    string RetainedBy,
    string? SubjectId = null,
    string? ContentHash = null,
    string? Description = null,
    string? SourceReference = null,
    string? Reviewer = null,
    DateTimeOffset? ReviewedAtUtc = null,
    DateOnly? EffectiveDate = null,
    long? EvidenceVersion = null,
    string? ReviewStatus = null,
    string? SubjectType = null);

public sealed record AccountingPostingCommandDto(
    Guid CommandId,
    Guid AggregateId,
    Guid PeriodId,
    DateOnly EffectiveDate,
    DateTimeOffset PostingDate,
    string IdempotencyKey,
    AccountingPostingIntentDto Intent = AccountingPostingIntentDto.Originating,
    Guid? SourceEventId = null,
    Guid? CorrelationId = null,
    Guid? CausationId = null,
    Guid? SourceJournalEntryId = null,
    long? ExpectedVersion = null,
    string? SourceEventType = null,
    TreasuryLedgerContextDto? TreasuryContext = null,
    AccountingPostingApprovalStateDto ApprovalState = AccountingPostingApprovalStateDto.Pending,
    string? ApprovalId = null,
    string? OperatorRationale = null,
    IReadOnlyList<AccountingPostingEvidenceReferenceDto>? Evidence = null,
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.HumanOperator,
    Guid? LedgerBookId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Accounting.Lots.BondCouponRecognitionInstructionDto? BondCouponRecognition { get; init; }

    /// <summary>Operator delegation used only by the narrowly scoped system fill posting boundary.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomatedPostingGrantReferenceDto? AutomationGrant { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThreeWayFeeCorrectionEvidenceDto? ThreeWayFeeCorrection { get; init; }

    /// <summary>
    /// The actual posting actor, supplied by the validated command boundary. Null retains an
    /// explicitly unattributed legacy command; it never means that an approver posted it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Actor { get; init; }

    /// <summary>
    /// Who prepared the entry, when the writer knows. The store refuses an approved adjustment
    /// whose recorded approver is this same person. Null keeps writers that do not track a
    /// preparer working unchanged; it never means the approver prepared it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreparedBy { get; init; }

    /// <summary>Exact approved transaction-date FX authority reviewed with intercompany amounts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConsolidationFxAmountDto? IntercompanyFx { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssetAccountingPreparerAttestationDto? CashDividendAttestation { get; init; }

    public IReadOnlyList<AccountingPostingEvidenceReferenceDto> Evidence { get; init; } =
        Evidence ?? [];

    public AccountingBookContextDto? BookContext { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ControlledCloseAuthorizationId { get; init; }

    public Guid? BookPositionId { get; init; }

    public EconomicEventReferenceDto? EconomicEvent { get; init; }

    public ProjectionLineageDto? ProjectionLineage { get; init; }

    public AccountingRulePackReferenceDto? RulePackReference { get; init; }

    /// <summary>Reviewed canonical lot inputs for the atomic amortization posting boundary.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Accounting.Lots.OpenLotAmortizationInstructionDto? LotAmortization { get; init; }

    /// <summary>Reviewed predecessor and successor snapshots committed with this journal.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Accounting.Lots.OpenLotSuccessorInstructionDto? LotCorporateAction { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Accounting.Lots.OpenLotCapitalReturnInstructionDto? LotCapitalReturn { get; init; }

    /// <summary>Reviewed per-lot principal paydown committed with this journal through the atomic lot boundary.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydownInstructionDto? LotFactorPaydown { get; init; }

    /// <summary>
    /// Origin of the figures this posting carries. Defaults to <see cref="DataProvenance.Real"/>.
    /// A non-real value is the retained "simulated mark": the append boundary refuses to persist a
    /// figure whose evidence declares a simulated origin unless this mark is set, and — once set —
    /// the mark is written onto the journal so a simulated figure can never be mistaken for real.
    /// </summary>
    public DataProvenance Provenance { get; init; } = DataProvenance.Real;
}
