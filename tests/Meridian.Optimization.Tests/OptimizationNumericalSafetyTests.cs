using Meridian.QuantScript.Tests.Optimization;
using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.Optimization.Tests;

/// <summary>
/// Synthetic invalid risk models and deliberately defective solver output. Expected outcomes follow
/// algebra and finite-arithmetic requirements, independently of HiGHS and Math.NET.
/// </summary>
public sealed class OptimizationNumericalSafetyTests
{
    [Theory]
    [InlineData(1e-12)]
    [InlineData(1)]
    [InlineData(1e12)]
    public void Optimize_ValidRiskScaleChanges_RetainsClosedFormAllocationAndNumericalEvidence(double scale)
    {
        // Independent derivative: var(w)=s*(4w²+(1-w)²); d/dw=10sw-2s => w=0.2.
        // Minimum variance = 0.8s. No solver/EVD output is used to construct that expectation.
        var request = new MinimumVarianceRequest(
            [new PortfolioAsset("SYNTHETIC-A", 0.02), new PortfolioAsset("SYNTHETIC-B", 0.01)],
            new double[,] { { 4 * scale, 0 }, { 0, scale } });

        var result = new MinimumVariancePortfolio(OptimizationEngine.CreateDefault()).Optimize(request);

        result.IsUsable.Should().BeTrue(string.Join("; ", result.Optimization.Diagnostics));
        result.Allocations![0].Weight.Should().BeApproximately(0.2, 1e-7);
        result.Allocations[1].Weight.Should().BeApproximately(0.8, 1e-7);
        (result.Variance!.Value / scale).Should().BeApproximately(0.8, 1e-12);
        result.Optimization.MatrixAnalysis!.Passed.Should().BeTrue();
        result.Optimization.MatrixAnalysis.RuntimeAssemblyVersion.Should().Be("5.0.0.0");
        result.Optimization.Verification!.Optimality!.Passed.Should().BeTrue();
        result.Optimization.VerificationScope.Should().Contain("numerical KKT");
    }

    [Theory]
    [InlineData(1e-12)]
    [InlineData(1e-100)]
    [InlineData(1e-200)]
    public void Solve_SmallIndefiniteRiskMatrix_RejectsBeforeCallingSolver(double scale)
    {
        // Eigenvectors (1,1) and (1,-1) give eigenvalues 6s and -2s. Changing return units
        // cannot turn the negative-risk direction into a convex portfolio objective.
        var backend = UnusedBackend();
        var problem = TwoAssets(new double[,] { { 2 * scale, 4 * scale }, { 4 * scale, 2 * scale } });

        var result = new OptimizationEngine(backend).Solve(problem);

        result.Status.Should().Be(OptimizationStatus.InvalidProblem);
        result.Diagnostics.Should().Contain(d => d.Contains("not positive semidefinite", StringComparison.Ordinal));
        result.IsUsable.Should().BeFalse();
        backend.Runs.Should().Be(0);
    }

