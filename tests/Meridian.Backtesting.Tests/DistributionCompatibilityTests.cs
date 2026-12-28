using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.OptionsOverwrite;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

public sealed class DistributionCompatibilityTests
{
    [Fact]
    public void ResearchUsesOrdinaryPopulationKurtosisAndRejectsFlatReturns()
    {
        var shape = SelectionBiasStatistics.Describe([-1, -1, -1, 3])!;
        shape.Skewness.Should().BeApproximately(2 / Math.Sqrt(3), 1e-12);
        shape.Kurtosis.Should().BeApproximately(7d / 3, 1e-12);
        SelectionBiasStatistics.Describe([7, 7, 7, 7]).Should().BeNull();
        SelectionBiasStatistics.Describe([]).Should().BeNull();
    }

    [Theory]
    [InlineData(99, 103, 0.75, -1.6875)]
    [InlineData(100, 100, 0, 0)]
    public void OptionsMonthlyShapeUsesSampleDeviationAndSubtractsThree(int low, int high, double skew, double excess)
    {
        var curve = Enumerable.Range(1, 4).SelectMany(month => new[]
        {
            (new DateOnly(2025, month, 1), 100m, 100m),
            (new DateOnly(2025, month, 2), (decimal)(month == 4 ? high : low), 100m)
        }).ToArray();
        var metrics = OptionsOverwriteMetricsCalculator.Calculate([], curve, 0);
        metrics.ReturnSkewness.Should().BeApproximately(skew, 1e-12);
        metrics.ReturnKurtosis.Should().BeApproximately(excess, 1e-12);
    }
}
