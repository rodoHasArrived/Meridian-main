using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class IBHistoricalWindowTests
{
    private static readonly DateOnly Today = new(2024, 3, 1);
    private static readonly DateTimeOffset Now = new(2024, 3, 1, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LeapDayUsesPresentAnchor()
    {
        var leap = new DateOnly(2024, 2, 29);
        var window = IBHistoricalWindow.Daily(leap, leap, Today);
        Assert.Equal("", window.EndDateTime);
        Assert.Equal("2 D", window.Duration);
        Assert.Equal("ADJUSTED_LAST", window.Measurement);
        Assert.True(window.RegularHours);
    }

    [Fact]
    public void LeapYearUsesCalendarYear()
        => Assert.Equal("1 Y", IBHistoricalWindow.Daily(new(2023, 3, 2), Today, Today).Duration);

    [Fact]
    public void RefusesOldAdjustedHistory()
        => Assert.Throws<NotSupportedException>(() => IBHistoricalWindow.Daily(new(2023, 3, 1), Today, Today));

    [Fact]
    public void RefusesFutureAdjustedHistory()
        => Assert.Throws<NotSupportedException>(() => IBHistoricalWindow.Daily(Today, Today.AddDays(1), Today));

    [Fact]
    public void RefusesReversedDates()
        => Assert.Throws<ArgumentOutOfRangeException>(() => IBHistoricalWindow.Daily(Today, Today.AddDays(-1), Today));

    [Theory]
    [InlineData("1 secs", "1800 S")]
    [InlineData("5 secs", "3600 S")]
    [InlineData("10 secs", "14400 S")]
    [InlineData("15 secs", "14400 S")]
    [InlineData("30 secs", "28800 S")]
    [InlineData("1 min", "1 D")]
    [InlineData("2 mins", "2 D")]
    [InlineData("5 mins", "1 W")]
    public void PagesAreContiguousAndBounded(string size, string duration)
    {
        var start = Now.AddDays(-8);
        var cursor = Now;
        var pages = IBHistoricalWindow.Intraday(start, Now, size, Now).Take(400).ToList();
        Assert.Equal(duration, pages.First().Duration);
        foreach (var page in pages)
        {
            Assert.Equal(cursor, page.End);
            Assert.True(page.Start < page.End);
            cursor = page.Start;
        }
        Assert.Equal(start, cursor);
    }

    [Fact]
    public void FortyTwoHoursUseTwoDays()
    {
        var end = Now.ToOffset(TimeSpan.FromHours(-5));
        var window = Assert.Single(IBHistoricalWindow.Intraday(end.AddHours(-42), end, "5 mins", Now));
        Assert.Equal("2 D", window.Duration);
        Assert.Equal("20240301-18:00:00", window.EndDateTime);
    }

    [Fact]
    public void FractionalSecondRoundsOut()
    {
        var end = Now.AddTicks(-1);
        var window = Assert.Single(IBHistoricalWindow.Intraday(end.AddTicks(-1), end, "1 secs", Now));
        Assert.Equal("20240301-18:00:00", window.EndDateTime);
        Assert.Equal(end, window.End);
    }

    [Theory]
    [InlineData("30 secs")]
    [InlineData("1 day")]
    [InlineData("unknown")]
    public void RefusesStaleSmallBarsAndInvalidSizes(string size)
        => Assert.Throws<NotSupportedException>(() => IBHistoricalWindow.Intraday(Now.AddMonths(-7), Now, size, Now).ToList());

    [Fact]
    public void RejectsEmptyInterval()
        => Assert.Throws<ArgumentOutOfRangeException>(() => IBHistoricalWindow.Intraday(Now, Now, "1 min", Now).ToList());
}
