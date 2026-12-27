using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>Retains reconciliation run details and coordinates observation continuity against run history.</summary>
[RequiresProductionCapability(typeof(IDurableReconciliationRunRepository))]
public interface IReconciliationRunRepository
{
    /// <summary>
    /// Upserts within one host data partition. The reconciliation ID belongs to one strategy run
    /// and bank entity. Retrying the same observation preserves its position among tied timestamps.
    /// No method on this interface provides a cross-tenant lookup or a journal transaction.
    /// </summary>
    Task SaveAsync(ReconciliationRunDetail detail, CancellationToken ct = default);

    /// <summary>
    /// Atomically upserts a run and recomputes first-observation continuity against the complete
    /// retained history for the strategy run. Implementations must serialize this operation with
    /// competing writers and return the exact persisted detail.
    /// </summary>
    Task<ReconciliationRunDetail> SaveWithFirstObservationContinuityAsync(
        ReconciliationRunDetail detail,
        CancellationToken ct = default) =>
        throw new NotSupportedException(
            "This reconciliation repository does not implement atomic first-observation continuity. " +
            "Implement SaveWithFirstObservationContinuityAsync before using ReconciliationRunService writes.");

    /// <summary>
    /// Executes a callback while the latest retained snapshot for a strategy run is protected from
    /// competing repository writes. Implementations must hold the same mutation lease used by
    /// <see cref="SaveWithFirstObservationContinuityAsync"/> until the callback completes. The
    /// callback must not re-enter this repository; implementations should fail fast on re-entry.
    /// </summary>
    Task<TResult> ExecuteWithLatestForRunLeaseAsync<TResult>(
        string runId,
        Func<ReconciliationRunDetail?, CancellationToken, Task<TResult>> callback,
        CancellationToken ct = default) =>
        throw new NotSupportedException(
            "This reconciliation repository does not implement leased latest-snapshot reads. " +
            "Implement ExecuteWithLatestForRunLeaseAsync before using reconciliation governance decisions.");

    Task<ReconciliationRunDetail?> GetByIdAsync(string reconciliationRunId, CancellationToken ct = default);

    Task<ReconciliationRunDetail?> GetLatestForRunAsync(string runId, CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationRunSummary>> GetHistoryForRunAsync(string runId, CancellationToken ct = default);
}

/// <summary>
/// Production history survives reopening. A durable implementation must supply the two
/// atomic operations instead of inheriting compatibility defaults. Verify behavior using
/// the run repository contract and restart tests before registering an implementation.
/// </summary>
public interface IDurableReconciliationRunRepository : IReconciliationRunRepository
{
    abstract Task<ReconciliationRunDetail> IReconciliationRunRepository.SaveWithFirstObservationContinuityAsync(
        ReconciliationRunDetail detail, CancellationToken ct);

    abstract Task<TResult> IReconciliationRunRepository.ExecuteWithLatestForRunLeaseAsync<TResult>(
        string runId, Func<ReconciliationRunDetail?, CancellationToken, Task<TResult>> callback, CancellationToken ct);
}
