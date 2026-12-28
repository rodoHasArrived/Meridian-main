using Meridian.Optimization.Portfolio;
using Meridian.Optimization.Solvers;

namespace Meridian.Optimization.Tests;

public sealed class UnitBudgetReductionTests
{
    [Theory]
    [InlineData(.35)]
    [InlineData(.40)]
    [InlineData(1)]
    public void IdenticalRiskFactorsHaveConstantVarianceAndVerifiableDuals(double cap)
    {
        var request = new MinimumVarianceRequest(
            [new("A", .04, 0, cap), new("B", .05, 0, cap), new("C", .06, 0, cap)],
            new double[,] { { .003, .003, .003 }, { .003, .003, .003 }, { .003, .003, .003 } },
            TargetReturn: .05, GroupLimits: [new("AB", ["A", "B"], .2, .7)]);
        var answer = new MinimumVariancePortfolio(OptimizationEngine.CreateDefault()).Optimize(request);
        Assert.True(answer.IsUsable, string.Join(", ", answer.Optimization.Diagnostics));
        Assert.Contains("constant quadratic", answer.Optimization.SolverModelStatus);
        Assert.Equal(.003, answer.Variance!.Value, 13);
        Assert.All(answer.Allocations!, a => Assert.InRange(a.Weight, -1e-10, cap + 1e-10));
        Assert.True(answer.ExpectedReturn >= .05 - 1e-10);
        var kkt = answer.Optimization.Verification!.Optimality!;
        Assert.True(kkt.Passed);
        Assert.Equal(.006, kkt.Duals!.Rows[0], 13);
        Assert.Equal(.003, kkt.DualObjective!.Value, 13);
    }

    [Fact]
    public void ConstantRiskReductionRequiresExactBudgetAndUniformCost()
    {
        var q = new double[,] { { 1, 1 }, { 1, 1 } };
        var budget = LinearConstraint.Equal("full", [1, 1], 1);
        int Reduction(LinearConstraint row, double cost = 0) =>
            HighsOptimizationBackend.ConstantQuadraticBudget(new("test", [new("a", 0, 1), new("b", 0, 1)],
                [0, cost], [LinearConstraint.AtMost("group", [1, 0], .6), row], q));
        Assert.Equal(1, Reduction(budget));
        Assert.Equal(-1, Reduction(budget, double.Epsilon));
        Assert.Equal(-1, Reduction(budget with { Lower = Math.BitDecrement(1d) }));
        Assert.Equal(-1, Reduction(budget with { Coefficients = [1, Math.BitIncrement(1d)] }));
        q[1, 1] = Math.BitIncrement(1d);
        Assert.Equal(-1, Reduction(budget));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(.125, .25)]
    public void AFeasibleNullDirectionHasZeroGapAndPreservesOffset(double a, double b)
    {
        // 1/2 (a·x - b·y)² is minimized at x = b/(a+b), y = a/(a+b).
        var problem = new OptimizationProblem("hedge", [new("X", 0, 1), new("Y", 0, 1)], [0, 0],
            [LinearConstraint.Equal("invested", [1, 1], 1)], new double[,] { { a * a, -a * b }, { -a * b, b * b } }, 17);
        var result = OptimizationEngine.CreateDefault().Solve(problem);
        Assert.True(result.IsUsable, string.Join(", ", result.Diagnostics));
        Assert.Equal(b / (a + b), result.Solution![0]);
        Assert.Equal(a / (a + b), result.Solution[1]);
        Assert.Equal(17, result.Objective);
        var proof = result.Verification!.Optimality!;
        Assert.True(proof.Passed);
        Assert.Equal(0, proof.RelativeGap);
        Assert.Equal(17, proof.DualObjective);
    }

