using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Tests.Infrastructure;

namespace Meridian.Tests.Storage;

public sealed class HistoricalBarStoragePrecisionTests : TempDirectoryAsyncTestBase
{
    private static readonly DateOnly Day = new(2026, 11, 20);

    [Fact]
    public async Task Wal_ReopensUncommittedBarsWithTheOriginalPayloadAndChecksum()
    {
        var events = new[] { Event(1, 100m), Event(2, 1e20m), Event(3, 101m) };
        var options = new WalOptions { SyncMode = WalSyncMode.EveryWrite, CorruptionMode = WalCorruptionMode.Halt };
        var lines = new List<string>();
        await using (var wal = new WriteAheadLog(TestDataRoot, options))
        {
            await wal.InitializeAsync();
            foreach (var item in events)
                lines.Add((await wal.AppendAsync(item, "HistoricalBar")).Payload);
        }

        lines[0].Should().Be(JsonSerializer.Serialize(events[0], MarketDataJsonContext.Default.MarketEvent));
        lines[1].Should().NotContain("notional");
        await using var restarted = new WriteAheadLog(TestDataRoot, options);
        await restarted.InitializeAsync();
        var recovered = new List<string>();
        await foreach (var record in restarted.GetUncommittedRecordsAsync())
            recovered.Add(record.Payload);
        recovered.Should().Equal(lines);
        recovered.Select(StoredMarketEventJson.Deserialize).Should().Equal(events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jsonl_OverflowBetweenOrdinaryBars_WritesOneRecordEachAndSurvivesExternalSorting(bool batch)
    {
        var options = new StorageOptions { RootPath = TestDataRoot, Compress = false };
        var events = new[] { Event(3, 101m), Event(2, 1e20m), Event(1, 100m) };
        await using (var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options),
                         batch ? JsonlBatchOptions.Default : JsonlBatchOptions.NoBatching))
        {
            foreach (var item in events)
                await sink.AppendAsync(item);
            await sink.FlushAsync();
        }

        var file = Directory.GetFiles(TestDataRoot, "*.jsonl", SearchOption.AllDirectories).Single();
        var lines = await File.ReadAllLinesAsync(file);
        lines.Should().HaveCount(3);
        lines[0].Should().Be(JsonSerializer.Serialize(events[0], MarketDataJsonContext.Default.MarketEvent));
        lines[2].Should().Be(JsonSerializer.Serialize(events[2], MarketDataJsonContext.Default.MarketEvent));
        lines.Select(StoredMarketEventJson.Deserialize).Should().Equal(events);

        var replay = new JsonlReplayer(TestDataRoot, sortRunRecordLimit: 1, maxMergeReaders: 2);
        var recovered = new List<MarketEvent>();
        await foreach (var item in replay.ReadEventsAsync())
            recovered.Add(item);
        // Identical timestamps retain the original file and line order across runs.
        recovered.Select(item => item.Sequence).Should().Equal(3L, 2L, 1L);
        recovered.Should().Equal(events);
    }

    [Fact]
    public async Task Backfill_RetainsFractionWhenCalculatedNotionalOverflowsAndRetryMatches()
    {
        var bar = (HistoricalBar)Event(2, 1e20m).Payload;
        var writer = new JsonlBackfillBarWriter(TestDataRoot);
        var path = await writer.WriteAsync(DataGranularity.Daily, [bar], "fixture");
        await writer.WriteAsync(DataGranularity.Daily, [bar], "fixture");
        var record = (await File.ReadAllLinesAsync(path)).Should().ContainSingle().Which;
        StoredMarketEventJson.Deserialize(record)!.Payload.Should().Be(bar);
    }

    private static MarketEvent Event(int sequence, decimal price)
    {
        var bar = new HistoricalBar("SPY", Day, price, price, price, price, 1_000_000_000, "fixture", sequence)
        {
            ExactVolume = 1_000_000_000.5m
        };
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, sequence);
    }
}
