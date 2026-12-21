using Meridian.Contracts.Integrations;

namespace Meridian.Storage.FundAccounts;

/// <summary>The host supplies a shared, persistent, purpose-isolated key ring for protected continuations.</summary>
public interface IFinancialCursorProtector
{
    byte[] Protect(string scope, string cursor);
    string Unprotect(string scope, byte[] value);
}

public sealed record FinancialSyncLease(FinancialSyncRequest Request, Guid RunId, Guid WorkerId, long Fence,
    int Attempt, FinancialSyncCheckpoint Checkpoint);
public sealed record FinancialSyncClaim(FinancialSyncRun Run, FinancialSyncLease? Lease);
public sealed record FinancialRecovery(Guid RunId, long ExpectedVersion, bool Revalidate, string? RefetchReason = null);
public sealed record FinancialMonitorScope(FinancialSyncScope Scope, IReadOnlyList<FinancialAccountBinding> Accounts);

/// <summary>Every mutating operation is bound to a scope and the live execution fence.</summary>
public partial interface IFinancialSyncStore
{
    Task<FinancialActivityClaim?> ClaimActivityAsync(FinancialMonitorScope access, CancellationToken ct);
    Task CompleteActivityAsync(FinancialMonitorScope access, FinancialActivityClaim claim, CancellationToken ct);
    Task FailActivityAsync(FinancialMonitorScope access, FinancialActivityClaim claim, bool invalidEvidence, CancellationToken ct);
    Task RetryActivityAsync(FinancialMonitorScope access, Guid runId, long version, FinancialDeliveryRetry retry,
        string actor, CancellationToken ct);
    Task<FinancialSyncClaim> BeginAsync(FinancialSyncRequest request, FinancialRecovery? recovery, CancellationToken ct);
    Task<FinancialSyncLease> RestartAsync(FinancialSyncLease lease, CancellationToken ct);
    Task RenewAsync(FinancialSyncLease lease, CancellationToken ct);
    Task StageAsync(FinancialSyncLease lease, FinancialSyncPage page, CancellationToken ct);
    Task<IReadOnlyList<FinancialSyncPage>> ReadStagedAsync(FinancialSyncLease lease, CancellationToken ct);
    Task<FinancialSyncRun> FailAsync(FinancialSyncLease lease, FinancialSyncStatus status, string code, CancellationToken ct);
    Task<FinancialSyncRun?> FindAsync(FinancialSyncScope scope, Guid runId, CancellationToken ct);
    Task<IReadOnlyList<FinancialSyncRun>> ListAsync(FinancialMonitorScope access, int offset, int limit, CancellationToken ct);
}
