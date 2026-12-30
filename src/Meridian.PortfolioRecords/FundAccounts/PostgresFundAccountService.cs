using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.FundAccounts;
using static Meridian.Contracts.Text.TextPrimitives;
using static Meridian.PortfolioRecords.FundAccounts.AccountOperationRules;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>
/// PostgreSQL-backed fund account service.
/// Delegates all persistence to <see cref="IFundAccountStore"/> and preserves the
/// business-logic rules from <see cref="InMemoryFundAccountService"/>.
/// </summary>
public sealed class PostgresFundAccountService : IFundAccountService, IAccountManagementService, IAccountQueryService
{
    private readonly IFundAccountStore _store;

    public PostgresFundAccountService(IFundAccountStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    // ── Account definition ────────────────────────────────────────────────────

    public async Task<AccountSummaryDto> CreateAccountAsync(
        CreateAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var dto = new AccountSummaryDto(
            request.AccountId,
            request.AccountType,
            request.EntityId,
            request.FundId,
            request.SleeveId,
            request.VehicleId,
            request.AccountCode,
            request.DisplayName,
            request.BaseCurrency,
            request.Institution,
            IsActive: true,
            request.EffectiveFrom,
            EffectiveTo: null,
            request.PortfolioId,
            request.LedgerReference,
            request.StrategyId,
            request.RunId,
            request.OperationalStatus,
            request.CustodianDetails,
            request.BankDetails);

        if (!await _store.TryCreateAccountAsync(dto, ct).ConfigureAwait(false))
            throw new InvalidOperationException($"Account {request.AccountId} already exists.");
        return dto;
    }

    public Task<AccountSummaryDto?> GetAccountAsync(Guid accountId, CancellationToken ct = default)
        => _store.GetAccountAsync(accountId, ct);

    public Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsAsync(
        AccountStructureQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return _store.QueryAccountsAsync(query, ct);
    }

    public async Task<AccountSummaryDto?> UpdateCustodianDetailsAsync(
        Guid accountId,
        UpdateCustodianAccountDetailsRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var existing = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (existing is null)
            return null;
        EnsureAllowed(existing, "update-custodian-details");
        var updated = existing with { CustodianDetails = request.Details };
        await _store.UpsertAccountAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<AccountSummaryDto?> UpdateBankDetailsAsync(
        Guid accountId,
        UpdateBankAccountDetailsRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var existing = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (existing is null)
            return null;
        EnsureAllowed(existing, "update-bank-details");
        var updated = existing with { BankDetails = request.Details };
        await _store.UpsertAccountAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<AccountSummaryDto?> DeactivateAccountAsync(
        Guid accountId, string deactivatedBy, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var existing = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (existing is null)
            return null;
        var updated = existing with { IsActive = false, EffectiveTo = DateTimeOffset.UtcNow };
        await _store.UpsertAccountAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<FundAccountsDto> GetFundAccountsAsync(Guid fundId, CancellationToken ct = default)
    {
        var accounts = await _store.QueryAccountsAsync(
            new AccountStructureQuery { FundId = fundId, ActiveOnly = true }, ct).ConfigureAwait(false);
        return new FundAccountsDto(
            fundId,
            CustodianAccounts: accounts.Where(a => a.AccountType == AccountTypeDto.Custody).ToList(),
            BankAccounts: accounts.Where(a => a.AccountType == AccountTypeDto.Bank).ToList(),
            BrokerageAccounts: accounts.Where(a => a.AccountType == AccountTypeDto.Brokerage).ToList(),
            OtherAccounts: accounts.Where(a =>
                a.AccountType != AccountTypeDto.Custody &&
                a.AccountType != AccountTypeDto.Bank &&
                a.AccountType != AccountTypeDto.Brokerage).ToList());
    }

    // ── Balance snapshots ─────────────────────────────────────────────────────

    public async Task<AccountBalanceSnapshotDto> RecordBalanceSnapshotAsync(
        RecordAccountBalanceSnapshotRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        FundAccountStatementValidation.RequireMajorUnit(request.Currency, nameof(request.Currency));
        var account = await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        EnsureAllowed(account, "record-balance-snapshot", request.IsBackfill);

        var dto = new AccountBalanceSnapshotDto(
            Guid.NewGuid(),
            request.AccountId,
            FundId: account.FundId,
            request.AsOfDate,
            request.Currency,
            request.CashBalance,
            request.SecuritiesMarketValue,
            request.AccruedInterest,
            request.PendingSettlement,
            request.Source,
            DateTimeOffset.UtcNow,
            request.ExternalReference,
            request.UnrealizedPnl,
            request.RealizedPnl,
            request.ProviderBalanceAt,
            request.FetchedAt);

        await _store.InsertBalanceSnapshotAsync(dto, ct).ConfigureAwait(false);
        return dto;
    }

    public Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceHistoryAsync(
        Guid accountId, DateOnly? fromDate = null, DateOnly? toDate = null, CancellationToken ct = default)
        => _store.GetBalanceHistoryAsync(accountId, fromDate, toDate, ct);

    public Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(
        Guid accountId, CancellationToken ct = default)
        => _store.GetLatestBalanceSnapshotAsync(accountId, ct);

    // ── Statement ingestion ───────────────────────────────────────────────────

    public async Task<CustodianStatementBatchDto> IngestCustodianStatementAsync(
        IngestCustodianStatementRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        FundAccountStatementValidation.Validate(request);
        var account = await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        EnsureAllowed(account, "ingest-custodian-statement", request.IsBackfill, allowSuspended: true);

        var batch = new CustodianStatementBatchDto(
            request.BatchId,
            request.AccountId,
            request.AsOfDate,
            request.CustodianName,
            request.SourceFormat,
            request.Lines.Count,
            DateTimeOffset.UtcNow,
            request.LoadedBy,
            request.Authority,
            BondHoldingNormalization.ContentHash(request));

        await _store.InsertCustodianStatementBatchAsync(batch, request.Lines, ct).ConfigureAwait(false);
        var retained = await _store.GetCustodianStatementBatchesAsync(request.AccountId, request.AsOfDate, ct).ConfigureAwait(false);
        return retained.Single(b => b.BatchId == batch.BatchId);
    }

    public async Task<BankStatementBatchDto> IngestBankStatementAsync(
        IngestBankStatementRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        FundAccountStatementValidation.Validate(request);
        var account = await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        EnsureAllowed(account, "ingest-bank-statement", request.IsBackfill, allowSuspended: true);
        if (FundAccountStatementValidation.StatesMinorUnit(request))
            FundAccountStatementValidation.RequireMajorUnits(request,
                await _store.GetBankStatementLinesAsync(request.AccountId, null, null, ct).ConfigureAwait(false));

        var batch = new BankStatementBatchDto(
            request.BatchId,
            request.AccountId,
            request.StatementDate,
            request.BankName,
            request.Lines.Count,
            DateTimeOffset.UtcNow,
            request.LoadedBy,
            request.StatementRevision,
            request.IsTransactionFeed ? true : null,
            FundAccountStatementValidation.FeedReceipt(request));

        await _store.InsertBankStatementBatchAsync(batch, FundAccountStatementValidation.RetainAuthority(request), ct).ConfigureAwait(false);
        if (batch.FeedDelivery is null)
            return batch;
        return await _store.GetBankStatementBatchAsync(request.AccountId, request.BatchId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The retained bank feed delivery is unavailable after ingestion.");
    }

    public async Task<IReadOnlyList<CustodianPositionLineDto>> GetCustodianPositionsAsync(
        Guid accountId, DateOnly asOfDate, CancellationToken ct = default)
    {
        var positions = await _store.GetCustodianPositionsAsync(accountId, asOfDate, ct).ConfigureAwait(false)
            ?? Array.Empty<CustodianPositionLineDto>();
        var batches = await _store.GetCustodianStatementBatchesAsync(accountId, asOfDate, ct).ConfigureAwait(false)
            ?? Array.Empty<CustodianStatementBatchDto>();
        return AccountReconciliationChecks.SelectCustodianState(accountId, asOfDate, positions, batches).Positions;
    }

    public Task<CustodianHoldingSnapshotDto?> GetCustodianSnapshotAsync(Guid accountId, DateOnly asOf,
        DateTimeOffset? knownAt = null, CancellationToken ct = default)
        => _store.GetCustodianSnapshotAsync(accountId, asOf, knownAt, ct);

    public Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesAsync(
        Guid accountId, DateOnly? fromDate = null, DateOnly? toDate = null, CancellationToken ct = default)
        => _store.GetBankStatementLinesAsync(accountId, fromDate, toDate, ct);

    public Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesForStatementDateAsync(
        Guid accountId, DateOnly statementDate, CancellationToken ct = default)
        => _store.GetBankStatementLinesForStatementDateAsync(accountId, statementDate, ct);

    public Task<BankStatementEvidence> GetBankStatementEvidenceAsync(
        Guid accountId, BankStatementEvidenceScope scope, CancellationToken ct = default)
        => _store.GetBankStatementEvidenceAsync(accountId, scope, ct);

    // ── Reconciliation ─────────────────────────────────────────────────────────

    public async Task<AccountReconciliationRunDto> ReconcileAccountAsync(
        ReconcileAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;

        await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        var snapshots = await _store.GetBalanceHistoryAsync(request.AccountId, request.AsOfDate, request.AsOfDate, ct).ConfigureAwait(false)
            ?? Array.Empty<AccountBalanceSnapshotDto>();
        var positions = await _store.GetCustodianPositionsAsync(request.AccountId, request.AsOfDate, ct).ConfigureAwait(false)
            ?? Array.Empty<CustodianPositionLineDto>();
        var custodianBatches = await _store.GetCustodianStatementBatchesAsync(request.AccountId, request.AsOfDate, ct).ConfigureAwait(false)
            ?? Array.Empty<CustodianStatementBatchDto>();
        (positions, custodianBatches) = AccountReconciliationChecks.SelectCustodianState(request.AccountId,
            request.AsOfDate, positions, custodianBatches);
        var bankLines = await _store.GetBankStatementLinesForStatementDateAsync(request.AccountId, request.AsOfDate, ct).ConfigureAwait(false)
            ?? Array.Empty<BankStatementLineDto>();

        var snapshot = snapshots.OrderByDescending(s => s.RecordedAt).FirstOrDefault();

        var runId = Guid.NewGuid();
        var results = new List<AccountReconciliationResultDto>();

        var cashCheck = AccountReconciliationChecks.BuildCashBalanceCheck(runId, snapshot, bankLines);
        if (cashCheck is not null)
        {
            results.Add(cashCheck);
        }

        var continuityCheck = AccountReconciliationChecks.BuildCashContinuityCheck(runId, snapshots);
        if (continuityCheck is not null)
            results.Add(continuityCheck);

        var positionCheck = AccountReconciliationChecks.BuildPositionCountCheck(runId, positions, custodianBatches);
        if (positionCheck is not null)
        {
            results.Add(positionCheck);
        }

        var run = AccountReconciliationChecks.BuildRunSummary(
            runId, request.AccountId, request.AsOfDate, request.RequestedBy, now, results);

        await _store.InsertReconciliationRunAsync(run, results, ct).ConfigureAwait(false);
        return run;
    }

    public async Task<AccountReconciliationRunDto> RecordStatementTieOutAsync(
        RecordStatementTieOutRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        var runId = Guid.NewGuid();
        var results = AccountReconciliationChecks.BuildStatementTieOut(runId, request);
        var run = AccountReconciliationChecks.BuildRunSummary(
            runId, request.AccountId, request.StatementDate, request.RequestedBy, DateTimeOffset.UtcNow, results);
        await _store.InsertReconciliationRunAsync(run, results, ct).ConfigureAwait(false);
        return run;
    }

    public Task<IReadOnlyList<AccountReconciliationRunDto>> GetReconciliationRunsAsync(
        Guid accountId, CancellationToken ct = default)
        => _store.GetReconciliationRunsAsync(accountId, ct);

    public Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsForAccountsAsync(
        IReadOnlyCollection<Guid> accountIds, bool openOnly = false, CancellationToken ct = default)
        => _store.GetReconciliationResultsForAccountsAsync(accountIds, openOnly, ct);

    public Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsAsync(
        Guid reconciliationRunId, CancellationToken ct = default)
        => _store.GetReconciliationResultsAsync(reconciliationRunId, ct);

    public async Task<IReadOnlyList<PositionReconciliationBreakDto>> GetOpenPositionBreaksAsync(
        Guid accountId, CancellationToken ct = default)
    {
        var runs = await _store.GetReconciliationRunsAsync(accountId, ct).ConfigureAwait(false);
        var accountResults = await _store.GetReconciliationResultsForAccountsAsync([accountId], openOnly: true, ct).ConfigureAwait(false);
        var resultsByRun = accountResults.ToLookup(result => result.ReconciliationRunId);
        var breaks = new List<PositionReconciliationBreakDto>();
        foreach (var run in runs)
        {
            var results = resultsByRun[run.ReconciliationRunId];
            breaks.AddRange(results
                .Where(r => r.IsOpenBreak
                    && (string.Equals(r.Category, "Position", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.Category, "Positions", StringComparison.OrdinalIgnoreCase)))
                .Select(r => new PositionReconciliationBreakDto(
                    r.ResultId,
                    accountId,
                    run.AsOfDate,
                    r.CheckLabel,
                    r.ExpectedAmount ?? 0m,
                    r.ActualAmount ?? 0m,
                    r.Variance ?? 0m,
                    r.Reason)));
        }
        return breaks;
    }

    public async Task<IReadOnlyList<CashReconciliationBreakDto>> GetOpenCashBreaksAsync(
        Guid accountId, CancellationToken ct = default)
    {
        var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        var runs = await _store.GetReconciliationRunsAsync(accountId, ct).ConfigureAwait(false);
        var accountResults = await _store.GetReconciliationResultsForAccountsAsync([accountId], openOnly: true, ct).ConfigureAwait(false);
        var resultsByRun = accountResults.ToLookup(result => result.ReconciliationRunId);
        var breaks = new List<CashReconciliationBreakDto>();
        foreach (var run in runs)
        {
            var results = resultsByRun[run.ReconciliationRunId];
            breaks.AddRange(results
                .Where(r => r.IsOpenBreak && string.Equals(r.Category, "Cash", StringComparison.OrdinalIgnoreCase))
                .Select(r => new CashReconciliationBreakDto(
                    r.ResultId,
                    accountId,
                    run.AsOfDate,
                    account?.BaseCurrency ?? "USD",
                    r.ExpectedAmount ?? 0m,
                    r.ActualAmount ?? 0m,
                    r.Variance ?? 0m,
                    r.Reason)));
        }
        return breaks;
    }

    public async Task<IReadOnlyList<AccountReconciliationBreakDto>> GetOpenBreaksAsync(
        Guid accountId, CancellationToken ct = default)
    {
        var positionBreaks = await GetOpenPositionBreaksAsync(accountId, ct).ConfigureAwait(false);
        var cashBreaks = await GetOpenCashBreaksAsync(accountId, ct).ConfigureAwait(false);
        return positionBreaks.Select(b => new AccountReconciliationBreakDto(PositionBreak: b))
            .Concat(cashBreaks.Select(b => new AccountReconciliationBreakDto(CashBreak: b)))
            .ToList();
    }

    // ── Sync history ──────────────────────────────────────────────────────────

    public async Task<AccountSyncHistoryEntryDto> RecordSyncHistoryAsync(
        RecordAccountSyncHistoryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var capability = RequireText(request.Capability, nameof(request.Capability));
        await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        var entry = AccountOperationRules.CreateSyncHistory(request, capability, DateTimeOffset.UtcNow);

        return await _store.UpsertSyncHistoryAsync(entry, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<AccountSyncHistoryEntryDto>> GetSyncHistoryAsync(
        Guid accountId, string? capability = null, CancellationToken ct = default)
        => _store.GetSyncHistoryAsync(accountId, NormalizeOptional(capability), ct);

    public async Task<AccountSyncHistoryEntryDto?> GetLatestSyncHistoryAsync(
        Guid accountId, string? capability = null, CancellationToken ct = default)
    {
        var history = await _store.GetSyncHistoryAsync(accountId, NormalizeOptional(capability), ct).ConfigureAwait(false);
        return history.OrderByDescending(e => e.AttemptedAt).ThenByDescending(e => e.CompletedAt).FirstOrDefault();
    }

    // ── Readiness ─────────────────────────────────────────────────────────────

    public async Task<AccountReadinessSnapshotDto?> GetReadinessAsync(
        Guid accountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account is null)
            return null;

        var syncHistory = await _store.GetSyncHistoryAsync(accountId, null, ct).ConfigureAwait(false);
        var marginSnapshots = await _store.GetMarginSnapshotsAsync(accountId, ct).ConfigureAwait(false);
        var activeResults = await _store.GetReconciliationResultsForAccountsAsync([accountId], openOnly: true, ct)
            .ConfigureAwait(false);
        var openBreakCount = activeResults.Count;

        var now = DateTimeOffset.UtcNow;
        var latestSync = syncHistory.OrderByDescending(e => e.AttemptedAt).ThenByDescending(e => e.CompletedAt).FirstOrDefault();
        var latestMargin = marginSnapshots.OrderByDescending(e => e.EffectiveAt).ThenByDescending(e => e.RecordedAt).FirstOrDefault();
        var lastSuccessfulSync = syncHistory
            .Where(static e => e.Status is AccountSyncStatusDto.Succeeded or AccountSyncStatusDto.Degraded)
            .OrderByDescending(e => e.CompletedAt ?? e.AttemptedAt)
            .FirstOrDefault();

        return AccountReadinessAssembler.BuildReadinessSnapshot(account, latestSync, latestMargin, lastSuccessfulSync, openBreakCount, now);
    }

    // ── Margin snapshots ──────────────────────────────────────────────────────

    public async Task<MarginSnapshotDto> RecordMarginSnapshotAsync(
        RecordMarginSnapshotRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var currency = FundAccountStatementValidation.RequireMajorUnit(
            RequireText(request.Currency, nameof(request.Currency)), nameof(request.Currency)).ToUpperInvariant();
        await RequireAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        var correlationId = NormalizeOptional(request.CorrelationId);
        // Resolve ID: re-use if same (accountId, correlationId) so upsert on (account_id, effective_at) works correctly
        Guid snapshotId = Guid.NewGuid();
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            var existing = await _store.GetMarginSnapshotsAsync(request.AccountId, ct).ConfigureAwait(false);
            var match = existing.FirstOrDefault(e =>
                string.Equals(e.CorrelationId, correlationId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                if (match.EffectiveAt != request.EffectiveAt && existing.Any(e =>
                        e.MarginSnapshotId != match.MarginSnapshotId && e.EffectiveAt == request.EffectiveAt))
                {
                    throw new InvalidOperationException("A different margin snapshot already exists at the corrected effective time.");
                }
                snapshotId = match.MarginSnapshotId;
            }
        }

        var snapshot = AccountOperationRules.CreateMarginSnapshot(request, currency, snapshotId, DateTimeOffset.UtcNow);

        // The store resolves correlated identity atomically: a concurrent first delivery with the
        // same correlation converges on the snapshot ID that was retained.
        var retainedId = await _store.UpsertMarginSnapshotAsync(snapshot, ct).ConfigureAwait(false);
        return retainedId == snapshot.MarginSnapshotId ? snapshot : snapshot with { MarginSnapshotId = retainedId };
    }

    public Task<IReadOnlyList<MarginSnapshotDto>> GetMarginSnapshotsAsync(
        Guid accountId, CancellationToken ct = default)
        => _store.GetMarginSnapshotsAsync(accountId, ct);

    public async Task<MarginSnapshotDto?> GetLatestMarginSnapshotAsync(
        Guid accountId, CancellationToken ct = default)
    {
        var snapshots = await _store.GetMarginSnapshotsAsync(accountId, ct).ConfigureAwait(false);
        return snapshots.OrderByDescending(s => s.EffectiveAt).ThenByDescending(s => s.RecordedAt).FirstOrDefault();
    }

    // ── IAccountQueryService ──────────────────────────────────────────────────

    public async Task<IReadOnlyList<AccountSummaryDto>> ListAccountsAsync(
        AccountTypeDto? accountType, bool? isActive, string? currency, CancellationToken ct = default)
    {
        var query = new AccountStructureQuery { ActiveOnly = isActive == true };
        var all = await _store.QueryAccountsAsync(query, ct).ConfigureAwait(false);
        return all
            .Where(a => (accountType is null || a.AccountType == accountType)
                && (isActive is null || a.IsActive == isActive.Value)
                && (string.IsNullOrWhiteSpace(currency) || string.Equals(a.BaseCurrency, currency, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<AccountSettlementInstructionView>> ListSettlementInstructionsAsync(
        Guid? accountId = null, CancellationToken ct = default)
    {
        var query = new AccountStructureQuery();
        if (accountId.HasValue)
            query = query with { AccountId = accountId };
        var accounts = await _store.QueryAccountsAsync(query, ct).ConfigureAwait(false);
        return accounts
            .SelectMany(a => new[]
            {
                new AccountSettlementInstructionView(a.AccountId, "Custodian", a.CustodianDetails?.SubAccountNumber, a.Institution),
                new AccountSettlementInstructionView(a.AccountId, "Bank", a.BankDetails?.AccountNumber, a.BankDetails?.BankName ?? a.Institution)
            })
            .Where(static x => !string.IsNullOrWhiteSpace(x.Reference))
            .OrderBy(static x => x.AccountId)
            .ThenBy(static x => x.InstructionType, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceTimelineAsync(
        Guid accountId, DateOnly? fromDate = null, DateOnly? toDate = null, CancellationToken ct = default)
        => GetBalanceHistoryAsync(accountId, fromDate, toDate, ct);

    public async Task<IReadOnlyList<AccountOpenBreakView>> ListOpenBreaksAsync(
        Guid? accountId = null, CancellationToken ct = default)
    {
        AccountStructureQuery query = accountId.HasValue
            ? new AccountStructureQuery { AccountId = accountId }
            : new AccountStructureQuery();
        var accounts = await _store.QueryAccountsAsync(query, ct).ConfigureAwait(false);

        var ids = accounts.Select(static account => account.AccountId).ToArray();
        if (_store is PostgresFundAccountStore postgres &&
            !(AppContext.TryGetSwitch("Meridian.PortfolioRecords.UseLegacyOpenBreakLookup", out var legacy) && legacy))
        {
            var rows = await postgres.ReadOpenBreaksAsync(ids, ct).ConfigureAwait(false);
            var byAccount = rows.ToLookup(static row => row.AccountId, static row => row.Result);
            var open = new List<AccountOpenBreakView>(rows.Count);
            foreach (var account in accounts)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var result in byAccount[account.AccountId])
                {
                    if (result.IsOpenBreak)
                        open.Add(ToBreakView(account.AccountId, result));
                }
            }
            return OrderOpenBreaks(open);
        }

        var activeResults = await _store.GetReconciliationResultsForAccountsAsync(ids, openOnly: true, ct)
            .ConfigureAwait(false);
        var resultsByRun = activeResults.ToLookup(result => result.ReconciliationRunId);
        var runsToPlace = resultsByRun.Count;
        var views = new List<AccountOpenBreakView>();
        foreach (var account in accounts)
        {
            // The results name their run, not their account. Stop once every run has been found.
            if (runsToPlace == 0)
                break;
            var runs = await _store.GetReconciliationRunsAsync(account.AccountId, ct).ConfigureAwait(false);
            foreach (var run in runs)
            {
                var results = resultsByRun[run.ReconciliationRunId];
                if (results.Any())
                    runsToPlace--;
                views.AddRange(results
                    .Where(static r => r.IsOpenBreak)
                    .Select(r => ToBreakView(account.AccountId, r)));
            }
        }

        return OrderOpenBreaks(views);
    }

    private static AccountOpenBreakView ToBreakView(Guid accountId, AccountReconciliationResultDto result) =>
        new(accountId, result.ReconciliationRunId, result.ResultId,
            result.CheckLabel, result.Category, result.Variance, result.Reason);

    private static List<AccountOpenBreakView> OrderOpenBreaks(List<AccountOpenBreakView> views) =>
        views.OrderByDescending(static r => r.Variance ?? 0m)
            .ThenBy(static r => r.CheckLabel, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ── Private helpers ───────────────────────────────────────────────────────

    private async Task<AccountSummaryDto> RequireAccountAsync(Guid accountId, CancellationToken ct)
        => await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account {accountId} not found.");

    private static string RequireText(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{parameterName} is required.", parameterName);
        return value.Trim();
    }
}
