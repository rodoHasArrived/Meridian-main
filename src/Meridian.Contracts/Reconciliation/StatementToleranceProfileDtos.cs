using System.Text.Json.Serialization;

namespace Meridian.Contracts.Reconciliation;

/// <summary>
/// A cash tolerance rule. Amounts are in the currency the run compares in: US dollars for broker and
/// custodian runs, the account's own currency for a bank-statement run. A basis-point tolerance is a
/// fraction of the expected amount (the larger of the two allowances applies); the settlement window
/// is in days.
/// </summary>
public sealed record StatementCashToleranceRuleDto(
    string RuleId,
    decimal AbsoluteCashTolerance,
    decimal? BasisPointCashTolerance,
    decimal SettlementDateToleranceDays);

/// <summary>A position tolerance rule: quantity in native units, market value in the run's comparison currency, price per unit.</summary>
public sealed record StatementPositionToleranceRuleDto(
    string RuleId,
    decimal QuantityTolerance,
    decimal MarketValueTolerance,
    decimal PriceTolerance)
{
    /// <summary>
    /// Basis points of the expected (internal) market value; the larger of this and
    /// <see cref="MarketValueTolerance"/> applies. A stated price may then differ by the same basis points.
    /// Null or zero adds nothing.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BasisPointMarketValueTolerance { get; init; }
}

/// <summary>A transaction tolerance rule: amount in the run's comparison currency (see <see cref="StatementCashToleranceRuleDto"/>), settlement window in days, price per unit.</summary>
public sealed record StatementTransactionToleranceRuleDto(
    string RuleId,
    decimal AbsoluteCashTolerance,
    decimal SettlementDateToleranceDays,
    decimal PriceTolerance);

/// <summary>
/// The thresholds statement matching applies. Within a category a row matches when any one rule
/// allows it, so adding a rule can only widen what matches.
/// </summary>
public sealed record StatementToleranceRulesDto(
    IReadOnlyList<StatementCashToleranceRuleDto> CashRules,
    IReadOnlyList<StatementPositionToleranceRuleDto> PositionRules,
    IReadOnlyList<StatementTransactionToleranceRuleDto> TransactionRules)
{
    /// <summary>
    /// Business days either side of a trade date within which an unmatched transaction pair is offered
    /// for review. Null means the default of 2. Widening it is a loosening.
    /// </summary>
    public int? CandidateDateWindowDays { get; init; }

    /// <summary>
    /// The most one run may accept inside tolerance in total, in base currency, summed over the absolute
    /// amount differences of its within-tolerance matches. Null sets no limit; raising or removing it is a
    /// loosening. Broker and custodian runs compare in US dollars. A bank-statement run compares in the
    /// account's own currency, so its total is converted to the ledger book's base currency first, or sent
    /// to review when no dated rate is available.
    /// </summary>
    public decimal? AbsorbedVarianceCap { get; init; }
}

/// <summary>Where a profile version came from.</summary>
public static class StatementToleranceProfileOrigins
{
    public const string BuiltIn = "BuiltIn";
    public const string ImportedFromLegacyFile = "ImportedFromLegacyFile";
    public const string Edited = "Edited";
}

/// <summary>
/// One immutable version of a tolerance profile. Statement runs record the profile id and version
/// they were matched with, and a recorded version always means these thresholds.
/// </summary>
public sealed record StatementToleranceProfileVersionDto(
    int Version,
    StatementToleranceRulesDto Rules,
    string ChangedBy,
    DateTimeOffset ChangedAtUtc,
    string Reason,
    string Origin)
{
    /// <summary>Who approved a loosening, when it needed a second person. Null for a change that needed none.</summary>
    public string? ApprovedBy { get; init; }

    public DateTimeOffset? ApprovedAtUtc { get; init; }

    /// <summary>
    /// The first statement period end this version applies to. Statement runs for earlier periods keep
    /// the version before it. Null means it applies from when it was saved.
    /// </summary>
    public DateOnly? EffectiveFrom { get; init; }
}

/// <summary>
/// A loosening waiting for a second person. It changes no run until it is approved, and its maker cannot
/// approve it. <see cref="BaseVersion"/> is the version it was proposed against; approval is refused if
/// the profile has changed since.
/// </summary>
public sealed record StatementTolerancePendingRevisionDto(
    int ProposedVersion,
    int BaseVersion,
    StatementToleranceRulesDto Rules,
    string ProposedBy,
    DateTimeOffset ProposedAtUtc,
    string Reason,
    IReadOnlyList<StatementToleranceChangeDto> Changes)
{
    /// <summary>
    /// Digest of this exact proposal: its thresholds, maker, time and reason. Approving or withdrawing
    /// must send it back, so a decision never lands on a proposal that replaced the one on screen under
    /// the same <see cref="ProposedVersion"/>. Computed on every read and never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProposalId { get; init; }

    /// <summary>
    /// The version in force today, when it is not <see cref="BaseVersion"/> (an approved loosening can wait
    /// for a later effective date). Null otherwise. Computed on every read and never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? InForceVersion { get; init; }

    /// <summary>
    /// The change from <see cref="InForceVersion"/>: what today's limits would become if the approver chose
    /// today as the effective date. <see cref="Changes"/> compares with the newest version instead.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StatementToleranceChangeDto>? ChangesFromInForce { get; init; }

    /// <summary>
    /// The effective date an approval that names none gets: the later of today and the date
    /// <see cref="BaseVersion"/> starts. An earlier date must be confirmed. Computed on every read and never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? DefaultEffectiveFrom { get; init; }

    /// <summary>
    /// The version in force for each span of statement period ends, earliest first, with the change from it.
    /// An effective date replaces the version in force on that date and every later one, so an approver who
    /// picks an earlier date can see everything it changes. Computed on every read and never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StatementToleranceInForcePeriodDto>? InForcePeriods { get; init; }
}

