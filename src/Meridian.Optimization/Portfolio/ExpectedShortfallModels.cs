namespace Meridian.Optimization.Portfolio;

/// <summary>Caller-declared scenario origin; historical does not mean independently verified.</summary>
public enum PortfolioScenarioKind
{
    Synthetic,
    Historical,
    Hypothetical,
}

/// <summary>Versioned input attribution. Every return is a simple return fraction over the same horizon.</summary>
public sealed record PortfolioScenarioEvidence(
    string DatasetId,
    string Version,
    string SourceReference,
    DateTimeOffset InformationAsOf,
    string ReturnHorizon,
    string ReturnBasis,
    PortfolioScenarioKind Kind);

/// <summary>A caller-identified asset in one currency. Weights are fractions of the supplied portfolio value.</summary>
public sealed record ScenarioPortfolioAsset(string AssetId, string Currency, decimal MinWeight = 0m, decimal MaxWeight = 1m);

/// <summary>
/// One complete joint return scenario, keyed by asset identity. Probability is explicit, not inferred
/// from row count. AvailableAt is the time the caller declares this scenario was available for research.
/// Historical rows additionally require the observation date; missing returns are not zero returns.
/// </summary>
public sealed record PortfolioReturnScenario(
    string ScenarioId,
    decimal Probability,
    IReadOnlyDictionary<string, decimal> Returns,
    DateTimeOffset AvailableAt,
    DateOnly? ObservationDate = null);

/// <summary>Aggregate long-only allocation bounds for an explicitly named set of assets.</summary>
public sealed record ScenarioPortfolioGroupLimit(
    string Name, IReadOnlyList<string> AssetIds, decimal MinWeight, decimal MaxWeight);

/// <summary>
/// Fully invested, long-only, single-currency allocation minimizing probability-weighted expected
/// shortfall of loss (-simple return). ConfidenceLevel is in [0,1); tail mass is 1-ConfidenceLevel.
/// This request contains research inputs, never an order or an authoritative position snapshot.
/// </summary>
public sealed record ExpectedShortfallRequest(
    string Currency,
    decimal PortfolioValue,
    IReadOnlyList<ScenarioPortfolioAsset> Assets,
    IReadOnlyList<PortfolioReturnScenario> Scenarios,
    decimal ConfidenceLevel,
    PortfolioScenarioEvidence Evidence)
{
    /// <summary>Minimum probability-weighted simple return over Evidence.ReturnHorizon.</summary>
    public decimal? MinimumExpectedReturn { get; init; }

    /// <summary>Optional ceiling on expected shortfall as a return fraction, including negative loss.</summary>
    public decimal? MaximumExpectedShortfall { get; init; }

    public IReadOnlyList<ScenarioPortfolioGroupLimit>? GroupLimits { get; init; }

    /// <summary>
    /// Absolute weight verification budget, limited to [0, 0.000001]. Return/loss checks use this
    /// budget times min(1, the largest absolute supplied return); no weights are clipped or normalized.
    /// </summary>
    public decimal VerificationTolerance { get; init; } = 0.00000001m;

    /// <summary>
    /// Absolute currency budget for allocation bounds, conservation, scenario/return consistency,
    /// expected-return floors, loss ceilings and objective agreement, limited to [0,1]. Both this
    /// budget and the fractional budget must pass; decimal arithmetic is not arbitrary precision.
    /// </summary>
    public decimal MonetaryTolerance { get; init; } = 0.01m;
}

public sealed record ExpectedShortfallAllocation(string AssetId, decimal Weight, decimal AllocatedValue);

/// <summary>Retained loss and the exact portion of this scenario's probability consumed by the worst tail.</summary>
public sealed record PortfolioScenarioLoss(
    string ScenarioId, decimal Probability, decimal Return, decimal Loss,
    decimal ProbabilityInTail, decimal ContributionToExpectedShortfall);

public sealed record PortfolioFinancialConstraintCheck(
    string Name, decimal Value, decimal? Lower, decimal? Upper, decimal Tolerance, string Unit, bool Satisfied);

/// <summary>Decimal re-evaluation of the published allocation against the original financial inputs.</summary>
public sealed record ExpectedShortfallPlan(
    IReadOnlyList<ExpectedShortfallAllocation> Allocations,
    IReadOnlyList<PortfolioScenarioLoss> ScenarioLosses,
    decimal ExpectedReturn,
    decimal ValueAtRiskLoss,
    decimal ExpectedShortfall,
    decimal ExpectedShortfallAmount,
    decimal TailProbability,
    decimal ReturnVerificationTolerance,
    IReadOnlyList<PortfolioFinancialConstraintCheck> Checks);

/// <summary>
/// Only a usable result carries a plan. Inputs is a defensive read-only copy, retained for replay;
/// it records caller assertions without establishing source authenticity or trade/ledger authority.
/// Optimization.Objective is in scaled loss units; multiply by LossScale to recover return units.
/// </summary>
public sealed record ExpectedShortfallResult(
    OptimizationResult Optimization,
    ExpectedShortfallRequest? Inputs,
    ExpectedShortfallPlan? Plan,
    decimal LossScale,
    IReadOnlyList<string> Assumptions)
{
    public const string CalculationVersion = "weighted-expected-shortfall-v1";
    public string ModelVersion => CalculationVersion;
    public OptimizationStatus Status => Optimization.Status;
    public bool IsUsable => Optimization.IsUsable && Plan is not null;
}
