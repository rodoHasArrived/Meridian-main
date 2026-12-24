using System.Diagnostics;
using Meridian.Application.Monitoring;
using Meridian.Storage.Interfaces;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Pipeline;

// Save points: the WAL is synced for every batch, but the sink is synced, the dedup identities are
// confirmed and the WAL is acknowledged once per interval for all batches since the last time.
//
// Syncing the sink costs one fsync per file touched, and a batch touches up to one file per symbol,
// so doing it per batch limits the pipeline to roughly one fsync per event on a wide symbol list.
// The WAL already makes the batch durable, so nothing is lost by waiting:
//
//   * a crash before the save point replays the window from the WAL;
//   * the sink skips the events of that window its files already hold (IReplaySuppressingSink);
//   * the WAL is acknowledged only after the sink flush and the dedup commit both succeeded.
//
// A save point runs in the background while the consumer fills the next window, because syncing
// hundreds of files takes long enough to show in the tail latency of the events arriving meanwhile.
// Only one runs at a time: when the next falls due first, the consumer waits for it, which bounds the
// unacknowledged log to two windows and applies backpressure when the sink cannot sync.
//
// The consumer owns _openWindow and _closingWindow. The background task only reads the closing window
// and sets its progress flags; the consumer reuses it once the task has finished.
public sealed partial class EventPipeline
{
    /// <summary>Events after which a save point is taken before its interval has passed.</summary>
    internal const int MaxSavePointEvents = 20_000;

    // How often an idle consumer holding an open window looks for an explicit flush request.
    private static readonly TimeSpan SavePointPollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan SavePointRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly TimeSpan _savePointInterval;
    private SavePointWindow? _openWindow;
    private SavePointWindow? _closingWindow;
    private Task _savePointTask = Task.CompletedTask;

    // Cross-thread: written by FlushAsync callers, read by the consumer.
    private bool _savePointRequested;

    // Another pipeline waits for a claim this window holds: take the save point at once.
    private bool _savePointForced;

    // Cross-thread: events accepted by the sink but not acknowledged, in either window.
    private int _savePointEventCount;

    // Cross-thread: true while RecoverAsync replays, read by the periodic flusher.
    private bool _replayInProgress;

    /// <summary>Whether sink syncs are grouped into save points instead of running per batch.</summary>
    public bool UsesSavePoints => _savePointInterval > TimeSpan.Zero;

    private bool HasPendingSavePoint => Volatile.Read(ref _savePointEventCount) > 0;

    private TimeSpan ResolveSavePointInterval(TimeSpan? interval)
    {
        if (interval is not { } value || value <= TimeSpan.Zero)
            return TimeSpan.Zero;

        if (_wal is not null && _sink is IReplaySuppressingSink { CanSuppressStoredReplay: true })
        {
            _openWindow = new SavePointWindow();
            _closingWindow = new SavePointWindow();
            return value;
        }

        _logger.LogInformation(
            "Pipeline save points need a write-ahead log and a sink that can recognise stored events on replay; the sink is synced after every batch instead");
        return TimeSpan.Zero;
    }

    private void RequestSavePoint()
    {
        if (UsesSavePoints)
            Volatile.Write(ref _savePointRequested, true);
    }

    // A flush request waits for the queue to drain. Honouring it between the batches of a backlog
    // would sync the sink once per batch again; the interval still bounds the wait on a busy feed.
    private bool IsSavePointDue() =>
        _savePointForced ||
        (Volatile.Read(ref _savePointRequested) && _channel.Reader.Count == 0) ||
        _openWindow!.EventCount >= MaxSavePointEvents ||
        _timeProvider.GetElapsedTime(_openWindow.OpenedTimestamp) >= _savePointInterval;

    private bool IsClaimHeldForSavePoint(string? claimKey) =>
        claimKey is not null && (_openWindow?.ClaimKeys.Contains(claimKey) == true || _closingWindow?.ClaimKeys.Contains(claimKey) == true);

