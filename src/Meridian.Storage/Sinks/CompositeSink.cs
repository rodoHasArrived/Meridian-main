using System.Runtime.CompilerServices;
using Meridian.Core.Resilience;
using Meridian.Domain.Events;
using Meridian.Storage.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Storage.Sinks;

/// <summary>
/// Health state of an individual storage sink within the composite.
/// </summary>
public enum SinkHealthState : byte
{
    /// <summary>Sink is operating normally.</summary>
    Healthy,

    /// <summary>Sink has experienced failures but is still receiving writes.</summary>
    Degraded,

    /// <summary>Sink circuit breaker is open; writes are being skipped.</summary>
    Failed
}

/// <summary>
/// Immutable snapshot of per-sink health information, suitable for metrics and diagnostics.
/// </summary>
public sealed record SinkHealth(
    string SinkType,
    int SinkIndex,
    SinkHealthState State,
    int ConsecutiveFailures,
    DateTimeOffset LastFailureTime,
    DateTimeOffset? CircuitResetTime,
    long TotalFailures
)
{
    /// <summary>Events recorded for this sink that it has not stored yet.</summary>
    public long UndeliveredEvents { get; init; }
}

/// <summary>
/// Determines how the composite sink behaves when one or more child sinks fail.
/// </summary>
public enum FailurePolicy : byte
{
    /// <summary>
    /// Continue writing to remaining healthy sinks when one fails (default). With a backlog
    /// directory configured, what the failed sink missed is recorded and delivered to it later.
    /// </summary>
    ContinueOnPartialFailure,

    /// <summary>Throw if any sink fails an append or cannot be written because its circuit is open.</summary>
    FailOnAnyFailure
}

/// <summary>
/// Fans out events to multiple storage sinks, enabling multi-format storage
/// (e.g., JSONL + Parquet simultaneously) without modifying the EventPipeline.
/// Includes per-sink circuit breaker health tracking to avoid hammering
/// a persistently failing sink.
/// <para>
/// Under <see cref="FailurePolicy.ContinueOnPartialFailure"/> a successful <see cref="FlushAsync"/>
/// lets the caller commit and truncate its write-ahead log, including events a failing child never
/// stored. Give the composite a backlog directory whenever its caller does that: each child's
/// missed events are then recorded durably before the flush succeeds, and redelivered once the
/// child accepts writes again, in this run or after a restart. Without one, missed events are only
/// counted. Redelivery is at least once and does not preserve order relative to newer events.
/// </para>
/// </summary>
public sealed class CompositeSink : IRecoverableStorageSink, IWalCheckpointSink
{
    // Redelivery runs inside a flush, which the pipeline's consumer waits for.
    private static readonly TimeSpan RedeliveryBudget = TimeSpan.FromSeconds(5);

    private readonly IReadOnlyList<IStorageSink> _sinks;
    private readonly string[] _sinkTypeNames;
    private readonly string[] _sinkLabels;
    private readonly ILogger<CompositeSink> _logger;
    private readonly int _maxConsecutiveFailures;
    private readonly TimeSpan _circuitResetTimeout;
    private readonly FailurePolicy _failurePolicy;
    private readonly TimeProvider _timeProvider;

    private long _appendFailures;

    // EventPipeline retains the same event instance for an in-process append retry. Weak keys
    // retain per-child acknowledgements only as long as that event is alive; successful children
    // must not receive it again when another child fails or cancellation interrupts fan-out.
    private readonly ConditionalWeakTable<MarketEvent, AppendProgress> _appendProgress = new();

