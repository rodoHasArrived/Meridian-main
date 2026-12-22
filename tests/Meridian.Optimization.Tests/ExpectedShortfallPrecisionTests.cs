using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.Optimization.Tests;

public sealed class ExpectedShortfallPrecisionTests
{
    private const decimal Quantum = 0.0000000000000000000000000001m;
    private const decimal Notional = 10_000_000_000_000_000_000_000_000_000m;
    private static readonly ExpectedShortfallPortfolio Optimizer = new(OptimizationEngine.CreateDefault());

    private static ExpectedShortfallRequest Request() => ExpectedShortfallPortfolioTests.Request() with
    {
        PortfolioValue = Notional,
        Assets = [new("A", "USD", 1, 1), new("B", "USD", 0, 0)],
    };

    [Fact]
    public void Optimize_ExpectedReturnRoundsUpBeforeScaling_CannotMeetAnImpossibleFloor()
    {
        // Exact mean (-1+3)/2 * 1e-28 = 1e-28 ($1). Multiplying .5 first in decimal
        // previously rounded to 0+2e-28 ($2), falsely satisfying the requested $2 floor.
        var request = Request() with
        {
            Scenarios = [ExpectedShortfallPortfolioTests.Scenario("loss", 0.5m, -Quantum, 0),
                ExpectedShortfallPortfolioTests.Scenario("gain", 0.5m, 3 * Quantum, 0)],
            MinimumExpectedReturn = 2 * Quantum,
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Infeasible, string.Join("; ", result.Optimization.Diagnostics));
        result.Plan.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Optimize_RepresentableTinyMean_IsNotDestroyedBeforeScaling(bool offsettingReturns)
    {
        var request = Request() with
        {
            Scenarios = [ExpectedShortfallPortfolioTests.Scenario("first", 0.5m, offsettingReturns ? -Quantum : Quantum, 0),
                ExpectedShortfallPortfolioTests.Scenario("second", 0.5m, offsettingReturns ? 3 * Quantum : Quantum, 0)],
            MinimumExpectedReturn = Quantum,
        };
        var result = Optimizer.Optimize(request);
        result.IsUsable.Should().BeTrue(string.Join("; ", result.Optimization.Diagnostics));
        result.Plan!.ExpectedReturn.Should().Be(Quantum);
        result.Plan.Checks.Should().Contain(c => c.Name == "minimum-expected-return-amount" && c.Value == 1m && c.Satisfied);
    }

    [Fact]
    public void Optimize_UnrepresentableMeanWithMaterialAmount_RefusesPublishedZero()
    {
        var request = Request() with
        {
            Scenarios = [ExpectedShortfallPortfolioTests.Scenario("flat", 0.5m, 0, 0),
                ExpectedShortfallPortfolioTests.Scenario("gain", 0.5m, Quantum, 0)],
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains("expected-return-to-currency-consistency"));
    }

    [Fact]
    public void Optimize_RareOffTailGainLosesPrecision_RejectsEvenWhenAggregateErrorIsSmall()
    {
        // The rare scenario gains $0.25 but .25*1e-28 rounds to zero. Its $0.0025
        // mean error fits a cent budget and the loss tail is zero, so each row needs a check.
        var request = Request() with
        {
            Assets = [new("A", "USD", 0.25m, 0.25m), new("B", "USD", 0.75m, 0.75m)],
            Scenarios = [ExpectedShortfallPortfolioTests.Scenario("rare-gain", 0.01m, Quantum, 0),
                ExpectedShortfallPortfolioTests.Scenario("flat", 0.99m, 0, 0)],
        };
        var result = Optimizer.Optimize(request);
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains("scenario-return-to-currency:rare-gain"));
    }
}
