using Meridian.Optimization.Portfolio;
using Meridian.QuantScript.Tests.Optimization;

namespace Meridian.Optimization.Tests;

public sealed class MinimumVarianceFeasibilityTests
{
    private static MinimumVarianceRequest Problem(params PortfolioAsset[] assets)
    {
        var covariance = new double[assets.Length, assets.Length];
        for (var i = 0; i < assets.Length; i++)
            covariance[i, i] = 1;
        return new(assets, covariance);
    }

    private static MinimumVarianceResult BeforeSolve(MinimumVarianceRequest request, OptimizationStatus expected,
        CancellationToken ct = default, OptimizationTolerances? tolerances = null)
    {
        var backend = new OptimizationEngineTests.ScriptedBackend(_ => throw new InvalidOperationException("unexpected solver call"));
        var outcome = new MinimumVariancePortfolio(new(backend)).Optimize(request, tolerances, ct);
        Assert.Equal(0, backend.Runs);
        Assert.Equal(expected, outcome.Status);
        Assert.Null(outcome.Optimization.Solver);
        Assert.Null(outcome.Optimization.Solution);
        Assert.Null(outcome.Allocations);
        Assert.Null(outcome.ExpectedReturn);
        Assert.Null(outcome.Volatility);
        return outcome;
    }

    [Fact]
    public void AggregateFloorsAndCapsAreBudgetContradictions()
    {
        var cap = Problem(new("A", .2, 0, .3), new("B", .1, 0, .3), new("C", .1, 0, .3));
        var failed = BeforeSolve(cap, OptimizationStatus.Infeasible);
        Assert.NotNull(failed.Optimization.MatrixAnalysis);
        Assert.Contains("0.1", Assert.Single(failed.Optimization.Diagnostics));
        var floor = Problem(new("A", .2, .6), new("B", .1, .5));
        var gap = Assert.Single(BeforeSolve(floor, OptimizationStatus.Infeasible).Optimization.Diagnostics);
        Assert.Contains("floors", gap);
        Assert.Contains("1.1", gap);
    }

    [Fact]
    public void OutsideBoundsTightenGroupLimitsInBothDirections()
    {
        // The equity floor forces bonds <= .6 and its cap forces bonds >= .5.
        var request = Problem(new("B1", .01), new("B2", .02), new("Equity", .06, .4, .5));
        var problem = request with
        {
            GroupLimits = [new("Bonds", ["B1", "B2"], .7, .8), new("Fixed income", ["B1", "B2"], 0, .45)]
        };
        var issues = BeforeSolve(problem, OptimizationStatus.Infeasible).Optimization.Diagnostics;
        Assert.Contains(issues, d => d.Contains("Bonds") && d.Contains("0.6"));
        Assert.Contains(issues, d => d.Contains("Fixed income") && d.Contains("0.5"));
    }

    [Fact]
    public void TargetUsesCapacityRatherThanUnconstrainedBestAsset()
    {
        // .4 * .10 + .4 * .05 + .2 * -.01 = .058. The best asset alone cannot meet a 7% floor.
        var problem = Problem(new("A", .10, 0, .4), new("B", .05, 0, .4), new("C", -.01, .2, .5))
            with
        { TargetReturn = .07, ReturnUnit = "per year" };
        var reason = Assert.Single(BeforeSolve(problem, OptimizationStatus.Infeasible).Optimization.Diagnostics);
        Assert.Contains("0.058", reason);
        Assert.Contains("per year", reason);
        Assert.Contains("0.012", reason);
    }

    [Fact]
    public void InvalidInputsAndCancellationTakePrecedenceOverBudgetExplanations()
    {
        var request = Problem(new("A", 0, 0, .3), new("B", 0, 0, .3));
        BeforeSolve(request, OptimizationStatus.Cancelled, new CancellationToken(true));
        BeforeSolve(request, OptimizationStatus.InvalidProblem, tolerances: new() { SolverPrimalFeasibility = double.NaN });
        BeforeSolve(request with { GroupLimits = [new("empty", [], 0, 1)] }, OptimizationStatus.InvalidProblem);
        BeforeSolve(request with { Covariance = new double[,] { { 1, 2 }, { 2, 1 } } }, OptimizationStatus.InvalidProblem);
        BeforeSolve(Problem(new PortfolioAsset(" ", .01)), OptimizationStatus.InvalidProblem);
        BeforeSolve(Problem(new PortfolioAsset("A", .01, .6, .5)), OptimizationStatus.InvalidProblem);
    }

