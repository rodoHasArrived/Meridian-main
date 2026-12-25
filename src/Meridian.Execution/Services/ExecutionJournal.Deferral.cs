namespace Meridian.Execution.Services;

// Entries appended ahead of their flush. An order writes several records before its broker call and
// needs all of them on disk at that call, not one by one, so the last append can flush the rest.
public sealed partial class ExecutionJournal
{
    // Entries on disk are always the first _durableCount: appends and flushes happen in list order.
    // A failed flush leaves the later ones here and in the log, which writes them again next time.
    private int _durableCount;
    private readonly HashSet<Guid> _deferredAttempts = [];

    /// <summary>
    /// Appends an entry without waiting for the disk. It becomes durable with the next ordinary append
    /// or <see cref="EnsureDurableAsync"/>, and readers do not see it before then. The caller must
    /// reach one of those before it routes the order, records related state elsewhere, or returns.
    /// </summary>
    internal Task AppendDeferredAsync(ExecutionJournalEntry entry, CancellationToken ct) => AppendCoreAsync(entry, false, true, ct);

    /// <summary>
    /// Puts every entry of <paramref name="attemptId"/> on disk. Does nothing when a flush, from this
    /// attempt or a concurrent one, has already covered them.
    /// </summary>
    internal async Task EnsureDurableAsync(Guid attemptId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_deferredAttempts.Contains(attemptId))
                await FlushDeferredLockedAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Puts every waiting entry on disk, whichever attempt it belongs to. <paramref name="ct"/> stops
    /// the wait for the journal, not a flush that has begun: interrupting one would fault its segment.
    /// </summary>
    internal async Task EnsureAllDurableAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        { await FlushDeferredLockedAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The orders in <paramref name="scope"/> that have any entry here, including entries that are
    /// still waiting for a flush and that <see cref="ReadAsync"/> leaves out. Use it to decide that the
    /// journal does not know an order: the OMS lists an order as soon as its first entries are appended.
    /// </summary>
    public async Task<IReadOnlySet<(Guid? AccountId, string OrderId)>> GetKnownOrdersAsync(
        string scope, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            return _entries.Where(entry => entry.Scope == scope).Select(entry => (entry.AccountId, entry.OrderId)).ToHashSet();
        }
        finally { _gate.Release(); }
    }

    private async Task FlushDeferredLockedAsync(CancellationToken ct)
    {
        if (_durableCount == _entries.Count)
            return;
        await _wal.FlushAsync(ct).ConfigureAwait(false);
        MarkAllDurableLocked();
    }

    private void NoteAppendedLocked(ExecutionJournalEntry entry, bool deferred)
    {
        if (!deferred)
            MarkAllDurableLocked();
        else if (entry.AttemptId is { } attemptId)
            _deferredAttempts.Add(attemptId);
    }

    private void MarkAllDurableLocked()
    {
        _durableCount = _entries.Count;
        _deferredAttempts.Clear();
    }
}
