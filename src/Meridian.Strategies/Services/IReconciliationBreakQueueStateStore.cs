namespace Meridian.Strategies.Services;

/// <summary>
/// Persistence port behind <see cref="ReconciliationBreakQueueRepository"/>. The repository owns
/// every casework rule and keeps the loaded queue in memory; a store only loads that state,
/// provides the cross-process mutation lease, and atomically commits a mutation.
/// </summary>
internal interface IReconciliationBreakQueueStateStore
{
    /// <summary>Display location of the legacy JSONL audit sidecar, used in integrity errors.</summary>
    string LegacyAuditLocation { get; }

    /// <summary>
    /// <see langword="true"/> when commits diff the mutated state against the state that was
    /// loaded, so the repository must attach a copy of that state to the load stamp.
    /// </summary>
    bool TracksCommittedState { get; }

    /// <summary>Whether the retained state is still exactly the version identified by <paramref name="loadedStamp"/>.</summary>
    ValueTask<bool> IsCurrentAsync(object? loadedStamp, CancellationToken ct);

    /// <summary>Reads and envelope-validates the retained state and reports the version read.</summary>
    Task<ReconciliationBreakQueueStoredState> ReadAsync(CancellationToken ct);

    /// <summary>Opens the legacy audit sidecar for one-time migration, or <see langword="null"/> when there is none.</summary>
    Task<TextReader?> OpenLegacyAuditAsync(CancellationToken ct);

    /// <summary>Acquires the lease that brackets one load-decide-commit mutation.</summary>
    Task<IAsyncDisposable> AcquireMutationLeaseAsync(ReconciliationBreakQueueLeaseKind kind, CancellationToken ct);

    /// <summary>Binds the repository's normalized in-memory copy of a freshly loaded state to its stamp.</summary>
    object? AttachCommittedState(object? stamp, ReconciliationBreakQueueRepository.RepositoryState state);

    /// <summary>
    /// Atomically retains a mutation and returns the stamp of the committed state. Throws
    /// <see cref="ReconciliationBreakQueueConcurrencyException"/> when a concurrent writer
    /// committed a conflicting change after the state was loaded; nothing is retained then.
    /// </summary>
    Task<object?> CommitAsync(ReconciliationBreakQueueCommit commit, CancellationToken ct);
}

/// <summary>State read from a store. <see cref="Snapshot"/> is <see langword="null"/> when nothing has been retained.</summary>
internal sealed record ReconciliationBreakQueueStoredState(
    ReconciliationBreakQueueRepository.BreakQueueSnapshot? Snapshot,
    bool LegacyAuditPresent,
    object? Stamp);

/// <summary>One commit request: the full snapshot (file store) and the mutated state (row stores).</summary>
internal sealed record ReconciliationBreakQueueCommit(
    object? LoadedStamp,
    Func<ReconciliationBreakQueueRepository.BreakQueueSnapshot> BuildSnapshot,
    ReconciliationBreakQueueRepository.RepositoryState? Current,
    ReconciliationBreakQueueCommitIsolation Isolation,
    IReadOnlyCollection<string> DependentBreakIds);

internal enum ReconciliationBreakQueueLeaseKind
{
    /// <summary>Ordinary casework, lineage, and bulk mutation.</summary>
    Mutation,

    /// <summary>Close-scope checkpoint, seal, recovery, and reopen; always exclusive across processes.</summary>
    CloseScope
}

/// <summary>What a concurrent commit may have changed without invalidating this mutation's decisions.</summary>
internal enum ReconciliationBreakQueueCommitIsolation
{
    /// <summary>Nothing: any intervening commit is a conflict and the mutation is re-run.</summary>
    Serialized,

    /// <summary>
    /// Other breaks only. The mutation's decisions read only its dependent breaks, its own command
    /// receipt, and close-scope locks, so it may commit if those rows are unchanged since load.
    /// </summary>
    BreakScoped,

    /// <summary>
    /// Anything except the close-scope locks the mutation changes; used only while the exclusive
    /// close-scope lease is held.
    /// </summary>
    CloseScopeScoped
}

/// <summary>
/// A reconciliation queue commit lost an optimistic-concurrency race: another writer changed state
/// this mutation depended on after it was loaded. Nothing was retained. The repository re-runs the
/// mutation against current state; this escapes only after repeated losses.
/// </summary>
public sealed class ReconciliationBreakQueueConcurrencyException : InvalidOperationException
{
    public ReconciliationBreakQueueConcurrencyException(string message)
        : base(message)
    {
    }

    public ReconciliationBreakQueueConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
