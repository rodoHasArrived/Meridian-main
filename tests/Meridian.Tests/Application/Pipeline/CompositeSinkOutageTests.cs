using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Pipeline;
using Meridian.Domain.Events;
using Meridian.ProcessTestHelper;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Columnar;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Sinks;
using Parquet;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

/// <summary>
/// The whole persistence path during a Parquet outage: the WAL is committed and truncated because
/// the other sink stored everything, and Parquet still ends up complete.
/// </summary>
public sealed class CompositeSinkOutageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-sink-outage-{Guid.NewGuid():N}");

    public CompositeSinkOutageTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParquetOutageAcrossCommitTruncationAndRestart_LosesNothing(bool acceptsAppends)
    {
        const int Count = 40;
        var storage = new StorageOptions { RootPath = Path.Combine(_root, "data") };
        var walDirectory = Path.Combine(_root, "wal");
        var dedupDirectory = Path.Combine(_root, "dedup");
        // Rotates after every record or so, which gives truncation closed segments to remove.
        WriteAheadLog OpenWal() => new(walDirectory, new WalOptions { MaxWalFileSizeBytes = 1 });

        var healthyPath = Path.Combine(_root, "healthy.txt");
        await using (var ledger = new PersistentDedupLedger(dedupDirectory))
        {
            await ledger.InitializeAsync();
            // An outage that accepts appends fails every write, the final one on disposal included.
            // Events stored there instead would be redelivered, and how many depends on when the first
            // flush runs.
            var parquet = new OutageSink(
                new ParquetStorageSink(storage, null,
                    static (_, _, _) => Task.FromException(new IOException("synthetic write outage"))),
                refusesAppends: !acceptsAppends);
            await using var pipeline = new EventPipeline(
                Create(healthyPath, parquet), EventPipelinePolicy.DurableStreaming,
                flushInterval: TimeSpan.FromMilliseconds(50), wal: OpenWal(), dedupLedger: ledger);
            await pipeline.RecoverAsync();
            for (var i = 1; i <= Count; i++)
                await pipeline.PublishAsync(CreateTrade(i));

            await WaitUntilAsync(() => pipeline.ConsumedCount == Count
                && Directory.GetFiles(walDirectory, "*.wal").Length <= 2);
        }

        (await File.ReadAllLinesAsync(healthyPath)).Should().HaveCount(Count);

        await using (var ledger = new PersistentDedupLedger(dedupDirectory))
        {
            await ledger.InitializeAsync();
            await using var pipeline = new EventPipeline(
                Create(healthyPath, new OutageSink(new ParquetStorageSink(storage), refusesAppends: false)),
                EventPipelinePolicy.DurableStreaming, wal: OpenWal(), dedupLedger: ledger);
            await pipeline.RecoverAsync();
        }

        (await File.ReadAllLinesAsync(healthyPath)).Should().HaveCount(Count, "nothing is replayed to the sink that stored it");
        (await ReadParquetSequencesAsync(storage.RootPath)).Should().BeEquivalentTo(Enumerable.Range(1, Count).Select(i => (long)i));
    }

    private CompositeSink Create(string healthyPath, IStorageSink parquet) =>
        new([new SequenceFileSink(healthyPath), parquet], maxConsecutiveFailures: 1,
            backlogDirectory: Path.Combine(_root, "backlog"));

    private static MarketEvent CreateTrade(long sequence)
    {
        var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero).AddMilliseconds(sequence);
        return MarketEvent.Trade(at, "SPY",
            new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, sequence, "TEST", "XNAS"), "TEST", sequence);
    }

    private static async Task<List<long>> ReadParquetSequencesAsync(string root)
    {
        var sequences = new List<long>();
        foreach (var file in Directory.GetFiles(root, "*.parquet", SearchOption.AllDirectories))
        {
            await using var stream = File.OpenRead(file);
            await using var reader = await ParquetReader.CreateAsync(stream);
            var field = reader.Schema.GetDataFields().Single(f => f.Name == "SequenceNumber");
            for (var i = 0; i < reader.RowGroupCount; i++)
            {
                using var rowGroup = reader.OpenRowGroupReader(i);
                sequences.AddRange((long[])(await rowGroup.ReadColumnAsync(field)).Data);
            }
        }

        return sequences;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    // Wraps Parquet in both runs: the backlog is named after the sink type.
    private sealed class OutageSink(IStorageSink inner, bool refusesAppends) : IStorageSink
    {
        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default) =>
            refusesAppends ? ValueTask.FromException(new IOException("synthetic outage")) : inner.AppendAsync(evt, ct);

        public Task FlushAsync(CancellationToken ct = default) => inner.FlushAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