    /// <summary>
    /// Waits for events, starting the save point of an idle pipeline when it falls due. Returns
    /// <see langword="false"/> once the channel is completed, drained and acknowledged.
    /// </summary>
    private async ValueTask<bool> WaitForEventsAsync()
    {
        var available = _channel.Reader.WaitToReadAsync(_cts.Token);
        if (!UsesSavePoints)
            return await available.ConfigureAwait(false);

        // When events are already waiting this returns at once, and the consumer loop checks whether
        // the save point is due.
        var waiting = available.AsTask();
        while (_openWindow!.HasPending && !waiting.IsCompleted)
        {
            if (IsSavePointDue())
                await StartSavePointAsync().ConfigureAwait(false);
            else
                await Task.WhenAny(waiting, Task.Delay(SavePointPollInterval, _cts.Token)).ConfigureAwait(false);
        }

        // Observes cancellation, which leaves both windows to the final flush.
        if (await waiting.ConfigureAwait(false))
            return true;

        if (_openWindow.HasPending)
            await StartSavePointAsync().ConfigureAwait(false);
        await _savePointTask.ConfigureAwait(false);
        return false;
    }

    /// <summary>Moves a batch the WAL holds and the sink accepted into the open window.</summary>
    private void DeferToSavePoint(List<TracedMarketEvent> batchBuffer, long maxWalSequence)
    {
        var window = _openWindow!;
        if (!window.HasPending)
        {
            if (maxWalSequence <= _lastCommittedWalSequence)
            {
                // Nothing in this batch was persisted (rejects and duplicates only).
                Interlocked.Add(ref _consumedCount, batchBuffer.Count);
                return;
            }

            window.OpenedTimestamp = _timeProvider.GetTimestamp();
        }

        window.EventCount += batchBuffer.Count;
        window.MaxWalSequence = Math.Max(window.MaxWalSequence, maxWalSequence);
        for (var i = 0; i < batchBuffer.Count; i++)
        {
            var reservation = batchBuffer[i].Reservation;
            if (!reservation.IsHeld)
                continue;

            window.Reservations.Add(reservation);
            window.ClaimKeys.Add(reservation.Key);
            batchBuffer[i] = batchBuffer[i] with { Reservation = default };
        }

        Interlocked.Add(ref _savePointEventCount, batchBuffer.Count);
    }

    /// <summary>
    /// Closes the open window and starts its save point, after waiting for the previous one.
    /// </summary>
    private async Task StartSavePointAsync()
    {
        await _savePointTask.ConfigureAwait(false);

        // Cleared first: a request that arrives from here on is honoured by the next save point.
        Volatile.Write(ref _savePointRequested, false);
        _savePointForced = false;

        (_openWindow, _closingWindow) = (_closingWindow, _openWindow);
        _openWindow!.Reset();
        _savePointTask = Task.Run(() => TakeSavePointAsync(_closingWindow!));
    }

    /// <summary>
    /// Syncs the sink, confirms the window's identities, then acknowledges the WAL. Retries until it
    /// succeeds or the pipeline shuts down. The sync also covers events appended since the window
    /// closed; those are acknowledged by their own save point.
    /// </summary>
    private async Task TakeSavePointAsync(SavePointWindow window)
    {
        Activity.Current = null;
        while (!window.Acknowledged)
        {
            try
            {
                if (!window.SinkFlushed)
                {
                    var started = Stopwatch.GetTimestamp();
                    await _sink.FlushAsync(_cts.Token).ConfigureAwait(false);
                    PipelinePhaseMetrics.Record(PipelinePhase.SinkSync, started);
                    window.SinkFlushed = true;
                    Interlocked.Exchange(ref _lastFlushTimestamp, _timeProvider.GetTimestamp());
                }

                await AcknowledgeSavePointAsync(window, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref _consumerIterationFailures);
                Interlocked.Exchange(ref _lastConsumerFaultTicks, DateTimeOffset.UtcNow.UtcTicks);
                _logger.LogError(ex,
                    "Pipeline save point failed for {EventCount} events through WAL sequence {Sequence}; they are durable in the WAL and the save point will be retried",
                    window.EventCount, window.MaxWalSequence);
                await Task.Delay(SavePointRetryDelay, _cts.Token).ConfigureAwait(false);
            }
        }
    }

    // The window's events are durable in the sink. A failure here leaves the window unacknowledged,
    // and the retry repeats only what is outstanding.
    private async Task AcknowledgeSavePointAsync(SavePointWindow window, CancellationToken ct)
    {
        if (_dedupLedger is not null && window.Reservations.Count > 0 && !window.DedupCommitted)
        {
            var started = Stopwatch.GetTimestamp();
            await _dedupLedger.CommitDurableAsync(window.Reservations, ct).ConfigureAwait(false);
            PipelinePhaseMetrics.Record(PipelinePhase.DedupCommit, started);
        }

        window.DedupCommitted = true;

        // As in the per-batch path: the local horizon advances first because the commit marker only
        // saves replay work. Without it, recovery finds the events already stored.
        Interlocked.Exchange(ref _lastCommittedWalSequence, window.MaxWalSequence);
        try
        {
            var started = Stopwatch.GetTimestamp();
            await _wal!.CommitAsync(window.MaxWalSequence, ct).ConfigureAwait(false);
            PipelinePhaseMetrics.Record(PipelinePhase.WalCommit, started);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "WAL commit failed after a successful save point for sequence {Seq}. Events are safe in the sink; recovery may read them again and will skip them",
                window.MaxWalSequence);
        }

