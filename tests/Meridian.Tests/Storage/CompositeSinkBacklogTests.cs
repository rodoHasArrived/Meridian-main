using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// The pipeline commits and truncates its WAL once a composite flush succeeds. Events a child
/// sink missed must therefore survive outside that WAL until the child has stored them.
/// </summary>
public sealed class CompositeSinkBacklogTests : IDisposable
{
    private static readonly TimeSpan CircuitReset = TimeSpan.FromSeconds(60);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-sink-backlog-{Guid.NewGuid():N}");
    private readonly ManualClock _clock = new();

    public CompositeSinkBacklogTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task MissedEvents_AreDeliveredOnceTheCircuitCloses_AndCounted()
    {
        var healthy = new MemorySink();
        var flaky = new OutageSink { Down = true };
        await using var composite = Create(healthy, flaky);
        var failuresBefore = WriteFailures();

        await AppendAsync(composite, 1, 5);
        await composite.FlushAsync();

        (WriteFailures() - failuresBefore).Should().Be(5, "one write failed and the open circuit skipped four");
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(5);

        flaky.Down = false;
        _clock.Advance(CircuitReset);
        await AppendAsync(composite, 6, 6);
        await composite.FlushAsync();

        flaky.Flushed.Should().BeEquivalentTo([1, 2, 3, 4, 5, 6]);
        healthy.Flushed.Should().Equal(1, 2, 3, 4, 5, 6);
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(0);
    }

    [Fact]
    public async Task MissedEvents_AreDeliveredAfterARestart_WithoutNewTraffic()
    {
        await using (var composite = Create(new MemorySink(), new OutageSink { Down = true }))
        {
            await AppendAsync(composite, 1, 5);
            await composite.FlushAsync();
        }

        var healthy = new MemorySink();
        var recovered = new OutageSink();
        await using (var restarted = Create(healthy, recovered))
            await restarted.RecoverAsync();

        recovered.Flushed.Should().Equal(1, 2, 3, 4, 5);
        healthy.Flushed.Should().BeEmpty("the healthy sink already stored them");

        var third = new OutageSink();
        await using (var again = Create(new MemorySink(), third))
            await again.RecoverAsync();
        third.Flushed.Should().BeEmpty("delivered events are forgotten");
    }

    [Fact]
    public async Task ChildThatAcceptsButCannotFlush_OpensItsCircuit_AndIsRepairedWhenItRecovers()
    {
        var healthy = new MemorySink();
        var stuck = new OutageSink { FlushDown = true };
        await using var composite = Create(healthy, stuck, maxConsecutiveFailures: 3);

        for (var i = 1; i <= 2; i++)
        {
            await AppendAsync(composite, i, i);
            var early = () => composite.FlushAsync();
            await early.Should().ThrowAsync<AggregateException>("the circuit is still closed and nothing is recorded yet");
        }

        // The appends in between succeeded, and must not have hidden the failing flushes.
        await AppendAsync(composite, 3, 3);
        await composite.FlushAsync();
        composite.GetSinkHealthReport()[1].State.Should().Be(SinkHealthState.Failed);
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(3);

        await AppendAsync(composite, 4, 5);
        await composite.FlushAsync();
        healthy.Flushed.Should().Equal(1, 2, 3, 4, 5);

        // A probe that still cannot flush opens the circuit again at once.
        _clock.Advance(CircuitReset);
        await AppendAsync(composite, 6, 6);
        composite.GetSinkHealthReport()[1].State.Should().Be(SinkHealthState.Degraded, "an accepted append proves nothing");
        await composite.FlushAsync();
        composite.GetSinkHealthReport()[1].State.Should().Be(SinkHealthState.Failed);

        stuck.FlushDown = false;
        _clock.Advance(CircuitReset + CircuitReset);
        await composite.FlushAsync();
        composite.GetSinkHealthReport()[1].State.Should().Be(SinkHealthState.Healthy);
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(0);
        stuck.Flushed.Should().BeEquivalentTo([1, 2, 3, 4, 5, 6]);
    }

