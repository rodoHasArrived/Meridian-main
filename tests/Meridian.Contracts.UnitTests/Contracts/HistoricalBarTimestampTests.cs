using FluentAssertions;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Contracts.UnitTests.Contracts;

/// <summary>
/// Pins <see cref="HistoricalBar.ToTimestampUtc"/>: a date label at midnight UTC that precedes the session.
/// Many replay and storage paths key daily bars on this value, so it must not drift silently.
/// </summary>
public sealed class HistoricalBarTimestampTests
{
    [Fact]
    public void ToTimestampUtc_ReturnsMidnightUtcAtStartOfSessionDate()
    {
        var bar = new HistoricalBar("SPY", new DateOnly(2026, 3, 9), 500m, 505m, 498m, 503m, 1_000);

        var timestamp = bar.ToTimestampUtc();

        timestamp.Should().Be(new DateTimeOffset(2026, 3, 9, 0, 0, 0, TimeSpan.Zero));
        timestamp.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ToTimestampUtc_PrecedesEveryIntradayEventOfTheSameSession()
    {
        // The look-ahead hazard the documentation describes: the daily close sorts before the open.
        var session = new DateOnly(2026, 7, 2);
        var bar = new HistoricalBar("SPY", session, 500m, 505m, 498m, 503m, 1_000);
        var usOpenUtc = new DateTimeOffset(2026, 7, 2, 13, 30, 0, TimeSpan.Zero);
        var usCloseUtc = new DateTimeOffset(2026, 7, 2, 20, 0, 0, TimeSpan.Zero);

        bar.ToTimestampUtc().Should().BeBefore(usOpenUtc);
        bar.ToTimestampUtc().Should().BeBefore(usCloseUtc);
        (usCloseUtc - bar.ToTimestampUtc()).Should().Be(TimeSpan.FromHours(20));
    }

    [Fact]
    public void ToTimestampUtc_DoesNotDependOnSourceOrPriceBasis()
    {
        var session = new DateOnly(2025, 12, 31);
        var first = new HistoricalBar("ABC", session, 1m, 2m, 1m, 2m, 10, Source: "alpaca");
        var second = new HistoricalBar("ABC", session, 1m, 2m, 1m, 2m, 10, Source: "stooq",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted);

        first.ToTimestampUtc().Should().Be(second.ToTimestampUtc());
    }
}
