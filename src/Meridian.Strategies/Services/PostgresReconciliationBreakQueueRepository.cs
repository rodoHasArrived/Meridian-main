using Meridian.Contracts.Operations;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

/// <summary>
/// Durable, multi-user reconciliation break queue stored in PostgreSQL with one row per break.
/// Casework behavior is identical to <see cref="FileReconciliationBreakQueueRepository"/>: both
/// run the shared <see cref="ReconciliationBreakQueueRepository"/> rules and differ only in the
/// persistence port.
/// </summary>
/// <remarks>
/// Concurrency posture: optimistic per-break row versions. Casework on different breaks commits
/// concurrently from any number of processes; a commit that lost a race on a break (or on state its
/// decision read) is re-run against the winner's state, so a stale expected version returns the
/// ordinary <see cref="Meridian.Contracts.Workstation.ReconciliationBreakQueueTransitionStatus.Conflict"/>
/// result. Close-scope checkpoints, seals, recovery, and reopen hold an exclusive session advisory
/// lock across processes. Within one process an instance still serializes its own operations.
/// </remarks>
public sealed class PostgresReconciliationBreakQueueRepository : ReconciliationBreakQueueRepository
{
    public PostgresReconciliationBreakQueueRepository(
        ReconciliationBreakQueueStoreOptions options,
        ILogger<PostgresReconciliationBreakQueueRepository> logger,
        IReconciliationSlaPolicyProvider? slaPolicyProvider = null,
        IReconciliationSlaCalendarResolver? slaCalendarResolver = null,
        IPreparerAttestationReferenceClassifier? preparerAttestationReferences = null)
        : this(CreateStateStore(options), logger, slaPolicyProvider, slaCalendarResolver, preparerAttestationReferences)
    {
    }

    private PostgresReconciliationBreakQueueRepository(
        PostgresReconciliationBreakQueueStateStore stateStore,
        ILogger<PostgresReconciliationBreakQueueRepository> logger,
        IReconciliationSlaPolicyProvider? slaPolicyProvider,
        IReconciliationSlaCalendarResolver? slaCalendarResolver,
        IPreparerAttestationReferenceClassifier? preparerAttestationReferences)
        : base(stateStore, logger, slaPolicyProvider, slaCalendarResolver, preparerAttestationReferences)
    {
        StateStore = stateStore;
    }

    internal PostgresReconciliationBreakQueueStateStore StateStore { get; }

    private static PostgresReconciliationBreakQueueStateStore CreateStateStore(ReconciliationBreakQueueStoreOptions options)
        => new(options, CreateJsonOptions());
}
