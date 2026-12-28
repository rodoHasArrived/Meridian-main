using System.Text;
using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.QuantScript.Api;

/// <summary>Constraints for <see cref="PortfolioBuilder.MinimumVariance"/>.</summary>
public sealed class MinimumVarianceConstraints
{
    /// <summary>Optional minimum mean daily simple return (same unit as <see cref="PriceSeries.DailyReturns"/>).</summary>
    public double? TargetReturn { get; init; }

    public double MinWeight { get; init; } = 0.0;
    public double MaxWeight { get; init; } = 1.0;

    /// <summary>Optional per-symbol bound overrides: symbol → (min, max).</summary>
    public IReadOnlyDictionary<string, (double Min, double Max)>? WeightOverrides { get; init; }

    /// <summary>Optional aggregate group limits (sector, issuer, …).</summary>
    public IReadOnlyList<PortfolioGroupLimit>? GroupLimits { get; init; }
}

/// <summary>
/// QuantScript-facing report for a HiGHS-solved minimum-variance portfolio. <see cref="Portfolio"/>
/// is populated only when the solver proved optimality and Meridian's independent verifier accepted
/// the weights; otherwise <see cref="Status"/> and <see cref="Diagnostics"/> explain why.
/// </summary>
public sealed class PortfolioOptimizationReport
{
    internal PortfolioOptimizationReport(MinimumVarianceResult result, PortfolioResult? portfolio, int observations, DateOnly? from, DateOnly? to)
    {
        Result = result;
        Portfolio = portfolio;
        Observations = observations;
        From = from;
        To = to;
    }

    public MinimumVarianceResult Result { get; }
    public PortfolioResult? Portfolio { get; }
    public OptimizationStatus Status => Result.Status;
    public bool IsUsable => Result.IsUsable && Portfolio is not null;
    public int Observations { get; }
    public DateOnly? From { get; }
    public DateOnly? To { get; }
    public IReadOnlyList<string> Diagnostics => Result.Optimization.Diagnostics;
    public SolverIdentity? Solver => Result.Optimization.Solver;

    public override string ToString()
    {
        var text = new StringBuilder();
        text.Append("Minimum-variance portfolio: ").Append(Status);
        if (Solver is { } solver)
            text.Append($" | solver {solver.Name} {solver.RuntimeVersion} ({solver.PackageId} {solver.PackageVersion}, {solver.License})");
        text.Append($" | {Observations} aligned daily observations");
        if (From is { } from && To is { } to)
            text.Append($" {from:yyyy-MM-dd}..{to:yyyy-MM-dd}");
        if (Result.Allocations is { } allocations)
        {
            foreach (var allocation in allocations)
                text.AppendLine().Append($"  {allocation.Symbol,-12} {allocation.Weight,10:P3}");
            text.AppendLine().Append($"  expected daily return {Result.ExpectedReturn:G6}, daily volatility {Result.Volatility:G6}");
            if (Result.Optimization.Verification is { } verification)
                text.AppendLine().Append($"  independently verified: max scaled violation {verification.MaxScaledViolation:E2}");
        }
        foreach (var diagnostic in Diagnostics)
            text.AppendLine().Append("  ! ").Append(diagnostic);
        return text.ToString();
    }
}

public static partial class PortfolioBuilder
{
    private static readonly Lazy<OptimizationEngine> DefaultEngine = new(OptimizationEngine.CreateDefault);

    internal static OptimizationEngine Engine => DefaultEngine.Value;

    /// <summary>Reports whether the HiGHS solver runtime can be loaded in this process.</summary>
    public static SolverAvailability OptimizerAvailability() => DefaultEngine.Value.Probe();

    /// <summary>
    /// Fully invested minimum-variance portfolio solved as a convex QP by HiGHS. The report
    /// includes solver status and independent numerical verification of every bound, budget,
    /// target-return and group constraint. Only verified outcomes include portfolios.
    /// <para>
    /// Inputs: mean daily simple returns and the sample covariance computed over adjacent intervals common to
    /// every series (so the covariance is positive semidefinite by construction).
    /// </para>
    /// </summary>
    public static PortfolioOptimizationReport MinimumVariance(MinimumVarianceConstraints constraints, params PriceSeries[] series) =>
        MinimumVariance(DefaultEngine.Value, constraints, CancellationToken.None, series);

    internal static PortfolioOptimizationReport MinimumVariance(
        OptimizationEngine engine,
        MinimumVarianceConstraints constraints,
        CancellationToken cancellationToken,
        params PriceSeries[] series)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(series);
        if (series.Length == 0)
            throw new ArgumentException("At least one series is required", nameof(series));

        var sample = PortfolioObservations.Align(series);
        var common = sample.Ends;
        var mu = sample.Streams.Select(MeanReturn).ToArray();
        var issues = new List<string>();
        if (common.Length < 2)
            issues.Add($"Only {common.Length} daily return observation(s) are common to every series. At least 2 are required.");
        // The dictionary supplied by a caller may use a looser symbol comparer.
        var limits = constraints.WeightOverrides?.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        if (limits is not null)
        {
            var symbols = series.Select(s => s.Symbol).ToHashSet(StringComparer.Ordinal);
            foreach (var key in limits.Keys.Where(key => !symbols.Contains(key)))
                issues.Add($"Weight override '{key}' does not match an input symbol exactly.");
        }
        var assets = series.Select((s, i) =>
        {
            var (min, max) = limits is not null && limits.TryGetValue(s.Symbol, out var bounds)
                ? bounds
                : (constraints.MinWeight, constraints.MaxWeight);
            return new PortfolioAsset(s.Symbol, mu[i], min, max);
        }).ToArray();

        MinimumVarianceResult result;
        if (issues.Count != 0)
        {
            var invalid = new OptimizationResult("minimum-variance-portfolio", OptimizationStatus.InvalidProblem, null, null, null, null, null, null,
                OptimizationTolerances.Default,
                issues,
                0, TimeSpan.Zero);
            result = new MinimumVarianceResult(invalid, null, null, null, null, []);
        }
        else
        {
            var covariance = StatisticsEngine.CovarianceMatrix(sample.Streams);
            var request = new MinimumVarianceRequest(assets, covariance, constraints.TargetReturn, constraints.GroupLimits, "mean daily simple return");
            result = new MinimumVariancePortfolio(engine).Optimize(request, cancellationToken: cancellationToken);
        }

        PortfolioResult? portfolio = null;
        if (result.IsUsable)
        {
            var weights = result.Allocations!.ToDictionary(static a => a.Symbol, static a => a.Weight);
            portfolio = new PortfolioResult(weights, series);
        }

        return new PortfolioOptimizationReport(result, portfolio, common.Length,
            common.Length > 0 ? common[0] : null, common.Length > 0 ? common[^1] : null);
    }

    private static double MeanReturn(double[] returns)
    {
        if (returns.Length == 0)
            return 0;
        // Preserve small offsets in the sum and the division remainder. In particular,
        // a constant stream must retain its own value at a binding return target.
        double sum = 0, correction = 0;
        foreach (var x in returns)
        {
            var next = sum + x;
            correction += Math.Abs(sum) >= Math.Abs(x) ? (sum - next) + x : (x - next) + sum;
            sum = next;
        }
        var mean = sum / returns.Length;
        return mean + (Math.FusedMultiplyAdd(-mean, returns.Length, sum) + correction) / returns.Length;
    }
}
