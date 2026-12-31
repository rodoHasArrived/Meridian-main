using System.Text.Json.Serialization;
using Meridian.Contracts.AssetOperations;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// A hypothetical trade settling on the analysis start. A positive <paramref name="FaceChange"/> buys and a
/// negative one sells original face. <paramref name="CleanPricePer100"/> is the stated nominal clean price per 100 of
/// current face (index-adjusted for inflation-linked bonds);
/// accrued interest comes from the shared bond model. It is not a quote and does not establish that the
/// trade could be executed at that price.
/// </summary>
public sealed record AlmAlternativeTradeDto(Guid SecurityId, decimal FaceChange, decimal CleanPricePer100, decimal TransactionCost = 0m);

[JsonConverter(typeof(JsonStringEnumConverter<AlmExerciseKind>))]
public enum AlmExerciseKind { Call, Put }

/// <summary>
/// Assumes a declared call or put is exercised in full on one of its contractual exercise dates. The
/// exercise is never treated as confirmed: its redemption is shown as a forecast receipt.
/// </summary>
public sealed record AlmExerciseAssumptionDto(Guid SecurityId, [property: JsonRequired] AlmExerciseKind Kind, DateOnly ExerciseDate);

/// <summary>Declared new money added to settled cash on the analysis start, with its stated source.</summary>
public sealed record AlmCashContributionDto(string Currency, decimal Amount, string Source);

/// <summary>One named set of asset-side changes, evaluated together against the unchanged liability profile.</summary>
public sealed record AlmPortfolioAlternativeDto(string Name, IReadOnlyList<AlmAlternativeTradeDto> Trades)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmExerciseAssumptionDto>? Exercises { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmCashContributionDto>? Contributions { get; init; }
}

/// <summary>Evaluates alternatives against one retained asset-liability run, which is read and never changed.</summary>
public sealed record AssetLiabilityAlternativesRequest(string BaseRunId, IReadOnlyList<AlmPortfolioAlternativeDto> Alternatives)
{
    public string? RunId { get; init; }
}

/// <summary>Cash and face evidence for one evaluated trade. A purchase has a negative cash change.</summary>
public sealed record AlmTradeEvidenceDto(Guid SecurityId, string Currency, decimal FaceBefore, decimal FaceAfter,
    decimal AccruedInterest, decimal DirtyConsideration, decimal TransactionCost, decimal CashChange);

/// <summary>
/// Cash effect of an assumed exercise on the face held after trades. <paramref name="InterestForgone"/> is the
/// contractual interest scheduled after the exercise date that would no longer be received.
/// </summary>
public sealed record AlmExerciseEvidenceDto(Guid SecurityId, AlmExerciseKind Kind, DateOnly ExerciseDate, decimal RedemptionPrice,
    decimal RedemptionCash, decimal InterestForgone, DateOnly? LatestNoticeDate);

