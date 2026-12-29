using System.Diagnostics;
using Meridian.Application.Monitoring;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Pipeline;

/// <summary>
/// Makes the batches a pipeline has stored durable together instead of one at a time: flush the sink,
/// commit the identities, then commit the write-ahead log, always in that order.
/// </summary>
/// <remarks>
/// Every event is on disk in the write-ahead log before it reaches the sink, so a crash inside an open
/// window loses nothing. Recovery replays the uncommitted records and asks the sink which of them it
/// already holds. Flushing runs beside the consumer; the consumer waits only when
/// <see cref="MaxPendingEvents"/> is reached, which bounds memory while a sink is failing.
/// </remarks>
internal sealed class PipelineCheckpointer(
    ICheckpointedStorageSink sink,
    IDedupStore dedup,
    WriteAheadLog wal,
    TimeSpan interval,
    TimeProvider timeProvider,
    Action<long> onCommitted,
    Action<Exception> onFailure,
    ILogger logger)
{
    /// <summary>Events stored but not yet flushed at which a checkpoint starts without waiting for the interval.</summary>
    internal const int EarlyCheckpointEvents = 20_000;

    /// <summary>Events stored but not yet flushed at which the consumer waits for a checkpoint to finish.</summary>
    internal const int MaxPendingEvents = 80_000;

    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    // Guards the pending window and marks batch boundaries: held by the consumer for as long as the sink
    // may hold part of a batch that has not been added to the window.
    private readonly SemaphoreSlim _windowGate = new(1, 1);
    private readonly Lock _keysLock = new();
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private List<DedupReservation> _reservations = [];
    private long _sequence;
    private int _pendingEvents;
    private int _awaitingWalCommit;
    private bool _partialBatch;
    private long _batchStarted;
    private readonly Queue<(long Started, int Events)> _pendingBatches = new();

    internal int PendingEvents
    {
        get
        {
            lock (_keysLock)
                return _pendingEvents + _awaitingWalCommit;
        }
    }

    internal TimeSpan OldestPendingAge
    {
        get
        {
            lock (_keysLock)
                return _pendingBatches.TryPeek(out var batch) ? timeProvider.GetElapsedTime(batch.Started) : TimeSpan.Zero;
        }
    }

    private long _checkpointStarted = long.MinValue;

    public TimeSpan ActiveCheckpointAge
    {
        get
        {
            var started = Volatile.Read(ref _checkpointStarted);
            return started == long.MinValue ? TimeSpan.Zero : timeProvider.GetElapsedTime(started);
        }
    }

    /// <summary>Whether <paramref name="key"/> is claimed by an event that is stored but not yet committed.</summary>
    public bool Holds(string? key)
    {
        if (key is null)
            return false;
        lock (_keysLock)
            return _keys.Contains(key);
    }

    /// <summary>Marks that the sink is about to receive part of a batch.</summary>
    public async ValueTask BeginBatchAsync(CancellationToken ct)
    {
        await _windowGate.WaitAsync(ct).ConfigureAwait(false);
        if (!_partialBatch)
            _batchStarted = timeProvider.GetTimestamp();
        _partialBatch = true;
        _windowGate.Release();
    }

    /// <summary>Adds a completely stored batch to the window.</summary>
    public async ValueTask CompleteBatchAsync(IReadOnlyList<DedupReservation> reservations, long sequence, int events, CancellationToken ct)
    {
        await _windowGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_keysLock)
            {
                if (events > 0)
                    _pendingBatches.Enqueue((_batchStarted, events));
                foreach (var reservation in reservations)
                    _keys.Add(reservation.Key);
            }

            _reservations.AddRange(reservations);
            _sequence = Math.Max(_sequence, sequence);
            Interlocked.Add(ref _pendingEvents, events);
            _partialBatch = false;
        }
        finally
        {
            _windowGate.Release();
        }

        if (Volatile.Read(ref _pendingEvents) >= EarlyCheckpointEvents && _wake.CurrentCount == 0)
        {
            try
            { _wake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Waits while the window is full. A failing sink keeps the consumer here, so the queue fills and the
    /// loss is reported to producers instead of growing in memory.
    /// </summary>
    public async Task WaitForRoomAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _pendingEvents) >= MaxPendingEvents)
        {
            try
            {
                await CheckpointAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                onFailure(ex);
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Checkpoints on the interval until cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        Activity.Current = null;
        try
        {
            while (true)
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    await Task.WhenAny(_wake.WaitAsync(wait.Token), Task.Delay(interval, timeProvider, wait.Token)).ConfigureAwait(false);
                    await wait.CancelAsync().ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                if (PendingEvents == 0)
                    continue;
                try
                {
                    await CheckpointAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    onFailure(ex);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Flushes and commits everything stored when it is called. On failure the window is kept and the next
    /// call retries it: flushing twice is harmless, and nothing is acknowledged early.
    /// </summary>
    public async Task CheckpointAsync(CancellationToken ct)
    {
        await _checkpointGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<DedupReservation> reservations;
            long sequence;
            int events;
            SinkCheckpoint? boundary;
            await _windowGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                events = Volatile.Read(ref _pendingEvents);
                if (events > 0 || _awaitingWalCommit > 0)
                    Volatile.Write(ref _checkpointStarted, timeProvider.GetTimestamp());

                // Only between batches do the file lengths hold nothing newer than the window. Otherwise
                // keep the previous boundary, which only makes a recovery scan longer.
                boundary = _partialBatch ? null : sink.CaptureCheckpoint();
                reservations = _reservations;
                _reservations = [];
                sequence = _sequence;
            }
            finally
            {
                _windowGate.Release();
            }

            try
            {
                var started = Stopwatch.GetTimestamp();
                await sink.FlushAsync(ct).ConfigureAwait(false);
                started = PipelineStageMetrics.Observe(PipelineStageMetrics.SinkFlush, started);
                if (reservations.Count > 0)
                {
                    await dedup.CommitDurableAsync(reservations, ct).ConfigureAwait(false);
                    PipelineStageMetrics.Observe(PipelineStageMetrics.DedupCommit, started);
                }
            }
            catch
            {
                await _windowGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                _reservations.InsertRange(0, reservations);
                _windowGate.Release();
                throw;
            }

            lock (_keysLock)
            {
                _awaitingWalCommit += events;
                Interlocked.Add(ref _pendingEvents, -events);
                foreach (var reservation in reservations)
                    _keys.Remove(reservation.Key);
            }

            if (events == 0 && _awaitingWalCommit == 0)
                return;

            onCommitted(sequence);
            try
            {
                var started = Stopwatch.GetTimestamp();
                await wal.CommitAsync(sequence, ct).ConfigureAwait(false);
                lock (_keysLock)
                {
                    // Batches arriving during the flush retain their original age. A failed
                    // WAL commit leaves the entire outstanding interval visible until retry.
                    while (_awaitingWalCommit > 0)
                        _awaitingWalCommit -= _pendingBatches.Dequeue().Events;
                }
                PipelineStageMetrics.Observe(PipelineStageMetrics.WalCommit, started);
                if (boundary is not null)
                {
                    await sink.SaveCheckpointAsync(boundary, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex,
                    "Pipeline checkpoint through sequence {Sequence} is stored, but recording it failed. " +
                    "Restart may replay these records; their committed identities suppress them",
                    sequence);
            }
        }
        finally
        {
            Volatile.Write(ref _checkpointStarted, long.MinValue);
            _checkpointGate.Release();
        }
    }

    /// <summary>
    /// Drops claims that were never committed so another pipeline over the same store can take these
    /// events. Their write-ahead log records stay uncommitted and are replayed.
    /// </summary>
    public void ReleaseUncommitted()
    {
        foreach (var reservation in _reservations)
            dedup.Release(in reservation);
        _reservations = [];
        lock (_keysLock)
            _keys.Clear();
    }
}
