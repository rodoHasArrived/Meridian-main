namespace Meridian.Contracts.Workstation;

/// <summary>Server-owned shared close evidence check at each publication or ledger-lock boundary.</summary>
public interface IClosePublicationReadinessGuard
{
    Task<IReadOnlyList<OperationsWorkflowBlockerDto>> ValidateWithEvidenceAsync(
        Guid workflowId, long expectedVersion, CloseReadinessScopeDto? scope, Action<IReadOnlyList<string>> capture,
        string? tenantId = null, string? companyId = null, CancellationToken ct = default)
        => ValidateAsync(workflowId, expectedVersion, scope, tenantId, companyId, ct);

    Task<IReadOnlyList<OperationsWorkflowBlockerDto>> ValidateAsync(
        Guid workflowId,
        long expectedVersion,
        CloseReadinessScopeDto? scope,
        string? tenantId = null,
        string? companyId = null,
        CancellationToken ct = default);
}

/// <summary>
/// Re-read financial contributors and the shared book's membership and workflow snapshots
/// under the reconciliation freeze. Never invoke a workflow mutation or acquire another close lease.
/// </summary>
public interface IFinancialCloseEvidenceVerifier
{
    Task<bool> MatchesFinancialEvidenceAsync(CloseReadinessScopeDto scope, string expectedVersion,
        string? tenantId, string? companyId, CancellationToken ct);
}
