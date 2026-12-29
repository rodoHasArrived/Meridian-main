using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using Meridian.Application.Monitoring;
using Meridian.Core.Performance;
using Meridian.Core.Services;
using Meridian.DataIntegration.Etl;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Shared;
using Meridian.Platform.Tracing;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Meridian.Contracts.Monitoring;
using Meridian.Contracts.Pipeline;
using Meridian.Core.Pipeline;

namespace Meridian.Application.Pipeline;

public sealed partial class EventPipeline
{
    /// <summary>
    /// Recovers uncommitted events from the WAL and replays them to the storage sink.
    /// Call this method once on startup, before publishing new events, to ensure
    /// data from a prior crash is not lost.
    /// </summary>
    /// <remarks>
    /// This method initializes the WAL and reads any records that were written but not committed
    /// (i.e., not yet confirmed persisted to the primary sink). Replay honours the dedup trust
    /// rules: only durability-confirmed (version 2) entries suppress a record; legacy version-1
    /// identities are untrusted here, so their records are replayed to the sink and upgraded to
    /// version 2 only after the sink flush succeeds. Sink failures propagate — recovery fails
    /// closed rather than acknowledging records it could not replay, and it likewise fails
    /// closed when a record's identity is claimed by an in-flight reservation this recovery
    /// pass does not hold (recovery must complete before live ingestion starts). A replay
    /// interrupted before its durable boundary releases all pending identity claims so it can
    /// be retried. A sink that records its own missed writes resumes them here as well. If no WAL
    /// is configured, that is all this method does.
    /// </remarks>
    public async Task RecoverAsync(CancellationToken ct = default)
    {
        if (_wal == null)
        {
            await _sink.RecoverIfSupportedAsync(ct).ConfigureAwait(false);
            return;
        }

        // [3.1] E2E trace propagation: wrap recovery in a dedicated activity so WAL replay
        // appears as a structured span in distributed traces and can be correlated to the
        // startup sequence.
        using var recoveryActivity = MarketDataTracing.StartWalRecoveryActivity();

        _logger.LogInformation("Initializing WAL for pipeline recovery");
        await _wal.InitializeAsync(ct).ConfigureAwait(false);

        if (_windowSink is not null)
            await _windowSink.InitializeWindowAsync(_wal, ct).ConfigureAwait(false);

        // After taking the WAL's owner lock, and before replay so a sink gets older events first.
        await _sink.RecoverIfSupportedAsync(ct).ConfigureAwait(false);

        var recovered = 0;
        var skipped = 0;
        var unrecoverable = 0;
        var alreadyStored = 0;
        var recoveredSink = _sink as IRecoveredEventSink;
        Func<MarketEvent, string?>? identityOf = recoveredSink is not null && _dedupLedger is not null ? _dedupLedger.GetIdentity : null;
        long maxRecoveredSequence = 0;
        var chunkAppended = 0;
        var chunkProcessed = 0;
        var heldReservations = new List<DedupReservation>();
        var chunkClaimKeys = new HashSet<string>(StringComparer.Ordinal);

        // A cumulative WAL commit acknowledges every sequence at or below its horizon, so an
        // intermediate one is only safe when enumeration cannot yield a lower sequence later.
        // Segment names prove that (see RecoveryEnumerationIsSequenceOrdered); a clock rollback
        // across a rotation breaks it, and committing mid-enumeration would then let the next
        // pass filter still-unreplayed records as committed and lose them. When unproven, the
        // sink flush and dedup commits still run per chunk — keeping memory bounded — and only
        // the WAL horizon commit waits for the final, post-enumeration call.
        var sequenceOrderedEnumeration = _wal.RecoveryEnumerationIsSequenceOrdered();
        if (!sequenceOrderedEnumeration)
        {
            _logger.LogWarning(
                "WAL segment names do not prove sequence-ordered recovery enumeration; deferring the " +
                "cumulative WAL commit until every record has been replayed");
        }

        // Drives the current chunk through its durable boundary: sink flush, then dedup commit,
        // then a best-effort cumulative WAL commit through the horizon processed so far.
        async Task CommitRecoveredChunkAsync(bool finalChunk = false)
        {
            if (chunkAppended > 0)
                await _sink.FlushAsync(ct).ConfigureAwait(false);

            // Replayed identities become durability-confirmed only after the sink flush above.
            // An unavailable dedup store fails recovery closed here; the sink data is durable,
            // so a retried recovery replays at most a duplicate, never a loss.
            if (_dedupLedger != null && heldReservations.Count > 0)
            {
                await _dedupLedger.CommitDurableAsync(heldReservations, ct).ConfigureAwait(false);
                heldReservations.Clear();
            }

            // Committed identities suppress later duplicates as version-2 entries, so the
            // per-chunk claim-key set resets with the reservations it described.
            chunkClaimKeys.Clear();

            // [1.2] WAL-sink transaction: update local sequence tracking BEFORE committing the
            // WAL.  If CommitAsync fails (e.g. transient disk error), _lastCommittedWalSequence
            // still reflects the successfully flushed extent so the next startup does not
            // re-replay already-persisted events.  The commit itself is best-effort: a failure
            // here is non-fatal because sink data is already durable.
            if ((sequenceOrderedEnumeration || finalChunk) && maxRecoveredSequence > _lastCommittedWalSequence)
            {
                _lastCommittedWalSequence = maxRecoveredSequence;
                try
                {
                    await _wal.CommitAsync(maxRecoveredSequence, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex,
                        "WAL commit failed after successful sink flush during recovery (sequence {Seq}). " +
                        "Sink data is safe; WAL records may be replayed again on the next startup but are " +
                        "suppressed by their durability-confirmed dedup entries when a dedup store is configured",
                        maxRecoveredSequence);
                }
            }

            // Publish the statistic per committed chunk: these events crossed their durable
            // boundary and their WAL records will not be enumerated again, so deferring the
            // count to the end of the pass would permanently underreport them if a later
            // chunk fails.
            if (chunkAppended > 0)
            {
                Interlocked.Add(ref _recoveredCount, chunkAppended);

                // Publish the replay metric here too, for the same reason: these records are
                // durable and will not be enumerated again, so a later chunk failure must not
                // strand their telemetry — a retry recovers only what remains and could never
                // restore it. This chunk's own count, not the running total: the series is a
                // cumulative counter that must keep accumulating across recovery passes.
                PrometheusMetrics.RecordWalReplay(chunkAppended);
            }

            chunkAppended = 0;
            chunkProcessed = 0;
        }

        try
        {
            await foreach (var walRecord in _wal.GetUncommittedRecordsAsync(ct).ConfigureAwait(false))
            {
                if (walRecord.RecordType == "COMMIT")
                    continue;

                chunkProcessed++;

                MarketEvent? evt;
                try
                {
                    evt = walRecord.DeserializePayload<MarketEvent>();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    unrecoverable++;
                    if (_wal.CorruptionMode == WalCorruptionMode.Halt)
                    {
                        // Count the corruption before failing closed — the halt exists because
                        // corruption was found, so metrics must reflect it — without claiming
                        // the record was skipped (Halt does not skip it).
                        _wal.ReportUnreadablePayload(recordSkip: false);
                        throw new InvalidDataException(
                            $"WAL recovery halted: record {walRecord.Sequence} has a checksum-valid but " +
                            "undeserializable payload. Repair or remove the record before restarting.", ex);
                    }

                    // Route the semantic payload failure through the WAL corruption policy so
                    // Alert mode raises its monitoring signal, then advance the processed
                    // horizon: like checksum corruption, a non-Halt unreadable record is
                    // dropped once (with its signal) rather than re-alerting on every startup
                    // and pinning the WAL segment forever.
                    _wal.ReportUnreadablePayload();
                    _logger.LogError(ex,
                        "WAL record {Sequence} has an undeserializable payload and cannot be replayed; " +
                        "it will be dropped once the recovery horizon is committed",
                        walRecord.Sequence);
                    maxRecoveredSequence = Math.Max(maxRecoveredSequence, walRecord.Sequence);
                    continue;
                }

                if (evt == null)
                {
                    unrecoverable++;
                    if (_wal.CorruptionMode == WalCorruptionMode.Halt)
                    {
                        _wal.ReportUnreadablePayload(recordSkip: false);
                        throw new InvalidDataException(
                            $"WAL recovery halted: record {walRecord.Sequence} deserialized to a null event. " +
                            "Repair or remove the record before restarting.");
                    }

                    _wal.ReportUnreadablePayload();
                    _logger.LogError(
                        "WAL record {Sequence} deserialized to a null event and cannot be replayed",
                        walRecord.Sequence);
                    maxRecoveredSequence = Math.Max(maxRecoveredSequence, walRecord.Sequence);
                    continue;
                }

                if (_dedupLedger != null)
                {
                    // Recovery-scope lookup: only durability-confirmed identities (or an earlier
                    // record in this same pass) suppress the replay. Legacy version-1 identities
                    // fall through and are replayed, then upgraded at the chunk commit.
                    var reservationResult = await _dedupLedger
                        .TryReserveAsync(evt, DedupLookupScope.WalRecovery, ct).ConfigureAwait(false);
                    if (reservationResult.IsSuppressed)
                    {
                        // A pending claim only suppresses a record when this recovery pass holds
                        // it (an earlier record in the current chunk). An external, memory-only
                        // claim proves nothing durable: its holder may abandon without persisting,
                        // and committing the horizon past this record would lose its only WAL
                        // copy — fail closed instead; recovery must run before live ingestion.
                        if (reservationResult.Status == DedupReservationStatus.PendingElsewhere &&
                            (reservationResult.Reservation.Key is null ||
                             !chunkClaimKeys.Contains(reservationResult.Reservation.Key)))
                        {
                            throw new InvalidOperationException(
                                $"WAL recovery found an in-flight dedup claim for record {walRecord.Sequence} " +
                                "that this recovery pass does not hold. Recovery must complete before live " +
                                "ingestion starts; acknowledging the record past an external memory-only " +
                                "claim could lose it.");
                        }

                        skipped++;
                        maxRecoveredSequence = Math.Max(maxRecoveredSequence, walRecord.Sequence);
                        continue;
                    }

                    heldReservations.Add(reservationResult.Reservation);
                    chunkClaimKeys.Add(reservationResult.Reservation.Key);
                }

                // The previous run may have stored this event without committing it. Then only its
                // flush and commit are outstanding; appending it again would duplicate it.
                _windowSink?.TrackSequence(evt, walRecord.Sequence);
                if (identityOf is not null && await recoveredSink!.HoldsSinceCheckpointAsync(evt, identityOf, ct).ConfigureAwait(false))
                {
                    alreadyStored++;
                }
                else
                {
                    // Sink failures propagate: recovery must fail closed instead of acknowledging
                    // records it could not replay.
                    await _sink.AppendAsync(evt, ct).ConfigureAwait(false);
                    recovered++;
                }

                maxRecoveredSequence = Math.Max(maxRecoveredSequence, walRecord.Sequence);
                chunkAppended++;

                // Bounded chunks keep pending reservations and the recovery horizon from
                // accumulating across an arbitrarily large backlog — exactly the startup
                // scenario recovery exists for.
                if (chunkProcessed >= RecoveryCommitBatchSize)
                {
                    await CommitRecoveredChunkAsync().ConfigureAwait(false);
                }
            }

            recoveryActivity?.SetTag("pipeline.recovered_count", recovered);
            recoveryActivity?.SetTag("pipeline.skipped_dedup_count", skipped);
            recoveryActivity?.SetTag("pipeline.unrecoverable_count", unrecoverable);

            if (recovered > 0 || alreadyStored > 0 || skipped > 0 || unrecoverable > 0)
            {
                // Enumeration is complete, so the full horizon is durably acknowledgeable even
                // when segment names could not prove ordering.
                await CommitRecoveredChunkAsync(finalChunk: true).ConfigureAwait(false);

                try
                {
                    await _wal.TruncateAsync(_lastCommittedWalSequence, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex,
                        "WAL truncate failed after recovery committed through sequence {Seq}; " +
                        "committed segments are reclaimed by a later periodic truncation",
                        _lastCommittedWalSequence);
                }

                _logger.LogInformation(
                    "Recovered {RecoveredCount} uncommitted events from WAL through sequence {MaxSequence} " +
                    "({AlreadyStoredCount} already in storage, {SkippedCount} suppressed as durability-confirmed duplicates, " +
                    "{UnrecoverableCount} unrecoverable)",
                    recovered, maxRecoveredSequence, alreadyStored, skipped, unrecoverable);
            }
            else
            {
                _logger.LogInformation("WAL recovery complete, no uncommitted events found");
            }
        }
        catch
        {
            // Recovery failed before the current chunk's durable boundary: release its pending
            // identity claims so a retried recovery (or live ingress) can process these events
            // again. Earlier chunks already committed and are unaffected.
            if (_dedupLedger != null)
            {
                foreach (var reservation in heldReservations)
                {
                    _dedupLedger.Release(in reservation);
                }
            }

            throw;
        }
        finally
        {
            recoveredSink?.EndRecovery();
        }

        // No emission here: every committed chunk already added its own count as it crossed the
        // durability boundary, including the final one, and adding the pass total on top would
        // count each record twice. A pass that replays nothing has nothing to report — the WAL
        // scan tally and recovery duration are published by the WAL itself, for every consumer.
    }
}
