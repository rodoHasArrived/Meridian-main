namespace Meridian.QuantScript.Tests;

public sealed class RollingMomentsTests
{
    [Fact]
    public void RollingStatistics_MissingReturn_InvalidatesEveryContainingWindowThenRecovers()
    {
        var start = new DateOnly(2025, 1, 1);
        double[] values = [0.01, double.NaN, 0.01, 0.02, 0.03, 0.04];
        var series = new ReturnSeries("A", ReturnKind.Arithmetic,
            values.Select((value, day) => new ReturnPoint(start.AddDays(day), value)).ToArray());

        var means = series.RollingMean(3).Points;
        var deviations = series.RollingSd(3).Points;
        foreach (var i in new[] { 2, 3 })
        {
            double.IsNaN(means[i].Value).Should().BeTrue();
            double.IsNaN(deviations[i].Value).Should().BeTrue();
        }
        means[4].Value.Should().BeApproximately(0.02, 1e-12);
        deviations[4].Value.Should().BeApproximately(0.01, 1e-12);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(20)]
    [InlineData(252)]
    [InlineData(999)]
    [InlineData(1000)]
    public void EveryWindowMatchesDirectSampleEstimates(int window)
    {
        var random = new Random(312);
        var values = Enumerable.Range(0, 999).Select(_ => random.NextDouble() - 0.5).ToArray();
        var means = StatisticsEngine.RollingMean(values, window);
        var deviations = StatisticsEngine.RollingSd(values, window);
        for (var i = 0; i < values.Length; i++)
        {
            if (i < window - 1)
            {
                double.IsNaN(means[i]).Should().BeTrue();
                double.IsNaN(deviations[i]).Should().BeTrue();
                continue;
            }
            var sample = values[(i - window + 1)..(i + 1)];
            var mean = sample.Average();
            var sd = window == 1 ? 0 : Math.Sqrt(sample.Sum(x => Math.Pow(x - mean, 2)) / (window - 1));
            means[i].Should().BeApproximately(mean, 1e-12);
            deviations[i].Should().BeApproximately(sd, 1e-12);
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1e150)]
    public void ExpiringAnOutlierRestoresTheLocalEstimate(double outlier)
    {
        double[] values = [2, outlier, 1, 2, 3, 4];
        StatisticsEngine.RollingMean(values, 3)[4].Should().Be(2);
        StatisticsEngine.RollingSd(values, 3)[4].Should().Be(1);
    }

    [Theory]
    [InlineData(1.5e154)]
    [InlineData(1e-250)]
    [InlineData(1e300)]
    public void SampleDeviation_IsScaleInvariant(double size)
    {
        var sd = StatisticsEngine.RollingSd([0, size], 2)[1];
        (sd / size).Should().BeApproximately(1 / Math.Sqrt(2), 1e-14);
    }

    [Fact]
    public void LargeCommonOffset_DoesNotDistortVariance()
    {
        StatisticsEngine.RollingSd([1e16, 1e16 + 2, 1e16 + 4], 3)[2].Should().Be(2);
    }

    [Fact]
    public void NonpositiveWindowsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StatisticsEngine.RollingMean([1.0], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => StatisticsEngine.RollingSd([1.0], -1));
    }
}