/// <summary>
/// The measures compared in one currency. Shortfall is zero when a complete ladder keeps the reserve and
/// null when the ladder is incomplete. The key-rate measure is the largest absolute net vertex DV01.
/// </summary>
public sealed record AlmAlternativeMeasuresDto(decimal? SettledCash, decimal? SurplusIncludingCash, decimal? FundingRatioIncludingCash,
    decimal? NetDv01, decimal? LargestNetKeyRateDv01, decimal? DurationGap, decimal? ClosingLiquidity,
    DateOnly? FirstShortfallDate, decimal? LargestShortfall)
{
    /// <summary>Lowest end-of-day liquidity above the reserve; negative when short. Absent before alm-alternatives-v2.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? FundingHeadroom { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AlmAlternativeMeasure>))]
public enum AlmAlternativeMeasure { FundingShortfall, SurplusIncludingCash, ParallelRateExposure, KeyRateExposure, FundingHeadroom }

[JsonConverter(typeof(JsonStringEnumConverter<AlmEffectDirection>))]
public enum AlmEffectDirection { Improved, Unchanged, Worsened, Unavailable }

/// <summary>
/// Direction of one measure against the base. Exposures compare absolute sizes, so a smaller mismatch of
/// either sign is an improvement. Measures are never weighted or combined into a score.
/// </summary>
public sealed record AlmAlternativeEffectDto(AlmAlternativeMeasure Measure, AlmEffectDirection Direction, decimal? Change);

public sealed record AlmAlternativeCurrencyDto(string Currency, AlmAlternativeMeasuresDto Base, AlmAlternativeMeasuresDto Alternative,
    IReadOnlyList<AlmAlternativeEffectDto> Effects);

/// <summary>An immunization check whose status differs; a null status means the check did not apply on that side.</summary>
public sealed record AlmCheckChangeDto(string Currency, string Condition, AlmCheckStatus? Base, AlmCheckStatus? Alternative, string Detail);

[JsonConverter(typeof(JsonStringEnumConverter<AlmAlternativeStatus>))]
public enum AlmAlternativeStatus { Evaluated, Unavailable }

/// <summary>
/// One evaluated alternative. When required evidence is missing the status is
/// <see cref="AlmAlternativeStatus.Unavailable"/>, no measure is reported and <paramref name="Issues"/> say why.
/// </summary>
public sealed record AlmAlternativeResultDto(AlmPortfolioAlternativeDto Definition, AlmAlternativeStatus Status, bool IsComplete,
    IReadOnlyList<AlmTradeEvidenceDto> Trades, IReadOnlyList<AlmExerciseEvidenceDto> Exercises,
    IReadOnlyList<AlmAlternativeCurrencyDto> Currencies, IReadOnlyList<AlmCheckChangeDto> CheckChanges,
    IReadOnlyList<AlmEconomicPositionDto> EconomicPositions, IReadOnlyList<AlmCurrencyLadderDto> Ladders,
    IReadOnlyList<AlmImmunizationCheckDto> Immunization, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)
{
    /// <summary>Contractual ladder comparisons under the same stress. Absent on earlier evaluations.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmAlternativeStressDto>? FundingStressComparisons { get; init; }
}

/// <summary>Compact paired evidence. No closing balance is inferred from an incomplete or absent currency.</summary>
public sealed record AlmAlternativeStressDto(string MethodologyVersion, AlmFundingStressDto Definition, string Currency,
    decimal? BaseClosing, decimal? AlternativeClosing, DateOnly? BaseFirstShortfall, DateOnly? AlternativeFirstShortfall,
    bool IsComplete, IReadOnlyList<string> Issues)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BaseInitialFunding { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AlternativeInitialFunding { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BaseRequiredFunding { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AlternativeRequiredFunding { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? BaseFullFundingDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AlternativeFullFundingDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RequiredFundingChange => AlternativeRequiredFunding - BaseRequiredFunding;
}

public sealed record AssetLiabilityAlternativesResult(string RunId, string MethodologyVersion, string AnalysisMethodologyVersion,
    AccountCashForecastScopeDto Scope, string BaseRunId, DateTimeOffset BaseGeneratedAt, DateOnly AnalysisStart, DateOnly HorizonEnd,
    Guid? HoldingsBatchId, string? HoldingsContentHash, string LiabilityProfileId, string LiabilityProfileVersion,
    string LiabilityProfileContentSha256, IReadOnlyList<AlmAlternativeResultDto> Alternatives, IReadOnlyList<string> Limitations,
    DateTimeOffset GeneratedAt);

public sealed record AssetLiabilityAlternativesSnapshotDto(AssetLiabilityAlternativesRequest Request, AssetLiabilityAlternativesResult Result);

/// <summary>A retained evaluation summarized for history browsing.</summary>
public sealed record AssetLiabilityAlternativesRunSummaryDto(string RunId, DateTimeOffset GeneratedAt, string BaseRunId,
    DateOnly AnalysisStart, IReadOnlyList<string> Alternatives);

public interface IAssetLiabilityAlternativeService
{
    /// <summary>
    /// Evaluates each alternative independently against <paramref name="baseRun"/>. Holdings keep their retained
    /// values; only newly bought securities, trade cash and assumed exercises are calculated.
    /// </summary>
    Task<AssetLiabilityAlternativesResult> EvaluateAsync(AccountCashForecastScopeDto scope, AssetLiabilityAnalysisSnapshotDto baseRun,
        AssetLiabilityAlternativesRequest request, CancellationToken ct = default);
}
