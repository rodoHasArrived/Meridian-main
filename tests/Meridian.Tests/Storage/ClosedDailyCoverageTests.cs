using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;
using Meridian.Testing;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class ClosedDailyCoverageTests
{
    private static DateOnly Day(int day) => new(2026, 12, day);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static MarketEvent Bar(string source, int day, DateTimeOffset observed, decimal price = 50m, long shares = 1000)
    {
        var date = Day(day);
        var alpaca = source == "alpaca";
        var start = alpaca ? UsEquityTradeDate.CalendarStartUtc(date) : UsEquityTradeDate.StartUtc(date);
        var bar = new HistoricalBar("PREF", date, price, price, price, price, shares, source, IsAdjusted: true,
            PriceBasis: HistoricalPriceBasis.SplitAdjusted)
        {
            AggregateWindow = new(start, alpaca ? "1Day" : "1/day", TimeSpan.FromHours(alpaca ? 24 : 23), "daily", false)
            { Feed = alpaca ? "iex" : null }
        };
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "PREF", bar, source) with { ReceivedAtUtc = observed };
    }

    private static Task SeedAsync(string root, MarketEvent earlier) =>
        new JsonlBackfillBarWriter(root, new Clock(earlier.ReceivedAtUtc))
            .WriteAsync(DataGranularity.Daily, [(HistoricalBar)earlier.Payload], earlier.Source);

    [Theory]
    [InlineData("alpaca", "2026-12-25T16:00:00Z", 25)]
    [InlineData("alpaca", "2026-12-25T16:00:00Z", 50)]
    [InlineData("polygon", "2026-12-25T02:30:00Z", 25)]
    [InlineData("polygon", "2026-12-25T02:30:00Z", 50)]
    public async Task UnrequestedWeekdayBlocksRestatementEvenOnAHoliday(string source, string received, int closingPrice)
    {
        using var data = TestArtifactDirectory.Create(nameof(UnrequestedWeekdayBlocksRestatementEvenOnAHoliday));
        var at = DateTimeOffset.Parse(received, CultureInfo.InvariantCulture);
        var prior = Bar(source, 24, at.AddMinutes(-20));
        await SeedAsync(data.RootPath, prior);
        var incoming = Bar(source, 24, at, closingPrice, 1500);
        var store = new SeriesDownloads(data.RootPath);
        var outcome = await store.RecordClosedDailyAsync("refresh", Day(24), Day(24), at.AddMinutes(-1), at, [incoming]);

        outcome.Should().Be(DailyRefreshOutcome.FullRefreshRequired);
        (await store.ConfirmsAdjustedRefreshAsync(Day(24), [incoming])).Should().BeFalse();
        var reader = new SeriesDownloads(data.RootPath);
        (await HistoricalBarVersions.SelectAsync([prior, incoming], reader)).Should().Equal(prior);
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(14, true)]
    public async Task JobConfirmationAndReplayAgreeOnLeadingWeekends(int jobStart, bool expected)
    {
        using var data = TestArtifactDirectory.Create(nameof(JobConfirmationAndReplayAgreeOnLeadingWeekends));
        var at = new DateTimeOffset(2026, 12, 19, 6, 0, 0, TimeSpan.Zero);
        var earlier = Bar("alpaca", 14, at.AddHours(-1));
        var rows = Enumerable.Range(14, 5).Select(day => Bar("alpaca", day, at, 25m)).ToArray();
        var store = new SeriesDownloads(data.RootPath);
        await store.RecordClosedDailyAsync("job", Day(14), Day(18), at.AddMinutes(-1), at, rows,
            new DailyRefreshScope(Day(jobStart), Day(18)));
        (await store.ConfirmsAdjustedRefreshAsync(Day(jobStart), rows)).Should().Be(expected);
        var read = await HistoricalBarVersions.SelectAsync([earlier, .. rows], new SeriesDownloads(data.RootPath, at));
        var monday = read.Single(item => ((HistoricalBar)item.Payload).SessionDate == Day(14));
        ((HistoricalBar)monday.Payload).Close.Should().Be(expected ? 25m : 50m);
    }

    [Fact]
    public async Task ARepricedMondayCannotPrecedeAnUnmarkedTuesdayOnTheOldScale()
    {
        using var data = TestArtifactDirectory.Create(nameof(ARepricedMondayCannotPrecedeAnUnmarkedTuesdayOnTheOldScale));
        var at = new DateTimeOffset(2026, 12, 15, 16, 0, 0, TimeSpan.Zero);
        var tuesday = Bar("alpaca", 15, at.AddMinutes(-20));
        await SeedAsync(data.RootPath, tuesday);
        var monday = Bar("alpaca", 14, at, 25);
        var store = new SeriesDownloads(data.RootPath);
        var outcome = await store.RecordClosedDailyAsync("monday", Day(14), Day(14), at.AddMinutes(-1), at, [monday]);
        outcome.Should().Be(DailyRefreshOutcome.FullRefreshRequired);
        var reader = new SeriesDownloads(data.RootPath);
        (await HistoricalBarVersions.SelectAsync([tuesday, monday], reader)).Should().Equal(tuesday);
    }
}
