using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Pipeline;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

/// <summary>
/// The write-ahead log is the only committed copy of an event while a checkpoint window is open. These
/// tests stop the pipeline inside that window and require every event exactly once afterwards.
/// </summary>
public sealed class PipelineCheckpointTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 21, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-checkpoint-{Guid.NewGuid():N}");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledInsideTheWindow_RecoveryStoresEveryEventOnce(bool dataReachedTheFiles)
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        await run.PublishAsync(1, 500);
        await run.Pipeline.FlushAsync();
        await run.PublishAsync(501, 700);
        if (dataReachedTheFiles)
            await run.Sink.FlushAsync();

        var recovered = await RecoverCopyAsync(run.Root);

        recovered.Should().Equal(Enumerable.Range(1, 1200).Select(i => (long)i));
    }

    /// <summary>
    /// Recovery decides what storage already holds by event identity. A book numbered from 1 again after
    /// a reset, and identical trades in one second, used to share one, so recovery must keep them apart.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledInsideTheWindow_RecoveryKeepsRenumberedBooksAndIdenticalTrades(bool windowReachedTheFiles)
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        var committed = Books(Start).Concat(Prints(1)).ToArray();
        var firstHalf = Books(Start.AddMinutes(1)).Concat(Prints(2)).ToArray();
        var secondHalf = Books(Start.AddMinutes(2)).Concat(Prints(3)).ToArray();
        await PublishAsync(committed);
        await run.Pipeline.FlushAsync();
        await PublishAsync(firstHalf);
        await run.Sink.FlushAsync();
        await PublishAsync(secondHalf);
        if (windowReachedTheFiles)
            await run.Sink.FlushAsync();

        var copy = CopyRoot(run.Root);
        await using (await Run.StartAsync(copy, Never))
        {
        }

        Stored(copy).Should().BeEquivalentTo(committed.Concat(firstHalf).Concat(secondHalf).Select(Describe));

        async Task PublishAsync(IReadOnlyList<MarketEvent> events)
        {
            var target = run.Pipeline.ConsumedCount + events.Count;
            foreach (var evt in events)
                await run.Pipeline.PublishAsync(evt);
            await WaitUntilAsync(() => run.Pipeline.ConsumedCount >= target);
        }

        static IEnumerable<MarketEvent> Books(DateTimeOffset from) => Enumerable.Range(1, 10).Select(sequence =>
        {
            var at = from.AddMilliseconds(sequence);
            return MarketEvent.L2Snapshot(at, "BOOK", new LOBSnapshot(at, "BOOK",
                [new OrderBookLevel(OrderBookSide.Bid, 0, 100m, 5m)], [], SequenceNumber: sequence, StreamId: "IB"), "TEST");
        });

        // One whole-second time, no provider sequence, same price and size: only the arrival differs.
        static IEnumerable<MarketEvent> Prints(int batch) => Enumerable.Range(1, 5).Select(arrival => MarketEvent.Trade(Start, "PRINT",
            new Trade(Start, "PRINT", 100m, 100, AggressorSide.Unknown, 0, "IB-TBT", "NYSE") { ArrivalId = $"session-{batch}-{arrival}" }, "TEST"));

        static string Describe(MarketEvent evt) => evt.Payload is Trade trade
            ? $"trade {trade.ArrivalId}"
            : $"book {evt.Timestamp:O} {((LOBSnapshot)evt.Payload!).SequenceNumber}";

        static string[] Stored(string root) => Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories)
            .Where(file => !file.Contains("_dedup", StringComparison.Ordinal))
            .SelectMany(file => File.ReadAllLines(file))
            .Select(line => Describe(JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!))
            .ToArray();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("longer-than-file")]
    public async Task UnusableCheckpointRecord_StillStoresEveryEventOnce(string fault)
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        await run.PublishAsync(1, 200);
        await run.Pipeline.FlushAsync();
        await run.PublishAsync(201, 200);
        await run.Sink.FlushAsync();

        var recovered = await RecoverCopyAsync(run.Root, root =>
        {
            var record = Run.CheckpointPath(root);
            File.Exists(record).Should().BeTrue();
            if (fault == "missing")
                File.Delete(record);
            else if (fault == "damaged")
                File.WriteAllText(record, "{\"x\":");
            else
                File.WriteAllText(record, File.ReadAllText(record).Replace("}", "", StringComparison.Ordinal)
                    .Replace(",", "9999,", StringComparison.Ordinal) + "9999}");
        });

        recovered.Should().Equal(Enumerable.Range(1, 400).Select(i => (long)i));
    }

    [Fact]
    public async Task LastLineWithoutANewline_IsReplayedBecauseTheWriterTruncatesIt()
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never, symbols: 1);
        await run.PublishAsync(1, 50);
        await run.Sink.FlushAsync();

        var recovered = await RecoverCopyAsync(run.Root, root =>
        {
            var file = Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories).Single(f => !f.Contains("_dedup", StringComparison.Ordinal));
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite);
            stream.SetLength(stream.Length - 1);
        });

        recovered.Should().Equal(Enumerable.Range(1, 50).Select(i => (long)i));
    }

    [Fact]
    public async Task RecoveryKilledAndRepeated_StillStoresEveryEventOnce()
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        await run.PublishAsync(1, 300);
        await run.Sink.FlushAsync();

        var first = CopyRoot(run.Root);
        await using (var interrupted = await Run.StartAsync(first, Never))
        {
            await interrupted.PublishAsync(301, 100);
            var recovered = await RecoverCopyAsync(first);
            recovered.Should().Equal(Enumerable.Range(1, 400).Select(i => (long)i));
        }
    }

    [Theory]
    [InlineData(FailurePolicy.ContinueOnPartialFailure)]
    [InlineData(FailurePolicy.FailOnAnyFailure)]
    public async Task SecondSinkConfiguredAfterACrash_StoresTheWindowOnceInEachSink(FailurePolicy policy)
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        await run.PublishAsync(1, 150);
        await run.Sink.FlushAsync();
        await run.PublishAsync(151, 50);

        var copy = CopyRoot(run.Root);
        var added = new CollectingSink();
        await using (await Run.StartAsync(copy, Never, wrap: sink => new CompositeSink([sink, added], failurePolicy: policy,
            backlogDirectory: Path.Combine(copy, "_wal", "undelivered"))))
        {
        }

        ReadSequences(copy).Should().Equal(Enumerable.Range(1, 200).Select(i => (long)i));
        added.Sequences.Should().BeEquivalentTo(Enumerable.Range(1, 200).Select(i => (long)i));
    }

    [Fact]
    public async Task RowsAnotherWriterAppendedAfterTheCheckpoint_SurviveRecovery()
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never, symbols: 1);
        await run.PublishAsync(1, 20);
        await run.Pipeline.FlushAsync();
        await run.PublishAsync(21, 20);

        var recovered = await RecoverCopyAsync(run.Root, root =>
        {
            var file = Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories).Single(f => !f.Contains("_dedup", StringComparison.Ordinal));
            File.AppendAllText(file, JsonSerializer.Serialize(Trade(9_000, "SYM0"), MarketDataJsonContext.Default.MarketEvent) + "\n");
        });

        recovered.Should().Equal(Enumerable.Range(1, 40).Select(i => (long)i).Append(9_000));
    }

    [Fact]
    public async Task RepeatInsideTheOpenWindow_IsSuppressedWithoutARetry()
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        await run.PublishAsync(1, 100);
        await run.PublishAsync(1, 100);

        run.Pipeline.DeduplicatedCount.Should().Be(100);
        run.Pipeline.GetStatistics().ConsumerIterationFailures.Should().Be(0);
        await run.Pipeline.FlushAsync();
        ReadSequences(run.Root).Should().Equal(Enumerable.Range(1, 100).Select(i => (long)i));
    }

    [Fact]
    public async Task Interval_CommitsWithoutAnotherEvent()
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), TimeSpan.FromMilliseconds(50));
        await run.PublishAsync(1, 10);

        await WaitUntilAsync(() => File.Exists(Run.CheckpointPath(run.Root)));

        // Every identity is now committed, so a copy has nothing left to replay.
        var copy = CopyRoot(run.Root);
        await using var restarted = await Run.StartAsync(copy, Never);
        restarted.Pipeline.RecoveredCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Composite_PublishesImmutablePartsAndReplaysOnlyMissingRows(bool compactBeforeCrash)
    {
        var root = Path.Combine(_root, "live");
        ParquetStorageSink Parts(string directory) => new(new StorageOptions { RootPath = directory },
            new ParquetStorageOptions { BufferSize = 10, FlushInterval = Never });
        var parts = Parts(root);
        await using var run = await Run.StartAsync(root, Never, wrap: json => new CompositeSink([json, parts]));
        await run.PublishAsync(1, 300);
        run.Pipeline.GetStatistics().CheckpointPendingEvents.Should().Be(300);
        Directory.GetFiles(root, "*.parquet-part", SearchOption.AllDirectories).Should().BeEmpty();
        await run.Pipeline.FlushAsync();
        var first = Directory.GetFiles(root, "*.parquet-part", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
        first.Should().HaveCount(5);
        await run.PublishAsync(301, 200);
        await parts.FlushAsync();
        foreach (var (file, bytes) in first)
            File.ReadAllBytes(file).Should().Equal(bytes);
        Directory.GetFiles(root, "*.parquet-part", SearchOption.AllDirectories).Should().HaveCount(10);
        if (compactBeforeCrash)
            await parts.DisposeAsync();

        var copy = CopyRoot(root);
        await using (await Run.StartAsync(copy, TimeSpan.Zero, wrap: json => new CompositeSink([json, Parts(copy)])))
        {
        }
        ReadSequences(copy).Should().Equal(Enumerable.Range(1, 500).Select(i => (long)i));
        long rows = 0;
        foreach (var file in Directory.GetFiles(copy, "*.parquet*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".parquet" or ".parquet-part"))
        {
            await using var stream = File.OpenRead(file);
            await using var reader = await Parquet.ParquetReader.CreateAsync(stream);
            for (var i = 0; i < reader.RowGroupCount; i++)
            {
                using var group = reader.OpenRowGroupReader(i);
                rows += group.RowCount;
            }
        }
        rows.Should().Be(500);
    }

    [Fact]
    public async Task ManyBatches_ShareOneFlushPerFile()
    {
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never);
        await run.PublishAsync(1, 5_000);
        run.Pipeline.GetStatistics().CheckpointPendingEvents.Should().Be(5_000);
        run.Pipeline.GetStatistics().OldestPendingAge.Should().BePositive();
        await run.Pipeline.FlushAsync();
        run.Pipeline.GetStatistics().CheckpointPendingEvents.Should().Be(0);
        run.Pipeline.GetStatistics().OldestPendingAge.Should().Be(TimeSpan.Zero);

        run.Sink.GetStatistics().FsyncCount.Should().Be(5, "each of the five files is flushed once for all batches");
    }

    [Fact]
    public async Task BlockedCheckpoint_RemainsVisibleAfterLastBatchIsConsumed()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), Never,
            write: async (_, _, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            });
        await run.PublishAsync(1, 1);
        await WaitUntilAsync(() => run.Pipeline.GetStatistics().ActiveConsumers == 0);
        var flush = run.Pipeline.FlushAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var blocked = run.Pipeline.GetStatistics();
            blocked.CurrentQueueSize.Should().Be(0);
            blocked.ConsumedCount.Should().Be(1);
            blocked.ActiveConsumers.Should().Be(0);
            blocked.OldestInFlightAge.Should().BeGreaterThan(TimeSpan.Zero);
        }
        finally
        {
            release.TrySetResult();
        }

        await flush.WaitAsync(TimeSpan.FromSeconds(5));
        run.Pipeline.GetStatistics().OldestInFlightAge.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task FailingSink_StopsTheConsumerAtTheWindowLimitAndLosesNothing()
    {
        var failing = true;
        var stored = 0;
        await using var run = await Run.StartAsync(Path.Combine(_root, "live"), TimeSpan.FromMilliseconds(20),
            write: (_, events, _) =>
            {
                if (Volatile.Read(ref failing))
                    throw new IOException("disk unavailable");
                Interlocked.Add(ref stored, events.Count);
                return Task.CompletedTask;
            });
        var total = PipelineCheckpointer.MaxPendingEvents + 20_000;
        var publishing = Task.Run(async () =>
        {
            for (var i = 1; i <= total; i++)
                await run.Pipeline.PublishAsync(Trade(i, $"SYM{i % 5}"));
        });

        await WaitUntilAsync(() => run.Pipeline.ConsumedCount >= PipelineCheckpointer.MaxPendingEvents);
        await Task.Delay(300);
        run.Pipeline.ConsumedCount.Should().BeLessThan(PipelineCheckpointer.MaxPendingEvents + 1_000);
        run.Pipeline.GetStatistics().ConsumerIterationFailures.Should().BePositive();

        Volatile.Write(ref failing, false);
        await publishing;
        await run.Pipeline.FlushAsync();
        stored.Should().Be(total);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    // What a killed process leaves: the files as they are, with nothing flushed or closed on the way out.
    private string CopyRoot(string source)
    {
        var target = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file) == WriteAheadLog.OwnerLockFileName)
                continue;
            var copy = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = File.Create(copy);
            input.CopyTo(output);
        }

        // The record names files by full path; the copy lives elsewhere.
        var record = Run.CheckpointPath(target);
        if (File.Exists(record))
            File.WriteAllText(record, File.ReadAllText(record).Replace(
                JsonEncodedText.Encode(source).ToString(), JsonEncodedText.Encode(target).ToString(), StringComparison.Ordinal));
        return target;
    }

    private async Task<long[]> RecoverCopyAsync(string source, Action<string>? alter = null)
    {
        var copy = CopyRoot(source);
        alter?.Invoke(copy);
        await using (await Run.StartAsync(copy, Never))
        {
        }

        return ReadSequences(copy);
    }

    private static long[] ReadSequences(string root) =>
        Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories)
            .Where(file => !file.Contains("_dedup", StringComparison.Ordinal))
            .SelectMany(file => File.ReadAllLines(file))
            .Select(line => JsonSerializer.Deserialize(line, MarketDataJsonContext.Default.MarketEvent)!.Sequence)
            .Order()
            .ToArray();

    private static MarketEvent Trade(long sequence, string symbol)
    {
        var at = Start.AddMilliseconds(sequence);
        return MarketEvent.Trade(at, symbol, new Trade(at, symbol, 100m + sequence % 50, 10, AggressorSide.Buy, sequence, "S", "XNAS"),
            source: "TEST", seq: sequence);
    }

    private sealed class CollectingSink : IStorageSink
    {
        public List<long> Sequences { get; } = [];

        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            Sequences.Add(evt.Sequence);
            return ValueTask.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Run : IAsyncDisposable
    {
        private readonly PersistentDedupLedger _ledger;
        private readonly int _symbols;

        private Run(string root, JsonlStorageSink sink, EventPipeline pipeline, PersistentDedupLedger ledger, int symbols) =>
            (Root, Sink, Pipeline, _ledger, _symbols) = (root, sink, pipeline, ledger, symbols);

        public string Root { get; }

        public JsonlStorageSink Sink { get; }

        public EventPipeline Pipeline { get; }

        public static string CheckpointPath(string root) => Path.Combine(root, "_wal", "sink-checkpoint.json");

        public static async Task<Run> StartAsync(string root, TimeSpan interval, int symbols = 5,
            Func<string, IReadOnlyList<MarketEvent>, CancellationToken, Task>? write = null,
            Func<IStorageSink, IStorageSink>? wrap = null)
        {
            var options = new StorageOptions { RootPath = root };
            // Nothing reaches a file on its own timer, so each test decides what the crash leaves behind.
            var batching = new JsonlBatchOptions { FlushInterval = Never, BatchSize = 100_000 };
            var sink = write is null
                ? new JsonlStorageSink(options, new JsonlStoragePolicy(options), batching, null, null, CheckpointPath(root))
                : new JsonlStorageSink(options, new JsonlStoragePolicy(options), batching, write);
            var ledger = new PersistentDedupLedger(Path.Combine(root, "_dedup"));
            await ledger.InitializeAsync();
            var pipeline = new EventPipeline(wrap is null ? sink : wrap(sink), EventPipelinePolicy.DurableStreaming, enablePeriodicFlush: false,
                wal: new WriteAheadLog(Path.Combine(root, "_wal")), dedupLedger: ledger, checkpointInterval: interval);
            await pipeline.RecoverAsync();
            return new Run(root, sink, pipeline, ledger, symbols);
        }

        public async Task PublishAsync(int first, int count)
        {
            var target = Pipeline.ConsumedCount + count;
            for (var i = first; i < first + count; i++)
                await Pipeline.PublishAsync(Trade(i, $"SYM{i % _symbols}"));
            await WaitUntilAsync(() => Pipeline.ConsumedCount >= target);
        }

        public async ValueTask DisposeAsync()
        {
            await Pipeline.DisposeAsync();
            await _ledger.DisposeAsync();
        }
    }
}
