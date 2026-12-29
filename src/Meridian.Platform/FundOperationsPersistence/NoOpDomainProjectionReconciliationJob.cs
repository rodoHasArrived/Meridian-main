namespace Meridian.Platform.FundOperationsPersistence;

/// <summary>Supplies an empty discrepancy result for a domain without a configured reconciliation implementation.</summary>
public sealed class NoOpDomainProjectionReconciliationJob(FundOperationsDomain domain) : IDomainProjectionReconciliationJob
{
    public FundOperationsDomain Domain { get; } = domain;

    public Task<IReadOnlyList<ProjectionDiscrepancy>> ReconcileAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ProjectionDiscrepancy>>([]);
}
