using Meridian.QuantScript.Tests.Optimization;

namespace Meridian.Optimization.Tests;

public sealed class ContinuousOptimalityTests
{
    [Theory]
    [InlineData(1e-12)]
    [InlineData(1)]
    [InlineData(1e12)]
    public void NativeDuals_AreInOriginalUnitsForRowsAndBounds(double scale)
    {
        // min 3x - 2y, 2x >= 4, 0 <= y <= 1. The marginal costs are 3/2 and -2.
        var problem = new OptimizationProblem("scaled",
            [new("x", 0, 4), new("y", 0, 1)], [3 * scale, -2 * scale],
            [LinearConstraint.AtLeast("demand", [2, 0], 4)], objectiveOffset: 7);
        var result = OptimizationEngine.CreateDefault().Solve(problem);

        result.IsUsable.Should().BeTrue(string.Join(", ", result.Diagnostics));
        var evidence = result.Verification!.Optimality!;
        evidence.Passed.Should().BeTrue();
        evidence.Duals!.Rows[0].Should().BeApproximately(1.5 * scale, scale * 1e-10);
        evidence.Duals.Columns[1].Should().BeApproximately(-2 * scale, scale * 1e-10);
        evidence.DualObjective.Should().BeApproximately(7 + 4 * scale, 1e-10 * Math.Max(1, scale));
        evidence.RelativeGap.Should().BeLessThan(1e-10);
    }

    [Theory]
    [InlineData(1e-14)]
    [InlineData(1)]
    [InlineData(1e14)]
    public void FeasibleSuboptimalPoint_WithCorrectObjectiveAndStationaryButInactiveDual_Fails(double cost)
    {
        var problem = new OptimizationProblem("inactive", [new("x", 0, 2)], [cost], [], objectiveOffset: 1e22);
        var result = Solve(problem, [1], new([], [cost]));

        Reject(result);
        var evidence = result.Verification!.Optimality!;
        evidence.MaxScaledStationarity.Should().Be(0);
        evidence.MaxScaledComplementarity.Should().Be(1);
        evidence.RelativeGap.Should().Be(1);
    }

    [Theory]
    [InlineData(1e-12)]
    [InlineData(1)]
    [InlineData(1e12)]
    public void ExactHedge_CertifiesZeroGapInOriginalUnits(double scale)
    {
        // The objective is scale * (x - 2y)^2 / 2.
        var problem = new OptimizationProblem("hedge", [new("x", 0, 1), new("y", 0, 1)], [0, 0],
            [LinearConstraint.Equal("budget", [1, 1], 1)],
            new double[,] { { scale, -2 * scale }, { -2 * scale, 4 * scale } });
        var result = OptimizationEngine.CreateDefault().Solve(problem);

        result.IsUsable.Should().BeTrue(string.Join(", ", result.Diagnostics));
        result.Solution.Should().Equal(2d / 3, 1d / 3);
        result.Objective.Should().Be(0);
        var evidence = result.Verification!.Optimality!;
        evidence.Passed.Should().BeTrue();
        evidence.MaxScaledStationarity.Should().Be(0);
        evidence.MaxScaledComplementarity.Should().Be(0);
        evidence.DualObjective.Should().Be(0);
        evidence.RelativeGap.Should().Be(0);

        // A tiny spurious budget multiplier still invalidates an otherwise exact hedge.
        var invalid = Solve(problem, [2d / 3, 1d / 3], new([scale * 1e-12], [0, 0]));
        Reject(invalid);
        invalid.Verification!.Optimality!.RelativeGap.Should().Be(1);
    }

    [Theory]
    [InlineData(0.7500000000000001, 1e-10)]
    [InlineData(0.75, double.NaN)]
    [InlineData(0.75, 0.01)]
    public void HedgePolishing_LeavesNearHedgeOrInvalidMultiplierForVerification(double diagonal, double multiplier)
    {
        // One ulp above 0.75 gives positive variance even though both products round to 0.5.
        var problem = new OptimizationProblem("near hedge", [new("x", 0, 1), new("y", 0, 1)], [0, 0],
            [LinearConstraint.Equal("budget", [1, 1], 1)],
            new double[,] { { diagonal, -1.5 }, { -1.5, 3 } });
        double[] weights = [2d / 3, 1d / 3];
        var duals = new ContinuousDuals([multiplier], [0, 0]);
        var native = new BackendRun(BackendTermination.Optimal, weights, 0, "synthetic", 0) { Duals = duals };

        Solvers.HighsOptimizationBackend.PolishExactHedge(problem, native, OptimizationTolerances.Default)
            .Should().BeSameAs(native);
        Reject(Solve(problem, weights, duals));
    }

