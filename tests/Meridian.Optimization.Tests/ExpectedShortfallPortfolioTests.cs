using Meridian.Optimization;
using Meridian.Optimization.Portfolio;
using Meridian.Optimization.Solvers;

namespace Meridian.Optimization.Tests;

/// <summary>All scenarios are synthetic. Expectations come from explicit piecewise-linear losses or weighted tail arithmetic.</summary>
public sealed class ExpectedShortfallPortfolioTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExpectedShortfallPortfolio Optimizer = new(OptimizationEngine.CreateDefault());

    internal static ExpectedShortfallRequest Request() => new("USD", 1_000_000m,
        [new("A", "USD"), new("B", "USD")],
        [Scenario("adverse-A", 0.5m, -0.20m, 0.05m), Scenario("adverse-B", 0.5m, 0.10m, -0.10m)],
        0.5m, new("synthetic-two-regimes", "1", "hand-calculated fixture", Cutoff, "one month",
            "Simple price returns; income and fees excluded", PortfolioScenarioKind.Synthetic));

    internal static PortfolioReturnScenario Scenario(string id, decimal probability, decimal a, decimal b) =>
        new(id, probability, new Dictionary<string, decimal> { ["A"] = a, ["B"] = b }, Cutoff.AddDays(-1));

    private static ExpectedShortfallRequest FixedHolding(decimal confidence = 0.75m) => Request() with
    {
        Assets = [new("A", "USD", 1, 1), new("B", "USD", 0, 0)],
        Scenarios = [Scenario("worst", 0.10m, -0.10m, 0), Scenario("cutoff", 0.20m, -0.04m, 0), Scenario("gain", 0.70m, 0.02m, 0)],
        ConfidenceLevel = confidence,
    };

    private static string Why(ExpectedShortfallResult result) => string.Join("; ", result.Optimization.Diagnostics);

    [Fact]
    public void Optimize_TwoRegimes_MatchesIntersectionOfIndependentLossLines()
    {
        // At confidence 0.5, ES is the larger of .25*wA-.05 and .10-.20*wA.
        // They intersect at wA=1/3, wB=2/3 and loss=1/30. Equal weights lose 0.075.
        var result = Optimizer.Optimize(Request());
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.Allocations[0].Weight.Should().BeApproximately(1m / 3m, 0.0000000001m);
        result.Plan.Allocations[1].Weight.Should().BeApproximately(2m / 3m, 0.0000000001m);
        result.Plan.ExpectedShortfall.Should().BeApproximately(1m / 30m, 0.0000000001m);
        result.Plan.ExpectedShortfall.Should().BeLessThan(0.075m);
        result.Plan.ExpectedShortfallAmount.Should().BeApproximately(1_000_000m / 30m, 0.000001m);
        result.Plan.Checks.Should().OnlyContain(static c => c.Satisfied);
        result.Optimization.Verification!.Optimality!.Passed.Should().BeTrue();
        result.Optimization.Solver!.PackageVersion.Should().Be(HighsOptimizationBackend.PackageVersion);
        result.Optimization.Solver.RuntimeVersion.Should().Be(HighsOptimizationBackend.PackageVersion);
        result.ModelVersion.Should().Be("weighted-expected-shortfall-v1");
    }

    [Fact]
    public void Optimize_WeightedCutoff_ConsumesFractionalProbabilityMass()
    {
        // Worst 25% = 10% at loss .10 and 15% of the 20% row at loss .04.
        // ES = (.10*.10 + .15*.04)/.25 = .064; mean return = -.01-.008+.014 = -.004.
        var result = Optimizer.Optimize(FixedHolding());
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ExpectedShortfall.Should().BeApproximately(0.064m, 0.0000000001m);
        result.Plan.ExpectedReturn.Should().Be(-0.004m);
        result.Plan.ValueAtRiskLoss.Should().Be(0.04m);
        result.Plan.ScenarioLosses.Single(static s => s.ScenarioId == "cutoff").ProbabilityInTail.Should().Be(0.15m);
        result.Plan.ScenarioLosses.Sum(static s => s.ProbabilityInTail).Should().Be(0.25m);
        result.Plan.ScenarioLosses.Sum(static s => s.ContributionToExpectedShortfall).Should().Be(result.Plan.ExpectedShortfall);
    }

    [Theory]
    [InlineData("0.005", "1", "0.04")]
    [InlineData("0.02", "0.2", "0.08")]
    public void Optimize_UnequalRegimeProbabilities_ChangeTheOptimalAllocation(string probability, string weight, string risk)
    {
        var p = decimal.Parse(probability, System.Globalization.CultureInfo.InvariantCulture);
        var request = Request() with
        {
            ConfidenceLevel = 0.95m,
            Scenarios = [Scenario("rare-A-loss", p, -0.4m, 0), Scenario("common-B-loss", 1m - p, 0, -0.1m)],
        };
        // At p=.005, holding only A gives .005/.05 * .4 = .04; both linear regions
        // decrease toward wA=1. At p=.02, their slopes straddle zero at .4*wA=.1*(1-wA).
        var result = Optimizer.Optimize(request);
        result.IsUsable.Should().BeTrue(Why(result));
        result.Plan!.Allocations[0].Weight.Should().BeApproximately(
            decimal.Parse(weight, System.Globalization.CultureInfo.InvariantCulture), 0.000000001m);
        result.Plan.ExpectedShortfall.Should().BeApproximately(
            decimal.Parse(risk, System.Globalization.CultureInfo.InvariantCulture), 0.000000001m);
    }

    [Fact]
    public void Optimize_ExactProbabilityBoundary_SeparatesLowerQuantileFromTailCutoff()
    {
        var result = Optimizer.Optimize(FixedHolding(0.9m));
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ValueAtRiskLoss.Should().Be(0.04m, "70%+20% reaches the lower 90th percentile at .04");
        result.Plan.ExpectedShortfall.Should().Be(0.10m, "the worst 10% consists entirely of the .10 loss");
    }

    [Fact]
    public void Optimize_TiedCutoffLosses_PreservesRiskWithoutCountingExcessMass()
    {
        var request = FixedHolding() with
        {
            Scenarios = [Scenario("a", 0.1m, -0.1m, 0), Scenario("b", 0.2m, -0.04m, 0),
                Scenario("c", 0.2m, -0.04m, 0), Scenario("d", 0.5m, 0.02m, 0)],
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ExpectedShortfall.Should().Be(0.064m);
        result.Plan.ScenarioLosses.Sum(static s => s.ProbabilityInTail).Should().Be(0.25m);
        result.Plan.ScenarioLosses.Single(static s => s.ScenarioId == "b").ProbabilityInTail.Should().Be(0.15m);
        result.Plan.ScenarioLosses.Single(static s => s.ScenarioId == "c").ProbabilityInTail.Should().Be(0);
    }

    [Fact]
    public void Optimize_AllScenariosGain_PreservesNegativeLoss()
    {
        var request = FixedHolding(0.5m) with
        {
            Scenarios = [Scenario("small-gain", 0.5m, 0.02m, 0), Scenario("large-gain", 0.5m, 0.05m, 0)],
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ExpectedShortfall.Should().Be(-0.02m);
        result.Plan.ExpectedShortfallAmount.Should().Be(-20_000m);
    }

    [Fact]
    public void Optimize_ZeroConfidence_AveragesTheEntireDistribution()
    {
        var result = Optimizer.Optimize(FixedHolding(0));
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ExpectedShortfall.Should().BeApproximately(0.004m, 0.0000000001m);
        result.Plan.TailProbability.Should().Be(1);
    }

    [Fact]
    public void Optimize_ReturnFloorAgainstCash_HasHandCalculatedAllocation()
    {
        var request = Request() with
        {
            Scenarios = [Scenario("loss", 0.5m, -0.2m, 0), Scenario("gain", 0.5m, 0.4m, 0)],
            MinimumExpectedReturn = 0.05m,
        };
        // E[A]=.10; cash has zero return. The floor requires A>=.5; tail loss=.2*A.
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.Allocations[0].Weight.Should().Be(0.5m);
        result.Plan.ExpectedReturn.Should().Be(0.05m);
        result.Plan.ExpectedShortfall.Should().Be(0.1m);
    }

    [Fact]
    public void Optimize_GroupFloor_RespectsOriginalDecimalGroupConstraint()
    {
        var request = Request() with { GroupLimits = [new("required-A", ["A"], 0.5m, 0.8m)] };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.Allocations[0].Weight.Should().Be(0.5m);
        result.Plan.ExpectedShortfall.Should().Be(0.075m);
        result.Plan.Checks.Should().Contain(c => c.Name == "group:required-A" && c.Value == 0.5m && c.Satisfied);
    }

    [Theory]
    [InlineData("unreachable-return")]
    [InlineData("unreachable-risk")]
    [InlineData("overcommitted-weights")]
    [InlineData("conflicting-groups")]
    public void Optimize_InfeasibleFinancialConstraints_WithholdsEveryPlan(string scenario)
    {
        var request = scenario switch
        {
            "unreachable-return" => Request() with { MinimumExpectedReturn = 0.5m },
            "unreachable-risk" => Request() with { MaximumExpectedShortfall = 0.01m },
            "overcommitted-weights" => Request() with { Assets = [new("A", "USD", 0.6m), new("B", "USD", 0.6m)] },
            _ => Request() with { GroupLimits = [new("A-heavy", ["A"], 0.8m, 1), new("B-heavy", ["B"], 0.8m, 1)] },
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Infeasible, Why(result));
        result.IsUsable.Should().BeFalse();
        result.Plan.Should().BeNull();
        result.Optimization.Solution.Should().BeNull();
        result.Inputs.Should().NotBeNull("the rejected feasible-form problem remains reproducible");
    }

    [Theory]
    [InlineData("0.000000000000000001")]
    [InlineData("10000000000000000000000000000")]
    public void Optimize_ExactAllocationAtSmallAndLargeNotionals_PreservesCurrencyPrecision(string notional)
    {
        var request = FixedHolding(0.5m) with
        {
            PortfolioValue = decimal.Parse(notional, System.Globalization.CultureInfo.InvariantCulture),
            Scenarios = [Scenario("known-loss", 1m, -0.1m, 0)],
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.Allocations.Sum(static a => a.AllocatedValue).Should().Be(request.PortfolioValue);
        result.Plan.ExpectedShortfallAmount.Should().Be(request.PortfolioValue / 10m);
    }

    [Fact]
    public void Optimize_TinyReturns_AreScaledWithoutBeingSilentlyTreatedAsZero()
    {
        var result = Optimizer.Optimize(FixedHolding(0.5m) with
        {
            PortfolioValue = 1_000_000_000_000_000_000m,
            Scenarios = [Scenario("small-loss", 1m, -0.00000000000000000001m, 0)],
        });
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ExpectedShortfall.Should().Be(0.00000000000000000001m);
        result.Plan.ExpectedShortfallAmount.Should().Be(0.01m);
    }

    [Fact]
    public void Optimize_ZeroReturns_ProducesVerifiedZeroRisk()
    {
        var result = Optimizer.Optimize(Request() with { Scenarios = [Scenario("zero", 1, 0, 0)] });
        result.Status.Should().Be(OptimizationStatus.Optimal, Why(result));
        result.Plan!.ExpectedShortfall.Should().Be(0);
        result.Plan.ExpectedReturn.Should().Be(0);
    }

    [Fact]
    public void Optimize_InputVersionChanges_RetainsDistinctAttribution()
    {
        var first = Optimizer.Optimize(Request());
        var second = Optimizer.Optimize(Request() with { Evidence = Request().Evidence with { Version = "2" } });
        first.IsUsable.Should().BeTrue(Why(first));
        second.IsUsable.Should().BeTrue(Why(second));
        first.Inputs!.Evidence.Version.Should().Be("1");
        second.Inputs!.Evidence.Version.Should().Be("2");
        first.Plan!.ExpectedShortfall.Should().Be(second.Plan!.ExpectedShortfall);
    }
}
