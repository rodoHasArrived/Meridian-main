using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;
using Meridian.Testing;

namespace Meridian.Tests.Storage;

public sealed class JsonlBackfillBarWriterTests
{
    [Theory]
    [InlineData(DataGranularity.Daily, "daily")]
    [InlineData(DataGranularity.Hour1, "hourly")]
    [InlineData(DataGranularity.Minute5, "5min")]
    [InlineData(DataGranularity.Hour4, "4hour")]
    [InlineData(DataGranularity.Weekly, "weekly")]
    [InlineData(DataGranularity.Monthly, "monthly")]
    public async Task WriteAsync_PreservesPartitionAndAppendsSerializedBars(DataGranularity granularity, string prefix)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_PreservesPartitionAndAppendsSerializedBars));
        var receivedAt = new DateTimeOffset(2026, 7, 2, 1, 0, 0, TimeSpan.Zero);
        IBackfillBarWriter writer = new JsonlBackfillBarWriter(artifacts.RootPath, new FixedClock(receivedAt));
        var first = new HistoricalBar("SPY", new DateOnly(2026, 7, 1), 100, 105, 99, 103, 500, "alpaca", 1);
        var second = new HistoricalBar("SPY", first.SessionDate, 103, 106, 102, 104, 600, "alpaca", 2);

        var path = await writer.WriteAsync(granularity, [first], "composite");
        var appendedPath = await writer.WriteAsync(granularity, [second], "composite");

        Assert.Equal(Path.Combine(artifacts.RootPath, "SPY", "HistoricalBar", $"bar_{prefix}_2026-07-01.jsonl"), path);
        Assert.Equal(path, appendedPath);
        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(2, lines.Length);
        Assert.Equal(
            MarketEvent.HistoricalBar(first.ToTimestampUtc(), "SPY", first, "alpaca", 1) with { ReceivedAtUtc = receivedAt },
            JsonSerializer.Deserialize(lines[0], MarketDataJsonContext.Default.MarketEvent));
        Assert.Equal(
            MarketEvent.HistoricalBar(second.ToTimestampUtc(), "SPY", second, "alpaca", 2) with { ReceivedAtUtc = receivedAt },
            JsonSerializer.Deserialize(lines[1], MarketDataJsonContext.Default.MarketEvent));
    }

    [Fact]
    public async Task WriteAsync_UnknownGranularity_ThrowsInsteadOfWritingADailyFile()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_UnknownGranularity_ThrowsInsteadOfWritingADailyFile));
        IBackfillBarWriter writer = new JsonlBackfillBarWriter(artifacts.RootPath);
        var bar = new HistoricalBar("SPY", new DateOnly(2026, 7, 1), 100, 105, 99, 103, 500);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            writer.WriteAsync((DataGranularity)byte.MaxValue, [bar], "stooq"));

        Assert.Empty(Directory.EnumerateFiles(artifacts.RootPath, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WriteAsync_CancelledBatch_DoesNotChangeCommittedFile()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_CancelledBatch_DoesNotChangeCommittedFile));
        IBackfillBarWriter writer = new JsonlBackfillBarWriter(artifacts.RootPath);
        var bar = new HistoricalBar("SPY", new DateOnly(2026, 7, 1), 100, 105, 99, 103, 500);
        var path = await writer.WriteAsync(DataGranularity.Daily, [bar], "stooq");
        var committed = await File.ReadAllBytesAsync(path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            writer.WriteAsync(DataGranularity.Daily, [bar], "stooq", cancellation.Token));

        Assert.Equal(committed, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task WriteAsync_AfterCompression_ExtendsTheArchiveAndKeepsBothVersions()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_AfterCompression_ExtendsTheArchiveAndKeepsBothVersions));
        var root = artifacts.RootPath;
        await WriteAsync(root, 1, Bar("AAPL", 185m));
        await WriteAsync(root, 1, Bar("MSFT", 370m));
        var compressed = await new FileMaintenanceService(new StorageOptions { RootPath = root })
            .CompressAsync(new FileCompressionOptions(BackupBeforeCompression: false, Paths: [root]));
        Assert.Equal(2, compressed.FilesCompressed);

        var path = await WriteAsync(root, 2, Bar("AAPL", 185.5m));

        Assert.EndsWith(".jsonl.gz", path, StringComparison.Ordinal);
        Assert.False(File.Exists(path[..^3]), "a plain copy beside the archive stops every replay of the root");
        Assert.True(await AtomicFileWriter.VerifyChecksumAsync(path));
        var stored = await ReadAsync(root);
        Assert.Equal([185m, 185.5m, 370m], stored.Select(Close).Order());
        Assert.Equal([185.5m, 370m], HistoricalBarVersions.Select(stored).Select(Close).Order());
    }

    [Fact]
    public async Task WriteAsync_RepeatedValuesAreSkipped_ButAReturnToOlderValuesIsKept()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_RepeatedValuesAreSkipped_ButAReturnToOlderValuesIsKept));
        var root = artifacts.RootPath;
        await WriteAsync(root, 1, Bar("AAPL", 185m));
        await WriteAsync(root, 2, Bar("AAPL", 185m));
        Assert.Single(await ReadAsync(root));

        await WriteAsync(root, 3, Bar("AAPL", 186m));
        await WriteAsync(root, 4, Bar("AAPL", 185m));
        await WriteAsync(root, 5, Bar("AAPL", 185m, source: "tiingo"));

        var stored = await ReadAsync(root);
        Assert.Equal([185m, 186m, 185m, 185m], stored.Select(Close));
        Assert.Equal(["stooq", "stooq", "tiingo"], HistoricalBarVersions.Select(stored).Select(item => item.Source).Order());
        Assert.All(HistoricalBarVersions.Select(stored), item => Assert.Equal(185m, Close(item)));
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw, true)]
    [InlineData(HistoricalPriceBasis.FullyAdjusted, false)]
    public async Task ExactVolume_IsANewVersionOfABarStoredWithoutIt(HistoricalPriceBasis basis, bool chosen)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExactVolume_IsANewVersionOfABarStoredWithoutIt));
        var root = artifacts.RootPath;
        var exact = Bar("NVDA", 100m, basis, "tiingo") with { ExactVolume = 100.5m };
        await WriteAsync(root, 1, Bar("NVDA", 100m, basis, "tiingo"));
        await WriteAsync(root, 2, exact);
        await WriteAsync(root, 3, exact);

        var stored = await ReadAsync(root);

        Assert.Equal([null, 100.5m], stored.Select(item => ((HistoricalBar)item.Payload).ExactVolume));
        // As for any restated value: an adjusted bar is replaced only by a download of its whole series.
        var selected = (HistoricalBar)Assert.Single(HistoricalBarVersions.Select(stored)).Payload;
        Assert.Equal(chosen ? 100.5m : 100m, selected.Quantity);

        if (basis != HistoricalPriceBasis.Raw)
        {
            await new SeriesDownloads(root).RecordAsync("job", exact.SessionDate, new DateOnly(2026, 7, 2), Downloaded.AddHours(4), [Event(4, exact)]);
            var replaced = await HistoricalBarVersions.SelectAsync(stored, new SeriesDownloads(root));
            Assert.Equal(100.5m, ((HistoricalBar)Assert.Single(replaced).Payload).Quantity);
        }
    }

    [Fact]
    public async Task WriteAsync_IntradayBarsOfOneSessionAreNotVersions()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_IntradayBarsOfOneSessionAreNotVersions));
        var writer = new JsonlBackfillBarWriter(artifacts.RootPath);
        await writer.WriteAsync(DataGranularity.Minute5, [Bar("AAPL", 185m)], "stooq");

        var path = await writer.WriteAsync(DataGranularity.Minute5, [Bar("AAPL", 185m)], "stooq");

        Assert.Equal(2, File.ReadAllLines(path).Length);
    }

    [Fact]
    public async Task WriteAsync_ConcurrentDownloadsOfOneBar_StoreItOnce()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_ConcurrentDownloadsOfOneBar_StoreItOnce));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(hour => WriteAsync(artifacts.RootPath, hour, Bar("AAPL", 185m))));

        Assert.Single(await ReadAsync(artifacts.RootPath));
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw, 186)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted, 185)]
    [InlineData(HistoricalPriceBasis.FullyAdjusted, 185)]
    [InlineData(HistoricalPriceBasis.Unknown, 185)]
    public void Select_UsesTheLatestRawBar_AndTheOriginalOfAnyOtherBasis(HistoricalPriceBasis basis, int expected)
    {
        MarketEvent[] stored = [Event(2, Bar("AAPL", 186m, basis)), Event(1, Bar("AAPL", 185m, basis))];

        Assert.Equal(expected, Close(Assert.Single(HistoricalBarVersions.Select(stored))));
    }

    [Fact]
    public void Select_BarsWithoutAReceiptTimeAreOldest_AndUndecidedAmongThemselves()
    {
        var old = Event(null, Bar("AAPL", 185m));
        var otherOld = Event(null, Bar("AAPL", 187m));

        Assert.Equal([185m, 187m], HistoricalBarVersions.Select([old, otherOld]).Select(Close));
        Assert.Equal(186m, Close(Assert.Single(HistoricalBarVersions.Select([old, otherOld, Event(1, Bar("AAPL", 186m))]))));
    }

    [Fact]
    public async Task SeriesDownloads_CountOnlyWhenTheirRequestsCoverTheSeriesToTheDayTheyRan()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_CountOnlyWhenTheirRequestsCoverTheSeriesToTheDayTheyRan));
        var today = DateOnly.FromDateTime(Downloaded.UtcDateTime);
        var original = Event(1, Bar("AAPL", 185m, HistoricalPriceBasis.SplitAdjusted));
        var restated = Event(2, Bar("AAPL", 92.5m, HistoricalPriceBasis.SplitAdjusted));
        async Task<decimal[]> ChosenAsync() => [.. (await HistoricalBarVersions.SelectAsync(
            [original, restated], new SeriesDownloads(artifacts.RootPath))).Select(Close)];
        Task RecordAsync(string id, DateOnly from, DateOnly to, int hour, params MarketEvent[] bars) =>
            new SeriesDownloads(artifacts.RootPath).RecordAsync(id, from, to, Downloaded.AddHours(hour), bars);

        await RecordAsync("stops-early", new DateOnly(2024, 1, 1), new DateOnly(2024, 6, 28), 3, restated);
        Assert.Equal([185m], await ChosenAsync());

        // A request in the middle failed, so months of the series were never fetched.
        await RecordAsync("has-a-hole", new DateOnly(2024, 1, 1), new DateOnly(2024, 6, 28), 3, restated);
        await RecordAsync("has-a-hole", new DateOnly(2025, 1, 2), today, 3, Event(3, LaterBar()));
        Assert.Equal([185m], await ChosenAsync());

        // The second request starts after a weekend.
        await RecordAsync("whole", new DateOnly(2024, 1, 1), new DateOnly(2024, 6, 28), 3, restated);
        await RecordAsync("whole", new DateOnly(2024, 7, 1), today, 4, Event(4, LaterBar()));
        Assert.Equal([92.5m], await ChosenAsync());

        // A session the source no longer returns is on the old scale, so it cannot stay in the series.
        await RecordAsync("without-it", new DateOnly(2024, 1, 1), today, 5, Event(5, LaterBar()));
        Assert.Empty(await ChosenAsync());

        static HistoricalBar LaterBar() => new("AAPL", new DateOnly(2025, 6, 2), 100m, 100m, 100m, 100m, 100, "stooq",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted);
    }

    [Fact]
    public async Task SeriesDownloads_AreNotRecordedForAsTradedBars()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_AreNotRecordedForAsTradedBars));

        await new JsonlBackfillBarWriter(artifacts.RootPath).RecordDownloadAsync(
            "job", new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 5), [Bar("AAPL", 185m)], "stooq");

        Assert.Empty(Directory.EnumerateFiles(artifacts.RootPath, "*", SearchOption.AllDirectories));
    }

    private static readonly DateTimeOffset Downloaded = new(2026, 7, 2, 0, 0, 0, TimeSpan.Zero);

    private static decimal Close(MarketEvent item) => ((HistoricalBar)item.Payload).Close;

    private static HistoricalBar Bar(string symbol, decimal close, HistoricalPriceBasis basis = HistoricalPriceBasis.Raw, string source = "stooq")
        => new(symbol, new DateOnly(2024, 1, 2), close, close, close, close, 100, source, PriceBasis: basis);

    private static MarketEvent Event(int? hour, HistoricalBar bar)
        => MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source)
            with
        { ReceivedAtUtc = hour is { } value ? Downloaded.AddHours(value) : default };

    private static Task<string> WriteAsync(string root, int hour, HistoricalBar bar)
        => new JsonlBackfillBarWriter(root, new FixedClock(Downloaded.AddHours(hour))).WriteAsync(DataGranularity.Daily, [bar], bar.Source);

    private static async Task<List<MarketEvent>> ReadAsync(string root)
    {
        var events = new List<MarketEvent>();
        await foreach (var item in new JsonlReplayer(root).ReadEventsAsync())
            events.Add(item);
        return events;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