    [Fact]
    public void ExactHedge_ExcludedByLimit_RetainsConstrainedOptimum()
    {
        var problem = new OptimizationProblem("capped", [new("x", 0, 1), new("y", 0, 1)], [0, 0],
            [LinearConstraint.Equal("budget", [1, 1], 1), LinearConstraint.AtMost("cap", [1, 0], 0.5)],
            new double[,] { { 1, -2 }, { -2, 4 } });
        var result = OptimizationEngine.CreateDefault().Solve(problem);

        result.IsUsable.Should().BeTrue(string.Join(", ", result.Diagnostics));
        result.Solution![0].Should().BeApproximately(0.5, 1e-10);
        result.Objective.Should().BeApproximately(0.125, 1e-10);
        result.Verification!.Optimality!.Duals!.Rows[1].Should().BeNegative();
    }

    [Fact]
    public void ConvexQuadratic_CorrectObjectiveWithCorruptGradientEvidence_Fails()
    {
        // min x² - 4x has solution x=2. At x=0 the gap alone vanishes with zero multipliers.
        var problem = new OptimizationProblem("qp", [new("x", -5, 5)], [-4], [], new double[,] { { 2 } });
        var result = Solve(problem, [0], new([], [0]));
        Reject(result);
        result.Verification!.Optimality!.MaxScaledStationarity.Should().Be(1);
        Solve(problem, [2], new([], [0])).Verification!.Optimality!.DualObjective.Should().Be(-4);
    }

    [Fact]
    public void MissingMalformedOrNonFiniteEvidence_IsNeverUsable()
    {
        var problem = new OptimizationProblem("bad-duals", [new("x", 0, 2)], [1],
            [LinearConstraint.AtLeast("floor", [1], 1)]);
        foreach (var invalid in new ContinuousDuals?[]
        {
            null, new([], [0]), new([1], []), new([double.NaN], [0]),
            new([1], [double.PositiveInfinity]), new([-1], [2]), new([0], [0])
        })
            Reject(Solve(problem, [1], invalid));
    }

    [Fact]
    public void OverflowingDualContribution_IsRejected()
    {
        var problem = new OptimizationProblem("overflow", [new("x", 2, 2)], [0], []);
        Reject(Solve(problem, [2], new([], [double.MaxValue])));
    }

    [Fact]
    public void EqualityAndFixedBounds_AllowEitherSign()
    {
        var problem = new OptimizationProblem("fixed", [new("x", -1, -1), new("y", -5, 5)], [-3, 4],
            [LinearConstraint.Equal("equality", [0, 1], 1)]);
        var result = Solve(problem, [-1, 1], new([4], [-3, 0]));
        result.IsUsable.Should().BeTrue();
        result.Verification!.Optimality!.DualObjective.Should().Be(7);
    }

    [Fact]
    public void IntegerSolve_DoesNotCertifyRelaxationDuals()
    {
        var problem = new OptimizationProblem("integer", [new("x", 0, 1, true)], [1], []);
        var result = OptimizationEngine.CreateDefault().Solve(problem);
        result.IsUsable.Should().BeTrue();
        result.Verification!.Optimality.Should().BeNull();
        result.VerificationScope.Should().Contain("Integer optimality is solver-reported");
    }

    [Fact]
    public void CancellingEqualityMultipliers_CannotHideStationarityError()
    {
        var problem = new OptimizationProblem("duplicate", [new("x", -10, 10), new("y", -10, 10)], [1, 0],
            [LinearConstraint.Equal("a", [1, 1], 0), LinearConstraint.Equal("b", [1, 1], 0)]);
        Reject(Solve(problem, [0, 0], new([1e20, -1e20], [0, 0])));
    }

    [Fact]
    public void CancellingCosts_PreserveSmallEqualityContributionInDualObjective()
    {
        var problem = new OptimizationProblem("fixed-costs",
            [new("x", 1, 1), new("y", 1, 1), new("z", 0, 2)], [1e16, -1e16, 1],
            [LinearConstraint.Equal("fixed-z", [0, 0, 1], 1)]);
        // The single feasible point costs exactly one. Its dual adds the unit term first.
        var engine = new OptimizationEngine(new OptimizationEngineTests.ScriptedBackend(_ =>
            new BackendRun(BackendTermination.Optimal, [1, 1, 1], 1, "exact", 0)
            { Duals = new([1], [1e16, -1e16, 0]) }));

        var result = engine.Solve(problem);

        result.IsUsable.Should().BeTrue(string.Join(", ", result.Diagnostics));
        result.Verification!.Optimality!.DualObjective.Should().Be(1);
        result.Verification.Optimality.RelativeGap.Should().Be(0);
    }

    [Fact]
    public void CancellingCosts_CannotHideInactiveBound()
    {
        var problem = new OptimizationProblem("cancellation", [new("x", 1, 1), new("y", 1, 1), new("z", 0, 1)],
            [1e9, -1e9, 1], []);
        Reject(Solve(problem, [1, 1, 1], new([], [1e9, -1e9, 1])));
    }