    [Fact]
    public async Task WithoutABacklog_AFailingFlushNeverStopsBeingReported()
    {
        await using var composite = new CompositeSink(
            [new MemorySink(), new OutageSink { FlushDown = true }], maxConsecutiveFailures: 1, timeProvider: _clock);
        await AppendAsync(composite, 1, 1);

        for (var i = 0; i < 3; i++)
        {
            var flush = () => composite.FlushAsync();
            await flush.Should().ThrowAsync<AggregateException>("success would let the caller discard the only copy");
        }
    }

    [Fact]
    public async Task EventsAcceptedButNotFlushedWhenTheCircuitOpens_SurviveARestart()
    {
        await using (var composite = Create(new MemorySink(), new OutageSink { DownFrom = 3 }))
        {
            await AppendAsync(composite, 1, 4);
            await composite.FlushAsync();
        }

        var recovered = new OutageSink();
        await using var restarted = Create(new MemorySink(), recovered);
        await restarted.RecoverAsync();

        recovered.Flushed.Should().BeEquivalentTo([1, 2, 3, 4]);
    }

    [Fact]
    public async Task EventsAcceptedButNotFlushedWhenTheCircuitOpens_AreNotDuplicatedInTheSameRun()
    {
        var flaky = new OutageSink { DownFrom = 3 };
        await using var composite = Create(new MemorySink(), flaky);
        await AppendAsync(composite, 1, 4);
        await composite.FlushAsync();

        flaky.DownFrom = long.MaxValue;
        _clock.Advance(CircuitReset);
        await composite.FlushAsync();

        flaky.Flushed.Should().BeEquivalentTo([1, 2, 3, 4]).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task CircuitTimeoutExpiringDuringAFlush_DoesNotForgetEventsTheSinkOnlyBuffered()
    {
        var flaky = new OutageSink { DownFrom = 3 };
        // Flushed after the flaky sink was skipped, so its circuit turns half-open mid-call.
        var healthy = new MemorySink { OnFlush = () => _clock.Advance(CircuitReset) };
        await using var composite = Create(flaky, healthy);
        await AppendAsync(composite, 1, 4);
        flaky.DownFrom = long.MaxValue;

        await composite.FlushAsync();

        flaky.Flushed.Should().BeEquivalentTo([1, 2, 3, 4]);
    }

    [Fact]
    public async Task OneEventASinkCanNeverStore_DoesNotBlockTheRest_AndStaysRecorded()
    {
        var picky = new OutageSink { Down = true, Refuses = 2 };
        await using var composite = Create(new MemorySink(), picky, maxConsecutiveFailures: 2);
        await AppendAsync(composite, 1, 5);
        await composite.FlushAsync();

        picky.Down = false;
        _clock.Advance(CircuitReset);
        await AppendAsync(composite, 6, 6);
        await composite.FlushAsync();

        picky.Flushed.Should().BeEquivalentTo([1, 3, 4, 5, 6]);
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(1);
    }

    [Fact]
    public async Task WhenAMissCannotBeRecorded_TheAppendFails_AndARetryDoesNotRepeatTheHealthyWrite()
    {
        var backlog = Path.Combine(_root, "backlog");
        await File.WriteAllTextAsync(backlog, "a file where the directory should be");
        var healthy = new MemorySink();
        await using var composite = Create(healthy, new OutageSink { Down = true });
        var evt = CreateTrade(1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => composite.AppendAsync(evt).AsTask());
        File.Delete(backlog);
        await composite.AppendAsync(evt);
        await composite.FlushAsync();

        healthy.Flushed.Should().Equal(1);
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(1);
    }

    [Fact]
    public async Task AFaultSharedByEverySink_OpensNoCircuit_SoWritesResumeAsSoonAsItClears()
    {
        var first = new OutageSink { FlushDown = true };
        var second = new OutageSink { FlushDown = true };
        await using var composite = Create(first, second, maxConsecutiveFailures: 2);
        await AppendAsync(composite, 1, 3);
        for (var i = 0; i < 6; i++)
            await Assert.ThrowsAsync<AggregateException>(() => composite.FlushAsync());

        composite.FailedSinkCount.Should().Be(0);
        first.FlushDown = second.FlushDown = false;
        await composite.FlushAsync();

        first.Flushed.Should().Equal(1, 2, 3);
        second.Flushed.Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(1)] // the live flush fails
    [InlineData(2)] // the outage ends, and the flush of the redelivered events fails
    public async Task EventsAChildCouldNotFlush_AreStoredOnce_WhenItWritesItsBufferAtShutdown(int failingFlush)
    {
        var stored = new List<long>();
        var child = new ShutdownWritingSink(stored) { FailingFlush = failingFlush, Down = failingFlush == 2 };
        await using (var composite = Create(new MemorySink(), child))
        {
            await AppendAsync(composite, 1, 3);
            await composite.FlushAsync();
            if (failingFlush == 2)
            {
                child.Down = false;
                _clock.Advance(CircuitReset);
                await composite.FlushAsync();
                stored.Should().BeEmpty("the redelivered events were accepted but their flush failed");
            }

            composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(3);
        }

        await using (var restarted = Create(new MemorySink(), new ShutdownWritingSink(stored)))
            await restarted.RecoverAsync();

        stored.Should().BeEquivalentTo([1, 2, 3]);
    }

    [Fact]
    public async Task WhenARedeliveryIsOnlyPartlyStored_OnlyTheRestIsOwed_AndNothingIsStoredTwice()
    {
        var stored = new List<long>();
        await using (var composite = Create(new MemorySink(), new ShutdownWritingSink(stored) { Down = true }))
        {
            await AppendAsync(composite, 1, 3);
            await composite.FlushAsync();
        }

        await using (var restarted = Create(new MemorySink(), new ShutdownWritingSink(stored) { Unstorable = 2 }))
        {
            await restarted.RecoverAsync();
            stored.Should().Equal(1, 3);
            restarted.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(1);
        }

        await using (var again = Create(new MemorySink(), new ShutdownWritingSink(stored)))
            await again.RecoverAsync();

        stored.Should().Equal(1, 3, 2);
    }

    [Fact]
    public async Task WhenAReclaimStopsPartWay_EventsAlreadyHandedBackAreStillRedelivered()
    {
        var stored = new List<long>();
        var child = new ShutdownWritingSink(stored) { FailingFlush = 2, Down = true, ReclaimLimit = 1 };
        await using var composite = Create(new MemorySink(), child);
        await AppendAsync(composite, 1, 3);
        await composite.FlushAsync();
        child.Down = false;
        _clock.Advance(CircuitReset);
        await composite.FlushAsync();

        // The child recovers and stores what it kept; only the first event is still owed.
        _clock.Advance(CircuitReset + CircuitReset);
        await composite.FlushAsync();

        stored.Should().BeEquivalentTo([1, 2, 3]);
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(0);
    }

    [Fact]
    public async Task WhenARedeliveryIsCancelled_ShutdownDoesNotStoreItsEventsTwice()
    {
        var stored = new List<long>();
        using var stop = new CancellationTokenSource();
        var child = new ShutdownWritingSink(stored) { FailingFlush = 2, Down = true, OnFailingFlush = stop.Cancel };
        await using (var composite = Create(new MemorySink(), child))
        {
            await AppendAsync(composite, 1, 3);
            await composite.FlushAsync();
            child.Down = false;
            _clock.Advance(CircuitReset);
            await composite.FlushAsync(stop.Token);
        }

        stored.Should().BeEmpty("the backlog owns events the child could not store");
        await using (var restarted = Create(new MemorySink(), new ShutdownWritingSink(stored)))
            await restarted.RecoverAsync();
        stored.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task WhenJsonlCannotWrite_ItsEventsAreStoredOnce_AlthoughItWritesItsBufferAtShutdown()
    {
        var options = new StorageOptions { RootPath = Path.Combine(_root, "data") };
        var down = true;
        JsonlStorageSink CreateJsonl() => new(options, new JsonlStoragePolicy(options), JsonlBatchOptions.Default,
            (_, events, _) => down
                ? Task.FromException(new IOException("synthetic full disk"))
                : File.AppendAllLinesAsync(Path.Combine(_root, "stored.txt"), events.Select(evt => evt.Sequence.ToString())));

        await using (var composite = Create(new MemorySink(), CreateJsonl()))
        {
            await AppendAsync(composite, 1, 3);
            await composite.FlushAsync();
            composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(3);
            down = false; // space is freed just before the host stops
        }

        await using (var restarted = Create(new MemorySink(), CreateJsonl()))
            await restarted.RecoverAsync();

        (await File.ReadAllLinesAsync(Path.Combine(_root, "stored.txt"))).Should().Equal("1", "2", "3");
    }

    [Fact]
    public async Task WhenJsonlCannotConfirmAWrite_TheEventsStayRecordedAcrossCircuitRetries()
    {
        var options = new StorageOptions { RootPath = Path.Combine(_root, "data") };
        var failures = 1;
        var jsonl = new JsonlStorageSink(options, new JsonlStoragePolicy(options), JsonlBatchOptions.Default)
        {
            FsyncFault = () =>
            {
                if (failures-- > 0)
                    throw new IOException("synthetic I/O error");
            }
        };
        await using var composite = Create(new MemorySink(), jsonl);
        await AppendAsync(composite, 1, 2);

        await composite.FlushAsync();

        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(2, "the disk may have dropped them");

        _clock.Advance(CircuitReset);
        await composite.FlushAsync();
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(2);
        failures.Should().Be(0, "the unconfirmed writer must not be retried");
        jsonl.GetStatistics().OpenWriterHandles.Should().Be(0);
    }

    [Fact]
    public async Task WhenJsonlLosesItsFileHandle_WritesStillOwedASyncAreNotReportedAsStored()
    {
        var options = new StorageOptions { RootPath = Path.Combine(_root, "data") };
        await using var jsonl = new JsonlStorageSink(options, new JsonlStoragePolicy(options),
            new JsonlBatchOptions { BatchSize = 1, FlushInterval = TimeSpan.FromHours(1) });
        await jsonl.AppendAsync(CreateTrade(1)); // written, not yet synced
        var file = Directory.GetFiles(options.RootPath, "*.jsonl", SearchOption.AllDirectories).Single();
        File.Move(file, file + ".moved");
        Directory.CreateDirectory(file); // the path cannot be opened as a file any more
        await jsonl.AppendAsync(CreateTrade(2));
        var handedBack = new List<long>();

        var restIsStored = await jsonl.ReclaimUnflushedAsync((evt, _) =>
        {
            handedBack.Add(evt.Sequence);
            return Task.CompletedTask;
        });

        handedBack.Should().Equal(2);
        restIsStored.Should().BeFalse("event 1 was never confirmed on disk");
        Directory.Delete(file);
    }

    [Fact]
    public async Task EventsWrittenButNotConfirmedOnDisk_StayRecordedUntilAGoodFlush()
    {
        var stored = new List<long>();
        var child = new ShutdownWritingSink(stored) { WrittenButUnconfirmed = true };
        await using var composite = Create(new MemorySink(), child);
        await AppendAsync(composite, 1, 2);
        await composite.FlushAsync();
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(2, "a power loss could still take them");

        child.WrittenButUnconfirmed = false;
        _clock.Advance(CircuitReset);
        await composite.FlushAsync();
        composite.GetSinkHealthReport()[1].UndeliveredEvents.Should().Be(0);
        stored.Should().Equal(1, 2);
    }

    private CompositeSink Create(IStorageSink healthy, IStorageSink flaky, int maxConsecutiveFailures = 1) =>
        new([healthy, flaky], maxConsecutiveFailures: maxConsecutiveFailures, circuitResetTimeout: CircuitReset,
            timeProvider: _clock, backlogDirectory: Path.Combine(_root, "backlog"));

    private static async Task AppendAsync(CompositeSink composite, int from, int to)
    {
        for (var i = from; i <= to; i++)
            await composite.AppendAsync(CreateTrade(i));
    }

    private static MarketEvent CreateTrade(long sequence)
    {
        var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero).AddMilliseconds(sequence);
        return MarketEvent.Trade(at, "SPY",
            new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, sequence, "TEST", "XNAS"), "TEST", sequence);
    }

