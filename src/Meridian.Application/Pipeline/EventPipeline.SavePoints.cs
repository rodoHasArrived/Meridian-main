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
// Everything below runs on the single consumer, except the members marked as cross-thread.
public sealed partial class EventPipeline
{
    /// <summary>Events after which a save point is taken before its interval has passed.</summary>
    internal const int MaxSavePointEvents = 20_000;

    // How often an idle consumer holding an open window looks for an explicit flush request.
    private static readonly TimeSpan SavePointPollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan SavePointRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly SavePointWindow? _savePoint;

    // Cross-thread: written by FlushAsync callers, read by the consumer.
    private bool _savePointRequested;

    // Another pipeline waits for a claim this window holds: take the save point at once.
    private bool _savePointForced;

    // Cross-thread: events in the open window, read by FlushAsync.
    private int _savePointEventCount;

    // Cross-thread: true while RecoverAsync replays, read by the periodic flusher.
    private bool _replayInProgress;

    /// <summary>Whether sink syncs are grouped into save points instead of running per batch.</summary>
    public bool UsesSavePoints => _savePoint is not null;

    private bool HasPendingSavePoint => Volatile.Read(ref _savePointEventCount) > 0;

    private SavePointWindow? CreateSavePointWindow(TimeSpan? interval)
    {
        if (interval is not { } value || value <= TimeSpan.Zero)
            return null;

        if (_wal is not null && _sink is IReplaySuppressingSink { CanSuppressStoredReplay: true })
            return new SavePointWindow(value);

        _logger.LogInformation(
            "Pipeline save points need a write-ahead log and a sink that can recognise stored events on replay; the sink is synced after every batch instead");
        return null;
    }

    private void RequestSavePoint()
    {
        if (_savePoint is not null)
            Volatile.Write(ref _savePointRequested, true);
    }

    // A flush request waits for the queue to drain. Honouring it between the batches of a backlog
    // would sync the sink once per batch again; the interval still bounds the wait on a busy feed.
    private bool IsSavePointDue() =>
        _savePointForced ||
        (Volatile.Read(ref _savePointRequested) && _channel.Reader.Count == 0) ||
        _savePoint!.EventCount >= MaxSavePointEvents ||
        _timeProvider.GetElapsedTime(_savePoint.OpenedTimestamp) >= _savePoint.Interval;

    /// <summary>
    /// Waits for events, taking the save point of an idle pipeline when it falls due. Returns
    /// <see langword="false"/> once the channel is completed, drained and acknowledged.
    /// </summary>
    private async ValueTask<bool> WaitForEventsAsync()
    {
        var available = _channel.Reader.WaitToReadAsync(_cts.Token);
        if (_savePoint is not { HasPending: true })
            return await available.ConfigureAwait(false);

        // When events are already waiting this returns at once, and the consumer loop checks whether
        // the save point is due.
        var waiting = available.AsTask();
        while (_savePoint.HasPending)
        {
            if (waiting.IsCompleted)
            {
                // Observes cancellation, which leaves the window to the final flush.
                if (await waiting.ConfigureAwait(false))
                    return true;

                await TakeSavePointAsync().ConfigureAwait(false);
                break;
            }

            if (IsSavePointDue())
            {
                await TakeSavePointAsync().ConfigureAwait(false);
                continue;
            }

            await Task.WhenAny(waiting, Task.Delay(SavePointPollInterval, _cts.Token)).ConfigureAwait(false);
        }

        return await waiting.ConfigureAwait(false);
    }

    /// <summary>Moves a batch the WAL holds and the sink accepted into the open window.</summary>
    private void DeferToSavePoint(List<TracedMarketEvent> batchBuffer, long maxWalSequence)
    {
        var window = _savePoint!;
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

        Volatile.Write(ref _savePointEventCount, window.EventCount);
    }

