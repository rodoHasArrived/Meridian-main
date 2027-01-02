using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Backfill;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Storage.Tests;

/// <summary>
/// A daily-bar capture stands in for many reads of the same files, so every window of it must be
/// what <see cref="JsonlReplayer.ReadEventsAsync"/> replays for that window, in the same order.
/// </summary>
public sealed class JsonlReplayerDailyBarCaptureTests : IDisposable
{
    private static readonly DateOnly First = new(2026, 3, 2);
    private static readonly DateOnly Last = First.AddDays(29);
    private static readonly Dictionary<string, int> Ranks =
        new(StringComparer.OrdinalIgnoreCase) { ["CCC"] = -1, ["AAA"] = 0, ["BBB"] = 4 };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-bar-capture-{Guid.NewGuid():N}");

    public JsonlReplayerDailyBarCaptureTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(0, 29)]
    [InlineData(5, 11)]
    [InlineData(7, 7)]
    [InlineData(29, 29)]
    [InlineData(9, 3)]
    public async Task EveryWindow_ReplaysWhatAReadOfTheFilesReplays(int fromDay, int toDay)
    {
        await WriteBarsAsync();
        var (from, to) = (First.AddDays(fromDay), First.AddDays(toDay));

        var (capture, limitReached) = await Replayer(First, Last).CaptureDailyBarsAsync(10_000);
        var direct = Replayer(from, to);
        var expected = await ReadAsync(direct);

        limitReached.Should().BeFalse();
        if (fromDay <= toDay)
            expected.Should().NotBeEmpty();
        capture!.Read(from, to).Should().Equal(expected);
        capture.Excluded(from, to).Should().Equal(direct.NonDailyBarsExcluded);
    }

    [Fact]
    public async Task ScopeWithAnotherEventType_IsNotCaptured()
    {
        await WriteBarsAsync();
        await WriteAsync("AAA/Trade/2026-03-10.jsonl", Trade("AAA", First.AddDays(8)));

        (await Replayer(First, Last).CaptureDailyBarsAsync(10_000)).Should().Be(((DailyBarCapture?)null, false));
    }

    [Fact]
    public async Task OtherEventsThatReplayWouldLeaveOut_DoNotPreventACapture()
    {
        await WriteBarsAsync();
        await WriteAsync("AAA/Trade/later.jsonl", Trade("AAA", Last.AddDays(1)));
        await WriteAsync("ZZZ/Trade/other.jsonl", Trade("ZZZ", First.AddDays(8)));

        var (capture, _) = await Replayer(First, Last).CaptureDailyBarsAsync(10_000);

        capture!.Read(First, Last).Should().Equal(await ReadAsync(Replayer(First, Last)));
    }

    [Fact]
    public async Task AggregateStampedAfterTheWindow_ThatReplayMovesInside_PreventsACapture()
    {
        await WriteBarsAsync();
        var start = new DateTimeOffset(Last.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero);
        var bar = new AggregateBarPayload("AAA", start, start.AddMinutes(1), 100m, 101m, 99m, 100m, 10, 100m, 1,
            AggregateTimeframe.Minute, "stooq", 1);
        await WriteAsync("AAA/AggregateBar/late.jsonl",
            new MarketEvent(start.AddDays(1), "AAA", MarketEventType.AggregateBar, bar, 1, "polygon"));

        (await Replayer(First, Last).CaptureDailyBarsAsync(10_000)).Capture.Should().BeNull();
    }

    [Theory]
    [InlineData("bar_daily_2024-02-29.jsonl", FileShare.None, 4096)]
    [InlineData("bar_daily_2024-02-29.jsonl", FileShare.ReadWrite, 65536)]
    [InlineData("bar_daily_2024-02-29.jsonl.gz", FileShare.None, 65536)]
    [InlineData("bar_daily_2024-02-30.jsonl", FileShare.None, 65536)]
    [InlineData("bar_daily.jsonl", FileShare.None, 65536)]
    [InlineData("bar_1min_2024-02-29.jsonl", FileShare.None, 65536)]
    public void OnlyStrictDailyPartitionsUseSmallRefills(string name, FileShare share, int expected)
    {
        JsonlArchiveFiles.ReadBufferSize(Path.Combine(_root, name), share).Should().Be(expected);
    }

    [Fact]
    public async Task ConcurrentDailyCaptures_ReadEverySourceAndRejectCorruptionBeyondFirstRefill()
    {
        const string path = "AAA/HistoricalBar/bar_daily_2026-03-02.jsonl";
        var bars = Enumerable.Range(0, 24).Select(i => Bar("AAA", First, $"source-{i:D2}")).ToArray();
        await WriteAsync(path, bars);
        var file = Path.Combine(_root, path);
        new FileInfo(file).Length.Should().BeGreaterThan(JsonlArchiveFiles.ReadBufferSize(file, FileShare.None));

        var captures = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Replayer(First, Last).CaptureDailyBarsAsync(bars.Length)));
        foreach (var capture in captures)
        {
            capture.LimitReached.Should().BeFalse();
            capture.Capture!.Read(First, Last).Select(Serialize).Should().Equal(bars.Select(Serialize));
        }

        await File.AppendAllTextAsync(file, "invalid-json\n");
        var read = () => Replayer(First, Last).CaptureDailyBarsAsync(bars.Length + 1);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*bar_daily_2026-03-02.jsonl*line 25*");
    }

    [Fact]
    public async Task MoreBarsThanTheLimit_ReportsTheLimit()
    {
        await WriteBarsAsync();
        var count = (await ReadAsync(Replayer(First, Last))).Count;

        (await Replayer(First, Last).CaptureDailyBarsAsync(count - 1)).Should().Be(((DailyBarCapture?)null, true));
        (await Replayer(First, Last).CaptureDailyBarsAsync(count)).Capture!.Count.Should().Be(count);
    }

    [Fact]
    public async Task MalformedRecordOutsideTheWindow_StillFails()
    {
        await WriteBarsAsync();
        await File.AppendAllTextAsync(Path.Combine(_root, "AAA", "HistoricalBar", "bar_daily.jsonl"),
            "{\"timestamp\":\"2020-01-02T15:00:00Z\",\"symbol\":\"AAA\"}\n");

        var act = () => Replayer(First, Last).CaptureDailyBarsAsync(10_000);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*bar_daily.jsonl*");
    }

    private JsonlReplayer Replayer(DateOnly from, DateOnly to) => new(_root, Ranks, from, to) { OrderByReceipt = true };

    /// <summary>Out-of-order rows, equal instants, a second source, a compressed file, bare bars and weekly bars.</summary>
    private async Task WriteBarsAsync()
    {
        var random = new Random(4242);
        var days = Enumerable.Range(0, 30).Select(First.AddDays).ToArray();
        await WriteAsync("AAA/HistoricalBar/bar_daily.jsonl", [.. days.OrderBy(_ => random.Next()).Select(day => Bar("AAA", day, "stooq"))]);
        await WriteAsync("AAA/HistoricalBar/bar_daily_second.jsonl", [.. days.Take(12).Select((day, index) => Bar("AAA", day, "alpaca") with
        {
            ReceivedAtUtc = new DateTimeOffset(day.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero),
            ReceivedAtMonotonic = 100 - index
        })]);
        await WriteAsync("CCC/HistoricalBar/bar_daily.jsonl", [.. days.Select(day => Bar("CCC", day, "stooq"))]);
        await WriteAsync("ZZZ/HistoricalBar/bar_daily.jsonl", [.. days.Select(day => Bar("ZZZ", day, "stooq"))]);
        await WriteAsync($"BBB/HistoricalBar/{BackfillBarFiles.Prefix(Infrastructure.Adapters.Core.DataGranularity.Weekly)}.jsonl",
            [.. days.Where((_, index) => index % 7 == 0).Select(day => Bar("BBB", day, "stooq"))]);

        Directory.CreateDirectory(Path.Combine(_root, "BBB", "HistoricalBar"));
        await using (var gzip = new GZipStream(File.Create(Path.Combine(_root, "BBB", "HistoricalBar", "bar_daily.jsonl.gz")), CompressionLevel.Fastest))
        await using (var writer = new StreamWriter(gzip))
        {
            foreach (var day in days)
                await writer.WriteLineAsync(Serialize(Bar("BBB", day, "stooq")));
        }

        await File.WriteAllLinesAsync(Path.Combine(_root, "CCC", "HistoricalBar", "bar_daily_retired.jsonl"),
            days.Take(5).Select(day => JsonSerializer.Serialize((HistoricalBar)Bar("CCC", day, "yahoo").Payload, MarketDataJsonContext.Default.HistoricalBar)));
    }

    private async Task WriteAsync(string relativePath, params MarketEvent[] events)
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path, events.Select(Serialize));
    }

    private static string Serialize(MarketEvent evt) => JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions);

    private static MarketEvent Bar(string symbol, DateOnly day, string source)
    {
        var close = 100.10m + day.DayNumber % 7;
        var bar = new HistoricalBar(symbol, day, close, close + 1.00m, close - 1m, close, 1_000, source, day.DayNumber, PriceBasis: HistoricalPriceBasis.Raw);
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber);
    }

    private static MarketEvent Trade(string symbol, DateOnly day)
    {
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero);
        return MarketEvent.Trade(at, symbol, new Trade(at, symbol, 100m, 10, AggressorSide.Buy, 1), "stooq");
    }

    private static async Task<List<MarketEvent>> ReadAsync(JsonlReplayer replayer)
    {
        var events = new List<MarketEvent>();
        await foreach (var evt in replayer.ReadEventsAsync())
            events.Add(evt);
        return events;
    }
}
