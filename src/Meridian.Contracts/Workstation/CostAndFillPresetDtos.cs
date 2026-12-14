namespace Meridian.Contracts.Workstation;

/// <summary>
/// Cost and fill settings carried by a preset version. Enum-valued settings are their names
/// (<c>PerShare</c>, <c>NextBar</c>, <c>Conservative</c>, ...) so this contract does not depend on the
/// backtesting SDK. Commission rate is dollars per share for <c>PerShare</c>, basis points of notional
/// for <c>Percentage</c>, and unused for <c>Free</c>; a null maximum means uncapped.
/// </summary>
public sealed record CostAndFillSettingsDto(
    string CommissionKind,
    decimal CommissionRate,
    decimal CommissionMinimum,
    decimal? CommissionMaximum,
    decimal SlippageBasisPoints,
    decimal MarketImpactCoefficient,
    decimal MaxParticipationRate,
    string FillTiming,
    string FillConservatism);

/// <summary>One immutable version of a preset. Runs record the version they used.</summary>
public sealed record CostAndFillPresetVersionDto(
    int Version,
    CostAndFillSettingsDto Settings,
    string ChangedBy,
    DateTimeOffset ChangedAtUtc,
    string Reason);

/// <summary>A named, host-scoped cost and fill preset with its full version history.</summary>
public sealed record CostAndFillPresetDto(
    string PresetId,
    string Name,
    bool IsDefault,
    bool IsBuiltIn,
    CostAndFillPresetVersionDto Current,
    IReadOnlyList<CostAndFillPresetVersionDto> History);

/// <summary>All presets on this host and which one new runs use when none is chosen.</summary>
public sealed record CostAndFillPresetCatalogDto(
    string DefaultPresetId,
    IReadOnlyList<CostAndFillPresetDto> Presets);

/// <summary>Creates a new preset at version 1. A reason is required and audited.</summary>
public sealed record CreateCostAndFillPresetRequest(
    string Name,
    CostAndFillSettingsDto Settings,
    string Reason);

/// <summary>
/// Adds a new version to a preset. <see cref="ExpectedVersion"/> must equal the current version so a
/// concurrent edit is refused instead of overwritten. Existing versions never change.
/// </summary>
public sealed record UpdateCostAndFillPresetRequest(
    int ExpectedVersion,
    CostAndFillSettingsDto Settings,
    string Reason);

/// <summary>Makes a preset the host default for runs that do not choose one.</summary>
public sealed record SetDefaultCostAndFillPresetRequest(
    string PresetId,
    string Reason);

/// <summary>Run parameter keys that record which preset version a run used.</summary>
public static class CostAndFillPresetParameterKeys
{
    public const string PresetId = "costPresetId";
    public const string PresetName = "costPresetName";
    public const string PresetVersion = "costPresetVersion";
}

/// <summary>The preset version a run used.</summary>
public sealed record CostAndFillPresetReferenceDto(
    string PresetId,
    string Name,
    int Version);