    /// <summary>
    /// Syncs the sink, confirms the window's identities, then acknowledges the WAL. Retries until it
    /// succeeds or the pipeline shuts down: reading on past a sink that cannot sync would grow the
    /// window without limit, so a failing sink applies backpressure as it does without save points.
    /// </summary>
    private async Task TakeSavePointAsync()
    {
        var window = _savePoint!;
        while (window.HasPending)
        {
            // Cleared first: a request that arrives while this runs is honoured by the next one.
            Volatile.Write(ref _savePointRequested, false);
            _savePointForced = false;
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

    // The window's events are durable in the sink. A failure here leaves the window open, and the
    // retry repeats only what is outstanding.
    private async Task AcknowledgeSavePointAsync(SavePointWindow window, CancellationToken ct)
    {
        if (_dedupLedger is not null && window.Reservations.Count > 0)
        {
            var started = Stopwatch.GetTimestamp();
            await _dedupLedger.CommitDurableAsync(window.Reservations, ct).ConfigureAwait(false);
            PipelinePhaseMetrics.Record(PipelinePhase.DedupCommit, started);
            window.Reservations.Clear();
        }

        if (window.MaxWalSequence > _lastCommittedWalSequence)
        {
            // As in the per-batch path: the local horizon advances first because the commit marker
            // only saves replay work. Without it, recovery finds the events already stored.
            _lastCommittedWalSequence = window.MaxWalSequence;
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
        }

        var acknowledged = window.EventCount;
        window.Reset();
        Interlocked.Add(ref _consumedCount, acknowledged);
        // Last: FlushAsync must never see an empty window before the events count as consumed.
        Volatile.Write(ref _savePointEventCount, 0);
    }

    // Shutdown: the final sink flush has just succeeded.
    private Task CompleteSavePointAfterFinalFlushAsync(CancellationToken ct) =>
        _savePoint is { HasPending: true } window ? AcknowledgeSavePointAsync(window, ct) : Task.CompletedTask;

    // Shutdown without a successful flush: the WAL still holds the events, so the claims must not
    // outlive this pipeline in a shared dedup store.
    private void ReleaseSavePointReservations()
    {
        if (_savePoint is null || _dedupLedger is null)
            return;

        foreach (var reservation in _savePoint.Reservations)
            _dedupLedger.Release(in reservation);
        _savePoint.Reservations.Clear();
    }

    /// <summary>Starts replay on a sink that can skip stored events; returns the commit chunk size.</summary>
    private int BeginReplay()
    {
        if (_sink is not IReplaySuppressingSink { CanSuppressStoredReplay: true } sink)
            return RecoveryCommitBatchSize;

        Volatile.Write(ref _replayInProgress, true);
        sink.BeginReplay();

        // The sink matches a chunk against the end of each file, so the first chunk must cover the
        // largest window an earlier run can have left open: a full one plus the batch that filled it.
        return Math.Max(RecoveryCommitBatchSize, MaxSavePointEvents + (2 * _maxAdaptiveBatchSize));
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

    /// <summary>Events accepted by the sink since the last save point.</summary>
    private sealed class SavePointWindow(TimeSpan interval)
    {
        public TimeSpan Interval { get; } = interval;
        public List<DedupReservation> Reservations { get; } = [];
        public HashSet<string> ClaimKeys { get; } = new(StringComparer.Ordinal);
        public int EventCount { get; set; }
        public long MaxWalSequence { get; set; }
        public long OpenedTimestamp { get; set; }

        /// <summary>The sink sync succeeded and only the acknowledgement is outstanding.</summary>
        public bool SinkFlushed { get; set; }

        public bool HasPending => EventCount > 0;

        /// <summary>Whether this window holds the claim, so a repeat delivery is a duplicate the WAL already has.</summary>
        public bool Holds(string claimKey) => ClaimKeys.Contains(claimKey);

        public void Reset()
        {
            Reservations.Clear();
            ClaimKeys.Clear();
            EventCount = 0;
            SinkFlushed = false;
        }
    }
}