    [Fact]
    public void Solve_SmallAsymmetricRiskMatrix_RejectsBeforeCallingSolver()
    {
        var backend = UnusedBackend();
        var problem = TwoAssets(new double[,] { { 1e-15, 2e-15 }, { 0, 1e-15 } });

        var result = new OptimizationEngine(backend).Solve(problem);

        result.Status.Should().Be(OptimizationStatus.InvalidProblem);
        result.Diagnostics.Should().Contain(d => d.Contains("not symmetric", StringComparison.Ordinal));
        backend.Runs.Should().Be(0);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Solve_NonFiniteReportedObjective_RejectsOptimalClaim(double reported)
    {
        var engine = Scripted([1.0], reported);
        var problem = new OptimizationProblem("bad-objective", [new DecisionVariable("USD-lot", 0, 2)], [2.0], []);

        var result = engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Solution.Should().BeNull();
        result.Verification!.Passed.Should().BeFalse();
    }

    [Fact]
    public void Solve_MissingReportedObjective_RejectsOptimalClaim()
    {
        var result = Scripted([1.0], null).Solve(
            new OptimizationProblem("missing-objective", [new DecisionVariable("USD-lot", 0, 2)], [2.0], []));

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.IsUsable.Should().BeFalse();
    }

    [Fact]
    public void Solve_OverflowingConstraintCancellation_RejectsUnverifiableExposure()
    {
        // Each coefficient and quantity is finite, but the products overflow to +∞ and -∞;
        // their sum is NaN. The exposure must not be classified as within [-1,1].
        var problem = new OptimizationProblem("exposure-overflow",
            [new DecisionVariable("A", 0, 3), new DecisionVariable("B", 0, 3)], [0.0, 0.0],
            [new LinearConstraint("net-exposure", [1e308, -1e308], -1, 1)]);

        var result = Scripted([2.0, 2.0], 0).Solve(problem);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Verification!.Violations.Should().ContainSingle(c => c.Name == "net-exposure");
        result.IsUsable.Should().BeFalse();
    }

    [Fact]
    public void Solve_OverflowingRecomputedObjective_RejectsUnverifiableCost()
    {
        var problem = new OptimizationProblem("cost-overflow", [new DecisionVariable("lot", 0, 3)], [1e308], []);

        var result = Scripted([2.0], 0).Solve(problem);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Verification!.Passed.Should().BeFalse();
        result.Objective.Should().BeNull();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    public void Solve_InvalidVerificationTolerance_RejectsBeforeCallingSolver(double tolerance)
    {
        var backend = UnusedBackend();
        var problem = new OptimizationProblem("invalid-tolerance", [new DecisionVariable("lot", 0, 3)], [1.0], []);

        var result = new OptimizationEngine(backend).Solve(problem,
            new OptimizationTolerances { VerificationFeasibility = tolerance });

        result.Status.Should().Be(OptimizationStatus.InvalidProblem);
        backend.Runs.Should().Be(0);
    }

    [Fact]
    public void Optimize_NonFiniteExpectedReturn_DoesNotPublishAllocations()
    {
        // A synthetic 200% long / 100% short book is feasible, but 2 * MaxValue overflows.
        var request = new MinimumVarianceRequest(
            [new PortfolioAsset("A", double.MaxValue, 2, 2), new PortfolioAsset("B", 0, -1, -1)],
            new double[2, 2]);

        var result = new MinimumVariancePortfolio(Scripted([2.0, -1.0], 0)).Optimize(request);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Allocations.Should().BeNull();
        result.ExpectedReturn.Should().BeNull();
        result.IsUsable.Should().BeFalse();
    }

    [Fact]
    public void Optimize_NegativeComputedVariance_DoesNotDescribePortfolioAsRiskFree()
    {
        // This matrix is within the spectral rounding budget, but the candidate's actual
        // variance is negative. A rounding allowance is not evidence of confirmed zero risk.
        var request = new MinimumVarianceRequest(
            [new PortfolioAsset("A", 0, 1, 1), new PortfolioAsset("B", 0, 0, 0)],
            new double[,] { { -1e-16, 0 }, { 0, 1 } });

        var result = new MinimumVariancePortfolio(Scripted([1.0, 0.0], -1e-16)).Optimize(request);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Allocations.Should().BeNull();
        result.Variance.Should().BeNull();
        result.Volatility.Should().BeNull();
    }

    private static OptimizationProblem TwoAssets(double[,] q) => new("synthetic-risk",
        [new DecisionVariable("A", -1, 1), new DecisionVariable("B", -1, 1)], [0.0, 0.0], [], q);

    private static OptimizationEngineTests.ScriptedBackend UnusedBackend() =>
        new(_ => throw new InvalidOperationException("Invalid inputs must not reach the solver."));

    private static OptimizationEngine Scripted(IReadOnlyList<double> values, double? objective) =>
        new(new OptimizationEngineTests.ScriptedBackend(_ => new BackendRun(BackendTermination.Optimal, values, objective, "synthetic-optimal", 1)));
}