    private sealed class AppendProgress(int sinkCount)
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly bool[] Succeeded = new bool[sinkCount];
    }

    // One entry per child when a backlog directory is configured, otherwise null.
    private readonly ChildDelivery[]? _deliveries;
    private readonly SemaphoreSlim _flushGate = new(1, 1);

    // Children whose last flush failed. A buffering sink accepts appends while it cannot store
    // them, so an accepted append proves nothing about such a child: only a flush that succeeds
    // may clear its failures or close its circuit.
    private readonly bool[] _flushFailed;

    // Appends that some child took but whose missed copies could not be recorded. Zero in normal
    // operation, which keeps the _appendProgress lookup off the hot path.
    private int _interruptedAppends;

    private sealed class ChildDelivery(SinkBacklog backlog)
    {
        public readonly SinkBacklog Backlog = backlog;
        public DateTimeOffset NextRedelivery;

        // Events the child accepted since its last successful flush. Accepting is not storing:
        // if its circuit opens before the next flush, these must be recorded too.
        private readonly Lock _sync = new();
        private List<MarketEvent> _unflushed = [];

        public void Accepted(MarketEvent evt)
        {
            lock (_sync)
                _unflushed.Add(evt);
        }

        public List<MarketEvent> TakeUnflushed()
        {
            lock (_sync)
            {
                if (_unflushed.Count == 0)
                    return [];
                var taken = _unflushed;
                _unflushed = [];
                return taken;
            }
        }

        public void Restore(List<MarketEvent> events)
        {
            if (events.Count == 0)
                return;
            lock (_sync)
            {
                events.AddRange(_unflushed);
                _unflushed = events;
            }
        }
    }

    /// <summary>
    /// Per-sink circuit breaker (shared <see cref="CircuitBreaker"/> primitive), indexed by
    /// sink position in <see cref="_sinks"/>.
    /// </summary>
    private readonly CircuitBreaker[] _breakers;

    private ParquetStorageSink? _parts;

    // Only opt in for a composition where every child can prove what it published on replay.
    bool IWalCheckpointSink.SupportsCheckpoints =>
        _sinks is [JsonlStorageSink, ParquetStorageSink];

    async Task IWalCheckpointSink.InitializeWindowAsync(Archival.WriteAheadLog wal, CancellationToken ct)
    {
        var parts = (ParquetStorageSink)_sinks[1];
        await parts.InitializeWindowAsync(wal, ct).ConfigureAwait(false);
        _parts = parts;
        if (_deliveries is not null)
            _deliveries[1].Backlog.Parts = parts;
    }

    void IWalCheckpointSink.TrackSequence(MarketEvent evt, long sequence) => _parts?.TrackSequence(evt, sequence);

    SinkCheckpoint ICheckpointedStorageSink.CaptureCheckpoint() =>
        ((ICheckpointedStorageSink)_sinks[0]).CaptureCheckpoint();

    Task ICheckpointedStorageSink.SaveCheckpointAsync(SinkCheckpoint checkpoint, CancellationToken ct) =>
        ((ICheckpointedStorageSink)_sinks[0]).SaveCheckpointAsync(checkpoint, ct);

    public CompositeSink(
        IEnumerable<IStorageSink> sinks,
        ILogger<CompositeSink>? logger = null,
        int maxConsecutiveFailures = 5,
        TimeSpan? circuitResetTimeout = null,
        FailurePolicy failurePolicy = FailurePolicy.ContinueOnPartialFailure,
        TimeProvider? timeProvider = null,
        string? backlogDirectory = null)
    {
        _sinks = sinks?.ToList() ?? throw new ArgumentNullException(nameof(sinks));
        _logger = logger ?? NullLogger<CompositeSink>.Instance;
        _failurePolicy = failurePolicy;
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_sinks.Count == 0)
            throw new ArgumentException("At least one sink must be provided.", nameof(sinks));

        if (maxConsecutiveFailures < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConsecutiveFailures), "Must be at least 1.");

        _maxConsecutiveFailures = maxConsecutiveFailures;
        _circuitResetTimeout = circuitResetTimeout ?? TimeSpan.FromSeconds(60);

        var breakerOptions = new CircuitBreakerOptions
        {
            FailureThreshold = _maxConsecutiveFailures,
            BreakDuration = _circuitResetTimeout,
        };

        _sinkTypeNames = new string[_sinks.Count];
        _sinkLabels = new string[_sinks.Count];
        _breakers = new CircuitBreaker[_sinks.Count];
        _flushFailed = new bool[_sinks.Count];
        for (var i = 0; i < _sinks.Count; i++)
        {
            _sinkTypeNames[i] = _sinks[i].GetType().Name;
            _sinkLabels[i] = StorageSinkMetrics.LabelFor(_sinks[i]);
            _breakers[i] = new CircuitBreaker(breakerOptions, _timeProvider);
        }

        // FailOnAnyFailure never acknowledges a missed event, and a single child has no healthy
        // peer to acknowledge one for it.
        if (backlogDirectory is not null && _sinks.Count > 1 && failurePolicy == FailurePolicy.ContinueOnPartialFailure)
        {
            _deliveries = new ChildDelivery[_sinks.Count];
            for (var i = 0; i < _sinks.Count; i++)
            {
                // Named by sink, so reordering the configured sinks does not swap their backlogs.
                var occurrence = _sinkLabels.Take(i).Count(label => label == _sinkLabels[i]);
                var name = occurrence == 0 ? _sinkLabels[i] : $"{_sinkLabels[i]}-{occurrence + 1}";
                _deliveries[i] = new ChildDelivery(
                    new SinkBacklog(Path.Combine(backlogDirectory, name), _sinkLabels[i], _logger));
            }
        }
    }

    /// <summary>Gets the number of underlying sinks.</summary>
    public int SinkCount => _sinks.Count;

    /// <summary>Gets the total number of individual sink append failures since startup.</summary>
    public long AppendFailures => Interlocked.Read(ref _appendFailures);

    /// <summary>Gets the configured failure policy.</summary>
    public FailurePolicy FailurePolicy => _failurePolicy;

    /// <summary>Gets the number of sinks currently in the <see cref="SinkHealthState.Healthy"/> state.</summary>
    public int HealthySinkCount => CountSinksByState(SinkHealthState.Healthy);

    /// <summary>Gets the number of sinks currently in the <see cref="SinkHealthState.Degraded"/> state.</summary>
    public int DegradedSinkCount => CountSinksByState(SinkHealthState.Degraded);

    /// <summary>Gets the number of sinks currently in the <see cref="SinkHealthState.Failed"/> state (circuit open).</summary>
    public int FailedSinkCount => CountSinksByState(SinkHealthState.Failed);

    /// <summary>Gets the total number of circuit breaker trip events across all sinks.</summary>
    public long TotalCircuitBreaks
    {
        get
        {
            long total = 0;
            for (var i = 0; i < _breakers.Length; i++)
            {
                total += _breakers[i].TripCount;
            }
            return total;
        }
    }

    /// <summary>
    /// Appends the event to every child sink whose circuit is not open.
    /// <para>
    /// Under <see cref="FailurePolicy.ContinueOnPartialFailure"/> individual sink failures are
    /// tolerated only while at least one sink accepts the write. When no sink accepts it (every
    /// sink failed or had its circuit open) this method throws, so callers such as the
    /// <c>EventPipeline</c> never treat an unpersisted event as durable and commit or truncate
    /// the write-ahead log that is still holding it.
    /// </para>
    /// <para>
    /// With a backlog directory, each child that did not accept the event gets it recorded in its
    /// backlog. If that recording fails the append throws, and a retry with the same event instance
    /// does not repeat the writes that succeeded.
    /// </para>
    /// <para>
    /// Under <see cref="FailurePolicy.FailOnAnyFailure"/> a sink whose circuit is open is not
    /// skipped: the append throws for as long as the circuit stays open, exactly as it does when
    /// that sink's write fails.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No child sink accepted the event, or the policy is
    /// <see cref="FailurePolicy.FailOnAnyFailure"/> and a sink failed or has an open circuit.
    /// </exception>
    public async ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
    {
        if (_failurePolicy == FailurePolicy.FailOnAnyFailure)
        {
            var progress = _appendProgress.GetValue(evt, _ => new AppendProgress(_sinks.Count));
            await progress.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var writes = new List<Task>(_sinks.Count);
                for (var i = 0; i < _sinks.Count; i++)
                {
                    if (!progress.Succeeded[i])
                        writes.Add(AppendAndAcknowledgeAsync(i, evt, progress, ct));
                }
                await Task.WhenAll(writes).ConfigureAwait(false);
            }
            finally
            {
                progress.Gate.Release();
            }
            return;
        }

        // Preserve the single-sink fast path and the upstream all-failed check: a partial
        // failure policy must still refuse an event that no child accepted.
        if (_sinks.Count == 1)
        {
            var outcome = await AppendToSinkAsync(0, evt, ct).ConfigureAwait(false);
            if (!outcome.Accepted)
                throw NoSinkAccepted("append", evt.Symbol, outcome.Failure is null ? [] : [outcome.Failure]);
            return;
        }

        AppendProgress? earlier = null;
        if (Volatile.Read(ref _interruptedAppends) > 0)
            _appendProgress.TryGetValue(evt, out earlier);

        // The checkpointed pair normally just buffers both writes synchronously.
        // Start both before awaiting and still observe both on cancellation.
        if (_sinks.Count == 2 && earlier is null)
        {
            var first = AppendToSinkAsync(0, evt, ct);
            var second = AppendToSinkAsync(1, evt, ct);
            if (first.IsCompletedSuccessfully && second.IsCompletedSuccessfully)
            {
                var left = first.Result;
                var right = second.Result;
                if (left.Accepted && right.Accepted)
                {
                    // Both children may only have buffered the event. Keep it available
                    // for redelivery if either circuit opens before a successful flush.
                    if (_deliveries is not null)
                    {
                        _deliveries[0].Accepted(evt);
                        _deliveries[1].Accepted(evt);
                    }
                    return;
                }
                await FinishAppendAsync(evt, [left, right], null, ct).ConfigureAwait(false);
                return;
            }

            var pair = await Task.WhenAll(first.AsTask(), second.AsTask()).ConfigureAwait(false);
            await FinishAppendAsync(evt, pair, null, ct).ConfigureAwait(false);
            return;
        }

        var tasks = new Task<SinkWriteOutcome>[_sinks.Count];
        for (var i = 0; i < _sinks.Count; i++)
        {
            tasks[i] = earlier?.Succeeded[i] == true
                ? Task.FromResult(SinkWriteOutcome.Success)
                : AppendToSinkAsync(i, evt, ct).AsTask();
        }

        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);
        await FinishAppendAsync(evt, outcomes, earlier, ct).ConfigureAwait(false);
    }

    private async ValueTask FinishAppendAsync(MarketEvent evt, SinkWriteOutcome[] outcomes, AppendProgress? earlier, CancellationToken ct)
    {
        if (outcomes.Any(static outcome => outcome.Accepted))
        {
            if (_deliveries is not null)
                await RecordDeliveriesAsync(evt, outcomes, earlier, ct).ConfigureAwait(false);
            else if (earlier is not null && _appendProgress.Remove(evt))
                Interlocked.Decrement(ref _interruptedAppends);
            return;
        }

        throw NoSinkAccepted("append", evt.Symbol,
            outcomes.Where(static outcome => outcome.Failure is not null)
                .Select(static outcome => outcome.Failure!).ToList());
    }

    private async Task RecordDeliveriesAsync(
        MarketEvent evt, SinkWriteOutcome[] outcomes, AppendProgress? earlier, CancellationToken ct)
    {
        for (var i = 0; i < outcomes.Length; i++)
        {
            if (outcomes[i].Accepted && earlier?.Succeeded[i] != true)
                _deliveries![i].Accepted(evt);
        }

        // Children that need nothing more for this event: they accepted it or it is recorded.
        bool[]? done = null;
        for (var i = 0; i < outcomes.Length; i++)
        {
            if (outcomes[i].Accepted)
                continue;

            done ??= Array.ConvertAll(outcomes, static outcome => outcome.Accepted);
            try
            {
                await _deliveries![i].Backlog.RecordAsync(evt, heldByChild: false, ct).ConfigureAwait(false);
                done[i] = true;
            }
            catch (Exception ex)
            {
                RememberInterruptedAppend(evt, done, earlier);
                if (ex is OperationCanceledException)
                    throw;
                throw new InvalidOperationException(
                    $"Sink {_sinkTypeNames[i]} did not store the event and it could not be recorded for redelivery.", ex);
            }
        }

        if (earlier is not null && _appendProgress.Remove(evt))
            Interlocked.Decrement(ref _interruptedAppends);
    }

    private void RememberInterruptedAppend(MarketEvent evt, bool[] done, AppendProgress? earlier)
    {
        var progress = earlier;
        if (progress is null)
        {
            progress = _appendProgress.GetValue(evt, _ => new AppendProgress(_sinks.Count));
            Interlocked.Increment(ref _interruptedAppends);
        }

        done.CopyTo(progress.Succeeded, 0);
    }

    private async Task AppendAndAcknowledgeAsync(int index, MarketEvent evt, AppendProgress progress, CancellationToken ct)
    {
        var outcome = await AppendToSinkAsync(index, evt, ct).ConfigureAwait(false);
        if (!outcome.Accepted)
            throw NoSinkAccepted("append", evt.Symbol, outcome.Failure is null ? [] : [outcome.Failure]);
        progress.Succeeded[index] = true;
    }

    private InvalidOperationException NoSinkAccepted(string operation, string? symbol, IReadOnlyList<Exception> failures)
    {
        _logger.LogError(
            "No storage sink accepted {SinkOperation} for {Symbol}: {FailedSinkCount} of {SinkCount} sinks failed and the rest have open circuits",
            operation, symbol, failures.Count, _sinks.Count);

        var message = $"No storage sink accepted the {operation} ({_sinks.Count} sink(s): every sink failed or has an open circuit breaker).";
        return failures.Count switch
        {
            0 => new InvalidOperationException(message),
            1 => new InvalidOperationException(message, failures[0]),
            _ => new InvalidOperationException(message, new AggregateException(failures)),
        };
    }

    private readonly record struct SinkWriteOutcome(bool Accepted, Exception? Failure)
    {
        public static SinkWriteOutcome Success => new(true, null);
        public static SinkWriteOutcome Skipped => new(false, null);
        public static SinkWriteOutcome Failed(Exception ex) => new(false, ex);
    }

    private async ValueTask<SinkWriteOutcome> AppendToSinkAsync(int i, MarketEvent evt, CancellationToken ct)
    {
        var breaker = _breakers[i];
        var status = breaker.Status;

        if (status == CircuitStatus.Open)
        {
            StorageSinkMetrics.WriteFailures.WithLabels(_sinkLabels[i]).Inc();

            // Circuit is open and reset timeout has not elapsed; skip this sink.
            _logger.LogDebug(
                "Skipping sink {SinkIndex}/{SinkCount} ({SinkType}) — circuit breaker open until {CircuitResetTime}",
                i + 1, _sinks.Count, _sinkTypeNames[i], breaker.OpenUntil);

            // A sink that cannot be written is a failed sink for this event. Skipping it would
            // quietly degrade FailOnAnyFailure to "write to the healthy sinks only".
            if (_failurePolicy == FailurePolicy.FailOnAnyFailure)
            {
                throw new InvalidOperationException(
                    $"Sink {_sinkTypeNames[i]} has an open circuit breaker and FailurePolicy is FailOnAnyFailure.");
            }

            return SinkWriteOutcome.Skipped;
        }

        var isHalfOpen = status == CircuitStatus.HalfOpen;

        try
        {
            await _sinks[i].AppendAsync(evt, ct).ConfigureAwait(false);

            // Success: reset consecutive failures (full reset on degraded, or close the circuit on half-open).
            if (breaker.ConsecutiveFailures > 0 && !Volatile.Read(ref _flushFailed[i]))
            {
                if (isHalfOpen)
                {
                    _logger.LogInformation(
                        "Sink {SinkIndex}/{SinkCount} ({SinkType}) circuit breaker closed — write succeeded after reset timeout",
                        i + 1, _sinks.Count, _sinkTypeNames[i]);
                }

                breaker.RecordSuccess();
            }

            return SinkWriteOutcome.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Interlocked.Increment(ref _appendFailures);
            StorageSinkMetrics.WriteFailures.WithLabels(_sinkLabels[i]).Inc();
            var tripsBefore = breaker.TripCount;
            breaker.RecordFailure();

            if (breaker.TripCount > tripsBefore)
            {
                _logger.LogError(ex,
                    "Sink {SinkIndex}/{SinkCount} ({SinkType}) circuit breaker OPENED after {ConsecutiveFailures} consecutive failures. " +
                    "Writes will be skipped until {CircuitResetTime}",
                    i + 1, _sinks.Count, _sinkTypeNames[i], breaker.ConsecutiveFailures, breaker.OpenUntil);
            }
            else
            {
                _logger.LogWarning(ex,
                    "Sink {SinkIndex}/{SinkCount} ({SinkType}) failed to append event for {Symbol} " +
                    "({ConsecutiveFailures}/{MaxConsecutiveFailures} consecutive failures)",
                    i + 1, _sinks.Count, _sinkTypeNames[i], evt.Symbol,
                    breaker.ConsecutiveFailures, _maxConsecutiveFailures);
            }

            if (_failurePolicy == FailurePolicy.FailOnAnyFailure)
            {
                throw new InvalidOperationException(
                    $"Sink {_sinkTypeNames[i]} failed and FailurePolicy is FailOnAnyFailure.", ex);
            }

            return SinkWriteOutcome.Failed(ex);
        }
    }

    /// <summary>
    /// Flushes every child sink whose circuit is not open. Throws when any attempted flush fails,
    /// and also when no sink was flushed at all because every circuit is open: a flush that
    /// persisted nothing must not let callers treat buffered events as durable.
    /// <para>
    /// With a backlog directory, a failed flush counts towards the child's circuit breaker like a
    /// failed append while another child stores the events, so a child that accepts appends but can
    /// never store them does not stop the healthy ones for good. Without one its events could only be lost, so every flush keeps failing.
    /// </para>
    /// <para>
    /// With a backlog directory, success also means that everything a skipped child has not stored
    /// is durably recorded, and part of the flush redelivers recorded events to children that can
    /// take them again.
    /// </para>
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_deliveries is null)
        {
            await FlushChildrenAsync(ct).ConfigureAwait(false);
            return;
        }

        // One flush at a time: a second one must not report success for events the first has
        // taken off a child's unflushed list but not yet flushed or recorded.
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FlushChildrenAsync(ct).ConfigureAwait(false);
            await RedeliverAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <inheritdoc />
    /// <exception cref="Archival.WalDirectoryInUseException">Another live instance owns a child's backlog.</exception>
    public async Task RecoverAsync(CancellationToken ct = default)
    {
        if (_deliveries is null)
            return;

        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var delivery in _deliveries)
                await delivery.Backlog.OpenExistingAsync(ct).ConfigureAwait(false);
            await RedeliverAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A run that stored to JSONL alone can crash with an open checkpoint window and restart with a
    /// second sink configured. Each child that can answer is asked on its own.
    /// </remarks>
    public async ValueTask<bool> HoldsSinceCheckpointAsync(
        MarketEvent evt, Func<MarketEvent, string?> identity, CancellationToken ct = default)
    {
        bool[]? held = null;
        for (var i = 0; i < _sinks.Count; i++)
        {
            if (_sinks[i] is IRecoveredEventSink child &&
                (child is ParquetStorageSink parts && parts.OwnedByBacklog(evt) ||
                 await child.HoldsSinceCheckpointAsync(evt, identity, ct).ConfigureAwait(false)))
            {
                (held ??= new bool[_sinks.Count])[i] = true;
            }
        }

        if (held is null)
            return false;

        // Held is not yet flushed: if the child's circuit opens first, the event must be recorded.
        for (var i = 0; _deliveries is not null && i < held.Length; i++)
        {
            if (held[i])
                _deliveries[i].Accepted(evt);
        }

        if (Array.TrueForAll(held, static stored => stored))
            return true;

        if (_failurePolicy == FailurePolicy.FailOnAnyFailure)
        {
            var progress = _appendProgress.GetValue(evt, _ => new AppendProgress(_sinks.Count));
            held.CopyTo(progress.Succeeded, 0);
        }
        else
            RememberInterruptedAppend(evt, held, earlier: null);
        return false;
    }

    /// <inheritdoc />
    public void EndRecovery()
    {
        foreach (var child in _sinks.OfType<IRecoveredEventSink>())
            child.EndRecovery();
    }

    private async Task FlushChildAsync(int i, CancellationToken ct)
    {
        if (_deliveries is null)
        {
            await _sinks[i].FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        var taken = _deliveries[i].TakeUnflushed();
        try
        {
            await FlushSinkAsync(i, ct).ConfigureAwait(false);
        }
        catch
        {
            _deliveries[i].Restore(taken);
            throw;
        }
    }

    private void RecordFlushFailure(int i, Exception ex)
    {
        var breaker = _breakers[i];
        var tripsBefore = breaker.TripCount;
        Volatile.Write(ref _flushFailed[i], true);
        breaker.RecordFailure();
        if (breaker.TripCount > tripsBefore)
        {
            _logger.LogError(ex,
                "Sink {SinkIndex}/{SinkCount} ({SinkType}) circuit breaker OPENED after {ConsecutiveFailures} consecutive failures, the last one a flush. " +
                "Writes will be skipped until {CircuitResetTime}",
                i + 1, _sinks.Count, _sinkTypeNames[i], breaker.ConsecutiveFailures, breaker.OpenUntil);
        }
    }

    // Redelivery follows a flush that succeeded, so a failure here is this child's own.
    private async Task FlushRedeliveredAsync(int i, CancellationToken ct)
    {
        try
        {
            await FlushSinkAsync(i, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordFlushFailure(i, ex);
            throw;
        }
    }

    // Every flush of a child with a backlog goes through here, so a success ends its run of failed
    // flushes. The caller records a failure: only it knows whether another child still stores events.
    private async Task FlushSinkAsync(int i, CancellationToken ct)
    {
        var breaker = _breakers[i];
        try
        {
            await _sinks[i].FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StorageSinkMetrics.WriteFailures.WithLabels(_sinkLabels[i]).Inc();
            throw;
        }

        if (Volatile.Read(ref _flushFailed[i]))
        {
            Volatile.Write(ref _flushFailed[i], false);
            breaker.RecordSuccess();
        }
    }

    // Records what a skipped child accepted but never flushed.
    private async Task RecordUnflushedAsync(int i, CancellationToken ct)
    {
        if (_sinks[i] is IReclaimableStorageSink reclaimable)
        {
            await ReclaimUnflushedAsync(reclaimable, _deliveries![i], ct).ConfigureAwait(false);
            return;
        }

        var taken = _deliveries![i].TakeUnflushed();
        var recorded = 0;
        try
        {
            for (; recorded < taken.Count; recorded++)
                await _deliveries[i].Backlog.RecordAsync(taken[recorded], heldByChild: true, ct).ConfigureAwait(false);
        }
        catch
        {
            _deliveries[i].Restore(taken.GetRange(recorded, taken.Count - recorded));
            throw;
        }
    }

    // The child gives up each event as the backlog records it, so exactly one of them owns it and a
    // shutdown cannot store it a second time.
    private static async Task ReclaimUnflushedAsync(
        IReclaimableStorageSink child, ChildDelivery delivery, CancellationToken ct)
    {
        var taken = delivery.TakeUnflushed();
        var recorded = new HashSet<MarketEvent>(ReferenceEqualityComparer.Instance);
        try
        {
            var restIsStored = await child.ReclaimUnflushedAsync(async (evt, token) =>
            {
                await delivery.Backlog.ReclaimAsync(evt, token).ConfigureAwait(false);
                recorded.Add(evt);
            }, ct).ConfigureAwait(false);
            if (restIsStored)
            {
                await delivery.Backlog.SettleReclaimedAsync(ct).ConfigureAwait(false);
                return;
            }

            // In a file, but not confirmed on disk: keep a record until the child's next good flush.
            foreach (var evt in taken)
            {
                if (recorded.Contains(evt))
                    continue;
                await delivery.Backlog.RecordAsync(evt, heldByChild: true, ct).ConfigureAwait(false);
                recorded.Add(evt);
            }
        }
        catch
        {
            delivery.Restore(taken.FindAll(evt => !recorded.Contains(evt)));
            throw;
        }
    }

    private async Task<Exception?> TryRecordUnflushedAsync(int i, CancellationToken ct)
    {
        try
        {
            await RecordUnflushedAsync(i, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex;
        }
    }

    // Recorded events the child took but could not store must not also be written at shutdown. Not
    // cancellable: a cancelled pass is often the last one before shutdown. A failure leaves them with
    // the child, and the next flush tries again.
    private async Task ReclaimOfferedAsync(int i)
    {
        if (_sinks[i] is IReclaimableStorageSink && _deliveries![i].Backlog.ChildHoldsOfferedEvents)
            await TryRecordUnflushedAsync(i, CancellationToken.None).ConfigureAwait(false);
    }

    // Best effort: everything here is already durable in a backlog, so nothing that goes wrong
    // may turn the flush that preceded it into a failure.
    private async Task RedeliverAsync(CancellationToken ct)
    {
        for (var i = 0; i < _sinks.Count; i++)
        {
            var delivery = _deliveries![i];
            if (delivery.Backlog.Pending == 0 ||
                _breakers[i].Status == CircuitStatus.Open ||
                _timeProvider.GetUtcNow() < delivery.NextRedelivery)
            {
                continue;
            }

            var index = i;
            var started = _timeProvider.GetTimestamp();
            RedeliveryResult result;
            try
            {
                result = await delivery.Backlog.RedeliverAsync(
                    async (evt, token) =>
                    {
                        if (_sinks[index] is ParquetStorageSink parts && await parts.AlreadyDeliveredAsync(evt, token).ConfigureAwait(false))
                            return new RedeliveryOutcome(true, true);
                        var outcome = await AppendToSinkAsync(index, evt, token).ConfigureAwait(false);
                        return new RedeliveryOutcome(outcome.Accepted, _breakers[index].Status != CircuitStatus.Open);
                    },
                    token => FlushRedeliveredAsync(index, token),
                    _timeProvider,
                    RedeliveryBudget,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await ReclaimOfferedAsync(i).ConfigureAwait(false);
                return;
            }

            await ReclaimOfferedAsync(i).ConfigureAwait(false);

            // Waiting as long as the pass took leaves live events at least half of the time.
            delivery.NextRedelivery = _timeProvider.GetUtcNow() + (result == RedeliveryResult.Refused
                ? _circuitResetTimeout
                : _timeProvider.GetElapsedTime(started));
            if (delivery.Backlog.Pending == 0)
            {
                _logger.LogInformation("Storage sink {SinkType} has received every event it missed", _sinkTypeNames[i]);
            }
        }
    }

    private async Task FlushChildrenAsync(CancellationToken ct)
    {
        List<Exception>? exceptions = null;
        List<(int Sink, Exception Failure)>? flushFailures = null;
        var flushed = 0;

        for (var i = 0; i < _sinks.Count; i++)
        {
            if (_breakers[i].Status == CircuitStatus.Open)
            {
                _logger.LogDebug(
                    "Skipping flush for sink {SinkIndex}/{SinkCount} ({SinkType}) — circuit breaker open",
                    i + 1, _sinks.Count, _sinkTypeNames[i]);
                if (_failurePolicy == FailurePolicy.FailOnAnyFailure)
                    (exceptions ??= new List<Exception>()).Add(
                        new InvalidOperationException($"Sink {_sinkTypeNames[i]} cannot flush while its circuit breaker is open."));
                if (_deliveries is not null && await TryRecordUnflushedAsync(i, ct).ConfigureAwait(false) is { } failure)
                    (exceptions ??= new List<Exception>()).Add(failure);
                continue;
            }

            try
            {
                await FlushChildAsync(i, ct).ConfigureAwait(false);
                flushed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Sink {SinkIndex}/{SinkCount} ({SinkType}) failed to flush",
                    i + 1, _sinks.Count, _sinkTypeNames[i]);
                (flushFailures ??= []).Add((i, ex));
            }
        }

        foreach (var (sink, flushFailure) in flushFailures ?? [])
        {
            // Isolate a child only while another one stores the events. When a shared fault fails
            // them all, open circuits would stop every write for the whole break; the caller's next
            // retry finds the sinks as soon as they recover.
            if (_deliveries is not null && flushed > 0)
                RecordFlushFailure(sink, flushFailure);

            // Once this failure has opened the circuit, the child is skipped like any other
            // open one: with a backlog its events are recorded and the flush can succeed.
            var failure = _deliveries is not null && _breakers[sink].Status == CircuitStatus.Open
                ? await TryRecordUnflushedAsync(sink, ct).ConfigureAwait(false)
                : flushFailure;
            if (failure is not null)
                (exceptions ??= new List<Exception>()).Add(failure);
        }

        foreach (var delivery in _deliveries ?? [])
        {
            try
            {
                await delivery.Backlog.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not record events missed by a storage sink; the flush is refused");
                (exceptions ??= new List<Exception>()).Add(ex);
            }
        }

        if (exceptions is { Count: > 0 })
        {
            throw new AggregateException("One or more sinks failed to flush.", exceptions);
        }

        if (flushed == 0)
        {
            throw NoSinkAccepted("flush", symbol: null, failures: []);
        }
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = 0; i < _sinks.Count; i++)
        {
            try
            {
                await _sinks[i].DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Sink {SinkIndex}/{SinkCount} ({SinkType}) failed during disposal",
                    i + 1, _sinks.Count, _sinkTypeNames[i]);
            }
        }

        foreach (var delivery in _deliveries ?? [])
            await delivery.Backlog.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a health report for every registered sink, including circuit breaker state,
    /// failure counts, and reset times. Useful for Prometheus metrics and diagnostics endpoints.
    /// </summary>
    public IReadOnlyList<SinkHealth> GetSinkHealthReport()
    {
        var report = new SinkHealth[_sinks.Count];

        for (var i = 0; i < _sinks.Count; i++)
        {
            var breaker = _breakers[i];

            report[i] = new SinkHealth(
                SinkType: _sinkTypeNames[i],
                SinkIndex: i,
                State: GetEffectiveState(breaker),
                ConsecutiveFailures: breaker.ConsecutiveFailures,
                LastFailureTime: breaker.LastFailureTime,
                CircuitResetTime: breaker.OpenUntil,
                TotalFailures: breaker.TotalFailures
            )
            {
                UndeliveredEvents = _deliveries?[i].Backlog.Pending ?? 0
            };
        }

        return report;
    }

    /// <summary>
    /// Maps the breaker status onto the sink health enum. <see cref="SinkHealthState.Degraded"/>
    /// covers both a half-open circuit (probe allowed) and a below-threshold failing sink.
    /// </summary>
    private static SinkHealthState GetEffectiveState(CircuitBreaker breaker) => breaker.Status switch
    {
        CircuitStatus.Open => SinkHealthState.Failed,
        CircuitStatus.HalfOpen => SinkHealthState.Degraded,
        _ => breaker.ConsecutiveFailures > 0 ? SinkHealthState.Degraded : SinkHealthState.Healthy,
    };

    private int CountSinksByState(SinkHealthState targetState)
    {
        var count = 0;
        for (var i = 0; i < _breakers.Length; i++)
        {
            if (GetEffectiveState(_breakers[i]) == targetState)
                count++;
        }
        return count;
    }
}
