using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundAccounts;

namespace Meridian.PortfolioRecords.Accounts;

/// <summary>
/// Queries account records, balances, statements, reconciliation results, sync history, and readiness snapshots.
/// </summary>
public interface IAccountQueryService
{
    Task<AccountSummaryDto?> GetAccountAsync(Guid accountId, CancellationToken ct = default);
    Task<IReadOnlyList<AccountSummaryDto>> ListAccountsAsync(AccountTypeDto? accountType, bool? isActive, string? currency, CancellationToken ct = default);
    Task<FundAccountsDto> GetFundAccountsAsync(Guid fundId, CancellationToken ct = default);
    Task<IReadOnlyList<AccountSettlementInstructionView>> ListSettlementInstructionsAsync(Guid? accountId = null, CancellationToken ct = default);
    Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceTimelineAsync(Guid accountId, DateOnly? fromDate = null, DateOnly? toDate = null, CancellationToken ct = default);
    Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(Guid accountId, CancellationToken ct = default);
    Task<IReadOnlyList<AccountOpenBreakView>> ListOpenBreaksAsync(Guid? accountId = null, CancellationToken ct = default);
    Task<IReadOnlyList<CustodianPositionLineDto>> GetCustodianPositionsAsync(Guid accountId, DateOnly asOfDate, CancellationToken ct = default);
    Task<CustodianHoldingSnapshotDto?> GetCustodianSnapshotAsync(Guid accountId, DateOnly asOf,
        DateTimeOffset? knownAt = null, CancellationToken ct = default)
        => Task.FromException<CustodianHoldingSnapshotDto?>(new NotSupportedException("Accepted custodian snapshots are unavailable."));
    Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesAsync(Guid accountId, DateOnly? fromDate = null, DateOnly? toDate = null, CancellationToken ct = default);

    /// <summary>
    /// The bank lines that can decide one question about the account, for the shared closing-balance rules to
    /// choose from. The default returns the whole history.
    /// </summary>
    async Task<BankStatementEvidence> GetBankStatementEvidenceAsync(Guid accountId, BankStatementEvidenceScope scope, CancellationToken ct = default)
    {
        var lines = await GetBankStatementLinesAsync(accountId, ct: ct).ConfigureAwait(false);
        return new(lines, lines.Count);
    }

    Task<IReadOnlyList<AccountReconciliationRunDto>> GetReconciliationRunsAsync(Guid accountId, CancellationToken ct = default);
    /// <summary>Reads retained results for the exact account set in one batch; openOnly excludes
    /// superseded, matched and unverified observations without changing their history.</summary>
    Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsForAccountsAsync(
        IReadOnlyCollection<Guid> accountIds, bool openOnly = false, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<AccountReconciliationResultDto>>(
            new NotSupportedException("This account authority does not support batched reconciliation results."));

    Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsAsync(Guid reconciliationRunId, CancellationToken ct = default);
    Task<IReadOnlyList<AccountSyncHistoryEntryDto>> GetSyncHistoryAsync(Guid accountId, string? capability = null, CancellationToken ct = default);
    Task<AccountSyncHistoryEntryDto?> GetLatestSyncHistoryAsync(Guid accountId, string? capability = null, CancellationToken ct = default);
    Task<AccountReadinessSnapshotDto?> GetReadinessAsync(Guid accountId, CancellationToken ct = default);
    Task<IReadOnlyList<MarginSnapshotDto>> GetMarginSnapshotsAsync(Guid accountId, CancellationToken ct = default);
    Task<MarginSnapshotDto?> GetLatestMarginSnapshotAsync(Guid accountId, CancellationToken ct = default);
}

public sealed record AccountSettlementInstructionView(Guid AccountId, string InstructionType, string? Reference, string? Institution);
public sealed record AccountOpenBreakView(Guid AccountId, Guid ReconciliationRunId, Guid ResultId, string CheckLabel, string Category, decimal? Variance, string Reason);
