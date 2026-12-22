using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.Optimization.Tests;

public sealed class ExpectedShortfallGeneratedTests
{
    private static readonly ExpectedShortfallPortfolio Optimizer = new(OptimizationEngine.CreateDefault());

    [Fact]
    public void Optimize_SeededTwoRiskRegimes_MatchesClosedFormAcross128Portfolios()
    {
        const int seed = 20261220;
        var random = new Random(seed);
        for (var i = 0; i < 128; i++)
        {
            var a = random.Next(1, 91) / 100m;
            var b = random.Next(1, 91) / 100m;
            var request = ExpectedShortfallPortfolioTests.Request() with
            {
                Scenarios = [ExpectedShortfallPortfolioTests.Scenario("A-loss", 0.5m, -a, 0),
                    ExpectedShortfallPortfolioTests.Scenario("B-loss", 0.5m, 0, -b)],
            };
            // Minimize max(a*wA, b*(1-wA)). The independent solution is wA=b/(a+b), ES=a*b/(a+b).
            var expectedWeight = b / (a + b);
            var expectedLoss = a * b / (a + b);
            var result = Optimizer.Optimize(request);
            var label = $"seed={seed}, case={i}, a={a}, b={b}: {string.Join("; ", result.Optimization.Diagnostics)}; "
                + $"row duals=[{string.Join(", ", result.Optimization.Verification?.Optimality?.Duals?.Rows ?? [])}]";
            result.IsUsable.Should().BeTrue(label);
            result.Plan!.Allocations[0].Weight.Should().BeApproximately(expectedWeight, 0.000000001m, label);
            result.Plan.ExpectedShortfall.Should().BeApproximately(expectedLoss, 0.000000001m, label);
        }
    }

    [Fact]
    public void Optimize_CommonReturnShiftAndScale_PreserveAllocationAndTransformLoss()
    {
        var request = ExpectedShortfallPortfolioTests.Request();
        var baseline = Optimizer.Optimize(request);
        baseline.IsUsable.Should().BeTrue(string.Join("; ", baseline.Optimization.Diagnostics));
        foreach (var (scale, shift) in new[] { (0.01m, 0m), (2m, 0m), (1m, 0.03m), (1m, -0.03m), (0.5m, 0.02m) })
        {
            // Positive homogeneity and translation invariance of a fully invested loss distribution:
            // ES(scale*r + shift) = scale*ES(r) - shift. The same unique minimizing weights apply.
            var transformed = request with
            {
                Scenarios = request.Scenarios.Select(s => s with
                {
                    Returns = s.Returns.ToDictionary(static kv => kv.Key, kv => scale * kv.Value + shift, StringComparer.Ordinal),
                }).ToArray(),
            };
            var result = Optimizer.Optimize(transformed);
            result.IsUsable.Should().BeTrue(string.Join("; ", result.Optimization.Diagnostics));
            result.Plan!.Allocations[0].Weight.Should().BeApproximately(baseline.Plan!.Allocations[0].Weight, 0.000000001m);
            result.Plan.ExpectedShortfall.Should().BeApproximately(scale * baseline.Plan.ExpectedShortfall - shift, 0.000000001m);
        }
    }

    [Fact]
    public void Optimize_SplittingScenarioProbabilityAndPermutingInputs_PreservesEconomicResult()
    {
        var request = ExpectedShortfallPortfolioTests.Request();
        var baseline = Optimizer.Optimize(request);
        var divided = request with
        {
            Assets = request.Assets.Reverse().ToArray(),
            Scenarios = [request.Scenarios[1], request.Scenarios[0] with { ScenarioId = "split-1", Probability = 0.2m },
                request.Scenarios[0] with { ScenarioId = "split-2", Probability = 0.3m }],
        };
        var result = Optimizer.Optimize(divided);
        result.IsUsable.Should().BeTrue(string.Join("; ", result.Optimization.Diagnostics));
        result.Plan!.ExpectedShortfall.Should().BeApproximately(baseline.Plan!.ExpectedShortfall, 0.000000001m);
        foreach (var allocation in baseline.Plan.Allocations)
            result.Plan.Allocations.Single(a => a.AssetId == allocation.AssetId).Weight.Should().BeApproximately(allocation.Weight, 0.000000001m);
    }
}
