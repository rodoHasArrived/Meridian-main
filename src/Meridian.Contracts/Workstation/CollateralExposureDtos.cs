namespace Meridian.Contracts.Workstation;

public sealed record ExposureSnapshotDto(
    DateTimeOffset AsOfUtc,
    string IngestionMode,
    IReadOnlyList<CounterpartyExposureDto> Counterparties,
    IReadOnlyList<ThresholdBreachDto> Breaches,
    IReadOnlyList<CollateralCallDto> CollateralCalls,
    IReadOnlyList<ExposureTrendPointDto> Trend);

public sealed record CounterpartyExposureDto(
    string Counterparty,
    decimal NetExposure,
    decimal GrossExposure,
    decimal CollateralBalance,
    decimal HaircutAdjustedCollateral,
    MarginRequirementDto MarginRequirement,
    bool CollateralSufficient,
    IReadOnlyList<ProductExposureDto> Products,
    string? Currency = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record ProductExposureDto(string ProductType, decimal NetExposure, decimal GrossExposure);

public sealed record MarginRequirementDto(decimal InitialMargin, decimal VariationMargin, decimal TotalRequired);

public sealed record HaircutRuleDto(string AssetClass, decimal HaircutPercent, decimal AdvanceRatePercent);

/// <summary>
/// A collateral shortfall Meridian computed from the current exposure rows. It is not a margin call
/// a counterparty issued: nothing was sent, agreed or scheduled, so there is no due date.
/// <para>
/// <see cref="RequiredAmount"/> is the haircut-adjusted collateral needed to reach the hard-breach
/// coverage level, <see cref="PostedAmount"/> is the haircut-adjusted collateral held, and
/// <see cref="ShortfallAmount"/> is the difference. All three are money in <see cref="Currency"/>
/// (<c>null</c> when the producer did not state one).
/// </para>
/// </summary>
public sealed record CollateralCallDto(
    string CallId,
    string Counterparty,
    decimal RequiredAmount,
    decimal PostedAmount,
    DateTimeOffset? DueByUtc,
    string Status,
    string Reason,
    decimal ShortfallAmount = 0m,
    string? Currency = null);

/// <summary>
/// A coverage ratio below a policy level. Despite their names, <see cref="ObservedExposure"/> is the
/// observed coverage ratio and <see cref="LimitExposure"/> the ratio level it fell below; both are
/// dimensionless. The names are kept for compatibility.
/// </summary>
public sealed record ThresholdBreachDto(
    string Counterparty,
    string ThresholdLevel,
    decimal ObservedExposure,
    decimal LimitExposure,
    DateTimeOffset DetectedAtUtc,
    string Message,
    string? Currency = null);

/// <summary>
/// One observed point: a single currency's net exposure and its lowest coverage ratio at the time
/// the newest contributing row was observed.
/// </summary>
public sealed record ExposureTrendPointDto(DateTimeOffset AsOfUtc, decimal NetExposure, decimal CollateralCoverageRatio, string? Currency = null);
