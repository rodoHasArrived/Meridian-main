using Meridian.Optimization;
using Meridian.Optimization.Portfolio;
using Meridian.QuantScript.Tests.Helpers;

namespace Meridian.QuantScript.Tests.Optimization;

public sealed class MinimumVariancePortfolioTests
{
    private static readonly OptimizationEngine Engine = OptimizationEngine.CreateDefault();

    [Fact]
    public void GroupLimit_BindsAndIsIndependentlyVerified()
    {
        // Two low-variance "rates" assets would take most of the book; cap them at 50% combined.
        var request = new MinimumVarianceRequest(
            [new PortfolioAsset("UST2", 0.02), new PortfolioAsset("UST5", 0.03), new PortfolioAsset("EQ", 0.08)],
            new double[,] { { 0.0004, 0.0003, 0 }, { 0.0003, 0.0009, 0 }, { 0, 0, 0.04 } },
            GroupLimits: [new PortfolioGroupLimit("rates", ["UST2", "UST5"], 0.0, 0.5)]);

        var result = new MinimumVariancePortfolio(Engine).Optimize(request);

        result.IsUsable.Should().BeTrue(string.Join("; ", result.Optimization.Diagnostics));
        var weights = result.Allocations!.ToDictionary(a => a.Symbol, a => a.Weight);
        (weights["UST2"] + weights["UST5"]).Should().BeApproximately(0.5, 1e-7);
        weights.Values.Sum().Should().BeApproximately(1.0, 1e-9);
        result.Optimization.Verification!.Checks.Should().Contain(c => c.Name == "group:rates" && c.Satisfied);
        // Reported variance is recomputed from Σ, not taken from the solver.
        var w = new[] { weights["UST2"], weights["UST5"], weights["EQ"] };
        var expectedVariance = 0.0004 * w[0] * w[0] + 0.0009 * w[1] * w[1] + 2 * 0.0003 * w[0] * w[1] + 0.04 * w[2] * w[2];
        result.Variance.Should().BeApproximately(expectedVariance, 1e-15);
    }

    [Fact]
    public void UnknownGroupSymbolOrDuplicateAsset_IsInvalid()
    {
        var unknownGroup = new MinimumVarianceRequest(
            [new PortfolioAsset("A", 0.01), new PortfolioAsset("B", 0.02)],
            new double[,] { { 0.01, 0 }, { 0, 0.02 } },
            GroupLimits: [new PortfolioGroupLimit("g", ["A", "Z"], 0, 1)]);
        var duplicate = new MinimumVarianceRequest(
            [new PortfolioAsset("A", 0.01), new PortfolioAsset("A", 0.02)],
            new double[,] { { 0.01, 0 }, { 0, 0.02 } });

        new MinimumVariancePortfolio(Engine).Optimize(unknownGroup).Status.Should().Be(OptimizationStatus.InvalidProblem);
        new MinimumVariancePortfolio(Engine).Optimize(duplicate).Status.Should().Be(OptimizationStatus.InvalidProblem);
    }

    [Fact]
    public void QuantScriptMinimumVariance_NegativeInfinityFrontierUsesSameVerifiedOptimum()
    {
        var a = Wavy("A", 120, 0.010, 7);
        var b = Wavy("B", 120, 0.004, 3);
        var c = Wavy("C", 120, 0.020, 5);

        var report = PortfolioBuilder.MinimumVariance(new MinimumVarianceConstraints(), a, b, c);
        var legacy = PortfolioBuilder.EfficientFrontier(new EfficientFrontierConstraints { TargetReturn = double.NegativeInfinity }, a, b, c);

        report.IsUsable.Should().BeTrue(report.ToString());
        report.Portfolio!.Weights.Values.Sum().Should().BeApproximately(1.0, 1e-9);
        var exact = SampleVariance(report.Portfolio.Returns());
        var feasibleAlternative = SampleVariance(PortfolioBuilder.EqualWeight(a, b, c).Returns());
        exact.Should().BeLessThanOrEqualTo(feasibleAlternative + 1e-12);
        SampleVariance(legacy.Returns()).Should().BeApproximately(exact, 1e-14);
        legacy.Weights.Should().BeEquivalentTo(report.Portfolio.Weights);
        report.ToString().Should().Contain("HiGHS").And.Contain("independently verified");
    }

    [Fact]
    public void QuantScriptMinimumVariance_InfeasibleBoundsAreReportedInsteadOfEqualWeightFallback()
    {
        var a = Wavy("A", 60, 0.01, 7);
        var b = Wavy("B", 60, 0.02, 5);

        var report = PortfolioBuilder.MinimumVariance(new MinimumVarianceConstraints { MaxWeight = 0.4 }, a, b);

        report.Status.Should().Be(OptimizationStatus.Infeasible);
        report.Portfolio.Should().BeNull();
        report.ToString().Should().Contain("Infeasible");
    }

    [Fact]
    public void QuantScriptMinimumVariance_UnreachableReturnTargetIsInfeasible()
    {
        var a = Wavy("A", 60, 0.01, 7);
        var b = Wavy("B", 60, 0.02, 5);

        var report = PortfolioBuilder.MinimumVariance(new MinimumVarianceConstraints { TargetReturn = 0.5 }, a, b);

        report.Status.Should().Be(OptimizationStatus.Infeasible);
    }

    [Fact]
    public void QuantScriptMinimumVariance_DisjointDateRangesAreInvalidNotGuessed()
    {
        var early = TestPriceSeriesBuilder.Build("EARLY", 20, startDate: new DateOnly(2024, 1, 2));
        var late = TestPriceSeriesBuilder.Build("LATE", 20, startDate: new DateOnly(2025, 1, 2));

        var report = PortfolioBuilder.MinimumVariance(new MinimumVarianceConstraints(), early, late);

        report.Status.Should().Be(OptimizationStatus.InvalidProblem);
        report.Observations.Should().Be(0);
    }

    [Fact]
    public void QuantScriptMinimumVariance_SolverUnavailableIsExplicit()
    {
        var unavailable = new OptimizationEngine(new OptimizationEngineTests.ScriptedBackend(
            _ => throw new InvalidOperationException("unused"),
            identify: () => throw new DllNotFoundException("highs")));

        var report = PortfolioBuilder.MinimumVariance(unavailable, new MinimumVarianceConstraints(), CancellationToken.None,
            Wavy("A", 30, 0.01, 7), Wavy("B", 30, 0.02, 5));

        report.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        report.ToString().Should().Contain("unavailable");
    }

    private static PriceSeries Wavy(string symbol, int bars, double amplitude, int period)
    {
        var date = new DateOnly(2024, 1, 2);
        var list = new List<PriceBar>(bars);
        for (var i = 0; i < bars; i++)
        {
            var close = (decimal)(100.0 * (1 + 0.0002 * i + amplitude * Math.Sin(2 * Math.PI * i / period)));
            list.Add(new PriceBar(date, close, close, close, close, 1_000L));
            date = date.AddDays(1);
        }
        return new PriceSeries(symbol, list);
    }

    private static double SampleVariance(ReturnSeries series)
    {
        var values = series.Points.Select(p => p.Value).ToArray();
        var mean = values.Average();
        return values.Sum(v => (v - mean) * (v - mean)) / (values.Length - 1);
    }
}
