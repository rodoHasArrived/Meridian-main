using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundAccounts;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>
/// Manages fund accounts (custodian and bank) including CRUD, balance snapshots,
/// statement ingestion, and account-level reconciliation.
/// Every fund may hold multiple accounts of each type.
/// </summary>
public interface IFundAccountService
{
    // ── Account CRUD ──────────────────────────────────────────────────────────────

    Task<AccountSummaryDto> CreateAccountAsync(
        CreateAccountRequest request, CancellationToken ct = default);

    Task<AccountSummaryDto?> GetAccountAsync(
        Guid accountId, CancellationToken ct = default);

    Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsAsync(
        AccountStructureQuery query, CancellationToken ct = default);

    Task<AccountSummaryDto?> UpdateCustodianDetailsAsync(
        Guid accountId,
        UpdateCustodianAccountDetailsRequest request,
        CancellationToken ct = default);

    Task<AccountSummaryDto?> UpdateBankDetailsAsync(
        Guid accountId,
        UpdateBankAccountDetailsRequest request,
        CancellationToken ct = default);

    Task<AccountSummaryDto?> DeactivateAccountAsync(
        Guid accountId, string deactivatedBy, CancellationToken ct = default);

    // ── Fund-level multi-account views ────────────────────────────────────────────

    /// Returns all accounts for a fund, grouped by type.
    Task<FundAccountsDto> GetFundAccountsAsync(
        Guid fundId, CancellationToken ct = default);

    // ── Balance snapshots ─────────────────────────────────────────────────────────

    Task<AccountBalanceSnapshotDto> RecordBalanceSnapshotAsync(
        RecordAccountBalanceSnapshotRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceHistoryAsync(
        Guid accountId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default);

    Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(
        Guid accountId, CancellationToken ct = default);

    // ── Statement ingestion ───────────────────────────────────────────────────────

    Task<CustodianStatementBatchDto> IngestCustodianStatementAsync(
        IngestCustodianStatementRequest request, CancellationToken ct = default);

    Task<BankStatementBatchDto> IngestBankStatementAsync(
        IngestBankStatementRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<CustodianPositionLineDto>> GetCustodianPositionsAsync(
        Guid accountId, DateOnly asOfDate, CancellationToken ct = default);

    /// <summary>The accepted full statement in force on <paramref name="asOf"/>, with its position lines.</summary>
    Task<CustodianHoldingSnapshotDto?> GetCustodianSnapshotAsync(
        Guid accountId, DateOnly asOf, DateTimeOffset? knownAt = null, CancellationToken ct = default)
        => Task.FromException<CustodianHoldingSnapshotDto?>(new NotSupportedException("Accepted custodian snapshots are unavailable."));

    Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesAsync(
        Guid accountId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken ct = default);

    /// <summary>
    /// Every line of the statements and feed deliveries whose header carries <paramref name="statementDate"/>. See
    /// <see cref="BankStatementClosingBalanceAuthority.ForStatementDate"/>, which stores without such a read use.
    /// </summary>
    async Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesForStatementDateAsync(
        Guid accountId, DateOnly statementDate, CancellationToken ct = default)
        => BankStatementClosingBalanceAuthority.ForStatementDate(
            await GetBankStatementLinesAsync(accountId, ct: ct).ConfigureAwait(false), statementDate).ToArray();

    /// <summary>
    /// The bank lines that can decide one question about the account, for
    /// <see cref="BankStatementClosingBalanceAuthority"/> to choose from. The default returns the whole history.
    /// </summary>
    async Task<BankStatementEvidence> GetBankStatementEvidenceAsync(
        Guid accountId, BankStatementEvidenceScope scope, CancellationToken ct = default)
    {
        var lines = await GetBankStatementLinesAsync(accountId, ct: ct).ConfigureAwait(false);
        return new(lines, lines.Count);
    }

    // ── Reconciliation ────────────────────────────────────────────────────────────

    Task<AccountReconciliationRunDto> ReconcileAccountAsync(
        ReconcileAccountRequest request, CancellationToken ct = default);

    /// <summary>
    /// Retains an operator's check of the account against its statement for one date. A difference stays an
    /// open break until a later check of the same date agrees.
    /// </summary>
    Task<AccountReconciliationRunDto> RecordStatementTieOutAsync(
        RecordStatementTieOutRequest request, CancellationToken ct = default)
        => Task.FromException<AccountReconciliationRunDto>(new NotSupportedException("Statement checks cannot be recorded by this account authority."));

    Task<IReadOnlyList<AccountReconciliationRunDto>> GetReconciliationRunsAsync(
        Guid accountId, CancellationToken ct = default);

    /// <summary>Reads retained results for the exact account set in one batch; openOnly excludes
    /// superseded, matched and unverified observations without changing their history.</summary>
    Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsForAccountsAsync(
        IReadOnlyCollection<Guid> accountIds, bool openOnly = false, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<AccountReconciliationResultDto>>(
            new NotSupportedException("This account authority does not support batched reconciliation results."));

    Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsAsync(
        Guid reconciliationRunId, CancellationToken ct = default);

    Task<IReadOnlyList<PositionReconciliationBreakDto>> GetOpenPositionBreaksAsync(
        Guid accountId, CancellationToken ct = default);

    Task<IReadOnlyList<CashReconciliationBreakDto>> GetOpenCashBreaksAsync(
        Guid accountId, CancellationToken ct = default);

    Task<IReadOnlyList<AccountReconciliationBreakDto>> GetOpenBreaksAsync(
        Guid accountId, CancellationToken ct = default);

    // ── Sync history and readiness ───────────────────────────────────────────

    Task<AccountSyncHistoryEntryDto> RecordSyncHistoryAsync(
        RecordAccountSyncHistoryRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<AccountSyncHistoryEntryDto>> GetSyncHistoryAsync(
        Guid accountId,
        string? capability = null,
        CancellationToken ct = default);

    Task<AccountSyncHistoryEntryDto?> GetLatestSyncHistoryAsync(
        Guid accountId,
        string? capability = null,
        CancellationToken ct = default);

    Task<AccountReadinessSnapshotDto?> GetReadinessAsync(
        Guid accountId,
        CancellationToken ct = default);

    // ── Margin snapshots ────────────────────────────────────────────────────

    Task<MarginSnapshotDto> RecordMarginSnapshotAsync(
        RecordMarginSnapshotRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<MarginSnapshotDto>> GetMarginSnapshotsAsync(
        Guid accountId,
        CancellationToken ct = default);

    Task<MarginSnapshotDto?> GetLatestMarginSnapshotAsync(
        Guid accountId,
        CancellationToken ct = default);
}