    [Theory]
    [InlineData(1e-20)]
    [InlineData(1)]
    [InlineData(1e20)]
    public void ZeroCostCarry_InheritedDualRoundoffWithinLocalBudget_IsUsable(double scale)
    {
        // Native two-regime CVaR produced these opposing multipliers. The smaller one was
        // formed from a unit-scale threshold cost; their difference is 1.39e-16 at scale=1.
        var problem = CarryProblem(scale, 2);
        var result = Solve(problem, [0, 1], new(
            [0.05494505494505508 * scale, -0.054945054945054944 * scale], [0, scale]));

        result.IsUsable.Should().BeTrue(string.Join("; ", result.Diagnostics));
        // The connected nonzero-cost coordinate can retain a one-ulp relative residual;
        // the zero-gradient carry would report residual 1 if the roundoff allowance failed.
        result.Verification!.Optimality!.MaxScaledStationarity.Should().BeLessThan(4 * 2.2204460492503131e-16);
    }

    [Fact]
    public void ZeroCostCarry_UnrelatedLargeCostCannotHideLocalGradientError()
    {
        Reject(Solve(CarryProblem(1e20, 1), [0, 1], new([1], [0, 1e20])));
    }

    [Theory]
    [InlineData(1e-20)]
    [InlineData(1)]
    [InlineData(1e20)]
    public void ZeroCostCarry_CancellingDualsCannotHideMaterialRelativeError(double scale)
    {
        // A unit/100,000 gradient error remains invalid under any objective denomination.
        Reject(Solve(CarryProblem(scale, 3), [0, 1], new([1e20 * scale, -1e20 * scale, 1e-5 * scale], [0, scale])));
    }

    [Fact]
    public void ZeroCostCarry_ZeroObjectiveHasNoRoundingAllowance()
    {
        Reject(Solve(CarryProblem(0, 1), [0, 1], new([1e-30], [0, 0])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ZeroCostCarry_LargeUnrelatedCostAndCancellingDualsCannotHideSuboptimality(bool fixedLargeCost)
    {
        // carry=x, so x=0 is cheaper than x=1 by one. A separate 1e20 cost rounds
        // the global objective/gap to the same binary64 value; it must not hide carry's error.
        var problem = new OptimizationProblem("joint-scales",
            [new("carry", 0, 1), new("x", 0, 1), new("unrelated", 1, fixedLargeCost ? 1 : 2)], [0, 1, 1e20],
            Enumerable.Range(0, 3).Select(i => LinearConstraint.Equal($"duplicate-{i}", [1, -1, 0], 0)).ToArray());
        Reject(Solve(problem, [1, 1, 1], new([1e20, -1e20, -1], [0, 0, 1e20])));
    }

    [Fact]
    public void ZeroCostCarry_ZeroRowPaddingDoesNotIncreaseRoundoffBudget()
    {
        var rows = Enumerable.Range(0, 2000).Select(i => LinearConstraint.Equal($"zero-{i}", [0, 0], 0)).ToList();
        rows.Add(LinearConstraint.Equal("carry", [1, 0], 0));
        var problem = new OptimizationProblem("padding", [new("carry", -1, 1), new("cost", 1, 2)], [0, 1], rows);
        var duals = new double[rows.Count];
        duals[^1] = 1e-12;
        Reject(Solve(problem, [0, 1], new(duals, [0, 1])));
    }

    private static OptimizationProblem CarryProblem(double cost, int duplicateRows) =>
        new("carry", [new("carry", -10, 10), new("cost", 1, 2)], [0, cost],
            Enumerable.Range(0, duplicateRows).Select(i => LinearConstraint.Equal($"carry-{i}", [1, 1], 1)).ToArray());

    [Fact]
    public void ZeroCostCarry_SharedFixedColumnDoesNotConnectIndependentCostBlocks()
    {
        // Substituting fixed=1 leaves carry=x and unrelated=1. The shared constant
        // must not connect the carry/x decision to the unrelated 1e20 objective scale.
        var rows = Enumerable.Range(0, 3).Select(i => LinearConstraint.Equal($"duplicate-{i}", [1, -1, 0, 1], 1)).ToList();
        rows.Add(LinearConstraint.Equal("unrelated", [0, 0, 1, 1], 2));
        var problem = new OptimizationProblem("fixed-bridge",
            [new("carry", 0, 1), new("x", 0, 1), new("unrelated", 1, 2), new("fixed", 1, 1)], [0, 1, 1e20, 0], rows);
        Reject(Solve(problem, [1, 1, 1, 1], new([1e20, -1e20, -1, 0], [0, 0, 1e20, 1])));
    }

    private static OptimizationResult Solve(OptimizationProblem problem, double[] x, ContinuousDuals? duals) =>
        new OptimizationEngine(new OptimizationEngineTests.ScriptedBackend(p =>
            new BackendRun(BackendTermination.Optimal, x, p.EvaluateObjective(x), "synthetic", 0)
            { Duals = duals })).Solve(problem);

    private static void Reject(OptimizationResult result)
    {
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Solution.Should().BeNull();
        result.Objective.Should().BeNull();
        result.RejectedCandidate.Should().NotBeNull();
        result.Verification!.Optimality!.Passed.Should().BeFalse();
    }
}
