using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// Whether a liability amount is fixed by a contract or estimated under stated assumptions.
/// Projected amounts are analysis inputs and never become confirmed obligations.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlmLiabilityBasis>))]
public enum AlmLiabilityBasis { Contractual, Projected }

/// <summary>Ladder bucket width. Buckets start on the analysis start date and end inclusively.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlmBucketFrequency>))]
public enum AlmBucketFrequency { Monthly, Quarterly, Annual }

/// <summary>
/// One liability payment in its own currency. A null <paramref name="Amount"/> is an unavailable
/// obligation: it keeps every total that depends on it unavailable rather than being read as zero.
/// </summary>
public sealed record AlmLiabilityCashFlowDto(string FlowId, DateOnly PaymentDate, string Currency, decimal? Amount,
    AlmLiabilityBasis Basis, string Category, string? Note = null);

/// <summary>
/// An analytical liability population supplied by the user or an external actuarial projection.
/// <paramref name="Source"/> and <paramref name="Version"/> name the provenance; <paramref name="Assumptions"/>
/// are the stated projection assumptions, retained verbatim. Meridian does not generate mortality,
/// lapse, benefit or other actuarial assumptions.
/// </summary>
public sealed record AlmLiabilityProfileDto(string ProfileId, string Name, string Version, string Source,
    IReadOnlyList<string> Assumptions, IReadOnlyList<AlmLiabilityCashFlowDto> Flows);

/// <summary>
/// Settled cash available on the analysis start date in one currency, with its source, and the
/// minimum reserve below which cumulative liquidity in that currency counts as a shortfall.
/// Expected receipts, credit lines and asset sales are not settled cash.
/// </summary>
public sealed record AlmOpeningLiquidityDto(string Currency, decimal Amount, string Source, decimal MinimumReserve = 0m);

/// <summary>
/// The explicitly selected liability discount basis: either a retained Discount curve version
/// (<paramref name="CurveId"/> and <paramref name="CurveVersionId"/>) or a stated flat annual-effective
/// rate assumption in one <paramref name="Currency"/>. Asset yields are never substituted.
/// </summary>
public sealed record AlmLiabilityDiscountDto(Guid? CurveId = null, Guid? CurveVersionId = null,
    decimal? FlatAnnualEffectiveRate = null, string? Currency = null, string? AssumptionLabel = null);

/// <summary>
/// An account-scoped asset-liability analysis request. The asset population is the account's
/// accepted bond holdings at <see cref="BondCalculationContext.AsOf"/>; nothing is executed or posted.
/// </summary>
public sealed record AssetLiabilityAnalysisRequest(BondCalculationContext Context, AlmLiabilityProfileDto? Liabilities,
    IReadOnlyList<AlmOpeningLiquidityDto> OpeningLiquidity, AlmLiabilityDiscountDto? LiabilityDiscount, DateOnly HorizonEnd,
    AlmBucketFrequency Buckets = AlmBucketFrequency.Monthly, decimal ParallelShiftBps = 100m,
    IReadOnlyList<BondWorkflowRatePillar>? SteepeningPillars = null, decimal Dv01MatchTolerancePercent = 10m)
{
    public string? RunId { get; init; }

    /// <summary>
    /// Key-rate tenors in whole years from the analysis start. Null uses
    /// <see cref="AlmKeyRateDefaults.TenorsYears"/>; an empty list skips the key-rate profile.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? KeyRateTenorsYears { get; init; }

    /// <summary>
    /// Optional declared reinvestment rates, at most one per currency. Each adds a separate hypothetical
    /// liquidity path; the contractual ladder and its funding check never include reinvestment income.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmReinvestmentAssumptionDto>? Reinvestment { get; init; }

    /// <summary>Optional hypothetical borrower terms, supplied instead of a manual liability profile.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(AlmArrangementDefinitionConverter))]
    public FinancialArrangementDefinition? ArrangementDefinition { get; init; }

    /// <summary>
    /// Optional named funding stresses, each re-run on the contractual funding ladder. They never alter
    /// the base ladder, economic measures or immunization checks.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmFundingStressDto>? FundingStresses { get; init; }

    /// <summary>
    /// Optional widening of the calibrated credit spread of every holding, in basis points, while the
    /// liability discount basis stays fixed. Null skips it. It measures spread (basis) risk that rate
    /// matching does not cover; a holding without a calibrated spread leaves the scenario unavailable.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AssetSpreadWideningBps { get; init; }

    /// <summary>
    /// Optional discount bases for liabilities in currencies other than that of <see cref="LiabilityDiscount"/>,
    /// at most one per currency. Each values only its own currency; values are never converted or added together.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmLiabilityDiscountDto>? AdditionalLiabilityDiscounts { get; init; }
}

