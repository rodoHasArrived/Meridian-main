using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;

namespace Meridian.Backtesting.Tests.StrategyBuilder;

/// <summary>
/// The screening calculations against values worked out by hand, and the refusals that keep a
/// short or gapped history from being compared with a full one.
/// </summary>
public sealed class StrategyBuilderDiscoveryMetricsTests
{
    [Fact]
    public void MissingTradeVolumeCannotEstablishIlliquidity()
    {
        var bars = Bars([100, 110, 120], [1, 0, 2]);
        bars[1] = bars[1] with { VolumeStatus = Meridian.Contracts.Domain.Models.VolumeAvailability.Unavailable };
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.MedianDollarVolume, bars, 3)
            .Value.Should().BeNull();
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TradedDayShare, bars, 3)
            .Value.Should().BeNull();
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.LastClose, bars, 3)
            .Value.Should().Be(120);
    }

    private static readonly DateOnly Monday = new(2016, 1, 4);

    /// <summary>Consecutive weekdays from <see cref="Monday"/> with the given closes and volumes.</summary>
    private static List<StrategyBuilderDiscoveryBar> Bars(double[] closes, long[]? volumes = null)
    {
        var bars = new List<StrategyBuilderDiscoveryBar>();
        var date = Monday;
        for (var i = 0; i < closes.Length; i++)
        {
            while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                date = date.AddDays(1);
            bars.Add(new StrategyBuilderDiscoveryBar(date, closes[i], volumes?[i] ?? 1_000));
            date = date.AddDays(1);
        }

        return bars;
    }

    [Fact]
    public void FractionalTradesCountTowardTradedDaysAndDollarVolume()
    {
        var bars = Bars([100, 110, 120], [0, 1, 2]);
        bars[0] = bars[0] with { ExactVolume = 0.5m };
        bars[1] = bars[1] with { ExactVolume = 1.25m };
        bars[2] = bars[2] with { ExactVolume = 2.75m };
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.MedianDollarVolume, bars, 3)
            .Value.Should().Be(137.5);
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TradedDayShare, bars, 3)
            .Value.Should().Be(1);
    }

    [Fact]
    public void TotalReturn_ComparesTheLastCloseWithTheCloseWindowBarsEarlier()
    {
        var bars = Bars([10, 11, 12, 13, 15]);

        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TotalReturn, bars, 2).Value
            .Should().BeApproximately(15d / 12d - 1d, 1e-12);
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TotalReturn, bars, 4).Value
            .Should().BeApproximately(0.5, 1e-12);
    }

    [Fact]
    public void AnnualizedVolatility_IsTheSampleDeviationOfDailyReturnsScaledBySqrt252()
    {
        // Returns +10% and -10%: mean 0, sample variance (0.01 + 0.01) / 1 = 0.02.
        var bars = Bars([100, 110, 99]);

        var (value, unavailable) = StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.AnnualizedVolatility, bars, 2);

        unavailable.Should().BeNull();
        value.Should().BeApproximately(Math.Sqrt(0.02) * Math.Sqrt(252d), 1e-12);
    }

    [Fact]
    public void MaxDrawdown_AndDistanceFromHigh_MeasureFallsFromThePeak()
    {
        var bars = Bars([100, 120, 90, 108, 96]);

        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.MaxDrawdown, bars, 4).Value
            .Should().BeApproximately(90d / 120d - 1d, 1e-12, "the worst fall is from 120 to 90");
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.DistanceFromHigh, bars, 5).Value
            .Should().BeApproximately(96d / 120d - 1d, 1e-12);
    }

    [Fact]
    public void Liquidity_UsesMedianDollarVolume_AndTheShareOfBarsThatTraded()
    {
        var bars = Bars([10, 10, 20, 10], [100, 0, 50, 300]);

        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.MedianDollarVolume, bars, 4).Value
            .Should().Be(1_000d, "the dollar volumes 0, 1000, 1000, 3000 have median 1000");
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TradedDayShare, bars, 4).Value
            .Should().Be(0.75);
    }

    [Fact]
    public void AShortHistory_IsUnavailable_NotComputedOverFewerBars()
    {
        var bars = Bars([10, 11, 12]);

        var (value, unavailable) = StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TotalReturn, bars, 20);

        value.Should().BeNull();
        unavailable.Should().Be("Needs 21 stored bars; 3 are stored up to the screen date.");
    }

    [Fact]
    public void AGappedHistory_IsUnavailable_BecauseABarCountWouldHideTheGap()
    {
        var bars = Bars([10, 11, 12, 13, 14, 15]);
        bars[0] = bars[0] with { Date = bars[0].Date.AddDays(-200) };

        var (value, unavailable) = StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TotalReturn, bars, 5);

        value.Should().BeNull();
        unavailable.Should().Contain("the history has gaps");
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TotalReturn, bars, 4).Value
            .Should().BeApproximately(15d / 11d - 1d, 1e-12, "the last five bars are contiguous");
    }

    [Fact]
    public void TrailingDividendYield_CountsOnlyExDatesInTheYearToTheScreenDate_AndNoneIsUnknownNotZero()
    {
        var asOf = new DateOnly(2016, 6, 30);
        (DateOnly, decimal)[] distributions =
        [
            (new DateOnly(2015, 6, 30), 9m), // exactly a year earlier: outside
            (new DateOnly(2015, 9, 15), 0.5m),
            (new DateOnly(2016, 3, 15), 0.5m),
            (new DateOnly(2016, 7, 1), 9m) // after the screen date: not yet known
        ];

        StrategyBuilderDiscoveryMetrics.TrailingDividendYield(distributions, asOf, 25d).Value.Should().BeApproximately(0.04, 1e-12);

        var (none, why) = StrategyBuilderDiscoveryMetrics.TrailingDividendYield([], asOf, 25d);
        none.Should().BeNull("a missing distribution record is not evidence that nothing was paid");
        why.Should().Contain("does not say whether none was paid");
    }
}
