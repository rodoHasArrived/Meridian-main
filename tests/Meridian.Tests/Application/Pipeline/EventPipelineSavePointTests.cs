using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Pipeline;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

/// <summary>
/// The write-ahead log is synced for every batch; the sink sync, dedup commit and log commit are
/// grouped into save points. Events may be reported consumed only once that group succeeded.
/// </summary>
public sealed class EventPipelineSavePointTests : IDisposable
{
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-save-points-{Guid.NewGuid():N}");

    public EventPipelineSavePointTests() => Directory.CreateDirectory(_root);

    /// <summary>
    /// The regression gate for ingest throughput. Syncs are counted, not timed, so a shared CI
    /// runner cannot make this flaky. Per-batch syncing needs about one per event here.
    /// </summary>
    [Fact]
    public async Task ManySymbols_SyncEachFileOncePerSavePoint_NotOncePerBatch()
    {
        const int symbols = 200, events = 10_000;
        var options = new StorageOptions { RootPath = Path.Combine(_root, "data") };
        var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options), JsonlBatchOptions.Default);
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "dedup"));
        await ledger.InitializeAsync();
        await using var pipeline = Create(sink, Never, ledger);
        await pipeline.RecoverAsync();

        for (var i = 1; i <= events; i++)
            await pipeline.PublishAsync(Trade($"S{i % symbols:D3}", i));
        await pipeline.FlushAsync();

        // One save point; a second is allowed if the queue ran empty just before the last events.
        sink.GetStatistics().FsyncCount.Should().BeInRange(symbols, symbols * 2);
        pipeline.ConsumedCount.Should().Be(events);
    }

    [Fact]
    public async Task EventsAreNotConsumedUntilTheSavePoint_AndFlushTakesOne()
    {
        var sink = new ReplaySink();
        await using var pipeline = Create(sink, Never);
        await pipeline.RecoverAsync();

        await pipeline.PublishAsync(Trade("SPY", 1));
        await WaitUntilAsync(() => sink.Appended.Count == 1);
        await Task.Delay(100);
        pipeline.ConsumedCount.Should().Be(0);
        sink.Flushes.Should().Be(0);

        await pipeline.FlushAsync();

        pipeline.ConsumedCount.Should().Be(1);
        sink.Flushes.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task IdlePipeline_TakesTheSavePointWhenTheIntervalPasses()
    {
        var sink = new ReplaySink();
        await using var pipeline = Create(sink, TimeSpan.FromMilliseconds(50));
        await pipeline.RecoverAsync();

        await pipeline.PublishAsync(Trade("SPY", 1));

        await WaitUntilAsync(() => pipeline.ConsumedCount == 1);
        sink.Flushes.Should().Be(1);
    }

    [Fact]
    public async Task FailedSinkSync_KeepsTheLogUnacknowledged_AndRetriesWithoutAppendingAgain()
    {
        var sink = new ReplaySink { FlushFailures = 2 };
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "dedup"));
        await ledger.InitializeAsync();
        await using var pipeline = Create(sink, TimeSpan.FromMilliseconds(20), ledger);
        await pipeline.RecoverAsync();

        await pipeline.PublishAsync(Trade("SPY", 1));
        await WaitUntilAsync(() => pipeline.GetStatistics().ConsumerIterationFailures >= 1);
        pipeline.ConsumedCount.Should().Be(0);
        (await CommitsInLogAsync()).Should().Be(0);

        await WaitUntilAsync(() => pipeline.ConsumedCount == 1);
        sink.Appended.Should().HaveCount(1);
        (await CommitsInLogAsync()).Should().Be(1);
    }

    [Fact]
    public async Task EventsKeepFlowing_WhileASavePointSyncsTheSink()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new ReplaySink { FlushGate = release.Task };
        await using var pipeline = Create(sink, TimeSpan.FromMilliseconds(20));
        await pipeline.RecoverAsync();

        await pipeline.PublishAsync(Trade("SPY", 1));
        await WaitUntilAsync(() => sink.FlushesStarted == 1);
        await pipeline.PublishAsync(Trade("SPY", 2));

        await WaitUntilAsync(() => sink.Appended.Count == 2);
        pipeline.ConsumedCount.Should().Be(0, "neither event is synced in the sink yet");

        release.SetResult();
        await WaitUntilAsync(() => pipeline.ConsumedCount == 2);
    }

    [Fact]
    public async Task SinkThatCannotSync_StopsTheConsumerAfterASecondWindow()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new ReplaySink { FlushGate = release.Task };
        await using var pipeline = Create(sink, TimeSpan.FromMilliseconds(20));
        await pipeline.RecoverAsync();

        await pipeline.PublishAsync(Trade("SPY", 1));
        await WaitUntilAsync(() => sink.FlushesStarted == 1);
        await pipeline.PublishAsync(Trade("SPY", 2));
        await WaitUntilAsync(() => sink.Appended.Count == 2);
        await Task.Delay(100);
        await pipeline.PublishAsync(Trade("SPY", 3));
        await Task.Delay(100);
        sink.Appended.Should().HaveCount(2, "the unacknowledged log is bounded to two windows");

        release.SetResult();
        await WaitUntilAsync(() => pipeline.ConsumedCount == 3);
    }

    [Fact]
    public async Task DuplicateInTheOpenWindow_IsSuppressedWithoutWaitingForTheSavePoint()
    {
        var sink = new ReplaySink();
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "dedup"));
        await ledger.InitializeAsync();
        await using var pipeline = Create(sink, Never, ledger);
        await pipeline.RecoverAsync();

        await pipeline.PublishAsync(Trade("SPY", 1));
        await WaitUntilAsync(() => sink.Appended.Count == 1);
        await pipeline.PublishAsync(Trade("SPY", 1));
        await pipeline.PublishAsync(Trade("SPY", 2));

        await WaitUntilAsync(() => sink.Appended.Count == 2);
        pipeline.DeduplicatedCount.Should().Be(1);
        pipeline.GetStatistics().ConsumerIterationFailures.Should().Be(0);
    }

    [Fact]
    public async Task TwoPipelinesClaimingEachOthersIdentities_BothFinish()
    {
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "dedup"));
        await ledger.InitializeAsync();
        var left = new ReplaySink();
        var right = new ReplaySink();
        await using var first = Create(left, Never, ledger, "wal-1");
        await using var second = Create(right, Never, ledger, "wal-2");
        await first.RecoverAsync();
        await second.RecoverAsync();

        await first.PublishAsync(Trade("SPY", 1));
        await second.PublishAsync(Trade("SPY", 2));
        await WaitUntilAsync(() => left.Appended.Count == 1 && right.Appended.Count == 1);
        await first.PublishAsync(Trade("SPY", 2));
        await second.PublishAsync(Trade("SPY", 1));

        await WaitUntilAsync(() => first.DeduplicatedCount == 1 && second.DeduplicatedCount == 1);
    }

    [Fact]
    public async Task Disposal_TakesTheOpenSavePoint()
    {
        var sink = new ReplaySink();
        var pipeline = Create(sink, Never);
        await pipeline.RecoverAsync();
        await pipeline.PublishAsync(Trade("SPY", 1));
        await WaitUntilAsync(() => sink.Appended.Count == 1);

        await pipeline.DisposeAsync();

        pipeline.ConsumedCount.Should().Be(1);
        (await CommitsInLogAsync()).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task SinkThatCannotRecogniseStoredEvents_IsSyncedEveryBatch()
    {
        var sink = new ReplaySink { CanSuppressStoredReplay = false };
        await using var pipeline = Create(sink, Never);
        pipeline.UsesSavePoints.Should().BeFalse();

        await pipeline.RecoverAsync();
        await pipeline.PublishAsync(Trade("SPY", 1));

        await WaitUntilAsync(() => pipeline.ConsumedCount == 1);
    }

    private EventPipeline Create(IStorageSink sink, TimeSpan interval, IDedupStore? ledger = null, string log = "wal") =>
        new(sink, EventPipelinePolicy.DurableStreaming, enablePeriodicFlush: false,
            wal: new WriteAheadLog(Path.Combine(_root, log)), dedupLedger: ledger, savePointInterval: interval);

    private static MarketEvent Trade(string symbol, long sequence)
    {
        var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero).AddMilliseconds(sequence);
        return MarketEvent.Trade(at, symbol, new Trade(at, symbol, 100m, 10, AggressorSide.Buy, sequence, "TEST", "XNAS"), "TEST", sequence);
    }

    private async Task<int> CommitsInLogAsync()
    {
        var commits = 0;
        foreach (var segment in Directory.GetFiles(Path.Combine(_root, "wal"), "*.wal"))
        {
            await using var stream = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            commits += (await reader.ReadToEndAsync()).Split('\n').Count(line => line.Contains("|COMMIT|", StringComparison.Ordinal));
        }

        return commits;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
            await Task.Delay(5, timeout.Token);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class ReplaySink : IReplaySuppressingSink
    {
        private int _flushes;
        private int _flushFailures;
        private int _flushesStarted;

        public ConcurrentQueue<MarketEvent> Appended { get; } = new();
        public Task FlushGate { get; init; } = Task.CompletedTask;
        public int FlushesStarted => Volatile.Read(ref _flushesStarted);
        public int Flushes => Volatile.Read(ref _flushes);
        public int FlushFailures { init => _flushFailures = value; }
        public bool CanSuppressStoredReplay { get; init; } = true;

        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            Appended.Enqueue(evt);
            return ValueTask.CompletedTask;
        }

        public async Task FlushAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _flushesStarted);
            await FlushGate.WaitAsync(ct);
            if (Interlocked.Decrement(ref _flushFailures) >= 0)
                throw new IOException("synthetic sync failure");
            Interlocked.Increment(ref _flushes);
        }

        public void BeginReplay() { }
        public void EndReplay(bool completed) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
