using Meridian.Contracts.FundStructure;

namespace Meridian.Storage.FundAccounts;

/// <summary>
/// Persistence interface for fund account data.
/// Implemented by <c>PostgresFundAccountStore</c> when a connection string is configured.
/// </summary>
public interface IFundAccountStore
{
    // Account definition
    /// <summary>
    /// Atomically inserts a new account, returning false when its identity already exists.
    /// An existing account must never be updated by this operation.
    /// </summary>
    Task<bool> TryCreateAccountAsync(AccountSummaryDto account, CancellationToken ct = default)
        => Task.FromException<bool>(
            new NotSupportedException("This fund-account store does not support atomic account creation."));

    Task UpsertAccountAsync(AccountSummaryDto account, CancellationToken ct = default);
    Task<AccountSummaryDto?> GetAccountAsync(Guid accountId, CancellationToken ct = default);
    Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsAsync(AccountStructureQuery query, CancellationToken ct = default);

    /// <summary>
    /// Enumerates matching accounts across every tenant, deliberately bypassing the ambient
    /// caller-tenant read predicate that <see cref="QueryAccountsAsync"/> applies.
    ///
    /// <para>This exists for one caller: the authoritative scope fan-out authority, which has to
    /// answer "which tenants does this security-level fact reach?" and would otherwise get a
    /// caller-scoped answer that looks complete while omitting every other tenant's holdings.
    /// Nothing read here may be returned to a caller — the authority reports only whether the
    /// affected set is confined to the caller's own scope, never what the other scopes are.</para>
    ///
    /// <para>The default implementation fails closed so a store that cannot honour the
    /// cross-tenant contract can never be mistaken for one that returned an empty set.</para>
    /// </summary>
    Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsAcrossTenantsAsync(
        AccountStructureQuery query,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<AccountSummaryDto>>(
            new NotSupportedException(
                "This fund-account store cannot enumerate accounts across tenants."));

    // Balance snapshots
    Task InsertBalanceSnapshotAsync(AccountBalanceSnapshotDto snapshot, CancellationToken ct = default);
    /// <summary>Latest as-of date, with recording time breaking ties. SQL stores can bound the read.</summary>
    async Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(Guid accountId, CancellationToken ct = default)
    {
        var history = await GetBalanceHistoryAsync(accountId, null, null, ct).ConfigureAwait(false);
        return history.OrderByDescending(s => s.AsOfDate).ThenByDescending(s => s.RecordedAt).FirstOrDefault();
    }

    Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceHistoryAsync(Guid accountId, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct = default);

    // Statement ingestion
    Task InsertCustodianStatementBatchAsync(CustodianStatementBatchDto batch, IReadOnlyList<CustodianPositionLineDto> lines, CancellationToken ct = default);
    Task InsertBankStatementBatchAsync(BankStatementBatchDto batch, IReadOnlyList<BankStatementLineDto> lines, CancellationToken ct = default);
    Task<BankStatementBatchDto?> GetBankStatementBatchAsync(Guid accountId, Guid batchId, CancellationToken ct = default)
        => Task.FromException<BankStatementBatchDto?>(new NotSupportedException("Retained bank statement batches are unavailable."));
    Task<IReadOnlyList<CustodianPositionLineDto>> GetCustodianPositionsAsync(Guid accountId, DateOnly asOfDate, CancellationToken ct = default);
    Task<IReadOnlyList<CustodianStatementBatchDto>> GetCustodianStatementBatchesAsync(Guid accountId, DateOnly asOfDate, CancellationToken ct = default);
    Task<CustodianHoldingSnapshotDto?> GetCustodianSnapshotAsync(Guid accountId, DateOnly asOf,
        DateTimeOffset? knownAt = null, CancellationToken ct = default)
        => Task.FromException<CustodianHoldingSnapshotDto?>(new NotSupportedException("Accepted custodian snapshots are unavailable."));
    Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesAsync(Guid accountId, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct = default);

    /// <summary>
    /// Every line of every statement and feed delivery whose header carries <paramref name="statementDate"/>,
    /// whatever dates the lines themselves have. All revisions are returned; the caller decides which one counts.
    /// </summary>
    Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesForStatementDateAsync(Guid accountId, DateOnly statementDate, CancellationToken ct = default);

    /// <summary>The lines that can decide one question, read as one snapshot. See <see cref="BankStatementEvidence"/>.</summary>
    Task<BankStatementEvidence> GetBankStatementEvidenceAsync(Guid accountId, BankStatementEvidenceScope scope, CancellationToken ct = default);

    // Reconciliation
    Task InsertReconciliationRunAsync(AccountReconciliationRunDto run, IReadOnlyList<AccountReconciliationResultDto> results, CancellationToken ct = default);
    Task<IReadOnlyList<AccountReconciliationRunDto>> GetReconciliationRunsAsync(Guid accountId, CancellationToken ct = default);
    /// <summary>Reads retained results for the exact account set in one batch; openOnly excludes
    /// superseded, matched and unverified observations without changing their history.</summary>
    Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsForAccountsAsync(
        IReadOnlyCollection<Guid> accountIds, bool openOnly = false, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<AccountReconciliationResultDto>>(
            new NotSupportedException("This account authority does not support batched reconciliation results."));

    Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsAsync(Guid reconciliationRunId, CancellationToken ct = default);

    // Sync history
    /// <summary>Atomically deduplicates within account/capability/correlation and returns the retained outcome.
    /// Completed outcomes cannot regress under delayed or simultaneous retries.</summary>
    Task<AccountSyncHistoryEntryDto> UpsertSyncHistoryAsync(AccountSyncHistoryEntryDto entry, CancellationToken ct = default)
        => Task.FromException<AccountSyncHistoryEntryDto>(
            new NotSupportedException("This fund-account store does not support atomic sync-history upsert."));
    Task InsertSyncHistoryAsync(AccountSyncHistoryEntryDto entry, CancellationToken ct = default);
    Task<IReadOnlyList<AccountSyncHistoryEntryDto>> GetSyncHistoryAsync(Guid accountId, string? capability, CancellationToken ct = default);

    // Margin snapshots
    /// <summary>Writes a margin snapshot keyed by account and effective time and returns the retained
    /// snapshot ID. A row already at that time is replaced only by the same snapshot identity or the same
    /// correlation ID (case-insensitive), so a concurrent correlated first delivery converges on the row
    /// that won; any other occupant is rejected.</summary>
    Task<Guid> UpsertMarginSnapshotAsync(MarginSnapshotDto snapshot, CancellationToken ct = default);
    Task<IReadOnlyList<MarginSnapshotDto>> GetMarginSnapshotsAsync(Guid accountId, CancellationToken ct = default);
}