/// <summary>
/// A hypothetical funding-liquidity stress applied to the contractual ladder. Every lever is explicit:
/// <list type="bullet">
/// <item><paramref name="ProjectedLiabilityIncreasePercent"/> raises projected liability amounts (for example
/// unexpected withdrawals). Contractual amounts are fixed by their contracts and are never scaled.</item>
/// <item><paramref name="ProjectedLiabilityAccelerationDays"/> brings projected payments forward, never before the analysis start.</item>
/// <item><paramref name="AssetReceiptDelayDays"/> pays every asset receipt later; receipts pushed past the horizon leave the ladder.</item>
/// <item><paramref name="DefaultedSecurityIds"/> remove every remaining receipt of those holdings (zero recovery).</item>
/// <item><paramref name="ExcludeForecastReceipts"/> removes receipts projected from forward or index curves.</item>
/// <item>Removal applies only to positive receipts; payments owed on short holdings are kept.</item>
/// </list>
/// A stress is an analysis input, not a forecast, mandate change or confirmed obligation.
/// </summary>
public sealed record AlmFundingStressDto(string Name, decimal ProjectedLiabilityIncreasePercent = 0m,
    int ProjectedLiabilityAccelerationDays = 0, int AssetReceiptDelayDays = 0, IReadOnlyList<Guid>? DefaultedSecurityIds = null,
    bool ExcludeForecastReceipts = false);

/// <summary>
/// One currency's contractual ladder under a funding stress, beside the unstressed base.
/// <paramref name="NewShortfall"/> is true when the base meets the reserve throughout and the stress does not;
/// it is null when either ladder is incomplete.
/// </summary>
public sealed record AlmFundingStressCurrencyDto(string Currency, bool IsComplete, decimal? ClosingLiquidity,
    DateOnly? FirstShortfallDate, decimal? LargestShortfall, decimal? ClosingLiquidityChange, bool? NewShortfall,
    int ReceiptsRemoved, int ReceiptsPushedBeyondHorizon, int LiabilityFlowsStressed, IReadOnlyList<string> Issues)
{
    /// <summary>Absent on historical summaries. Empty means no identified flows in this window.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmStressMovementDto>? Movements { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmReserveBreachEpisodeDto>? ReserveBreachEpisodes { get; init; }

    /// <summary>Absent on incomplete ladders and historical results without dated requirements.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlmRetainedFundingDto? RetainedFunding { get; init; }
}

/// <summary>
/// One signed funding flow or changed out-of-window payment. Asset identity is the retained position and
/// schedule index (zero-based) plus security. Liability IDs come directly from the profile.
/// A null stressed date denotes removal. A dated null amount denotes unavailable evidence.
/// </summary>
public sealed record AlmStressMovementDto(string Scenario, string Currency, string FlowId, Guid? SecurityId,
    string Basis, DateOnly PaymentDate, DateOnly OriginalEffectiveDate, DateOnly? StressedEffectiveDate,
    decimal? OriginalAmount, decimal? StressedAmount, string Reason);

