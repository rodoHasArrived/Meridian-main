using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Tests;

public sealed class RollingWindowStatisticsTests
{
    [Fact]
    public void Statistics_MatchHandComputedValues()
    {
        var window = new RollingWindowStatistics(capacity: 5);
        foreach (var value in new[] { 2d, 4d, 4d, 4d, 6d })
            window.Add(value);

        window.Mean.Should().Be(4d);
        window.SampleStandardDeviation.Should().BeApproximately(Math.Sqrt(2d), 1e-12);
        window.ZScore(6d).Should().BeApproximately(2d / Math.Sqrt(2d), 1e-12);
    }

    [Fact]
    public void Add_BeyondCapacity_EvictsOldestObservation()
    {
        var window = new RollingWindowStatistics(capacity: 3);
        foreach (var value in new[] { 100d, 1d, 2d, 3d })
            window.Add(value);

        window.Count.Should().Be(3);
        window.IsFull.Should().BeTrue();
        window.Mean.Should().Be(2d, "the first observation has left the window");
    }

    [Fact]
    public void ZScore_BelowMinimumObservations_IsNull()
    {
        var window = new RollingWindowStatistics(capacity: 30, minimumObservations: 10);
        for (var i = 0; i < 9; i++)
            window.Add(i);

        window.SampleStandardDeviation.Should().BeNull();
        window.ZScore(5d).Should().BeNull();

        window.Add(9d);
        window.ZScore(5d).Should().NotBeNull();
    }

    [Fact]
    public void ZScore_WithNoDispersion_IsNull()
    {
        var window = new RollingWindowStatistics(capacity: 4);
        for (var i = 0; i < 4; i++)
            window.Add(7d);

        window.ZScore(7d).Should().BeNull("a flat window has no deviation to scale by");
    }

    [Fact]
    public void Clear_ReturnsWindowToColdStart()
    {
        var window = new RollingWindowStatistics(capacity: 3);
        window.Add(1d);
        window.Add(2d);
        window.Clear();

        window.Count.Should().Be(0);
        window.Mean.Should().BeNull();
    }

    [Fact]
    public void Add_NonFiniteValue_Throws()
    {
        var window = new RollingWindowStatistics(capacity: 3);
        var act = () => window.Add(double.NaN);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