/// <summary>
/// One span of statement period ends governed by the same version: from <see cref="From"/> (null for the
/// earliest span) until the next span starts. <see cref="Changes"/> is what a pending loosening would change in it.
/// </summary>
public sealed record StatementToleranceInForcePeriodDto(
    int Version,
    DateOnly? From,
    IReadOnlyList<StatementToleranceChangeDto> Changes);

/// <summary>A host-scoped tolerance profile with its version history, newest first.</summary>
public sealed record StatementToleranceProfileDto(
    string ProfileId,
    bool IsBuiltIn,
    StatementToleranceProfileVersionDto Current,
    IReadOnlyList<StatementToleranceProfileVersionDto> History)
{
    /// <summary>A loosening waiting for approval, if any.</summary>
    public StatementTolerancePendingRevisionDto? Pending { get; init; }
}

/// <summary>
/// Every tolerance profile on this host. <see cref="DefaultProfileId"/> is used when a statement run
/// names none. <see cref="CompatibilityNotes"/> explains anything from an older configuration that was
/// imported, kept or not applied.
/// </summary>
public sealed record StatementToleranceProfileCatalogDto(
    int SchemaVersion,
    string DefaultProfileId,
    IReadOnlyList<StatementToleranceProfileDto> Profiles,
    IReadOnlyList<string> CompatibilityNotes);

/// <summary>Creates a profile at version 1. The id is what runs and schedules reference.</summary>
public sealed record CreateStatementToleranceProfileRequest(
    string ProfileId,
    StatementToleranceRulesDto Rules,
    string Reason);

/// <summary>
/// Adds a version. <see cref="ExpectedVersion"/> must be current. A change that widens what matches
/// must set <see cref="AcknowledgeLoosening"/>, so a looser threshold is never saved by accident, and is
/// then held as a pending revision until a second person approves it. A change that only narrows what
/// matches is saved at once.
/// </summary>
public sealed record ReviseStatementToleranceProfileRequest(
    int ExpectedVersion,
    StatementToleranceRulesDto Rules,
    string Reason,
    bool AcknowledgeLoosening = false);

/// <summary>
/// Approves the pending loosening named by <see cref="ProposalId"/>, copied from
/// <see cref="StatementTolerancePendingRevisionDto.ProposalId"/>. The approver must not be its maker. <see cref="EffectiveFrom"/> is the first
/// statement period end the new version applies to; null means the later of the approval date and the date the
/// current version starts. An earlier date reaches periods that have already ended, or brings an approved later
/// change forward, so it must be confirmed with <see cref="AcknowledgeEarlierPeriods"/> and is recorded in the
/// audit trail.
/// </summary>
public sealed record ApproveStatementToleranceRevisionRequest(
    int ProposedVersion,
    string ProposalId,
    string Reason,
    DateOnly? EffectiveFrom = null,
    bool AcknowledgeEarlierPeriods = false);

/// <summary>Withdraws the pending loosening named by <see cref="ProposalId"/> without saving it.</summary>
public sealed record WithdrawStatementToleranceRevisionRequest(
    int ProposedVersion,
    string ProposalId,
    string Reason);

/// <summary>Proposed thresholds for an existing or new profile. Previewing saves nothing.</summary>
public sealed record PreviewStatementToleranceProfileRequest(
    StatementToleranceRulesDto Rules);

/// <summary>Direction of one threshold change: Tighter, Looser, Added, Removed.</summary>
public sealed record StatementToleranceChangeDto(
    string Category,
    string RuleId,
    string Setting,
    string Unit,
    decimal? Before,
    decimal? After,
    string Direction);

/// <summary>
/// What a proposed version would change, and what that does and does not reach. Retained runs keep the
/// version they recorded; only runs started after saving use the new thresholds.
/// </summary>
public sealed record StatementToleranceImpactPreviewDto(
    string ProfileId,
    bool IsNewProfile,
    int? CurrentVersion,
    int ProposedVersion,
    IReadOnlyList<StatementToleranceChangeDto> Changes,
    bool Loosens,
    IReadOnlyList<string> Problems,
    int RetainedImportCount,
    IReadOnlyList<string> AffectedScheduleIds,
    IReadOnlyList<string> Consequences,
    IReadOnlyList<string> NotEstablished);
