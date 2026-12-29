using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Store;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Replay;
using Meridian.Storage.Store;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Read-side corruption disclosure for <see cref="JsonlMarketDataStore"/>: malformed JSONL lines
/// and torn compressed tails are read-time discoveries with no ingress pipeline to publish
/// through, so the store counts them (per-instance counters plus process-wide Prometheus series,
/// mirroring WAL recovery) instead of silently swallowing them. Intact events must still be
/// returned — disclosure never degrades the readable portion of the tape.
/// </summary>
public sealed class JsonlMarketDataStoreCorruptionTests : TempDirectoryTestBase
{
    [Fact]
    public async Task RangeQuery_CorruptionRemainsVisibleOnRepeatedOutOfRangeReads()
    {
        var trade = CreateTrade("AAPL", sequence: 1);
        await File.WriteAllLinesAsync(Path.Combine(TestDataRoot, "trade.jsonl"), [SerializeEvent(trade), "{"]);
        var store = new JsonlMarketDataStore(TestDataRoot);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var query = new MarketDataQuery(To: trade.Timestamp);
            await foreach (var row in store.QueryAsync(query))
                Assert.Fail($"Unexpected event at exclusive upper bound: {row.Timestamp}");
            store.MalformedLinesSkipped.Should().Be(attempt);
        }
    }

    [Fact]
    public async Task QueryAsync_MalformedLine_SkipsItReturnsIntactEventsAndCountsCorruption()
    {
        var lines = new[]
        {
            SerializeEvent(CreateTrade("AAPL", sequence: 1)),
            "{ this is not a valid market event",
            SerializeEvent(CreateTrade("AAPL", sequence: 2))
        };
        await File.WriteAllLinesAsync(Path.Combine(TestDataRoot, "AAPL_trade_data.jsonl"), lines);
        var store = new JsonlMarketDataStore(TestDataRoot);

        var events = await QueryAllAsync(store);

        events.Should().HaveCount(2, "both intact lines must still be returned");
        events.Select(e => e.Sequence).Should().BeEquivalentTo([1L, 2L]);
        store.MalformedLinesSkipped.Should().Be(1,
            "a skipped line means query results are incomplete and must be disclosed, not swallowed");
        store.TruncatedTailsDetected.Should().Be(0);
    }

    [Fact]
    public async Task QueryAsync_CleanFile_ReportsZeroCorruption()
    {
        await File.WriteAllLinesAsync(
            Path.Combine(TestDataRoot, "AAPL_trade_data.jsonl"),
            [SerializeEvent(CreateTrade("AAPL", sequence: 1))]);
        var store = new JsonlMarketDataStore(TestDataRoot);

        var events = await QueryAllAsync(store);

        events.Should().ContainSingle();
        store.MalformedLinesSkipped.Should().Be(0);
        store.TruncatedTailsDetected.Should().Be(0);
    }

    [Fact]
    public async Task QueryAsync_TruncatedCompressedTail_YieldsCompleteBlocksAndCountsTear()
    {
        // A crash mid-append can leave a torn trailing gzip member behind a complete one.
        var completeMember = GzipMember(SerializeEvent(CreateTrade("AAPL", sequence: 1)) + "\n");
        var fullSecondMember = GzipMember(SerializeEvent(CreateTrade("AAPL", sequence: 2)) + "\n");
        var tornTail = fullSecondMember[..(fullSecondMember.Length / 2)];
        await File.WriteAllBytesAsync(
            Path.Combine(TestDataRoot, "AAPL_trade_data.jsonl.gz"),
            [.. completeMember, .. tornTail]);
        var store = new JsonlMarketDataStore(TestDataRoot);

        var events = await QueryAllAsync(store);

        events.Should().ContainSingle("every complete block before the tear must still be returned")
            .Which.Sequence.Should().Be(1);
        store.TruncatedTailsDetected.Should().Be(1,
            "a torn tail means events past the tear were lost and must be disclosed, not treated as clean EOF");
    }

    [Fact]
    public async Task ReadersSideBySide_NeverMistakeEachOtherForASink()
    {
        // Closed file, no sink, last line cut short: every query must report it and strict replay must refuse it.
        var path = Path.Combine(TestDataRoot, "AAPL_trade_data.jsonl");
        await File.WriteAllTextAsync(path, SerializeEvent(CreateTrade("AAPL", sequence: 1)) + "\n" + SerializeEvent(CreateTrade("AAPL", sequence: 2))[..40]);
        // A sink wrote it once, so its lock file exists.
        await (await JsonlWriterLock.AcquireSharedAsync(path, TimeSpan.FromSeconds(5), CancellationToken.None)).DisposeAsync();
        var store = new JsonlMarketDataStore(TestDataRoot);
        const int readers = 8, reads = 300;
        var completedReplays = 0;
        var queries = Enumerable.Range(0, readers).Select(_ => Task.Run(async () =>
        {
            for (var read = 0; read < reads;)
            {
                try
                {
                    (await QueryAllAsync(store)).Should().ContainSingle();
                    read++;
                }
                catch (IOException)
                {
                    // Not read at all: the replay below leases a closed file for itself while it opens it.
                }
            }
        })).ToArray();
        var replaying = Task.Run(async () =>
        {
            while (!queries.All(static query => query.IsCompleted))
            {
                try
                {
                    await foreach (var _ in new JsonlReplayer(TestDataRoot).ReadEventsAsync())
                    {
                    }
                    completedReplays++;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException)
                {
                    // Refused because a query has the file open, or because of the damage: both are honest.
                }
            }
        });
        await Task.WhenAll(queries);
        await replaying;

        store.MalformedLinesSkipped.Should().Be(readers * reads);
        completedReplays.Should().Be(0, "a damaged closed file must never replay as if it were complete");
        var alone = async () =>
        {
            await foreach (var _ in new JsonlReplayer(TestDataRoot).ReadEventsAsync())
            {
            }
        };
        await alone.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task LineCutShortInAFileUnderMaintenance_IsStillReported()
    {
        var path = Path.Combine(TestDataRoot, "AAPL_trade_data.jsonl");
        await File.WriteAllTextAsync(path, SerializeEvent(CreateTrade("AAPL", sequence: 1)) + "\n{\"cut");
        JsonlWriteFence.TryEnterExclusive(path, out var fence).Should().BeTrue();
        using var _ = fence;
        JsonlWriterLock.TryAcquireExclusive(path, out var writers).Should().BeTrue();
        await using var __ = writers;
        // Compression keeps the source open for reading, so the strict reader cannot lease it.
        await using var compressing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var store = new JsonlMarketDataStore(TestDataRoot);

        (await QueryAllAsync(store)).Should().ContainSingle();
        store.MalformedLinesSkipped.Should().Be(1);
        var replay = async () =>
        {
            await foreach (var _ in new JsonlReplayer(TestDataRoot).ReadEventsAsync())
            {
            }
        };
        await replay.Should().ThrowAsync<InvalidDataException>();
    }

    private static string SerializeEvent(MarketEvent evt)
        => JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions);

    private static byte[] GzipMember(string content)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            gzip.Write(bytes, 0, bytes.Length);
        }

        return buffer.ToArray();
    }

    private static async Task<IReadOnlyList<MarketEvent>> QueryAllAsync(JsonlMarketDataStore store)
    {
        var results = new List<MarketEvent>();
        await foreach (var evt in store.QueryAsync(new MarketDataQuery()))
        {
            results.Add(evt);
        }

        return results;
    }

    private static MarketEvent CreateTrade(string symbol, int sequence)
    {
        var timestamp = new DateTimeOffset(2026, 8, 24, 12, 0, sequence, TimeSpan.Zero);
        var trade = new Trade(
            timestamp,
            symbol,
            100m + sequence,
            100,
            AggressorSide.Buy,
            sequence);

        return MarketEvent.Trade(timestamp, symbol, trade, "TEST", sequence);
    }
}
