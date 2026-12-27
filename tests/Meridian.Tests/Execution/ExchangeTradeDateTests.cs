using FluentAssertions;
using Meridian.Execution.Events;
using Meridian.Platform.Scheduling;

namespace Meridian.Tests.Execution;

public sealed class ExchangeTradeDateTests
{
    [Theory]
    // Winter (UTC-5): regular close, after hours past midnight UTC, and the 20:00 Eastern cutoff.
    [InlineData("2026-01-05T21:00:00Z", "2026-01-05")]
    [InlineData("2026-01-06T00:59:59Z", "2026-01-05")]
    [InlineData("2026-01-06T01:00:00Z", "2026-01-06")]
    // Summer (UTC-4): the same Eastern times fall an hour earlier in UTC.
    [InlineData("2026-07-07T23:59:59Z", "2026-07-07")]
    [InlineData("2026-07-08T00:00:00Z", "2026-07-08")]
    // Friday evening, the weekend and a holiday belong to the next session.
    [InlineData("2026-01-10T01:00:00Z", "2026-01-12")]
    [InlineData("2026-01-10T17:00:00Z", "2026-01-12")]
    [InlineData("2026-12-25T15:00:00Z", "2026-12-28")]
    // The evening before an unscheduled closure belongs to the session after it.
    [InlineData("2018-12-05T01:30:00Z", "2018-12-06")]
    public void For_UsesTheExchangeSession(string occurredAt, string expected) =>
        ExchangeTradeDate.For(DateTimeOffset.Parse(occurredAt), new TradingCalendar()).Should().Be(DateOnly.Parse(expected));

    [Fact]
    public void For_WithoutACalendar_StillSkipsWeekends()
    {
        ExchangeTradeDate.For(DateTimeOffset.Parse("2026-01-10T01:00:00Z")).Should().Be(new DateOnly(2026, 1, 12));
        ExchangeTradeDate.For(DateTimeOffset.Parse("2026-01-06T00:30:00Z")).Should().Be(new DateOnly(2026, 1, 5));
    }

    [Theory]
    // The Eastern calendar day only: no 20:00 cutoff and no move off a closed day.
    [InlineData("2026-01-06T00:30:00Z", "2026-01-05")]
    [InlineData("2026-01-06T01:00:00Z", "2026-01-05")]
    [InlineData("2026-01-06T04:59:59Z", "2026-01-05")]
    [InlineData("2026-01-06T05:00:00Z", "2026-01-06")]
    [InlineData("2026-07-08T03:59:59Z", "2026-07-07")]
    [InlineData("2026-07-08T04:00:00Z", "2026-07-08")]
    [InlineData("2026-01-10T17:00:00Z", "2026-01-10")]
    // Clocks move forward on 2026-03-08 and back on 2026-11-01.
    [InlineData("2026-03-08T04:59:59Z", "2026-03-07")]
    [InlineData("2026-03-09T04:00:00Z", "2026-03-09")]
    [InlineData("2026-11-02T04:59:59Z", "2026-11-01")]
    public void CalendarDate_IsTheEasternDay(string instant, string expected) =>
        ExchangeTradeDate.CalendarDate(DateTimeOffset.Parse(instant)).Should().Be(DateOnly.Parse(expected));
}
