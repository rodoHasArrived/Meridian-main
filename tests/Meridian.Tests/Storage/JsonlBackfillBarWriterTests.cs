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
    public async Task WriteAsync_ChangedMeasurementsAreRevisionsOfOneSession_IncludingAReturnToEarlierValues()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WriteAsync_ChangedMeasurementsAreRevisionsOfOneSession_IncludingAReturnToEarlierValues));
        var root = artifacts.RootPath;
        var original = Bar("AAPL", 25m, source: "polygon");
        var window = new HistoricalAggregateWindow(original.ToTimestampUtc(), "1day", TimeSpan.FromDays(1), "daily", false)
        { TradeCount = 10, Vwap = 25m };
        original = original with { AggregateWindow = window };
        var revised = original with { AggregateWindow = window with { TradeCount = 11 } };
        var other = revised with { AggregateWindow = revised.AggregateWindow! with { Vwap = 25.01m } };
        await WriteAsync(root, 1, original);
        await WriteAsync(root, 2, revised);
        await WriteAsync(root, 3, other);
        await WriteAsync(root, 4, other);
        var stored = await ReadAsync(root);
        Assert.Equal(3, stored.Count);
        Assert.Equal(other, Assert.Single(HistoricalBarVersions.Select(stored)).Payload);

        await WriteAsync(root, 5, original);
        var all = await ReadAsync(root);
        Assert.Equal(4, all.Count);
        Assert.Equal([original, original], HistoricalBarVersions.Select(all).Select(item => (HistoricalBar)item.Payload));
        Assert.Equal(other, Assert.Single(HistoricalBarVersions.Select(stored)).Payload);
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
    public async Task SeriesDownloads_RestatementRequiresEverySessionOfOneFeed_AndRespectsTheCutoff()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_RestatementRequiresEverySessionOfOneFeed_AndRespectsTheCutoff));
        var root = artifacts.RootPath;
        var start = new DateOnly(2024, 1, 2);
        var end = DateOnly.FromDateTime(Downloaded.UtcDateTime);
        MarketEvent Daily(int hour, DateOnly day, string? feed, decimal price)
        {
            var bar = new HistoricalBar("AAPL", day, price, price, price, price, 100, "alpaca", PriceBasis: HistoricalPriceBasis.SplitAdjusted);
            if (feed is not null)
                bar = bar with
                {
                    AggregateWindow = new(bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false)
                    { Feed = feed, TradeCount = hour, Vwap = price }
                };
            return Event(hour, bar);
        }

        var older = Daily(1, start, "iex", 110m);
        var later = Daily(1, end, "iex", 120m);
        var legacy = Daily(1, start, null, 111m);
        var sip = Daily(1, start, "sip", 112m);
        var partial = Daily(2, end, "iex", 60m);
        var split = Daily(3, start, "iex", 55m);
        var refreshed = Daily(3, end, "iex", 60m);
        var downloads = new SeriesDownloads(root);
        await downloads.RecordAsync("partial", end, end, Downloaded.AddHours(2), [partial]);
        await downloads.RecordAsync("full", start, end, Downloaded.AddHours(3), [split, refreshed]);
        MarketEvent[] first = [older, later, legacy, sip, partial];
        var asOf = new SeriesDownloads(root, Downloaded.AddHours(2));
        Assert.Equal([older, later, legacy, sip], await HistoricalBarVersions.SelectAsync(first, asOf));
        Assert.Equal([legacy, sip, split, refreshed], await HistoricalBarVersions.SelectAsync([.. first, split, refreshed], downloads));
    }

    [Fact]
    public async Task SeriesDownloads_DailyRestatementCannotReplaceIntradayWindows()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_DailyRestatementCannotReplaceIntradayWindows));
        var downloads = new SeriesDownloads(artifacts.RootPath);
        var original = Bar("AAPL", 100m, HistoricalPriceBasis.SplitAdjusted, "polygon");
        var minute = new HistoricalAggregateWindow(original.ToTimestampUtc().AddHours(15), "1min", TimeSpan.FromMinutes(1), "regular", false)
        { TradeCount = 1 };
        var first = Event(1, original with { AggregateWindow = minute });
        var second = Event(1, original with { AggregateWindow = minute with { StartUtc = minute.StartUtc.AddMinutes(1) } });
        var daily = Event(2, Bar("AAPL", 99m, HistoricalPriceBasis.SplitAdjusted, "polygon"));
        await downloads.RecordAsync("daily", original.SessionDate, DateOnly.FromDateTime(Downloaded.UtcDateTime), Downloaded.AddHours(2), [daily]);
        Assert.Equal([first, second, daily], await HistoricalBarVersions.SelectAsync([first, second, daily], downloads));
    }

    [Fact]
    public async Task SeriesDownloads_APartitionFromAnotherProviderCannotEstablishAWholeSeries()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_APartitionFromAnotherProviderCannotEstablishAWholeSeries));
        var today = DateOnly.FromDateTime(Downloaded.UtcDateTime);
        var first = Event(1, Bar("AAPL", 100m, HistoricalPriceBasis.SplitAdjusted, "alpaca"));
        var alternate = Event(2, Bar("AAPL", 50m, HistoricalPriceBasis.SplitAdjusted, "polygon"));
        var next = Event(2, new HistoricalBar("AAPL", today, 51m, 51m, 51m, 51m, 100, "alpaca",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        var downloads = new SeriesDownloads(artifacts.RootPath);
        await downloads.RecordAsync("mixed", new DateOnly(2024, 1, 2), today, Downloaded.AddHours(2), [alternate, next]);
        Assert.Equal([first, alternate, next], await HistoricalBarVersions.SelectAsync([first, alternate, next], downloads));
    }

    [Fact]
    public async Task SeriesDownloads_AnotherFeedBetweenWorkerRequestsCannotBeBridgedAsAHoliday()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_AnotherFeedBetweenWorkerRequestsCannotBeBridgedAsAHoliday));
        var downloads = new SeriesDownloads(artifacts.RootPath);
        var monday = new DateOnly(2026, 6, 29);
        MarketEvent Day(int offset, string feed, decimal close, int hour)
        {
            var bar = new HistoricalBar("AAPL", monday.AddDays(offset), close, close, close, close, 100, "alpaca",
                PriceBasis: HistoricalPriceBasis.SplitAdjusted);
            return Event(hour, bar with { AggregateWindow = new(bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false) { Feed = feed } });
        }
        MarketEvent[] original = [Day(0, "iex", 100m, 1), Day(1, "iex", 101m, 1), Day(2, "iex", 102m, 1)];
        MarketEvent[] parts = [Day(0, "iex", 50m, 2), Day(1, "sip", 50.5m, 3), Day(2, "iex", 51m, 4)];
        for (var i = 0; i < parts.Length; i++)
            await downloads.RecordAsync("worker", monday.AddDays(i), monday.AddDays(i), Downloaded.AddHours(i + 2), [parts[i]]);
        var chosen = await HistoricalBarVersions.SelectAsync([.. original, .. parts], downloads);
        Assert.Equal([.. original, parts[1]], chosen);
    }

    [Fact]
    public async Task SeriesDownloads_EasternSessionCanFinishAfterUtcMidnightWithoutMixingAdjustedScales()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_EasternSessionCanFinishAfterUtcMidnightWithoutMixingAdjustedScales));
        var monday = new DateOnly(2026, 12, 21);
        var received = new DateTimeOffset(2026, 12, 24, 0, 30, 0, TimeSpan.Zero);
        MarketEvent Day(int offset, decimal price, int daysAgo)
        {
            var bar = new HistoricalBar("SPY", monday.AddDays(offset), price, price, price, price, 100, "alpaca",
                PriceBasis: HistoricalPriceBasis.SplitAdjusted);
            return Event(null, bar) with { ReceivedAtUtc = received.AddDays(-daysAgo) };
        }
        MarketEvent[] original = [Day(0, 100m, 1), Day(1, 104m, 1)];
        MarketEvent[] refreshed = [Day(0, 50m, 0), Day(1, 52m, 0), Day(2, 53m, 0)];
        var downloads = new SeriesDownloads(artifacts.RootPath);
        await downloads.RecordAsync("refresh", monday, monday.AddDays(2), received, refreshed);
        var chosen = await HistoricalBarVersions.SelectAsync([.. original, .. refreshed], downloads);
        Assert.Equal([50m, 52m, 53m], chosen.Select(Close).ToArray());
    }

    [Fact]
    public async Task SeriesDownloads_IncompletePartBlocksOnlyItsOwnJobEvenWhenTheNextPartOverlaps()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_IncompletePartBlocksOnlyItsOwnJobEvenWhenTheNextPartOverlaps));
        var first = new DateOnly(2024, 1, 2);
        var end = DateOnly.FromDateTime(Downloaded.UtcDateTime);
        var original = Event(1, Bar("AAPL", 100m, HistoricalPriceBasis.SplitAdjusted));
        var restated = Event(2, Bar("AAPL", 50m, HistoricalPriceBasis.SplitAdjusted));
        var writer = new JsonlBackfillBarWriter(artifacts.RootPath, new FixedClock(Downloaded.AddMinutes(90)));
        await writer.RecordIncompleteDownloadAsync("failed", "aapl", first, first.AddDays(1),
            Downloaded.AddMinutes(75), [], "stooq");
        var downloads = new SeriesDownloads(artifacts.RootPath);
        await downloads.RecordAsync("failed", first, end, Downloaded.AddHours(2), [restated]);
        Assert.Equal([original], await HistoricalBarVersions.SelectAsync([original, restated], downloads));

        await downloads.RecordAsync("independent", first, end, Downloaded.AddHours(3), [restated]);
        Assert.Equal([restated], await HistoricalBarVersions.SelectAsync([original, restated], new SeriesDownloads(artifacts.RootPath)));
    }

    [Fact]
    public async Task SeriesDownloads_RestrictsNewAdjustedSessionsAfterAnIncompleteRepricingUntilAFreshDownload()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_RestrictsNewAdjustedSessionsAfterAnIncompleteRepricingUntilAFreshDownload));
        var first = new DateOnly(2026, 6, 29);
        MarketEvent Day(int offset, decimal price, int receipt, string symbol = "AAPL") =>
            Event(receipt, new HistoricalBar(symbol, first.AddDays(offset), price, price, price, price, 100, "stooq",
                PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        MarketEvent[] original = [Day(0, 100m, 1), Day(1, 102m, 1)];
        var changed = Day(0, 50m, 2);
        var added = Day(2, 52m, 2);
        var other = Day(2, 80m, 2, "MSFT");
        MarketEvent[] input = [added, .. original, changed, other];
        var downloads = new SeriesDownloads(artifacts.RootPath);
        await new JsonlBackfillBarWriter(artifacts.RootPath, new FixedClock(Downloaded.AddHours(2)))
            .RecordIncompleteDownloadAsync("partial", "AAPL", first, first.AddDays(2), Downloaded.AddMinutes(90),
                [(HistoricalBar)changed.Payload, (HistoricalBar)added.Payload], "stooq");
        Assert.Equal([.. original, other], await HistoricalBarVersions.SelectAsync(input, downloads));
        Assert.Equal([.. original, other], HistoricalBarVersions.Select(input));

        // Starting on Tuesday excludes the earlier session with conflicting prices.
        var shorter = new SeriesDownloads(artifacts.RootPath);
        Assert.Equal([original[1]], await HistoricalBarVersions.SelectAsync([original[1], added], shorter));
        var snapshot = await shorter.SnapshotAsync(["AAPL"], first.AddDays(1), first.AddDays(2), default);
        var sealedReader = new SeriesDownloads(artifacts.RootPath, Downloaded.AddHours(2), snapshot);
        Assert.Equal([original[1]], await HistoricalBarVersions.SelectAsync([added, original[1]], sealedReader));

        // Backtests consume independent chronological windows with one shared receipt cutoff.
        Assert.Equal([original[0]], await HistoricalBarVersions.SelectAsync([original[0], changed], downloads, first, null));
        Assert.Equal([original[1]], await HistoricalBarVersions.SelectAsync([original[1]], downloads, first, null));
        Assert.Equal([other], await HistoricalBarVersions.SelectAsync([added, other], downloads, first, null));

        var missing = Day(1, 51m, 3);
        var received = Downloaded.AddHours(3);
        await downloads.RecordAsync("complete", first, DateOnly.FromDateTime(received.UtcDateTime), received, [changed, missing, added]);
        var projected = await HistoricalBarVersions.SelectAsync([.. original, changed, missing, added], new SeriesDownloads(artifacts.RootPath));
        Assert.Equal([50m, 51m, 52m], projected.Select(Close).ToArray());
        var earlier = new SeriesDownloads(artifacts.RootPath, Downloaded.AddHours(2));
        Assert.Equal([.. original, other], await HistoricalBarVersions.SelectAsync(input, earlier));
        Assert.Equal([original[1]], await HistoricalBarVersions.SelectAsync([original[1], added], sealedReader));
    }

    [Fact]
    public async Task SeriesDownloads_EarlierWorkerCannotSupplyAnUnverifiedPriceToANarrowReplay()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_EarlierWorkerCannotSupplyAnUnverifiedPriceToANarrowReplay));
        var root = artifacts.RootPath;
        var monday = new DateOnly(2026, 6, 29);
        var tuesday = monday.AddDays(1);
        var wednesday = monday.AddDays(2);
        MarketEvent Day(DateOnly date, decimal price, int hour) => Event(hour,
            new HistoricalBar("AAPL", date, price, price, price, price, 100, "alpaca", PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        var previous = Day(tuesday, 102, 1);
        var next = Day(wednesday, 52, 2);
        var downloads = new SeriesDownloads(root);
        await downloads.RecordAsync("job", tuesday, wednesday, Downloaded.AddHours(2), [previous, next]);
        await downloads.RecordIncompleteAsync("job", "AAPL", monday, monday,
            Downloaded.AddMinutes(90), Downloaded.AddHours(3), [Day(monday, 50, 3)]);

        // The earlier observation of the same Tuesday values predates the job.
        var parts = await downloads.SnapshotAsync(["AAPL"], tuesday, wednesday, default);
        Assert.Equal([previous], await HistoricalBarVersions.SelectAsync([previous, next], new SeriesDownloads(root)));
        Assert.Equal([previous], await HistoricalBarVersions.SelectAsync([previous, next],
            new SeriesDownloads(root, Downloaded.AddHours(3), parts)));
        var beforeRefusal = new SeriesDownloads(root, Downloaded.AddHours(2));
        Assert.Equal([previous, next], await HistoricalBarVersions.SelectAsync([previous, next], beforeRefusal));
    }

    [Fact]
    public void AdjustedRestatements_RestrictOnlyTheReceiptsWithAConflictingPrice()
    {
        var monday = new DateOnly(2026, 6, 22);
        MarketEvent Day(int offset, decimal price, int receipt) => Event(receipt, new HistoricalBar("AAPL",
            monday.AddDays(offset), price, price, price, price, 100, "stooq", PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        var original = Day(0, 100m, 1);
        var independent = Day(2, 103m, 3);
        var last = Day(4, 105m, 5);
        MarketEvent[] input = [original, Day(0, 50m, 2), Day(1, 51m, 2), independent,
            Day(0, 25m, 4), Day(3, 26m, 4), last];

        Assert.Equal([original, independent, last], HistoricalBarVersions.Select(input));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NonCoveringRefresh_OnlyRestrictsNewSessionsFromItsOwnJob(bool retainStart, bool newSessionFirst)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(NonCoveringRefresh_OnlyRestrictsNewSessionsFromItsOwnJob));
        var monday = new DateOnly(2026, 6, 22);
        MarketEvent Day(int offset, decimal price, int receipt) => Event(receipt, new HistoricalBar("AAPL",
            monday.AddDays(offset), price, price, price, price, 100, "stooq", PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        var original = Day(0, 100m, 1);
        var tuesday = Day(1, 102m, 1);
        var changed = Day(1, 51m, newSessionFirst ? 3 : 2);
        var added = Day(2, 52m, newSessionFirst ? 2 : 3);
        var independent = Day(3, 104m, 5);
        var root = artifacts.RootPath;
        var writer = new JsonlBackfillBarWriter(root, new FixedClock(Downloaded.AddHours(4)));
        // This job fetched Tuesday and Wednesday successfully, but never requested Monday.
        foreach (var bar in new[] { changed, added }.Select(item => (HistoricalBar)item.Payload))
        {
            if (retainStart)
                await writer.RecordDownloadAsync("job", bar.SessionDate, bar.SessionDate, Downloaded.AddMinutes(90), [bar], "stooq");
            else
                await writer.RecordDownloadAsync("job", bar.SessionDate, bar.SessionDate, [bar], "stooq");
        }

        MarketEvent[] input = [original, tuesday, changed, added, independent];
        var downloads = new SeriesDownloads(root);
        var current = await HistoricalBarVersions.SelectAsync(input, downloads);
        Assert.Equal([original, tuesday, independent], current);

        var parts = await downloads.SnapshotAsync(["AAPL"], monday, monday.AddDays(3), default);
        var reader = new SeriesDownloads(root, Downloaded.AddHours(6), parts);
        var replay = new List<MarketEvent>();
        foreach (var window in input.GroupBy(item => item.Timestamp))
            replay.AddRange(await HistoricalBarVersions.SelectAsync(window.ToArray(), reader, monday, null));
        Assert.Equal(current, replay);
    }

    [Fact]
    public async Task RepeatedAdjustedPrice_OrdinaryPartialRefreshCannotSupplyANewScale() =>
        await CheckRepeatedRepricingAsync(false);

    [Fact]
    public async Task RepeatedAdjustedPrice_ExplicitlyIncompleteRefreshCannotSupplyANewScale() =>
        await CheckRepeatedRepricingAsync(true);

    private static async Task CheckRepeatedRepricingAsync(bool incomplete)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CheckRepeatedRepricingAsync));
        var root = artifacts.RootPath;
        var monday = new DateOnly(2026, 6, 22);
        HistoricalBar Day(int offset, decimal close) => new("AAPL", monday.AddDays(offset), close, close, close, close,
            100, "stooq", PriceBasis: HistoricalPriceBasis.SplitAdjusted);
        var tuesday = monday.AddDays(1);
        var wednesday = monday.AddDays(2);
        var changed = Day(1, 51m);
        var added = Day(2, 52m);
        await WriteAsync(root, 1, Day(0, 100m));
        await WriteAsync(root, 1, Day(1, 102m));
        await WriteAsync(root, 2, changed);
        var first = new JsonlBackfillBarWriter(root, new FixedClock(Downloaded.AddHours(2)));
        if (incomplete)
            await first.RecordIncompleteDownloadAsync("first", "AAPL", tuesday, tuesday, Downloaded.AddMinutes(90), [changed], "stooq");
        else
            await first.RecordDownloadAsync("first", tuesday, tuesday, Downloaded.AddMinutes(90), [changed], "stooq");

        // The second download does not write Tuesday's identical value again.
        await WriteAsync(root, 4, changed);
        await WriteAsync(root, 4, added);
        await new JsonlBackfillBarWriter(root, new FixedClock(Downloaded.AddHours(5)))
            .RecordDownloadAsync("second", tuesday, wednesday, Downloaded.AddHours(3), [changed, added], "stooq");
        await WriteAsync(root, 6, Day(3, 103m));
        var rows = await ReadAsync(root);
        Assert.Equal(5, rows.Count);
        var downloads = new SeriesDownloads(root);
        var current = await HistoricalBarVersions.SelectAsync(rows, downloads);
        Assert.Equal([100m, 102m, 103m], current.Select(Close));
        var parts = await downloads.SnapshotAsync(["AAPL"], monday, monday.AddDays(3), default);
        var reader = new SeriesDownloads(root, Downloaded.AddHours(7), parts);
        var replay = new List<MarketEvent>();
        foreach (var window in rows.GroupBy(row => row.Timestamp))
            replay.AddRange(await HistoricalBarVersions.SelectAsync(window.ToArray(), reader, monday, null));
        Assert.Equal(current, replay);
    }

    [Fact]
    public async Task OverlappingPartialDownload_CannotRemoveASessionConfirmedByAWholeDownload()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(OverlappingPartialDownload_CannotRemoveASessionConfirmedByAWholeDownload));
        var root = artifacts.RootPath;
        var tuesday = new DateOnly(2026, 6, 30);
        MarketEvent Day(int offset, decimal price, int receipt) => Event(receipt, new HistoricalBar("AAPL",
            tuesday.AddDays(offset), price, price, price, price, 100, "stooq", PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        var original = Day(0, 102m, 1);
        var repriced = Day(0, 101m, 2);
        var wednesday = Day(1, 103m, 4);
        MarketEvent[] rows = [original, repriced, wednesday];
        var downloads = new SeriesDownloads(root);
        await downloads.RecordAsync("whole", tuesday, tuesday.AddDays(2), Downloaded.AddHours(5), [original, wednesday]);
        // A partial request started earlier but completed last. Its Tuesday
        // price is unconfirmed. Wednesday is independently established.
        await downloads.RecordAsync("slow", tuesday, tuesday.AddDays(1), Downloaded.AddHours(3), Downloaded.AddHours(6),
            [repriced, wednesday]);
        var current = await HistoricalBarVersions.SelectAsync(rows, downloads);
        Assert.Equal([original, wednesday], current);

        var snapshot = await downloads.SnapshotAsync(["AAPL"], tuesday, tuesday.AddDays(2), default);
        var reader = new SeriesDownloads(root, Downloaded.AddHours(7), snapshot);
        var replay = new List<MarketEvent>();
        foreach (var window in rows.GroupBy(row => row.Timestamp))
            replay.AddRange(await HistoricalBarVersions.SelectAsync(window.ToArray(), reader, tuesday, null));
        Assert.Equal(current, replay);
    }

    [Fact]
    public async Task SeriesDownloads_AnEarlyEndingRefreshCannotDropUnrequestedLaterWeekdays()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_AnEarlyEndingRefreshCannotDropUnrequestedLaterWeekdays));
        var monday = new DateOnly(2026, 6, 29);
        MarketEvent Day(int offset, decimal close, int hour) => Event(hour, new HistoricalBar("AAPL",
            monday.AddDays(offset), close, close, close, close, 100, "alpaca", PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        var original = new[] { Day(0, 100m, 1), Day(1, 101m, 1), Day(2, 102m, 1) };
        var half = Day(0, 50m, 2);
        var downloads = new SeriesDownloads(artifacts.RootPath);
        await downloads.RecordAsync("incomplete", monday, monday, Downloaded.AddHours(3), [half]);
        Assert.Equal(original, await HistoricalBarVersions.SelectAsync([.. original, half], downloads));
        // Replay makes its choice one window at a time, before seeing Tuesday.
        Assert.Equal([original[0]], await HistoricalBarVersions.SelectAsync([original[0], half], downloads, monday, null));
        Assert.Equal([original[1]], await HistoricalBarVersions.SelectAsync([original[1]], downloads, monday, null));
    }

    [Fact]
    public async Task SeriesDownloads_TiedRefreshesMustAgree()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SeriesDownloads_TiedRefreshesMustAgree));
        var root = artifacts.RootPath;
        var a = Event(1, Bar("AAPL", 100m, HistoricalPriceBasis.FullyAdjusted));
        var b = Event(2, Bar("AAPL", 105m, HistoricalPriceBasis.FullyAdjusted));
        Task Add(string job, MarketEvent row) => new SeriesDownloads(root).RecordAsync(job,
            new DateOnly(2024, 1, 2), DateOnly.FromDateTime(Downloaded.UtcDateTime), Downloaded.AddHours(3), [row]);
        await Add("one", b);
        await Add("two", b);
        Assert.Equal(b, Assert.Single(await HistoricalBarVersions.SelectAsync([a, b], new SeriesDownloads(root))));
        await Add("three", a);
        await Assert.ThrowsAsync<InvalidDataException>(() => HistoricalBarVersions.SelectAsync([a, b], new SeriesDownloads(root)));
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