/// <summary>The outcome of one funding stress, with the exact definition it applied.</summary>
public sealed record AlmFundingStressResultDto(string MethodologyVersion, AlmFundingStressDto Definition,
    IReadOnlyList<AlmFundingStressCurrencyDto> Currencies, IReadOnlyList<string> Notes);

/// <summary>Default key-rate tenors used when a request names none.</summary>
public static class AlmKeyRateDefaults
{
    public static readonly IReadOnlyList<int> TenorsYears = [1, 2, 5, 10, 20, 30];
}

/// <summary>
/// A declared annual-effective rate earned on positive settled liquidity in one currency, with a
/// stated label. It is a hypothetical assumption, not a quoted or available yield. Deficits are not
/// charged or funded by it; they remain shortfalls.
/// </summary>
public sealed record AlmReinvestmentAssumptionDto(string Currency, decimal AnnualEffectiveRate, string Label);

/// <summary>One key-rate vertex: a tenor label and its date from the analysis start.</summary>
public sealed record AlmKeyRateDto(string Tenor, DateOnly Date);

/// <summary>A position's DV01 to one key rate; null when it cannot be repriced comparably.</summary>
public sealed record AlmKeyRateValueDto(string Tenor, decimal? Dv01);

/// <summary>
/// Asset and liability value lost per +1bp at one key rate (triangular bump between neighbouring
/// tenors). Net is asset minus liability; a positive net loses surplus when that rate rises.
/// </summary>
public sealed record AlmKeyRateExposureDto(string Tenor, DateOnly Date, decimal? AssetDv01, decimal? LiabilityDv01, decimal? NetDv01);

/// <summary>
/// The hypothetical liquidity path under a declared reinvestment rate. It is reported beside, never
/// in place of, the contractual ladder. <paramref name="FundingDependsOnReinvestment"/> is true when the
/// contractual ladder breaches the reserve and this path does not.
/// </summary>
public sealed record AlmReinvestmentOutcomeDto(string Label, decimal AnnualEffectiveRate, decimal? ReinvestmentIncome,
    decimal? ClosingLiquidity, DateOnly? FirstShortfallDate, decimal? LargestShortfall, bool? FundingDependsOnReinvestment);

/// <summary>Rejects undeclared terms in funding inputs while retaining existing manual profile compatibility.</summary>
internal sealed class AlmArrangementDefinitionConverter : JsonConverter<FinancialArrangementDefinition>
{
    public AlmArrangementDefinitionConverter() { }

    public override FinancialArrangementDefinition? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JsonSerializer.Deserialize<FinancialArrangementDefinition>(ref reader, new JsonSerializerOptions(options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false
        });

