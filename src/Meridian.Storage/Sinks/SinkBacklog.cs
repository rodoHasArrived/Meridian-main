using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Sinks;

/// <summary>How a child sink answered one redelivered event.</summary>
/// <param name="Accepted">The sink took the event.</param>
/// <param name="CanContinue">The sink can be offered the next event.</param>
internal readonly record struct RedeliveryOutcome(bool Accepted, bool CanContinue);

/// <summary>How a redelivery pass ended.</summary>
internal enum RedeliveryResult : byte
{
    /// <summary>Nothing is owed any more, or only events that arrived during the pass.</summary>
    Complete,

    /// <summary>The time budget ran out with more to deliver.</summary>
    BudgetReached,

    /// <summary>The sink refused something; wait before trying again.</summary>
    Refused
}

/// <summary>
/// Durable list of the events one child of a <see cref="CompositeSink"/> has not stored yet, kept
/// in a <see cref="WriteAheadLog"/> of its own. The pipeline's WAL may be committed and truncated
/// once an event is stored by a healthy sink or named here.
/// </summary>
/// <remarks>
/// Delivery is at least once: an event a sink stored just before a crash, or stored while
/// reporting failure, is offered again.
/// </remarks>
internal sealed class SinkBacklog(string directory, string sinkName, ILogger logger) : IAsyncDisposable
{
    internal ParquetStorageSink? Parts { get; set; }

    private const string RecordType = "UNDELIVERED";
    private const int ChunkSize = 1_000;

    private readonly SemaphoreSlim _gate = new(1, 1);

    // Journaled events the child already holds, in its own buffer at least. Once the child has
    // flushed they are durable there and must not be delivered again; if the process dies first,
    // this set dies with it and they are.
    private readonly HashSet<long> _heldByChild = [];

    // The group a failed redelivery stopped in, until the child has handed back what it could not
    // store. Events are matched by reference: these are the instances the child was given.
    private Chunk? _interrupted;
    private readonly Dictionary<MarketEvent, long> _offered = new(ReferenceEqualityComparer.Instance);
    private readonly List<MarketEvent> _returned = [];

    private WriteAheadLog? _journal;
    private long _lastSequence;
    private long _pending;
    private bool _unflushed;

    /// <summary>Events recorded and not yet stored by the child.</summary>
    public long Pending => Interlocked.Read(ref _pending);

