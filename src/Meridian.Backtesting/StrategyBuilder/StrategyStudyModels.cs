using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Caller-supplied run, data release, fixed experimental controls and reporting currency.
/// Controls identify everything held fixed outside the declared strategy changes.
/// </summary>
public sealed record StrategyStudyRun(string RunId, string DatasetId, string ControlId, string Currency, BacktestResult Result);

public sealed record StrategyCounterfactual(StrategyStudyRun Run, IReadOnlyCollection<string> EnabledFactors);

/// <summary>
/// Signed contributions in the study currency. Higher favors the strategy. ExecutionPrice is
/// already inside Trading and requires complete decision-price evidence to separate.
/// </summary>
public readonly record struct StrategyPnl(decimal Trading, decimal Commissions, decimal Funding, decimal? ExecutionPrice)
{
    public decimal Net => Trading + Commissions + Funding;
    public decimal? BeforeExecution => Trading - ExecutionPrice;
    public decimal? Execution => ExecutionPrice + Commissions;

    internal static StrategyPnl Zero => new(0m, 0m, 0m, 0m);

    public static StrategyPnl operator +(StrategyPnl x, StrategyPnl y) =>
        new(x.Trading + y.Trading, x.Commissions + y.Commissions, x.Funding + y.Funding, x.ExecutionPrice + y.ExecutionPrice);

    public static StrategyPnl operator -(StrategyPnl x, StrategyPnl y) =>
        new(x.Trading - y.Trading, x.Commissions - y.Commissions, x.Funding - y.Funding, x.ExecutionPrice - y.ExecutionPrice);

    internal StrategyPnl Divide(int n) => new(Trading / n, Commissions / n, Funding / n, ExecutionPrice / n);
}

public sealed record StrategyStudyCoverage(string DatasetId, string ControlId, string Currency, decimal InitialCapital,
    DateOnly From, DateOnly To, IReadOnlyList<string> Universe, IReadOnlyList<DateOnly> Closes,
    IReadOnlyList<string> Disclosures);

public sealed record StrategyRunOutcome(string RunId, StrategyPnl Pnl, decimal NetReturn, int Fills, int DecisionPricedFills);

/// <summary>Increment is the Möbius dividend for exactly this subset, including the baseline for the empty set.</summary>
public sealed record StrategyCoalition(IReadOnlyList<string> Factors, StrategyRunOutcome Outcome, StrategyPnl Increment,
    decimal IncrementReturn);

public sealed record StrategyFactorShare(string Factor, StrategyPnl Shapley, decimal ReturnContribution);

/// <summary>Change is full minus baseline. Residual records rounding from dividing each interaction among its members.</summary>
public sealed record StrategyAttribution(StrategyStudyCoverage Coverage, IReadOnlyList<StrategyCoalition> Coalitions,
    StrategyPnl Change, decimal ReturnChange, IReadOnlyList<StrategyFactorShare> Shares, StrategyPnl Residual);

/// <summary>One predeclared family of paired net-return comparisons. Block length counts common close intervals.</summary>
public sealed record StrategyComparisonSettings(int BlockLength, int Replications = 4999,
    int Seed = 20261221, double Confidence = 0.95);

public enum StrategyInferenceStatus
{
    Measured,
    InsufficientObservations,
    InsufficientBlocks,
    InsufficientReplications,
    ConstantDifferences,
    DegenerateResamples,
    EvidenceWarning
}

/// <summary>Pointwise percentile bounds on mean net return difference. Holm adjustment controls the declared family.</summary>
public sealed record PairedStrategyInference(double Lower, double Upper, double TwoSidedPValue,
    double HolmPValue, bool RejectZero);

public sealed record PairedStrategyComparison(StrategyRunOutcome Alternative, StrategyPnl Change, decimal ReturnChange,
    double MeanNetReturnDifference, StrategyInferenceStatus Status, PairedStrategyInference? Inference);

public sealed record StrategyComparison(StrategyStudyCoverage Coverage, StrategyComparisonSettings Settings,
    StrategyRunOutcome Baseline, IReadOnlyList<PairedStrategyComparison> Comparisons);