    public override void Write(Utf8JsonWriter writer, FinancialArrangementDefinition value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}

/// <summary>One asset receipt (negative for a short holding) scaled to the held face.</summary>
public sealed record AlmAssetCashFlowDto(Guid SecurityId, DateOnly PaymentDate, string Currency, decimal Interest,
    decimal Principal, bool IsForecast)
{
    public decimal Total => Interest + Principal;
}

/// <summary>
/// The asset-side inputs the engine needs for one held security, taken from the shared bond model:
/// signed present value, DV01 and full-revaluation scenario values, and scheduled cash flows.
/// </summary>
public sealed record AlmAssetPositionDto(Guid SecurityId, string Currency, decimal SignedOriginalFace,
    decimal? PresentValue, decimal? Dv01, IReadOnlyList<BondPortfolioScenarioValue> Scenarios,
    IReadOnlyList<AlmAssetCashFlowDto> CashFlows, bool HasEmbeddedOptionality, bool IsCurveDiscounted,
    IReadOnlyList<string> Issues)
{
    /// <summary>The schedule could not be resolved, so the timing and sign of missing flows are unknown.</summary>
    public bool CashFlowsUnavailable { get; init; }

    /// <summary>Signed key-rate DV01s from full repricing of the shared bond model; absent before alm-analysis-v3.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmKeyRateValueDto>? KeyRateDv01s { get; init; }
}

public sealed record AlmLadderBucketDto(DateOnly Start, DateOnly End, decimal AssetContractualReceipts,
    decimal AssetForecastReceipts, decimal KnownLiabilityPayments, int UnavailableLiabilityFlows,
    decimal? NetFlow, decimal? ClosingLiquidity, bool BelowMinimum)
{
    /// <summary>Hypothetical income at the declared reinvestment rate within this bucket.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ReinvestmentIncome { get; init; }

    /// <summary>Closing liquidity on the hypothetical reinvestment path.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ReinvestedClosingLiquidity { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AlmReserveBreachStatus>))]
public enum AlmReserveBreachStatus { Recovered, Open, Indeterminate }

/// <summary>One observed funding ladder breach. Recovery requires a known day end at or above reserve.</summary>
public sealed record AlmReserveBreachEpisodeDto(DateOnly BreachDate, decimal WorstShortfall, DateOnly WorstShortfallDate,
    DateOnly? RecoveryDate, AlmReserveBreachStatus Status);

/// <summary>
/// Cumulative liquidity in one currency. A shortfall is measured against the minimum liquidity and
/// is reported for the first bucket in which it occurs even when later receipts restore liquidity.
/// </summary>
public sealed record AlmCurrencyLadderDto(string Currency, decimal? OpeningLiquidity, IReadOnlyList<AlmLadderBucketDto> Buckets,
    DateOnly? FirstShortfallBucketEnd, decimal? LargestShortfall, decimal? ClosingLiquidity, int LiabilityFlowsBeyondHorizon,
    bool IsComplete, IReadOnlyList<string> Issues)
{
    /// <summary>First known end-of-day reserve breach. Earlier methodologies retained only the bucket end.</summary>
    public DateOnly? FirstShortfallDate { get; init; }

    /// <summary>Absent on legacy runs. Empty means no observed breach, subject to IsComplete.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmReserveBreachEpisodeDto>? ReserveBreachEpisodes { get; init; }

    /// <summary>Absent on incomplete ladders and historical results without dated requirements.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlmRetainedFundingDto? RetainedFunding { get; init; }

    /// <summary>Present only when a reinvestment rate was declared for this currency.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlmReinvestmentOutcomeDto? Reinvestment { get; init; }
}

public sealed record AlmLiabilityValuationFlowDto(string FlowId, DateOnly PaymentDate, string Currency, decimal? Amount,
    AlmLiabilityBasis Basis, decimal? DiscountFactor, decimal? PresentValue, string? Issue);

/// <summary>Assets and liabilities repriced under one scenario with the same rate-shift convention.</summary>
public sealed record AlmScenarioDto(string Scenario, decimal? AssetValue, decimal? LiabilityValue, decimal? Surplus,
    decimal? SurplusChange);

/// <summary>
/// Economic (discounted) position in one currency. Surplus and funding ratio are modeled economic
/// measures, not accounting equity, statutory surplus or regulatory capital. They count bond holdings
/// only; the settled cash that opens the funding ladder is added in the including-cash measures.
/// </summary>
public sealed record AlmEconomicPositionDto(string Currency, decimal? AssetValue, decimal? LiabilityValue, decimal? Surplus,
    decimal? FundingRatio, decimal? AssetDv01, decimal? LiabilityDv01, decimal? NetDv01, decimal? AssetDuration,
    decimal? LiabilityDuration, decimal? DurationGap, decimal? FirstOrderSurplusChange, IReadOnlyList<AlmScenarioDto> Scenarios,
    bool IsComplete, IReadOnlyList<string> Issues)
{
    /// <summary>Key-rate DV01 profile of both sides; absent when not requested and before alm-analysis-v3.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmKeyRateExposureDto>? KeyRates { get; init; }

    /// <summary>Settled opening cash in this currency; absent when not supplied and before alm-analysis-v5.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SettledCash { get; init; }

    /// <summary>Bond value plus settled cash minus liability value.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SurplusIncludingCash { get; init; }

    /// <summary>Bond value plus settled cash over liability value.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? FundingRatioIncludingCash { get; init; }

    /// <summary>Effective convexity from the full parallel up and down revaluations; not option-adjusted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AssetConvexity { get; init; }

    /// <summary>Effective convexity of the liabilities on the same shocks.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? LiabilityConvexity { get; init; }

    /// <summary>
    /// Sum of the surplus changes under equal parallel up and down shocks. The first-order effects cancel, so a
    /// negative amount means liabilities are more convex than assets and large moves either way cost surplus.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SymmetricShockSurplusChange { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AlmCheckStatus>))]
public enum AlmCheckStatus { Met, NotMet, Unavailable }

/// <summary>One condition of the immunization assessment and why it holds or not.</summary>
public sealed record AlmImmunizationCheckDto(string Currency, string Condition, AlmCheckStatus Status, string Detail);

public sealed record AlmDiscountBasisDto(string Kind, string Currency, string Description, Guid? CurveId, Guid? CurveVersionId,
    string? CurveContentSha256, DateOnly? CurveAsOf, decimal? FlatAnnualEffectiveRate);

public sealed record AssetLiabilityAnalysisResult(string RunId, string MethodologyVersion, AccountCashForecastScopeDto Scope,
    BondCalculationContext Context, DateOnly AnalysisStart, DateOnly HorizonEnd, Guid? HoldingsBatchId, string? HoldingsContentHash,
    string LiabilityProfileId, string LiabilityProfileVersion, string LiabilityProfileContentSha256, AlmDiscountBasisDto? LiabilityDiscount,
    IReadOnlyList<AlmAssetPositionDto> Assets, IReadOnlyList<AlmLiabilityValuationFlowDto> Liabilities,
    IReadOnlyList<AlmCurrencyLadderDto> Ladders, IReadOnlyList<AlmEconomicPositionDto> EconomicPositions,
    IReadOnlyList<AlmImmunizationCheckDto> Immunization, IReadOnlyList<string> Limitations, IReadOnlyList<string> Issues,
    bool IsComplete, DateTimeOffset GeneratedAt)
{
    /// <summary>The server-derived, projected liability profile and its calculation evidence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlmArrangementLiabilityEvidenceDto? ArrangementLiability { get; init; }

    /// <summary>
    /// Some accepted holdings were unavailable or excluded. Absent on runs retained before it was recorded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HoldingsPopulationIncomplete { get; init; }

    /// <summary>Funding stress outcomes; absent when none were requested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmFundingStressResultDto>? FundingStresses { get; init; }

    /// <summary>Resolved bases of the additional liability currencies; absent when none were requested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmDiscountBasisDto>? AdditionalLiabilityDiscounts { get; init; }

    /// <summary>Breaking points of each contractual ladder. Absent on runs retained before they were calculated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmFundingResilienceDto>? FundingResilience { get; init; }
}

public sealed record AlmArrangementLiabilityEvidenceDto(string DefinitionHash, ContractualCashFlowEvidence ProjectionEvidence,
    AlmLiabilityProfileDto Profile);

public sealed record AssetLiabilityAnalysisSnapshotDto(AssetLiabilityAnalysisRequest Request, AssetLiabilityAnalysisResult Result);

/// <summary>A retained run summarized for history browsing.</summary>
public sealed record AssetLiabilityRunSummaryDto(string RunId, DateTimeOffset GeneratedAt, DateOnly AnalysisStart,
    string LiabilityProfileId, string LiabilityProfileVersion, string LiabilityProfileContentSha256, bool IsComplete,
    IReadOnlyList<AlmCurrencyHeadlineDto> Currencies);

public sealed record AlmCurrencyHeadlineDto(string Currency, decimal? Surplus, decimal? FundingRatio, decimal? NetDv01,
    DateOnly? FirstShortfallBucketEnd, decimal? LargestShortfall)
{
    /// <summary>Absent on runs retained before funding headroom was calculated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? FundingHeadroom { get; init; }
}

/// <summary>
/// Measure differences between two retained runs and which inputs changed, with an additive
/// attribution of the economic surplus change where the retained evidence supports one.
/// </summary>
public sealed record AssetLiabilityRunComparisonDto(string BaseRunId, string CompareRunId, bool HoldingsChanged,
    bool LiabilityProfileChanged, bool DiscountBasisChanged, bool EconomicDateChanged,
    IReadOnlyList<AlmCurrencyDeltaDto> Currencies, IReadOnlyList<string> Notes)
{
    /// <summary>Per-currency surplus change attribution, calculated from retained evidence only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlmSurplusAttributionDto>? SurplusAttribution { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AlmSurplusEffect>))]
public enum AlmSurplusEffect
{
    /// <summary>Face bought, sold or matured, at the base run's value per face (the later run's value for new holdings).</summary>
    HoldingsChange,

    /// <summary>Everything else that moved the value of the face held in the later run: price, curves, carry, coupons paid and model.</summary>
    AssetRevaluation,

    /// <summary>Change in supplied settled opening cash.</summary>
    SettledCash,

    /// <summary>Base liability flows due by the later analysis start and absent from the later profile. They are assumed, not confirmed, paid.</summary>
    LiabilitiesDue,

    /// <summary>Added, removed, re-dated or re-estimated liability flows, valued on the base discount basis and date.</summary>
    LiabilityRevision,

    /// <summary>Unwinding of the discount as the analysis start moves forward on the base discount basis.</summary>
    LiabilityTimePassage,

    /// <summary>Replacing the base liability discount basis with the later one.</summary>
    LiabilityDiscountBasis,

    /// <summary>Difference between rounded totals and rounded effects.</summary>
    Rounding
}

/// <summary>One additive contribution to the surplus change; positive raises surplus.</summary>
public sealed record AlmSurplusEffectDto(AlmSurplusEffect Effect, decimal Amount, string Detail);

/// <summary>
/// Sequential attribution of the surplus change in one currency; the effects sum exactly to
/// <paramref name="Change"/>. When required evidence is missing <paramref name="IsAvailable"/> is false, the
/// effects are empty and <paramref name="Notes"/> say why. This is arithmetic, not causal attribution.
/// </summary>
public sealed record AlmSurplusAttributionDto(string MethodologyVersion, string Currency, bool IsAvailable, bool IncludesSettledCash,
    decimal? SurplusBase, decimal? SurplusCompare, decimal? Change, IReadOnlyList<AlmSurplusEffectDto> Effects, IReadOnlyList<string> Notes);

public sealed record AlmCurrencyDeltaDto(string Currency, decimal? SurplusBase, decimal? SurplusCompare, decimal? SurplusChange,
    decimal? FundingRatioBase, decimal? FundingRatioCompare, decimal? NetDv01Base, decimal? NetDv01Compare,
    decimal? LargestShortfallBase, decimal? LargestShortfallCompare)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? FundingHeadroomBase { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? FundingHeadroomCompare { get; init; }
}

public interface IAssetLiabilityAnalysisService
{
    Task<AssetLiabilityAnalysisResult> AnalyzeAsync(AccountCashForecastScopeDto scope, AssetLiabilityAnalysisRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Compares two retained runs and attributes the surplus change. Only the base run's exact retained discount
    /// curve version is read back; neither run is recalculated or changed.
    /// </summary>
    Task<AssetLiabilityRunComparisonDto> CompareAsync(AssetLiabilityAnalysisResult baseline, AssetLiabilityAnalysisResult compare,
        CancellationToken ct = default);
}