    // Only this class uses the sink, and its tests run one at a time.
    private static double WriteFailures() => StorageSinkMetrics.WriteFailures.WithLabels(nameof(OutageSink)).Value;

    private sealed class MemorySink : IStorageSink
    {
        private readonly List<long> _buffered = [];

        public List<long> Flushed { get; } = [];

        public Action? OnFlush { get; init; }

        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            lock (_buffered)
                _buffered.Add(evt.Sequence);
            return ValueTask.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default)
        {
            lock (_buffered)
            {
                Flushed.AddRange(_buffered);
                _buffered.Clear();
            }

            OnFlush?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class OutageSink : IStorageSink
    {
        private readonly MemorySink _memory = new();

        public bool Down { get; set; }

        public bool FlushDown { get; set; }

        public long DownFrom { get; set; } = long.MaxValue;

        public long Refuses { get; init; }

        public List<long> Flushed => _memory.Flushed;

        public async ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            if (Down || evt.Sequence >= DownFrom || evt.Sequence == Refuses)
                throw new IOException("synthetic outage");
            await _memory.AppendAsync(evt, ct);
        }

        public Task FlushAsync(CancellationToken ct = default) =>
            FlushDown ? Task.FromException(new IOException("synthetic flush outage")) : _memory.FlushAsync(ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Like the Parquet sink: it writes whatever it still buffers when it is disposed.
    private sealed class ShutdownWritingSink(List<long> stored) : IReclaimableStorageSink
    {
        private readonly List<MarketEvent> _buffered = [];
        private int _flushes;

        public int FailingFlush { get; init; }

        public Action? OnFailingFlush { get; init; }

        public long Unstorable { get; init; }

        /// <summary>The first flush writes its events but cannot confirm them, as when fsync fails.</summary>
        public bool WrittenButUnconfirmed { get; set; }

        public int ReclaimLimit { get; init; } = int.MaxValue;

        public bool Down { get; set; }

        public ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
        {
            if (Down)
                throw new IOException("synthetic outage");
            _buffered.Add(evt);
            return ValueTask.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default)
        {
            if (++_flushes == FailingFlush)
            {
                OnFailingFlush?.Invoke();
                ct.ThrowIfCancellationRequested();
                throw new IOException("synthetic flush outage");
            }

            Store();
            if (WrittenButUnconfirmed)
                throw new IOException("synthetic fsync failure");
            return _buffered.Count == 0 ? Task.CompletedTask : throw new IOException("synthetic unwritable file");
        }

        public async Task<bool> ReclaimUnflushedAsync(Func<MarketEvent, CancellationToken, Task> takeOver, CancellationToken ct = default)
        {
            for (var taken = 0; _buffered.Count > 0; taken++)
            {
                if (taken == ReclaimLimit)
                    throw new IOException("synthetic reclaim failure");
                await takeOver(_buffered[0], ct);
                _buffered.RemoveAt(0);
            }

            return !WrittenButUnconfirmed;
        }

        public ValueTask DisposeAsync()
        {
            Store();
            return ValueTask.CompletedTask;
        }

        private void Store()
        {
            stored.AddRange(_buffered.Select(evt => evt.Sequence).Where(sequence => sequence != Unstorable));
            _buffered.RemoveAll(evt => evt.Sequence != Unstorable);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}
