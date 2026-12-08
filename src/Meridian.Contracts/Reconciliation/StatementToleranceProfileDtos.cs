namespace Meridian.Contracts.Reconciliation;

/// <summary>
/// A cash tolerance rule. Amounts are in the statement's base currency; a basis-point tolerance is a
/// fraction of the expected amount (the larger of the two allowances applies); the settlement window
/// is in days.
/// </summary>
public sealed record StatementCashToleranceRuleDto(
    string RuleId,
    decimal AbsoluteCashTolerance,
    decimal? BasisPointCashTolerance,
    decimal SettlementDateToleranceDays);

/// <summary>A position tolerance rule: quantity in native units, market value in base currency, price per unit.</summary>
public sealed record StatementPositionToleranceRuleDto(
    string RuleId,
    decimal QuantityTolerance,
    decimal MarketValueTolerance,
    decimal PriceTolerance);

/// <summary>A transaction tolerance rule: amount in base currency, settlement window in days, price per unit.</summary>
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
    IReadOnlyList<StatementTransactionToleranceRuleDto> TransactionRules);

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
    string Origin);

/// <summary>A host-scoped tolerance profile with its version history, newest first.</summary>
public sealed record StatementToleranceProfileDto(
    string ProfileId,
    bool IsBuiltIn,
    StatementToleranceProfileVersionDto Current,
    IReadOnlyList<StatementToleranceProfileVersionDto> History);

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
/// must set <see cref="AcknowledgeLoosening"/>, so a looser threshold is never saved by accident.
/// </summary>
public sealed record ReviseStatementToleranceProfileRequest(
    int ExpectedVersion,
    StatementToleranceRulesDto Rules,
    string Reason,
    bool AcknowledgeLoosening = false);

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
