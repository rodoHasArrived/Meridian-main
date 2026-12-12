using Meridian.Contracts.AssetOperations;

namespace Meridian.Contracts.FixedIncome;

public sealed record BondComparisonRequest(string RunId, BondCalculationContext Context,
    IReadOnlyList<BondWorkflowRequest> Bonds)
{
    /// <summary>Researcher-supplied selection context. The bond requests fix the selected IDs.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BondScreeningQuery? ScreeningCriteria { get; init; }
}
public sealed record BondComparisonResult(string RunId, string ModelVersion, BondCalculationContext Context,
    IReadOnlyList<BondWorkflowResult> Bonds, IReadOnlyList<string> Issues, bool IsComplete);
public sealed record BondComparisonSnapshotDto(BondComparisonRequest Request, BondComparisonResult Result);

public sealed record BondPortfolioRiskRequest(BondCalculationContext Context,
    decimal ParallelShiftBps = 100m, decimal SpreadWideningBps = 100m,
    IReadOnlyList<BondWorkflowRatePillar>? SteepeningPillars = null)
{
    public string? RunId { get; init; }

    /// <summary>
    /// Opt in to simultaneous parallel-rate and credit-spread revaluation, native-currency
    /// scenario summaries and interaction attribution. Omitted legacy requests retain four scenarios.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeCombinedRateSpread { get; init; }
}
public sealed record BondPortfolioRiskPosition(Guid SecurityId, string? Issuer, string Currency,
    DateOnly? Maturity, decimal SignedOriginalFace, decimal? PresentValue, decimal? Dv01, decimal? Cs01,
    IReadOnlyList<BondPortfolioScenarioValue> Scenarios, IReadOnlyList<string> Issues)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BondWorkflowRequest? CalculationRequest { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BondCalculationInput? QuoteAuthority { get; init; }
    /// <summary>The accepted currency or face cannot be reconciled with the instrument economics.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HoldingTermsConflict { get; init; }

    /// <summary>Available only when baseline, rate-only, spread-only and combined values are comparable.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BondPortfolioRateSpreadAttribution? RateSpreadAttribution { get; init; }
}
public sealed record BondPortfolioScenarioValue(string Scenario, decimal? PresentValue, decimal? Change);

/// <summary>
/// One-factor-at-a-time value changes in native currency. InteractionEffect is the explicit
/// nonlinear residual; the three effects sum to CombinedChange. This is not causal attribution.
/// </summary>
public sealed record BondPortfolioRateSpreadAttribution(decimal RateEffect, decimal SpreadEffect,
    decimal InteractionEffect, decimal CombinedChange);

/// <summary>
/// Known values use the same positions with both baseline and scenario values; no covered
/// positions yields null amounts. Position counts refer to modeled security rows, with excluded
/// source holdings separately identified in the analysis. IsComplete also requires full source coverage.
/// </summary>
public sealed record BondPortfolioScenarioSummary(string Scenario, string Currency, int Positions,
    int CoveredPositions, decimal? KnownBaselinePresentValue, decimal? KnownPresentValue,
    decimal? KnownChange, bool IsComplete)
{
    /// <summary>Combined-scenario attribution over exactly this summary's covered position population.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BondPortfolioRateSpreadAttribution? RateSpreadAttribution { get; init; }
}

/// <summary>A source holding excluded before a modeled position could be established; never a zero exposure.</summary>
public sealed record BondPortfolioUnmodeledHolding(Guid? SecurityId, string Identifier, string Currency, string Reason);

/// <summary>Additive scenario evidence. Its absence on a retained legacy run means it was not calculated.</summary>
public sealed record BondPortfolioScenarioAnalysis(string MethodologyVersion,
    IReadOnlyList<BondPortfolioScenarioSummary> Summaries,
    IReadOnlyList<BondPortfolioUnmodeledHolding> UnmodeledHoldings, IReadOnlyList<string> Limitations);

public sealed record BondPortfolioRiskBucket(string Dimension, string Key, string Currency, int Holdings,
    int CoveredHoldings, decimal KnownPresentValue, decimal KnownDv01, decimal KnownCs01);
public sealed record BondPortfolioRiskResult(AccountCashForecastScopeDto Scope, BondCalculationContext Context,
    Guid? HoldingsBatchId, string? HoldingsContentHash, IReadOnlyList<BondPortfolioRiskPosition> Positions,
    IReadOnlyList<BondPortfolioRiskBucket> Buckets, IReadOnlyList<string> Issues, bool IsComplete)
{
    public string? RunId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BondPortfolioScenarioAnalysis? ScenarioAnalysis { get; init; }
}
public sealed record BondPortfolioRiskSnapshotDto(BondPortfolioRiskRequest Request, BondPortfolioRiskResult Result);

public interface IBondComparisonService
{
    Task<BondComparisonResult> CompareAsync(BondComparisonRequest request, CancellationToken ct = default);
}
public interface IBondPortfolioRiskService
{
    Task<BondPortfolioRiskResult> CalculateAsync(AccountCashForecastScopeDto scope, BondPortfolioRiskRequest request,
        CancellationToken ct = default);
}