    [Fact]
    public void ConstraintsExcludingTheNullPortfolioStillHaveAVerifiedPositiveMinimum()
    {
        var basis = new MinimumVarianceRequest([new("A", 0), new("B", 1)],
            new double[,] { { 1, -2 }, { -2, 4 } });
        foreach (var request in new[]
        {
            basis with { Assets = [new("A", 0, 0, .5), new("B", 1)] },
            basis with { TargetReturn = .5 },
            basis with { GroupLimits = [new("A cap", ["A"], 0, .5)] }
        })
        {
            // All three constraints force A <= .5. The variance is (3 A - 2)².
            var answer = new MinimumVariancePortfolio(OptimizationEngine.CreateDefault()).Optimize(request);
            Assert.True(answer.IsUsable, string.Join(", ", answer.Optimization.Diagnostics));
            Assert.DoesNotContain("reduced", answer.Optimization.SolverModelStatus);
            Assert.Equal(.5, answer.Allocations![0].Weight, 8);
            Assert.Equal(.25, answer.Variance!.Value, 8);
        }
    }

    [Fact]
    public void OffsetExposuresMustRetainTheLowPartOfEachProduct()
    {
        // In the supplied binary64 coefficients, the first exposure includes
        // 1/8192 and the second subtracts 1/2048. Weighted 3/4 and 1/4, the
        // residual is -1/32768 even though the two rounded products cancel.
        var exposure = LinearConstraint.AtLeast("exposure", [1000000000000.0001, -3000000000000.0005], 0);
        var problem = new OptimizationProblem("cancel", [new("X", 0, 1), new("Y", 0, 1)], [0, 0],
            [LinearConstraint.Equal("invested", [1, 1], 1), exposure], new double[,] { { 1, -3 }, { -3, 9 } });
        Assert.Equal(0d, exposure.Coefficients[0] * .75 + exposure.Coefficients[1] * .25);
        var report = SolutionVerifier.Verify(problem, [.75, .25], 0, OptimizationTolerances.Default);
        Assert.False(report.Passed);
        Assert.Equal(-1d / 32768, Assert.Single(report.Violations).Value);
        var reported = new BackendRun(BackendTermination.Optimal, [.75, .25], 0, "synthetic", 0)
        {
            Duals = new([1e-10, 0], [0, 0])
        };
        Assert.Same(reported, HighsOptimizationBackend.PolishExactHedge(problem, reported, OptimizationTolerances.Default));

        // A nearby feasible native candidate must also survive unchanged. It is
        // the proposed refinement to 3/4, 1/4 that violates the exposure floor.
        var x = Math.BitIncrement(.75);
        var nearby = reported with { Values = [x, 1 - x] };
        Assert.True(SolutionVerifier.Verify(problem, nearby.Values!, 0, OptimizationTolerances.Default).Passed);
        Assert.Same(nearby, HighsOptimizationBackend.PolishExactHedge(problem, nearby, OptimizationTolerances.Default));
        Assert.True(SolutionVerifier.Verify(problem, [.8, .2], .02, OptimizationTolerances.Default).Passed);
    }

    [Fact]
    public void ReportedReturnUsesTheSameSignedExposureAsTheTargetCheck()
    {
        var request = new MinimumVarianceRequest(
            [new("A", 1000000000000.0001), new("B", -3000000000000.0005)],
            new double[,] { { 1, -3 }, { -3, 9 } });
        var portfolios = new MinimumVariancePortfolio(OptimizationEngine.CreateDefault());
        var result = portfolios.Optimize(request);
        Assert.True(result.IsUsable, string.Join(", ", result.Optimization.Diagnostics));
        Assert.Equal(-1d / 32768, result.ExpectedReturn);
        var excluded = portfolios.Optimize(request with
        {
            Assets = [new("A", 1000000000000.0001, .75, .75), new("B", -3000000000000.0005, .25, .25)],
            TargetReturn = 0
        });
        Assert.False(excluded.IsUsable);
        Assert.Null(excluded.Allocations);
    }

    [Fact]
    public void ExposureBetweenOpposingValuesAlsoSurvivesSummation()
    {
        var problem = new OptimizationProblem("three", [new("X", 0, 1), new("Y", 0, 1), new("Z", 0, 1)],
            [0, 0, 0], [LinearConstraint.AtLeast("exposure", [1e16, -1, -1e16], 0)]);
        var report = SolutionVerifier.Verify(problem, [1, 1, 1], 0, OptimizationTolerances.Default);
        Assert.Equal(-1, Assert.Single(report.Violations).Value);
    }
}