    /// <summary>Loads a backlog left by an earlier run. Does nothing when there is none.</summary>
    public async Task OpenExistingAsync(CancellationToken ct)
    {
        if (!Directory.Exists(directory) || !Directory.EnumerateFiles(directory, "*.wal").Any())
            return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await OpenAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records an event the child has not stored. Durable after <see cref="FlushAsync"/>.
    /// <paramref name="heldByChild"/> says the child accepted the event but has not flushed it, so
    /// its next successful flush settles it.
    /// </summary>
    public async Task RecordAsync(MarketEvent evt, bool heldByChild, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var journal = await OpenAsync(ct).ConfigureAwait(false);
            await AppendAsync(journal, evt, ct).ConfigureAwait(false);
            if (heldByChild)
                _heldByChild.Add(_lastSequence);
            AddPending(1);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The last redelivery failed after the child had taken some of the events.</summary>
    public bool ChildHoldsOfferedEvents => _interrupted is not null;

    /// <summary>
    /// Takes over an event the child gave up. One that came from this backlog is still recorded
    /// here and becomes due again; any other is recorded. Finish with <see cref="SettleReclaimedAsync"/>.
    /// </summary>
    public async Task ReclaimAsync(MarketEvent evt, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_offered.Remove(evt, out var sequence))
            {
                // No longer the child's: a flush of what it still holds must not settle this one.
                _heldByChild.Remove(sequence);
                _returned.Add(evt);
                return;
            }

            var journal = await OpenAsync(ct).ConfigureAwait(false);
            await AppendAsync(journal, evt, ct).ConfigureAwait(false);
            AddPending(1);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Ends an interrupted redelivery once the child has handed back everything it still buffered.
    /// What it did not hand back is stored, so the group is forgotten; what it did goes to the back.
    /// </summary>
    public async Task SettleReclaimedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_interrupted is not { } chunk || _journal is null)
                return;

            chunk.Accepted.Clear();
            chunk.Refused.AddRange(_returned);
            _returned.Clear();
            var through = await SettleAsync(_journal, chunk, static _ => Task.CompletedTask, ct).ConfigureAwait(false);
            ForgetInterrupted();
            await _journal.TruncateAsync(through, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ForgetInterrupted()
    {
        _interrupted = null;
        _offered.Clear();
        _returned.Clear();
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_unflushed || _journal is null)
                return;
            await _journal.FlushAsync(ct).ConfigureAwait(false);
            _unflushed = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Offers recorded events to the child, oldest first, and forgets each group once the child
    /// has flushed it.
    /// </summary>
    public async Task<RedeliveryResult> RedeliverAsync(
        Func<MarketEvent, CancellationToken, Task<RedeliveryOutcome>> deliver,
        Func<CancellationToken, Task> flushChild,
        TimeProvider time,
        TimeSpan budget,
        CancellationToken ct)
    {
        // Held throughout: the journal is read while it is the active segment, and a concurrent
        // append could show the reader half a line, which it would skip as corruption.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var chunk = new Chunk();
        try
        {
            if (_journal is null || Pending == 0)
                return RedeliveryResult.Complete;

            // Not left to the caller: its own flush may have skipped this child.
            if (_heldByChild.Count > 0)
                await flushChild(ct).ConfigureAwait(false);
            ForgetInterrupted();

            await _journal.FlushAsync(ct).ConfigureAwait(false);
            _unflushed = false;

            var started = time.GetTimestamp();
            var lastKnown = _lastSequence;
            var refused = false;
            var result = RedeliveryResult.Complete;

            await foreach (var record in _journal.GetUncommittedRecordsAsync(ct).ConfigureAwait(false))
            {
                // Events refused in this pass are recorded again behind this point.
                if (record.Sequence > lastKnown)
                    break;

                var canContinue = await OfferAsync(_journal, record, chunk, deliver, ct).ConfigureAwait(false);
                refused |= chunk.Refused.Count > 0 || !canContinue;
                if (!canContinue)
                    break;

                if (chunk.Count < ChunkSize)
                    continue;

                await SettleAsync(_journal, chunk, flushChild, ct).ConfigureAwait(false);
                if (time.GetElapsedTime(started) >= budget)
                {
                    result = RedeliveryResult.BudgetReached;
                    break;
                }
            }

            var through = await SettleAsync(_journal, chunk, flushChild, ct).ConfigureAwait(false);
            if (through > 0)
                await _journal.TruncateAsync(through, ct).ConfigureAwait(false);
            if (refused)
                result = RedeliveryResult.Refused;

            // The journal is the truth and the count only follows it: a write that failed part-way
            // may have been recorded anyway, and a damaged record is never enumerated.
            if (result == RedeliveryResult.Complete)
                AddPending(-Pending);
            else if (Pending < 1)
                AddPending(1 - Pending);
            return result;
        }
        catch (Exception ex)
        {
            // Whatever the child took in this group is in its buffer. Its next flush settles it.
            foreach (var (sequence, evt) in chunk.Accepted)
            {
                _heldByChild.Add(sequence);
                _offered[evt] = sequence;
            }

            if (chunk.Accepted.Count > 0)
                _interrupted = chunk;
            if (ex is OperationCanceledException)
                throw;

            logger.LogWarning(ex,
                "Redelivery to storage sink {Sink} stopped; {UndeliveredCount} events stay recorded in {Directory}",
                sinkName, Pending, directory);
            return RedeliveryResult.Refused;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_journal is null)
                return;
            await _journal.DisposeAsync().ConfigureAwait(false);
            _journal = null;
            AddPending(-Pending);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Returns whether the child can be offered the next event.
    private async Task<bool> OfferAsync(
        WriteAheadLog journal,
        WalRecord record,
        Chunk chunk,
        Func<MarketEvent, CancellationToken, Task<RedeliveryOutcome>> deliver,
        CancellationToken ct)
    {
        if (!_heldByChild.Contains(record.Sequence))
        {
            var evt = Read(journal, record);
            if (evt is not null)
            {
                var outcome = await deliver(evt, ct).ConfigureAwait(false);
                if (outcome.Accepted)
                    chunk.Accepted.Add((record.Sequence, evt));
                else
                    chunk.Refused.Add(evt);

                chunk.Through = record.Sequence;
                chunk.Count++;
                return outcome.CanContinue;
            }
        }

        chunk.Through = record.Sequence;
        chunk.Count++;
        return true;
    }

    private MarketEvent? Read(WriteAheadLog journal, WalRecord record)
    {
        Exception? error = null;
        try
        {
            if (record.DeserializePayload<MarketEvent>() is { } evt)
            {
                Parts?.RestoreBacklogPosition(record.RecordType, evt);
                return evt;
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            error = ex;
        }

        journal.ReportUnreadablePayload();
        logger.LogError(error,
            "Undelivered event {Sequence} for storage sink {Sink} cannot be redelivered; that sink has a gap",
            record.Sequence, sinkName);
        return null;
    }

    // Makes a group durable in the child, then drops it from the journal. A refused event moves
    // to the back so that one event a sink can never store does not block the rest.
    private async Task<long> SettleAsync(
        WriteAheadLog journal, Chunk chunk, Func<CancellationToken, Task> flushChild, CancellationToken ct)
    {
        if (chunk.Count == 0)
            return chunk.Settled;

        if (chunk.Accepted.Count > 0)
            await flushChild(ct).ConfigureAwait(false);
        foreach (var refused in chunk.Refused)
        {
            await AppendAsync(journal, refused, ct).ConfigureAwait(false);
            AddPending(1);
        }

        await journal.CommitAsync(chunk.Through, ct).ConfigureAwait(false);
        _unflushed = false;

        var through = chunk.Through;
        _heldByChild.RemoveWhere(sequence => sequence <= through);
        AddPending(-chunk.Count);
        chunk.Reset(settled: through);
        return through;
    }

    private async Task AppendAsync(WriteAheadLog journal, MarketEvent evt, CancellationToken ct)
    {
        var type = Parts?.BacklogRecordType(evt) ?? RecordType;
        var record = await journal.AppendAsync(evt, type, ct).ConfigureAwait(false);
        _lastSequence = record.Sequence;
        _unflushed = true;
    }

    private async Task<WriteAheadLog> OpenAsync(CancellationToken ct)
    {
        if (_journal is not null)
            return _journal;

        var journal = new WriteAheadLog(directory, new WalOptions
        {
            SyncMode = WalSyncMode.BatchedSync,
            MaxWalFileSizeBytes = 16 * 1024 * 1024,
            ArchiveAfterTruncate = false
        });
        try
        {
            await journal.InitializeAsync(ct).ConfigureAwait(false);
            long found = 0;
            await foreach (var record in journal.GetUncommittedRecordsAsync(ct).ConfigureAwait(false))
            {
                Parts?.RestoreBacklogPosition(record.RecordType, null);
                found++;
                _lastSequence = Math.Max(_lastSequence, record.Sequence);
            }

            if (found > 0)
            {
                logger.LogWarning(
                    "Storage sink {Sink} still owes {UndeliveredCount} events from an earlier run; they will be redelivered",
                    sinkName, found);
            }

            AddPending(found);
            return _journal = journal;
        }
        catch
        {
            await journal.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void AddPending(long change)
    {
        Interlocked.Add(ref _pending, change);
        StorageSinkMetrics.UndeliveredEvents.WithLabels(sinkName).Inc(change);
    }

    private sealed class Chunk
    {
        public readonly List<(long Sequence, MarketEvent Event)> Accepted = [];
        public readonly List<MarketEvent> Refused = [];
        public long Through;
        public long Settled;
        public int Count;

        public void Reset(long settled)
        {
            Accepted.Clear();
            Refused.Clear();
            Count = 0;
            Settled = settled;
        }
    }
}