        window.Acknowledged = true;
        Interlocked.Add(ref _consumedCount, window.EventCount);
        // Last: FlushAsync must never see nothing pending before the events count as consumed.
        Interlocked.Add(ref _savePointEventCount, -window.EventCount);
    }

    // Shutdown, before the final flush: a cancelled save point has stopped using the sink.
    private async Task WaitForSavePointToStopAsync()
    {
        try
        {
            // Bounded: a sink that hangs must not hold up shutdown. The WAL still has its events.
            await _savePointTask.WaitAsync(_finalFlushTimeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Its window is completed after the final flush.
        }
    }

    // Shutdown: the final sink flush has just succeeded, which covers both windows. Oldest first,
    // because the WAL acknowledgement is cumulative.
    private async Task CompleteSavePointsAfterFinalFlushAsync(CancellationToken ct)
    {
        if (_closingWindow is { HasPending: true, Acknowledged: false } closing)
            await AcknowledgeSavePointAsync(closing, ct).ConfigureAwait(false);
        if (_openWindow is { HasPending: true, Acknowledged: false } open)
            await AcknowledgeSavePointAsync(open, ct).ConfigureAwait(false);
    }

    // Shutdown without a successful flush: the WAL still holds the events, so the claims must not
    // outlive this pipeline in a shared dedup store. Releasing a committed claim does nothing.
    private void ReleaseSavePointReservations()
    {
        if (_dedupLedger is null)
            return;

        foreach (var window in new[] { _closingWindow, _openWindow })
        {
            if (window is null || window.DedupCommitted)
                continue;
            foreach (var reservation in window.Reservations)
                _dedupLedger.Release(in reservation);
        }
    }

    /// <summary>Starts replay on a sink that can skip stored events; returns the commit chunk size.</summary>
    private int BeginReplay()
    {
        if (_sink is not IReplaySuppressingSink { CanSuppressStoredReplay: true } sink)
            return RecoveryCommitBatchSize;

        Volatile.Write(ref _replayInProgress, true);
        sink.BeginReplay();

        // The sink matches a chunk against the end of each file, so the first chunk must cover the
        // most an earlier run can have left unacknowledged: two full windows, each with the batch that
        // filled it, and the batch being appended.
        return Math.Max(RecoveryCommitBatchSize, (2 * MaxSavePointEvents) + (3 * _maxAdaptiveBatchSize));
    }

    private void EndReplay(bool completed)
    {
        if (!Volatile.Read(ref _replayInProgress))
            return;

        ((IReplaySuppressingSink)_sink).EndReplay(completed);
        Volatile.Write(ref _replayInProgress, false);
    }

    // Only a WAL-backed pipeline is live ingest. Backfill runs have no WAL and stay out of the
    // process-wide series.
    private void RecordPersistencePhase(PipelinePhase phase, long startedTimestamp)
    {
        if (_wal is not null)
            PipelinePhaseMetrics.Record(phase, startedTimestamp);
    }

    /// <summary>Events the sink accepted between two save points.</summary>
    private sealed class SavePointWindow
    {
        public List<DedupReservation> Reservations { get; } = [];

        // A repeat of one of these is a duplicate the WAL already holds, not an external claim.
        public HashSet<string> ClaimKeys { get; } = new(StringComparer.Ordinal);
        public int EventCount { get; set; }
        public long MaxWalSequence { get; set; }
        public long OpenedTimestamp { get; set; }
        public bool SinkFlushed { get; set; }
        public bool DedupCommitted { get; set; }
        public bool Acknowledged { get; set; }

        public bool HasPending => EventCount > 0;

        public void Reset()
        {
            Reservations.Clear();
            ClaimKeys.Clear();
            EventCount = 0;
            MaxWalSequence = 0;
            SinkFlushed = false;
            DedupCommitted = false;
            Acknowledged = false;
        }
    }
}