    [Fact]
    public void FractionalBoundaryAndShortableAssetsAreNotRuledOut()
    {
        var solver = new MinimumVariancePortfolio(OptimizationEngine.CreateDefault());
        var third = 1d / 3;
        var request = Problem(new("A", .1, 0, third), new("B", .1, 0, third), new("C", .1, 0, third));
        var boundary = solver.Optimize(request with { TargetReturn = .1 });
        Assert.True(boundary.IsUsable, string.Join(", ", boundary.Optimization.Diagnostics));
        Assert.All(boundary.Allocations!, a => Assert.Equal(third, a.Weight, 7));

        var shorts = Problem(new("long", .1, 0, 1.25), new("short", -.1, -.25, 1));
        // 1.25 * .1 - .25 * -.1 = .15.
        var leveraged = solver.Optimize(shorts with { TargetReturn = .15 });
        Assert.True(leveraged.IsUsable, string.Join(", ", leveraged.Optimization.Diagnostics));
        Assert.Equal(.15, leveraged.ExpectedReturn!.Value, 7);
        BeforeSolve(shorts with { TargetReturn = .151 }, OptimizationStatus.Infeasible);
    }

    [Fact]
    public void CoupledGroupConflictWithoutAnIndividualWitnessIsLeftToTheSolver()
    {
        var request = Problem(new("A", 0), new("B", 0), new("C", 0)) with
        {
            GroupLimits = [new("AB", ["A", "B"], 0, .4), new("BC", ["B", "C"], 0, .4)]
        };
        // AB + BC = 1 + B >= 1, yet both groups together permit only .8.
        var outcome = new MinimumVariancePortfolio(OptimizationEngine.CreateDefault()).Optimize(request);
        Assert.Equal(OptimizationStatus.Infeasible, outcome.Status);
        Assert.NotNull(outcome.Optimization.Solver);
        Assert.Null(outcome.Allocations);
    }

    [Fact]
    public void AnAmbiguousTerminationIsNotAProofOfUnboundedness()
    {
        var backend = new OptimizationEngineTests.ScriptedBackend(_ =>
            new(BackendTermination.InfeasibleOrUnbounded, [1], 1, "indeterminate", 2));
        var outcome = new MinimumVariancePortfolio(new(backend)).Optimize(Problem(new PortfolioAsset("A", 0)));
        Assert.Equal(OptimizationStatus.InfeasibleOrUnbounded, outcome.Status);
        Assert.Equal(1, backend.Runs);
        Assert.Null(outcome.Allocations);
        Assert.Null(outcome.Optimization.Solution);
        Assert.Contains("could not distinguish", Assert.Single(outcome.Optimization.Diagnostics));
    }

    [Fact]
    public void ChangesToAWorkingModelCannotRelaxIndependentVerification()
    {
        var request = new MinimumVarianceRequest(
            [new("A", 0, 0, .6), new("B", 0, 0, .6)], new double[2, 2]);
        var backend = new OptimizationEngineTests.ScriptedBackend(problem =>
        {
            ((DecisionVariable[])problem.Variables)[0] = new("A", 0, 1);
            return new(BackendTermination.Optimal, [1, 0], 0, "mock", 0) { Duals = new([0], [0, 0]) };
        });
        var result = new MinimumVariancePortfolio(new(backend)).Optimize(request);
        Assert.Equal(OptimizationStatus.VerificationFailed, result.Status);
        Assert.Null(result.Allocations);
        Assert.Null(result.Optimization.Solution);
        Assert.Contains(result.Optimization.Verification!.Checks, c => c.Upper == .6 && !c.Satisfied);
    }

    [Fact]
    public void BackendBuffersCannotRewriteOriginalCoefficientsOrAcceptedWeights()
    {
        var weights = new[] { .5, .5 };
        var problem = new OptimizationProblem("buffers", [new("A", 0, 1), new("B", 0, 1)],
            new double[2], [LinearConstraint.Equal("budget", new double[] { 1, 1 }, 1)], new double[2, 2]);
        var backend = new OptimizationEngineTests.ScriptedBackend(working =>
        {
            ((double[])working.LinearObjective)[0] = 123;
            ((double[])working.Constraints[0].Coefficients)[0] = -123;
            working.Quadratic![0, 0] = 1;
            return new(BackendTermination.Optimal, weights, 0, "mock", 0) { Duals = new([0], [0, 0]) };
        });
        var result = new OptimizationEngine(backend).Solve(problem);
        weights[0] = 100;
        Assert.True(result.IsUsable);
        Assert.Equal(.5, result.Solution![0]);
        Assert.Equal(0, problem.LinearObjective[0]);
        Assert.Equal(1, problem.Constraints[0].Coefficients[0]);
        Assert.Equal(0, problem.Quadratic![0, 0]);
    }
}
