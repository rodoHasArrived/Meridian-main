using Meridian.Optimization;
using Meridian.QuantScript.Tests.Helpers;

namespace Meridian.QuantScript.Tests.Optimization;

public sealed class FrontierSafeguardTests
{
    [Theory]
    [InlineData(3, 0.3, false)]
    [InlineData(3, 0.3, true)]
    [InlineData(1, 0.99, false)]
    public void LegacyMethodNeverPublishesAnOverweightFallback(int count, double cap, bool flat)
    {
        var series = Enumerable.Range(0, count).Select(i => flat
            ? TestPriceSeriesBuilder.BuildFlat($"A{i}", 20)
            : TestPriceSeriesBuilder.Build($"A{i}", 20)).ToArray();
        var constraints = new EfficientFrontierConstraints { MaxWeight = cap };
        var error = Assert.Throws<PortfolioOptimizationException>(() => PortfolioBuilder.EfficientFrontier(constraints, series));
        Assert.Equal(OptimizationStatus.Infeasible, error.Report.Status);
        Assert.Null(error.Report.Portfolio);
        Assert.Contains("Infeasible", error.Message);
    }

    [Fact]
    public void TenPercentagePointBudgetGapIsReportedAndNoPortfolioIsPublished()
    {
        var series = new[] { "A", "B", "C" }.Select(s => TestPriceSeriesBuilder.Build(s, 20)).ToArray();
        var report = PortfolioBuilder.MinimumVariance(new() { MaxWeight = 0.3 }, series);
        Assert.Equal(OptimizationStatus.Infeasible, report.Status);
        Assert.Null(report.Portfolio);
        Assert.Null(report.Result.Allocations);
        Assert.Contains(report.Diagnostics, d => d.Contains("0.9") && d.Contains("0.1") && d.Contains("cap"));
    }

    [Fact]
    public void MisspelledWeightOverrideCannotSilentlyRemoveTheCap()
    {
        var report = PortfolioBuilder.MinimumVariance(new()
        {
            WeightOverrides = new Dictionary<string, (double, double)> { ["MISPRINT"] = (0, .3) }
        }, TestPriceSeriesBuilder.Build("A", 20));
        Assert.Equal(OptimizationStatus.InvalidProblem, report.Status);
        Assert.Null(report.Portfolio);
        Assert.Contains(report.Diagnostics, d => d.Contains("MISPRINT"));
    }

    [Fact]
    public void AFlatPriceHistoryCannotMeetAPositiveTargetEvenForOneAsset()
    {
        var series = TestPriceSeriesBuilder.BuildFlat("A", 20);
        var error = Assert.Throws<PortfolioOptimizationException>(() =>
            PortfolioBuilder.EfficientFrontier(new() { TargetReturn = .01 }, series));
        Assert.Equal(OptimizationStatus.Infeasible, error.Report.Status);
        Assert.Contains("Target", error.Message);
        Assert.Null(error.Report.Portfolio);
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public void InvalidTargetIsNotTreatedAsTheNegativeInfinitySentinel(double target)
    {
        var error = Assert.Throws<PortfolioOptimizationException>(() =>
            PortfolioBuilder.EfficientFrontier(new() { TargetReturn = target }, TestPriceSeriesBuilder.Build("A", 20)));
        Assert.Equal(OptimizationStatus.InvalidProblem, error.Report.Status);
        Assert.Null(error.Report.Portfolio);
    }

    [Fact]
    public void TooFewCommonIntervalsHasItsOwnStatusAndObservationCount()
    {
        var error = Assert.Throws<PortfolioOptimizationException>(() =>
            PortfolioBuilder.EfficientFrontier(new(), TestPriceSeriesBuilder.Build("A", 2)));
        Assert.Equal(1, error.Report.Observations);
        Assert.Equal(OptimizationStatus.InvalidProblem, error.Report.Status);
        Assert.Null(error.Report.Portfolio);
    }

    [Fact]
    public void FeasibleLegacyCapsUseVerifiedWeightsIncludingOnAFlatObjective()
    {
        var series = new[] { "A", "B", "C", "D" }.Select(s => TestPriceSeriesBuilder.BuildFlat(s, 20)).ToArray();
        var weights = PortfolioBuilder.EfficientFrontier(new() { MaxWeight = .25, MinWeight = null }, series).Weights;
        Assert.Equal(4, weights.Count);
        Assert.All(weights.Values, x => Assert.Equal(.25, x, 9));
    }

    [Fact]
    public void CaseInsensitiveDictionaryCannotApplyAnOverrideToTwoOrdinalSymbols()
    {
        var report = PortfolioBuilder.MinimumVariance(new()
        {
            MaxWeight = .3,
            WeightOverrides = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = (0, .6)
            }
        }, TestPriceSeriesBuilder.BuildFlat("A", 20), TestPriceSeriesBuilder.BuildFlat("a", 20));
        Assert.Equal(OptimizationStatus.Infeasible, report.Status);
        Assert.Null(report.Portfolio);
    }

    [Fact]
    public void ConstantReturnAtTheBindingTargetIsFeasible()
    {
        var prices = new[] { 100m, 100.27m, 100.540729m, 100.8121889683m };
        var bars = prices.Select((p, i) => new PriceBar(new DateOnly(2025, 1, 1).AddDays(i), p, p, p, p, 1)).ToArray();
        var a = new PriceSeries("A", bars);
        var report = PortfolioBuilder.MinimumVariance(new() { TargetReturn = .0027 }, a);
        Assert.True(report.IsUsable, report.ToString());
        Assert.Equal(.0027, report.Result.ExpectedReturn);
        Assert.Equal(1, report.Portfolio!.Weights["A"]);
    }
}
