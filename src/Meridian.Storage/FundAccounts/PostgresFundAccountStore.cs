using System.Text;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.FundAccounts;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="IFundAccountStore"/>.
/// Uses raw Npgsql for all persistence; complex nested objects are stored as JSONB.
/// </summary>
public sealed partial class PostgresFundAccountStore : IFundAccountStore, IFinancialSyncStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly FundAccountStoreOptions _options;

    // Fund accounts may live in a separate database without a fund registry. The authenticated
    // creator owns a new account; retained ownership cannot be replaced by ordinary writes.
    private readonly IFundScopeTenantAccessor? _tenantAccessor;

    // W9-GOV-008 criterion 2: how strictly to enforce that scope. Defaults to the deployment-boundary
    // posture so existing construction sites keep their behaviour; the host injects the configured one.
    private readonly TenantScopeEnforcementOptions _tenantScope;

    public PostgresFundAccountStore(
        FundAccountStoreOptions options,
        IFundScopeTenantAccessor? tenantAccessor = null,
        TenantScopeEnforcementOptions? tenantScope = null,
        IFinancialCursorProtector? cursorProtector = null)
    {
        _cursorProtector = cursorProtector;
        _options = options;
        _tenantAccessor = tenantAccessor;
        _tenantScope = tenantScope ?? TenantScopeEnforcementOptions.DeploymentBoundary;
    }

    // SEC-005 slice 4c: the caller's tenant for the current ambient scope, or null.
    private string? ResolveCallerTenant() => _tenantAccessor is not null
        ? _tenantAccessor.ResolveCallerTenant()
        : FundScopeTenantAuthority.CurrentTenantId;

    private string? RequireWriteTenant()
    {
        var tenant = ResolveCallerTenant();
        if (_tenantScope.IsFailClosed && (string.IsNullOrWhiteSpace(tenant) ||
            string.Equals(tenant.Trim(), "all", StringComparison.OrdinalIgnoreCase)))
        {
            throw new UnauthorizedAccessException("A tenant-scoped caller is required to modify fund accounts.");
        }
        return tenant;
    }

    private async Task RequireAccountOwnerAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid accountId, CancellationToken ct)
    {
        if (!_tenantScope.IsFailClosed)
            return;

        var tenant = RequireWriteTenant();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT tenant_id FROM {Qualified("account_definition")} WHERE account_id = @account_id"
            + (transaction is null ? "" : " FOR SHARE");
        command.Parameters.AddWithValue("account_id", accountId);
        var owner = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(owner) ||
            !string.Equals(owner.Trim(), tenant!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("The fund account is not owned by the caller's tenant.");
        }
    }

    // Rejected, not emptied: an empty result is indistinguishable from a genuinely empty account set.
    // A background job holding retained authority declares it via FundScopeTenantAuthority.
    private void RejectUnscopedRead(string? callerTenantId)
    {
        if (TenantReadPredicate.ShouldRejectRead(callerTenantId, _tenantScope.Mode))
        {
            throw new TenantScopeRejectedException("fund accounts");
        }
    }

    private string Qualified(string table) => $"{_options.Schema}.{table}";

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    // ── Account definition ────────────────────────────────────────────────────

    public async Task<bool> TryCreateAccountAsync(AccountSummaryDto account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ct.ThrowIfCancellationRequested();
        var callerTenant = RequireWriteTenant();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await UpsertAccountAsync(connection, transaction: null, account, ct,
            callerTenant, allowUnattributed: !_tenantScope.IsFailClosed, createOnly: true).ConfigureAwait(false);
    }

    public async Task UpsertAccountAsync(AccountSummaryDto account, CancellationToken ct = default)
    {
        var callerTenant = RequireWriteTenant();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await UpsertAccountAsync(connection, transaction: null, account, ct,
            callerTenant, allowUnattributed: !_tenantScope.IsFailClosed).ConfigureAwait(false);
    }

    private async Task<bool> UpsertAccountAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        AccountSummaryDto account,
        CancellationToken ct,
        string? callerTenantStamp = null,
        bool allowUnattributed = true,
        bool createOnly = false)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        var conflictAction = createOnly ? "DO NOTHING" : """
            DO UPDATE SET
                account_type        = EXCLUDED.account_type,
                entity_id           = EXCLUDED.entity_id,
                fund_id             = EXCLUDED.fund_id,
                sleeve_id           = EXCLUDED.sleeve_id,
                vehicle_id          = EXCLUDED.vehicle_id,
                account_code        = EXCLUDED.account_code,
                display_name        = EXCLUDED.display_name,
                base_currency       = EXCLUDED.base_currency,
                institution         = EXCLUDED.institution,
                is_active           = EXCLUDED.is_active,
                effective_from      = EXCLUDED.effective_from,
                effective_to        = EXCLUDED.effective_to,
                portfolio_id        = EXCLUDED.portfolio_id,
                ledger_reference    = EXCLUDED.ledger_reference,
                strategy_id         = EXCLUDED.strategy_id,
                run_id              = EXCLUDED.run_id,
                operational_status  = EXCLUDED.operational_status,
                custodian_details   = EXCLUDED.custodian_details,
                bank_details        = EXCLUDED.bank_details,
                -- SEC-005 slice 4c: first-owner-wins — keep an already-stamped tenant, fill a null from the
                -- writing caller's tenant, so an account first written without a tenant in scope is stamped
                -- on a later write by a tenant-scoped operator.
                tenant_id           = coalesce(account_definition.tenant_id, EXCLUDED.tenant_id),
                updated_at          = now()
            -- Strict operation may update only its retained owner. Attribution of legacy rows
            -- belongs to reviewed backfill, never the first caller who knows their UUID.
            WHERE (@allow_unattributed AND (account_definition.tenant_id IS NULL OR @tenant_id IS NULL))
               OR lower(trim(account_definition.tenant_id)) = lower(trim(@tenant_id))
            """;
        cmd.CommandText = $"""
            INSERT INTO {Qualified("account_definition")}
                (account_id, account_type, entity_id, fund_id, sleeve_id, vehicle_id,
                 account_code, display_name, base_currency, institution, is_active,
                 effective_from, effective_to, portfolio_id, ledger_reference,
                 strategy_id, run_id, operational_status, custodian_details, bank_details, tenant_id, updated_at)
            VALUES
                (@account_id, @account_type, @entity_id, @fund_id, @sleeve_id, @vehicle_id,
                 @account_code, @display_name, @base_currency, @institution, @is_active,
                 @effective_from, @effective_to, @portfolio_id, @ledger_reference,
                 @strategy_id, @run_id, @operational_status, @custodian_details::jsonb, @bank_details::jsonb, @tenant_id, now())
            ON CONFLICT (account_id) {conflictAction}
            """;
        cmd.Parameters.AddWithValue("account_id", account.AccountId);
        cmd.Parameters.AddWithValue("account_type", account.AccountType.ToString());
        cmd.Parameters.AddWithValue("entity_id", account.EntityId.HasValue ? (object)account.EntityId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("fund_id", account.FundId.HasValue ? (object)account.FundId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("sleeve_id", account.SleeveId.HasValue ? (object)account.SleeveId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("vehicle_id", account.VehicleId.HasValue ? (object)account.VehicleId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("account_code", account.AccountCode);
        cmd.Parameters.AddWithValue("display_name", account.DisplayName);
        cmd.Parameters.AddWithValue("base_currency", account.BaseCurrency);
        cmd.Parameters.AddWithValue("institution", (object?)account.Institution ?? DBNull.Value);
        cmd.Parameters.AddWithValue("is_active", account.IsActive);
        cmd.Parameters.AddWithValue("effective_from", account.EffectiveFrom);
        cmd.Parameters.AddWithValue("effective_to", account.EffectiveTo.HasValue ? (object)account.EffectiveTo.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("portfolio_id", (object?)account.PortfolioId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("ledger_reference", (object?)account.LedgerReference ?? DBNull.Value);
        cmd.Parameters.AddWithValue("strategy_id", (object?)account.StrategyId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("run_id", (object?)account.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("operational_status", account.OperationalStatus.ToString());
        cmd.Parameters.AddWithValue("custodian_details",
            account.CustodianDetails is not null ? JsonSerializer.Serialize(account.CustodianDetails, JsonOpts) : DBNull.Value);
        cmd.Parameters.AddWithValue("bank_details",
            account.BankDetails is not null ? JsonSerializer.Serialize(account.BankDetails, JsonOpts) : DBNull.Value);
        cmd.Parameters.AddWithValue("allow_unattributed", allowUnattributed);
        cmd.Parameters.AddWithValue(
            "tenant_id",
            string.IsNullOrWhiteSpace(callerTenantStamp) ? DBNull.Value : callerTenantStamp.Trim());

        var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (createOnly)
            return affected > 0;

        if (affected == 0)
        {
            if (!allowUnattributed)
                throw new UnauthorizedAccessException("The fund account is not owned by the caller's tenant.");
            // The row exists but the conflict update was blocked by the tenant guard above: a tenant-scoped
            // caller attempted to modify an account owned by a different tenant. Fail instead of silently
            // succeeding. Unreachable under one-company-per-deployment (the guard always matches there).
            throw new InvalidOperationException(
                $"Fund account '{account.AccountId}' is owned by a different tenant and cannot be modified.");
        }

        return true;
    }

    public async Task<AccountSummaryDto?> GetAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var callerTenant = ResolveCallerTenant();
        RejectUnscopedRead(callerTenant);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT account_id, account_type, entity_id, fund_id, sleeve_id, vehicle_id,
                   account_code, display_name, base_currency, institution, is_active,
                   effective_from, effective_to, portfolio_id, ledger_reference,
                   strategy_id, run_id, operational_status, custodian_details, bank_details
            FROM {Qualified("account_definition")}
            WHERE account_id = @account_id
            """;
        cmd.Parameters.AddWithValue("account_id", accountId);
        // SEC-005 slice 4c: scope by the account's stamped tenant_id so a foreign account GUID resolves
        // to not-found. Under the deployment-boundary posture an unstamped (legacy) account still
        // resolves; under fail-closed it does not, and a tenantless caller is refused above.
        if (TenantReadPredicate.ShouldFilter(callerTenant))
        {
            cmd.CommandText += TenantReadPredicate.FilterClause("tenant_id", _tenantScope.Mode);
            cmd.Parameters.AddWithValue(
                TenantReadPredicate.ParameterName,
                TenantReadPredicate.NormalizeParameter(callerTenant!));
        }
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        return ReadAccountSummary(reader);
    }

    public Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsAsync(AccountStructureQuery query, CancellationToken ct = default)
        => QueryAccountsCoreAsync(query, applyCallerTenantPredicate: true, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsAcrossTenantsAsync(
        AccountStructureQuery query,
        CancellationToken ct = default)
        => QueryAccountsCoreAsync(query, applyCallerTenantPredicate: false, ct);

    private async Task<IReadOnlyList<AccountSummaryDto>> QueryAccountsCoreAsync(
        AccountStructureQuery query,
        bool applyCallerTenantPredicate,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        var callerTenant = applyCallerTenantPredicate ? ResolveCallerTenant() : null;
        if (applyCallerTenantPredicate)
        {
            // Validate caller authority before requiring database connectivity. The named
            // cross-tenant fan-out path deliberately bypasses this caller predicate.
            RejectUnscopedRead(callerTenant);
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        var sb = new StringBuilder();
        sb.AppendLine($"""
            SELECT account_id, account_type, entity_id, fund_id, sleeve_id, vehicle_id,
                   account_code, display_name, base_currency, institution, is_active,
                   effective_from, effective_to, portfolio_id, ledger_reference,
                   strategy_id, run_id, operational_status, custodian_details, bank_details
            FROM {Qualified("account_definition")}
            WHERE 1=1
            """);

        if (query.ActiveOnly)
        {
            sb.AppendLine("  AND is_active = true");
        }
        if (query.AccountId.HasValue)
        {
            sb.AppendLine("  AND account_id = @account_id");
            cmd.Parameters.AddWithValue("account_id", query.AccountId.Value);
        }
        if (query.EntityId.HasValue)
        {
            sb.AppendLine("  AND entity_id = @entity_id");
            cmd.Parameters.AddWithValue("entity_id", query.EntityId.Value);
        }
        if (query.FundId.HasValue)
        {
            sb.AppendLine("  AND fund_id = @fund_id");
            cmd.Parameters.AddWithValue("fund_id", query.FundId.Value);
        }
        if (query.SleeveId.HasValue)
        {
            sb.AppendLine("  AND sleeve_id = @sleeve_id");
            cmd.Parameters.AddWithValue("sleeve_id", query.SleeveId.Value);
        }
        if (query.VehicleId.HasValue)
        {
            sb.AppendLine("  AND vehicle_id = @vehicle_id");
            cmd.Parameters.AddWithValue("vehicle_id", query.VehicleId.Value);
        }
        if (query.PortfolioId is not null)
        {
            sb.AppendLine("  AND portfolio_id = @portfolio_id");
            cmd.Parameters.AddWithValue("portfolio_id", query.PortfolioId);
        }
        if (query.LedgerReference is not null)
        {
            sb.AppendLine("  AND ledger_reference = @ledger_reference");
            cmd.Parameters.AddWithValue("ledger_reference", query.LedgerReference);
        }
        if (query.StrategyId is not null)
        {
            sb.AppendLine("  AND strategy_id = @strategy_id");
            cmd.Parameters.AddWithValue("strategy_id", query.StrategyId);
        }
        if (query.RunId is not null)
        {
            sb.AppendLine("  AND run_id = @run_id");
            cmd.Parameters.AddWithValue("run_id", query.RunId);
        }

        // SEC-005 slice 4c: scope by the account's stamped tenant_id (closes the fund_account_id
        // alternate-identifier residual). The predicate is skipped only for the deliberate
        // cross-tenant enumeration used by the scope fan-out authority, which must see holdings in
        // every tenant to answer at all.
        if (TenantReadPredicate.ShouldFilter(callerTenant))
        {
            sb.AppendLine(TenantReadPredicate.FilterClause("tenant_id", _tenantScope.Mode));
            cmd.Parameters.AddWithValue(
                TenantReadPredicate.ParameterName,
                TenantReadPredicate.NormalizeParameter(callerTenant!));
        }

        cmd.CommandText = sb.ToString();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<AccountSummaryDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadAccountSummary(reader));
        }
        return results;
    }

    private static AccountSummaryDto ReadAccountSummary(NpgsqlDataReader reader)
    {
        var custodianJson = reader.IsDBNull(reader.GetOrdinal("custodian_details")) ? null : reader.GetString(reader.GetOrdinal("custodian_details"));
        var bankJson = reader.IsDBNull(reader.GetOrdinal("bank_details")) ? null : reader.GetString(reader.GetOrdinal("bank_details"));

        return new AccountSummaryDto(
            AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
            AccountType: Enum.Parse<AccountTypeDto>(reader.GetString(reader.GetOrdinal("account_type"))),
            EntityId: reader.IsDBNull(reader.GetOrdinal("entity_id")) ? null : reader.GetGuid(reader.GetOrdinal("entity_id")),
            FundId: reader.IsDBNull(reader.GetOrdinal("fund_id")) ? null : reader.GetGuid(reader.GetOrdinal("fund_id")),
            SleeveId: reader.IsDBNull(reader.GetOrdinal("sleeve_id")) ? null : reader.GetGuid(reader.GetOrdinal("sleeve_id")),
            VehicleId: reader.IsDBNull(reader.GetOrdinal("vehicle_id")) ? null : reader.GetGuid(reader.GetOrdinal("vehicle_id")),
            AccountCode: reader.GetString(reader.GetOrdinal("account_code")),
            DisplayName: reader.GetString(reader.GetOrdinal("display_name")),
            BaseCurrency: reader.GetString(reader.GetOrdinal("base_currency")),
            Institution: reader.IsDBNull(reader.GetOrdinal("institution")) ? null : reader.GetString(reader.GetOrdinal("institution")),
            IsActive: reader.GetBoolean(reader.GetOrdinal("is_active")),
            EffectiveFrom: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("effective_from")),
            EffectiveTo: reader.IsDBNull(reader.GetOrdinal("effective_to")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("effective_to")),
            PortfolioId: reader.IsDBNull(reader.GetOrdinal("portfolio_id")) ? null : reader.GetString(reader.GetOrdinal("portfolio_id")),
            LedgerReference: reader.IsDBNull(reader.GetOrdinal("ledger_reference")) ? null : reader.GetString(reader.GetOrdinal("ledger_reference")),
            StrategyId: reader.IsDBNull(reader.GetOrdinal("strategy_id")) ? null : reader.GetString(reader.GetOrdinal("strategy_id")),
            RunId: reader.IsDBNull(reader.GetOrdinal("run_id")) ? null : reader.GetString(reader.GetOrdinal("run_id")),
            OperationalStatus: Enum.Parse<AccountOperationalStatusDto>(reader.GetString(reader.GetOrdinal("operational_status"))),
            CustodianDetails: custodianJson is not null ? JsonSerializer.Deserialize<CustodianAccountDetailsDto>(custodianJson, JsonOpts) : null,
            BankDetails: bankJson is not null ? JsonSerializer.Deserialize<BankAccountDetailsDto>(bankJson, JsonOpts) : null);
    }

    // ── Balance snapshots ─────────────────────────────────────────────────────

    public async Task InsertBalanceSnapshotAsync(AccountBalanceSnapshotDto snapshot, CancellationToken ct = default)
    {
        RequireWriteTenant();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction, snapshot.AccountId, ct).ConfigureAwait(false);
        await InsertBalanceSnapshotAsync(connection, transaction, snapshot, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task InsertBalanceSnapshotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        AccountBalanceSnapshotDto snapshot,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Qualified("account_balance_snapshot")}
                (snapshot_id, account_id, fund_id, as_of_date, currency,
                 cash_balance, securities_market_value, accrued_interest,
                 pending_settlement, source, recorded_at, external_reference,
                 unrealized_pnl, realized_pnl, provider_balance_at, fetched_at)
            VALUES
                (@snapshot_id, @account_id, @fund_id, @as_of_date, @currency,
                 @cash_balance, @securities_market_value, @accrued_interest,
                 @pending_settlement, @source, @recorded_at, @external_reference,
                 @unrealized_pnl, @realized_pnl, @provider_balance_at, @fetched_at)
            ON CONFLICT (snapshot_id) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("snapshot_id", snapshot.SnapshotId);
        cmd.Parameters.AddWithValue("account_id", snapshot.AccountId);
        cmd.Parameters.AddWithValue("fund_id", snapshot.FundId.HasValue ? (object)snapshot.FundId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("as_of_date", snapshot.AsOfDate);
        cmd.Parameters.AddWithValue("currency", snapshot.Currency);
        cmd.Parameters.AddWithValue("cash_balance", snapshot.CashBalance);
        cmd.Parameters.AddWithValue("securities_market_value", snapshot.SecuritiesMarketValue.HasValue ? (object)snapshot.SecuritiesMarketValue.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("accrued_interest", snapshot.AccruedInterest.HasValue ? (object)snapshot.AccruedInterest.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("pending_settlement", snapshot.PendingSettlement.HasValue ? (object)snapshot.PendingSettlement.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("source", snapshot.Source);
        cmd.Parameters.AddWithValue("recorded_at", snapshot.RecordedAt);
        cmd.Parameters.AddWithValue("external_reference", (object?)snapshot.ExternalReference ?? DBNull.Value);
        cmd.Parameters.AddWithValue("unrealized_pnl", snapshot.UnrealizedPnl.HasValue ? (object)snapshot.UnrealizedPnl.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("realized_pnl", snapshot.RealizedPnl.HasValue ? (object)snapshot.RealizedPnl.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("provider_balance_at", snapshot.ProviderBalanceAt is { } balanceAt ? (object)balanceAt.ToUniversalTime() : DBNull.Value);
        cmd.Parameters.AddWithValue("fetched_at", snapshot.FetchedAt is { } fetchedAt ? (object)fetchedAt.ToUniversalTime() : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<AccountBalanceSnapshotDto?> GetLatestBalanceSnapshotAsync(Guid accountId, CancellationToken ct = default)
        => (await ReadBalancesAsync(accountId, null, null, true, ct).ConfigureAwait(false)).FirstOrDefault();

    public Task<IReadOnlyList<AccountBalanceSnapshotDto>> GetBalanceHistoryAsync(
        Guid accountId, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct = default)
        => ReadBalancesAsync(accountId, fromDate, toDate, false, ct);

    private async Task<IReadOnlyList<AccountBalanceSnapshotDto>> ReadBalancesAsync(
        Guid accountId, DateOnly? fromDate, DateOnly? toDate, bool latestOnly, CancellationToken ct)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var sb = new StringBuilder();
        sb.AppendLine($"""
            SELECT snapshot_id, account_id, fund_id, as_of_date, currency,
                   cash_balance, securities_market_value, accrued_interest,
                   pending_settlement, source, recorded_at, external_reference,
                   unrealized_pnl, realized_pnl, provider_balance_at, fetched_at
            FROM {Qualified("account_balance_snapshot")}
            WHERE account_id = @account_id
            """);
        cmd.Parameters.AddWithValue("account_id", accountId);
        if (fromDate.HasValue)
        {
            sb.AppendLine("  AND as_of_date >= @from_date");
            cmd.Parameters.AddWithValue("from_date", fromDate.Value);
        }
        if (toDate.HasValue)
        {
            sb.AppendLine("  AND as_of_date <= @to_date");
            cmd.Parameters.AddWithValue("to_date", toDate.Value);
        }
        sb.AppendLine("  ORDER BY as_of_date DESC, recorded_at DESC");
        if (latestOnly)
        {
            sb.AppendLine("  LIMIT 1");
        }

        cmd.CommandText = sb.ToString();

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<AccountBalanceSnapshotDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new AccountBalanceSnapshotDto(
                SnapshotId: reader.GetGuid(reader.GetOrdinal("snapshot_id")),
                AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
                FundId: reader.IsDBNull(reader.GetOrdinal("fund_id")) ? null : reader.GetGuid(reader.GetOrdinal("fund_id")),
                AsOfDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("as_of_date")),
                Currency: reader.GetString(reader.GetOrdinal("currency")),
                CashBalance: reader.GetDecimal(reader.GetOrdinal("cash_balance")),
                SecuritiesMarketValue: reader.IsDBNull(reader.GetOrdinal("securities_market_value")) ? null : reader.GetDecimal(reader.GetOrdinal("securities_market_value")),
                AccruedInterest: reader.IsDBNull(reader.GetOrdinal("accrued_interest")) ? null : reader.GetDecimal(reader.GetOrdinal("accrued_interest")),
                PendingSettlement: reader.IsDBNull(reader.GetOrdinal("pending_settlement")) ? null : reader.GetDecimal(reader.GetOrdinal("pending_settlement")),
                Source: reader.GetString(reader.GetOrdinal("source")),
                RecordedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("recorded_at")),
                ExternalReference: reader.IsDBNull(reader.GetOrdinal("external_reference")) ? null : reader.GetString(reader.GetOrdinal("external_reference")),
                UnrealizedPnl: reader.IsDBNull(reader.GetOrdinal("unrealized_pnl")) ? null : reader.GetDecimal(reader.GetOrdinal("unrealized_pnl")),
                RealizedPnl: reader.IsDBNull(reader.GetOrdinal("realized_pnl")) ? null : reader.GetDecimal(reader.GetOrdinal("realized_pnl")),
                ProviderBalanceAt: reader.IsDBNull(reader.GetOrdinal("provider_balance_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("provider_balance_at")),
                FetchedAt: reader.IsDBNull(reader.GetOrdinal("fetched_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("fetched_at"))));
        }
        return results;
    }

    // ── Statement ingestion ───────────────────────────────────────────────────

    public async Task InsertCustodianStatementBatchAsync(
        CustodianStatementBatchDto batch,
        IReadOnlyList<CustodianPositionLineDto> lines,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        if (_tenantScope.IsFailClosed && lines.Any(line => line.AccountId != batch.AccountId || line.BatchId != batch.BatchId))
            throw new UnauthorizedAccessException("Statement lines must belong to their account and batch.");
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, tx, batch.AccountId, ct).ConfigureAwait(false);
        await InsertCustodianStatementBatchAsync(connection, tx, batch, lines, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task InsertCustodianStatementBatchAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CustodianStatementBatchDto batch,
        IReadOnlyList<CustodianPositionLineDto> lines,
        CancellationToken ct)
    {
        if (batch.Authority is { IsFullSnapshot: true } && lines.Count != batch.LineCount
            || lines.Any(l => l.AccountId != batch.AccountId || l.BatchId != batch.BatchId || l.AsOfDate != batch.AsOfDate))
            throw new ArgumentException("Custodian statement membership must match the full batch.");
        var contentHash = BondHoldingNormalization.ContentHash(new(batch.BatchId, batch.AccountId, batch.AsOfDate,
            batch.CustodianName, batch.SourceFormat, null, lines, batch.LoadedBy, Authority: batch.Authority));
        if (batch.ContentSha256 is not null && batch.ContentSha256 != contentHash)
            throw new ArgumentException("Custodian statement content hash does not match the retained fields.");
        if (batch.Authority?.SupersedesBatchId is { } predecessor)
        {
            await using var prior = connection.CreateCommand();
            prior.Transaction = transaction;
            prior.CommandText = $"SELECT count(*) FROM {Qualified("custodian_statement_batch")} WHERE batch_id=@id AND account_id=@account AND as_of_date=@date AND (authority->>'revision')::int < @revision";
            prior.Parameters.AddWithValue("id", predecessor);
            prior.Parameters.AddWithValue("account", batch.AccountId);
            prior.Parameters.AddWithValue("date", batch.AsOfDate);
            prior.Parameters.AddWithValue("revision", batch.Authority.Revision);
            if (Convert.ToInt64(await prior.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1)
                throw new InvalidOperationException("Superseded statement must belong to this account/date and have an earlier revision.");
        }
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("custodian_statement_batch")}
                    (batch_id, account_id, as_of_date, custodian_name, source_format, file_name, line_count, ingested_at, loaded_by, authority, content_sha256)
                VALUES
                    (@batch_id, @account_id, @as_of_date, @custodian_name, @source_format, null, @line_count, @ingested_at, @loaded_by, @authority::jsonb, @hash)
                ON CONFLICT (batch_id) DO UPDATE SET batch_id = EXCLUDED.batch_id
                WHERE custodian_statement_batch.account_id = EXCLUDED.account_id
                  AND custodian_statement_batch.content_sha256 = EXCLUDED.content_sha256
                RETURNING (xmax = 0)
                """;
            cmd.Parameters.AddWithValue("batch_id", batch.BatchId);
            cmd.Parameters.AddWithValue("account_id", batch.AccountId);
            cmd.Parameters.AddWithValue("as_of_date", batch.AsOfDate);
            cmd.Parameters.AddWithValue("custodian_name", batch.CustodianName);
            cmd.Parameters.AddWithValue("source_format", batch.SourceFormat);
            cmd.Parameters.AddWithValue("line_count", batch.LineCount);
            cmd.Parameters.AddWithValue("ingested_at", batch.IngestedAt);
            cmd.Parameters.AddWithValue("loaded_by", batch.LoadedBy);
            cmd.Parameters.AddWithValue("authority", batch.Authority is null ? (object)DBNull.Value : JsonSerializer.Serialize(batch.Authority, JsonOpts));
            cmd.Parameters.AddWithValue("hash", contentHash);
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not bool inserted)
            {
                await using var retainedOwner = connection.CreateCommand();
                retainedOwner.Transaction = transaction;
                retainedOwner.CommandText = $"SELECT account_id FROM {Qualified("custodian_statement_batch")} WHERE batch_id=@id";
                retainedOwner.Parameters.AddWithValue("id", batch.BatchId);
                if (await retainedOwner.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid owner && owner != batch.AccountId)
                    throw new UnauthorizedAccessException("Custodian batch identity belongs to another account.");
                throw new InvalidOperationException("Custodian batch identity retains different content.");
            }
            if (!inserted)
                return;
        }
        foreach (var line in lines)
        {
            var rawPayload = JsonSerializer.Serialize(new
            {
                securityName = line.SecurityName,
                assetClass = line.AssetClass,
                isShort = line.IsShort,
                securityId = line.SecurityId,
                bond = line.Bond,
                retainedLine = line
            }, JsonOpts);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("custodian_position_line")}
                    (position_line_id, batch_id, account_id, as_of_date, security_identifier, identifier_type, quantity,
                     market_value, market_value_currency, cost_basis, accrued_income, settlement_pending, raw_payload)
                VALUES
                    (@position_line_id, @batch_id, @account_id, @as_of_date, @security_identifier, @identifier_type,
                     @quantity, @market_value, @market_value_currency, @cost_basis, @accrued, false, @raw_payload::jsonb)
                ON CONFLICT (position_line_id) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("position_line_id", line.LineId);
            cmd.Parameters.AddWithValue("batch_id", line.BatchId);
            cmd.Parameters.AddWithValue("account_id", line.AccountId);
            cmd.Parameters.AddWithValue("as_of_date", line.AsOfDate);
            cmd.Parameters.AddWithValue("security_identifier", line.Identifier);
            cmd.Parameters.AddWithValue("identifier_type", line.IdentifierType);
            cmd.Parameters.AddWithValue("quantity", line.Quantity);
            cmd.Parameters.AddWithValue("market_value", line.MarketValue);
            cmd.Parameters.AddWithValue("market_value_currency", line.Currency);
            cmd.Parameters.AddWithValue("cost_basis", line.CostBasis is { } cost ? (object)cost : DBNull.Value);
            cmd.Parameters.AddWithValue("accrued", line.Bond?.AccruedInterest is { } accrued ? (object)accrued : DBNull.Value);
            cmd.Parameters.AddWithValue("raw_payload", rawPayload);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Custodian line identity is already retained by another batch.");
        }
    }

    public async Task InsertBankStatementBatchAsync(
        BankStatementBatchDto batch,
        IReadOnlyList<BankStatementLineDto> lines,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        if (lines.Any(line => line.AccountId != batch.AccountId || line.BatchId != batch.BatchId))
            throw new UnauthorizedAccessException("Statement lines must belong to their account and batch.");
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Serialize a fund account's feed windows with other bank ingests, including removal-only
        // windows whose target transaction may not yet have a line to lock.
        await using (var accountLock = connection.CreateCommand())
        {
            accountLock.Transaction = tx;
            accountLock.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@scope, 0))";
            accountLock.Parameters.AddWithValue("scope", $"{_options.Schema}|bank-feed|{batch.AccountId:N}");
            await accountLock.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await RequireAccountOwnerAsync(connection, tx, batch.AccountId, ct).ConfigureAwait(false);
        await InsertBankStatementBatchAsync(connection, tx, batch, lines, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task InsertBankStatementBatchAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        BankStatementBatchDto batch,
        IReadOnlyList<BankStatementLineDto> lines,
        CancellationToken ct)
    {
        await using (var replay = connection.CreateCommand())
        {
            replay.Transaction = transaction;
            replay.CommandText = $"""
                SELECT COALESCE(feed_delivery->>'contentSha256', '') FROM {Qualified("bank_statement_batch")}
                WHERE account_id = @account AND batch_id = @batch
                """;
            replay.Parameters.AddWithValue("account", batch.AccountId);
            replay.Parameters.AddWithValue("batch", batch.BatchId);
            if (await replay.ExecuteScalarAsync(ct).ConfigureAwait(false) is string prior
                && (prior.Length != 0 || batch.FeedDelivery is not null))
            {
                if (prior == batch.FeedDelivery?.ContentSha256)
                    return;
                throw new InvalidOperationException("A retained feed delivery cannot change.");
            }
        }
        bool isNewBatch;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("bank_statement_batch")}
                    (batch_id, account_id, statement_date, bank_name, file_name, line_count, ingested_at, loaded_by, statement_revision, transaction_feed)
                VALUES
                    (@batch_id, @account_id, @statement_date, @bank_name, null, @line_count, @ingested_at, @loaded_by, @statement_revision, @transaction_feed)
                ON CONFLICT (batch_id) DO UPDATE SET batch_id = EXCLUDED.batch_id,
                    -- A feed delivery's header date is metadata that moves when a redelivery re-dates a
                    -- transaction; a complete statement's date is authority and never changes.
                    statement_date = CASE WHEN EXCLUDED.transaction_feed THEN EXCLUDED.statement_date
                        ELSE bank_statement_batch.statement_date END
                WHERE bank_statement_batch.feed_delivery IS NULL
                  AND bank_statement_batch.account_id = EXCLUDED.account_id
                  AND (EXCLUDED.transaction_feed OR bank_statement_batch.statement_date = EXCLUDED.statement_date)
                  AND bank_statement_batch.statement_revision = EXCLUDED.statement_revision
                  AND bank_statement_batch.transaction_feed = EXCLUDED.transaction_feed
                  AND (EXCLUDED.transaction_feed OR bank_statement_batch.line_count = EXCLUDED.line_count)
                  AND bank_statement_batch.bank_name = EXCLUDED.bank_name
                RETURNING (xmax = 0)
                """;
            cmd.Parameters.AddWithValue("batch_id", batch.BatchId);
            cmd.Parameters.AddWithValue("account_id", batch.AccountId);
            cmd.Parameters.AddWithValue("statement_date", batch.StatementDate);
            cmd.Parameters.AddWithValue("bank_name", batch.BankName);
            cmd.Parameters.AddWithValue("line_count", batch.LineCount);
            cmd.Parameters.AddWithValue("ingested_at", batch.IngestedAt);
            cmd.Parameters.AddWithValue("loaded_by", batch.LoadedBy);
            cmd.Parameters.AddWithValue("statement_revision", batch.StatementRevision ?? 1);
            cmd.Parameters.AddWithValue("transaction_feed", batch.IsTransactionFeed ?? false);
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not bool inserted)
                throw new UnauthorizedAccessException("The retained statement batch belongs to another account or has different statement authority.");
            isNewBatch = inserted;
        }

        if (batch.FeedDelivery is { } receipt)
        {
            if (batch.IsTransactionFeed != true)
                throw new InvalidOperationException("Only transaction feeds can retain retractions.");
            await using var retain = connection.CreateCommand();
            retain.Transaction = transaction;
            retain.CommandText = $"""
                WITH superseded AS (
                    SELECT to_jsonb(l) AS retained_row,
                           jsonb_build_object(
                               'lineId', l.statement_line_id, 'batchId', l.batch_id,
                               'accountId', l.account_id, 'transactionDate', l.statement_date,
                               'valueDate', l.value_date, 'amount', l.amount, 'currency', l.currency,
                               'transactionType', l.transaction_type, 'description', l.description,
                               'reference', l.external_reference, 'closingBalance', l.running_balance,
                               'lineSequence', l.line_sequence, 'statementRevision', b.statement_revision,
                               'statementAsOfDate', b.statement_date, 'isTransactionFeed', true) AS retained_line
                    FROM {Qualified("bank_statement_line")} l
                    JOIN {Qualified("bank_statement_batch")} b ON b.batch_id = l.batch_id AND b.account_id = l.account_id
                    WHERE l.account_id = @account AND b.bank_name = @source AND b.transaction_feed
                      AND l.statement_line_id = ANY(@affected)
                )
                UPDATE {Qualified("bank_statement_batch")} SET feed_delivery =
                    @receipt || jsonb_build_object(
                        'supersededRows', (SELECT COALESCE(jsonb_agg(retained_row), '[]'::jsonb) FROM superseded),
                        'supersededLines', (SELECT COALESCE(jsonb_agg(retained_line), '[]'::jsonb) FROM superseded))
                WHERE batch_id = @batch AND account_id = @account;
                DELETE FROM {Qualified("bank_statement_line")} l USING {Qualified("bank_statement_batch")} b
                WHERE l.batch_id = b.batch_id AND l.account_id = b.account_id AND l.account_id = @account
                  AND b.bank_name = @source AND b.transaction_feed AND l.statement_line_id = ANY(@removed)
                """;
            retain.Parameters.AddWithValue("receipt", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(receipt, JsonOpts));
            retain.Parameters.AddWithValue("account", batch.AccountId);
            retain.Parameters.AddWithValue("source", batch.BankName);
            retain.Parameters.AddWithValue("batch", batch.BatchId);
            retain.Parameters.AddWithValue("removed", receipt.RemovedLineIds.ToArray());
            retain.Parameters.AddWithValue("affected", receipt.RemovedLineIds.Concat(lines.Select(line => line.LineId)).ToArray());
            await retain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // A feed batch's membership can shrink when a later delivery supersedes one of its transactions.
        if (!isNewBatch && batch.IsTransactionFeed != true)
        {
            // The header row lock serializes concurrent retries through the membership check.
            await using var membership = connection.CreateCommand();
            membership.Transaction = transaction;
            membership.CommandText = $"SELECT statement_line_id FROM {Qualified("bank_statement_line")} WHERE batch_id = @batch_id";
            membership.Parameters.AddWithValue("batch_id", batch.BatchId);
            var retainedIds = new HashSet<Guid>();
            await using var reader = await membership.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                retainedIds.Add(reader.GetGuid(0));
            if (retainedIds.Count != lines.Count || !retainedIds.SetEquals(lines.Select(static line => line.LineId)))
                throw new InvalidOperationException("A retained bank statement's line membership cannot change; use a new statement revision.");
        }

        if (batch.IsTransactionFeed == true)
        {
            // A redelivery can carry the same transactions in another order, and each takes its
            // delivery ordinal. Reassigning them row by row would briefly give two rows one ordinal,
            // which the immediate (batch_id, line_sequence) unique index rejects. The delivery's own
            // rows release their ordinals first; the upserts below set the new ones in this
            // transaction, so a failed delivery leaves the retained ordinals as they were.
            await using var release = connection.CreateCommand();
            release.Transaction = transaction;
            release.CommandText = $"""
                UPDATE {Qualified("bank_statement_line")} released SET line_sequence = NULL
                WHERE released.statement_line_id = ANY(@line_ids)
                  AND released.account_id = @account_id
                  AND released.line_sequence IS NOT NULL
                  AND EXISTS (SELECT 1 FROM {Qualified("bank_statement_batch")} retained
                              WHERE retained.batch_id = released.batch_id AND retained.transaction_feed)
                """;
            release.Parameters.AddWithValue("line_ids", lines.Select(static line => line.LineId).ToArray());
            release.Parameters.AddWithValue("account_id", batch.AccountId);
            await release.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var line in lines)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("bank_statement_line")}
                    (statement_line_id, batch_id, account_id, statement_date, value_date,
                     amount, currency, transaction_type, description, external_reference, running_balance, line_sequence)
                VALUES
                    (@statement_line_id, @batch_id, @account_id, @statement_date, @value_date,
                     @amount, @currency, @transaction_type, @description, @external_reference, @running_balance, @line_sequence)
                ON CONFLICT (statement_line_id) DO UPDATE SET
                    batch_id = EXCLUDED.batch_id,
                    statement_date = EXCLUDED.statement_date,
                    value_date = EXCLUDED.value_date,
                    amount = EXCLUDED.amount,
                    currency = EXCLUDED.currency,
                    transaction_type = EXCLUDED.transaction_type,
                    description = EXCLUDED.description,
                    external_reference = EXCLUDED.external_reference,
                    running_balance = EXCLUDED.running_balance,
                    line_sequence = CASE WHEN @transaction_feed THEN EXCLUDED.line_sequence
                        ELSE COALESCE(bank_statement_line.line_sequence, EXCLUDED.line_sequence) END
                WHERE bank_statement_line.account_id = EXCLUDED.account_id
                  AND (
                  -- A transaction feed's later delivery of a transaction supersedes the earlier one.
                  @transaction_feed AND EXISTS (
                      SELECT 1 FROM {Qualified("bank_statement_batch")} retained
                      WHERE retained.batch_id = bank_statement_line.batch_id AND retained.transaction_feed
                        AND retained.bank_name = @source AND (retained.feed_delivery IS NULL OR @tracked))
                  OR bank_statement_line.batch_id = EXCLUDED.batch_id
                  AND bank_statement_line.statement_date = EXCLUDED.statement_date
                  AND bank_statement_line.value_date = EXCLUDED.value_date
                  AND bank_statement_line.amount = EXCLUDED.amount
                  AND bank_statement_line.currency = EXCLUDED.currency
                  AND bank_statement_line.transaction_type = EXCLUDED.transaction_type
                  AND bank_statement_line.description = EXCLUDED.description
                  AND bank_statement_line.external_reference IS NOT DISTINCT FROM EXCLUDED.external_reference
                  AND bank_statement_line.running_balance IS NOT DISTINCT FROM EXCLUDED.running_balance
                  AND (bank_statement_line.line_sequence IS NULL
                       OR bank_statement_line.line_sequence IS NOT DISTINCT FROM EXCLUDED.line_sequence))
                """;
            cmd.Parameters.AddWithValue("source", batch.BankName);
            cmd.Parameters.AddWithValue("tracked", batch.FeedDelivery is not null);
            cmd.Parameters.AddWithValue("statement_line_id", line.LineId);
            cmd.Parameters.AddWithValue("batch_id", line.BatchId);
            cmd.Parameters.AddWithValue("account_id", line.AccountId);
            cmd.Parameters.AddWithValue("statement_date", line.TransactionDate);
            cmd.Parameters.AddWithValue("value_date", line.ValueDate);
            cmd.Parameters.AddWithValue("amount", line.Amount);
            cmd.Parameters.AddWithValue("currency", line.Currency);
            cmd.Parameters.AddWithValue("transaction_type", line.TransactionType);
            cmd.Parameters.AddWithValue("description", line.Description);
            cmd.Parameters.AddWithValue("external_reference", (object?)line.Reference ?? DBNull.Value);
            cmd.Parameters.AddWithValue("running_balance", line.ClosingBalance.HasValue ? (object)line.ClosingBalance.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("line_sequence", NpgsqlTypes.NpgsqlDbType.Integer, (object?)line.LineSequence ?? DBNull.Value);
            cmd.Parameters.AddWithValue("transaction_feed", batch.IsTransactionFeed ?? false);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                throw new InvalidOperationException("A retained bank statement line cannot change; use a new statement revision.");
        }
    }

    public async Task<BankStatementBatchDto?> GetBankStatementBatchAsync(
        Guid accountId, Guid batchId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT b.batch_id, b.account_id, b.statement_date, b.bank_name, b.line_count,
                   b.ingested_at, b.loaded_by, b.statement_revision, b.transaction_feed,
                   b.feed_delivery::text,
                   COALESCE(NULLIF(b.feed_delivery->'supersededLines', 'null'::jsonb), (
                       SELECT jsonb_agg(jsonb_build_object(
                           'lineId', r.value->'statement_line_id', 'batchId', r.value->'batch_id',
                           'accountId', r.value->'account_id', 'transactionDate', r.value->'statement_date',
                           'valueDate', r.value->'value_date', 'amount', r.value->'amount',
                           'currency', r.value->'currency', 'transactionType', r.value->'transaction_type',
                           'description', r.value->'description', 'reference', r.value->'external_reference',
                           'closingBalance', r.value->'running_balance', 'lineSequence', r.value->'line_sequence',
                           'statementRevision', source.statement_revision,
                           'statementAsOfDate', source.statement_date, 'isTransactionFeed', true))
                       FROM jsonb_array_elements(COALESCE(b.feed_delivery->'supersededRows', '[]'::jsonb)) r
                       JOIN {Qualified("bank_statement_batch")} source
                         ON source.batch_id = (r.value->>'batch_id')::uuid
                        AND source.account_id = b.account_id
                        AND source.transaction_feed AND source.bank_name = b.bank_name
                        AND source.feed_delivery IS NOT NULL
                       WHERE (r.value->>'account_id')::uuid = b.account_id
                   ), '[]'::jsonb)::text,
                   COALESCE(jsonb_array_length(b.feed_delivery->'supersededRows'), 0)
            FROM {Qualified("bank_statement_batch")} b
            WHERE b.account_id = @account AND b.batch_id = @batch
            """;
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("batch", batchId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;

        BankFeedDeliveryReceiptDto? receipt = null;
        if (!reader.IsDBNull(9))
        {
            receipt = JsonSerializer.Deserialize<BankFeedDeliveryReceiptDto>(reader.GetString(9), JsonOpts)
                ?? throw new InvalidOperationException("The retained bank feed delivery is malformed.");
            var superseded = JsonSerializer.Deserialize<BankStatementLineDto[]>(reader.GetString(10), JsonOpts)
                ?? throw new InvalidOperationException("The retained bank feed history is malformed.");
            if (superseded.Length != reader.GetInt32(11))
                throw new InvalidOperationException("The retained bank feed history has missing, mismatched, or unverifiable source authority.");
            if (superseded.Any(line => line.AccountId != accountId))
                throw new InvalidOperationException("The retained bank feed history has mismatched ownership.");
            receipt = receipt with
            {
                SupersededLines = superseded
                .OrderBy(line => line.TransactionDate)
                .ThenBy(line => line.Reference, StringComparer.OrdinalIgnoreCase)
                .ThenBy(line => line.LineId)
                .ToArray()
            };
        }

        return new BankStatementBatchDto(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2),
            reader.GetString(3), reader.GetInt32(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetString(6),
            reader.GetInt32(7), reader.GetBoolean(8) ? true : null, receipt);
    }

    public async Task<IReadOnlyList<CustodianPositionLineDto>> GetCustodianPositionsAsync(
        Guid accountId, DateOnly asOfDate, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT position_line_id, batch_id, account_id, as_of_date,
                   security_identifier, identifier_type, quantity, market_value,
                   market_value_currency, cost_basis, raw_payload
            FROM {Qualified("custodian_position_line")}
            WHERE account_id = @account_id AND as_of_date = @as_of_date
            """;
        cmd.Parameters.AddWithValue("account_id", accountId);
        cmd.Parameters.AddWithValue("as_of_date", asOfDate);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<CustodianPositionLineDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var rawJson = reader.IsDBNull(reader.GetOrdinal("raw_payload")) ? null : reader.GetString(reader.GetOrdinal("raw_payload"));
            string? securityName = null;
            string? assetClass = null;
            bool isShort = false;
            Guid? securityId = null;
            BondHoldingEconomicsDto? bond = null;
            CustodianPositionLineDto? retainedLine = null;
            if (rawJson is not null)
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.TryGetProperty("securityName", out var snProp))
                    securityName = snProp.GetString();
                if (doc.RootElement.TryGetProperty("assetClass", out var acProp))
                    assetClass = acProp.GetString();
                if (doc.RootElement.TryGetProperty("isShort", out var isProp))
                    isShort = isProp.GetBoolean();
                if (doc.RootElement.TryGetProperty("securityId", out var identity) && identity.ValueKind == JsonValueKind.String)
                    securityId = identity.GetGuid();
                if (doc.RootElement.TryGetProperty("bond", out var economics) && economics.ValueKind == JsonValueKind.Object)
                    bond = economics.Deserialize<BondHoldingEconomicsDto>(JsonOpts);
                if (doc.RootElement.TryGetProperty("retainedLine", out var retained) && retained.ValueKind == JsonValueKind.Object)
                    retainedLine = retained.Deserialize<CustodianPositionLineDto>(JsonOpts);
            }
            if (retainedLine is not null)
            {
                if (retainedLine.LineId != reader.GetGuid(reader.GetOrdinal("position_line_id"))
                    || retainedLine.BatchId != reader.GetGuid(reader.GetOrdinal("batch_id")) || retainedLine.AccountId != accountId)
                    throw new InvalidOperationException("Retained custodian line identity does not match storage ownership.");
                results.Add(retainedLine);
                continue;
            }
            results.Add(new CustodianPositionLineDto(
                LineId: reader.GetGuid(reader.GetOrdinal("position_line_id")),
                BatchId: reader.GetGuid(reader.GetOrdinal("batch_id")),
                AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
                AsOfDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("as_of_date")),
                Identifier: reader.GetString(reader.GetOrdinal("security_identifier")),
                IdentifierType: reader.GetString(reader.GetOrdinal("identifier_type")),
                Quantity: reader.GetDecimal(reader.GetOrdinal("quantity")),
                MarketValue: reader.GetDecimal(reader.GetOrdinal("market_value")),
                Currency: reader.GetString(reader.GetOrdinal("market_value_currency")),
                SecurityName: securityName,
                AssetClass: assetClass,
                IsShort: isShort,
                CostBasis: reader.IsDBNull(reader.GetOrdinal("cost_basis")) ? null : reader.GetDecimal(reader.GetOrdinal("cost_basis")),
                SecurityId: securityId, Bond: bond));
        }
        return results;
    }

    public async Task<IReadOnlyList<CustodianStatementBatchDto>> GetCustodianStatementBatchesAsync(
        Guid accountId, DateOnly asOfDate, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT batch_id, account_id, as_of_date, custodian_name, source_format, line_count, ingested_at, loaded_by, authority, content_sha256
            FROM {Qualified("custodian_statement_batch")}
            WHERE account_id = @account_id AND as_of_date = @as_of_date
            ORDER BY ingested_at
            """;
        cmd.Parameters.AddWithValue("account_id", accountId);
        cmd.Parameters.AddWithValue("as_of_date", asOfDate);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<CustodianStatementBatchDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new CustodianStatementBatchDto(
                BatchId: reader.GetGuid(reader.GetOrdinal("batch_id")),
                AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
                AsOfDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("as_of_date")),
                CustodianName: reader.GetString(reader.GetOrdinal("custodian_name")),
                SourceFormat: reader.GetString(reader.GetOrdinal("source_format")),
                LineCount: reader.GetInt32(reader.GetOrdinal("line_count")),
                IngestedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("ingested_at")),
                LoadedBy: reader.GetString(reader.GetOrdinal("loaded_by")),
                Authority: reader.IsDBNull(reader.GetOrdinal("authority")) ? null : JsonSerializer.Deserialize<CustodianStatementAuthorityDto>(reader.GetString(reader.GetOrdinal("authority")), JsonOpts),
                ContentSha256: reader.IsDBNull(reader.GetOrdinal("content_sha256")) ? null : reader.GetString(reader.GetOrdinal("content_sha256"))));
        }
        return results;
    }

    public async Task<CustodianHoldingSnapshotDto?> GetCustodianSnapshotAsync(Guid accountId, DateOnly asOf,
        DateTimeOffset? knownAt = null, CancellationToken ct = default)
    {
        if (accountId == Guid.Empty || asOf == default || knownAt is { Offset: var offset } && offset != TimeSpan.Zero)
            throw new ArgumentException("Accepted snapshots require account, date and an optional UTC cutoff.");
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT batch_id, account_id, as_of_date, custodian_name, source_format, line_count,
                   ingested_at, loaded_by, authority, content_sha256
            FROM {Qualified("custodian_statement_batch")}
            WHERE account_id=@account AND as_of_date<=@asof AND authority IS NOT NULL
              AND (@known IS NULL OR ingested_at<=@known)
            ORDER BY as_of_date DESC
            """;
        cmd.Parameters.AddWithValue("account", accountId);
        cmd.Parameters.AddWithValue("asof", asOf);
        cmd.Parameters.AddWithValue("known", NpgsqlTypes.NpgsqlDbType.TimestampTz,
            knownAt is { } cutoff ? (object)cutoff : DBNull.Value);
        var batches = new List<CustodianStatementBatchDto>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                batches.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2),
                    reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetFieldValue<DateTimeOffset>(6),
                    reader.GetString(7), JsonSerializer.Deserialize<CustodianStatementAuthorityDto>(reader.GetString(8), JsonOpts),
                    reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
        var eligible = batches.Where(b => b.Authority is { IsAccepted: true, IsFullSnapshot: true }).ToArray();
        if (eligible.Length == 0)
            return null;
        var latest = eligible.Max(b => b.AsOfDate);
        // Legacy exact-date reads remain compatible. Selection below only retains the winning full batch.
        var lines = await GetCustodianPositionsAsync(accountId, latest, ct).ConfigureAwait(false);
        return CustodianHoldingSnapshotSelector.Select(accountId, asOf, knownAt, batches, lines);
    }

    public async Task<IReadOnlyList<BankStatementLineDto>> GetBankStatementLinesAsync(
        Guid accountId, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var sb = new StringBuilder();
        sb.AppendLine($"""
            SELECT l.statement_line_id, l.batch_id, l.account_id, l.statement_date, l.value_date,
                   l.amount, l.currency, l.transaction_type, l.description, l.external_reference, l.running_balance,
                   l.line_sequence, b.statement_revision, b.statement_date AS statement_as_of_date, b.transaction_feed
            FROM {Qualified("bank_statement_line")} l
            JOIN {Qualified("bank_statement_batch")} b ON b.batch_id = l.batch_id AND b.account_id = l.account_id
            WHERE l.account_id = @account_id
            """);
        cmd.Parameters.AddWithValue("account_id", accountId);
        if (fromDate.HasValue)
        {
            sb.AppendLine("  AND l.statement_date >= @from_date");
            cmd.Parameters.AddWithValue("from_date", fromDate.Value);
        }
        if (toDate.HasValue)
        {
            sb.AppendLine("  AND l.statement_date <= @to_date");
            cmd.Parameters.AddWithValue("to_date", toDate.Value);
        }
        sb.AppendLine("  ORDER BY l.statement_date DESC, b.statement_date DESC, b.statement_revision DESC, l.line_sequence");
        cmd.CommandText = sb.ToString();

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<BankStatementLineDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new BankStatementLineDto(
                LineId: reader.GetGuid(reader.GetOrdinal("statement_line_id")),
                BatchId: reader.GetGuid(reader.GetOrdinal("batch_id")),
                AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
                TransactionDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("statement_date")),
                ValueDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("value_date")),
                Amount: reader.GetDecimal(reader.GetOrdinal("amount")),
                Currency: reader.GetString(reader.GetOrdinal("currency")),
                TransactionType: reader.GetString(reader.GetOrdinal("transaction_type")),
                Description: reader.GetString(reader.GetOrdinal("description")),
                Reference: reader.IsDBNull(reader.GetOrdinal("external_reference")) ? null : reader.GetString(reader.GetOrdinal("external_reference")),
                ClosingBalance: reader.IsDBNull(reader.GetOrdinal("running_balance")) ? null : reader.GetDecimal(reader.GetOrdinal("running_balance")),
                LineSequence: reader.IsDBNull(reader.GetOrdinal("line_sequence")) ? null : reader.GetInt32(reader.GetOrdinal("line_sequence")),
                StatementRevision: reader.GetInt32(reader.GetOrdinal("statement_revision")),
                StatementAsOfDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("statement_as_of_date")),
                IsTransactionFeed: reader.GetBoolean(reader.GetOrdinal("transaction_feed")) ? true : null));
        }
        return results;
    }

    // ── Reconciliation ─────────────────────────────────────────────────────────

    public async Task InsertReconciliationRunAsync(
        AccountReconciliationRunDto run,
        IReadOnlyList<AccountReconciliationResultDto> results,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        if (results.Any(result => result.ReconciliationRunId != run.ReconciliationRunId))
            throw new UnauthorizedAccessException("Reconciliation results must belong to their run.");
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, tx, run.AccountId, ct).ConfigureAwait(false);
        await InsertReconciliationRunAsync(connection, tx, run, results, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task InsertReconciliationRunAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AccountReconciliationRunDto run,
        IReadOnlyList<AccountReconciliationResultDto> results,
        CancellationToken ct)
    {
        // Fence all writers of one account/date, including separate service instances.
        await using (var scopeLock = connection.CreateCommand())
        {
            scopeLock.Transaction = transaction;
            scopeLock.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@scope, 0))";
            scopeLock.Parameters.AddWithValue("scope", $"{_options.Schema}|reconciliation|{run.AccountId:N}|{run.AsOfDate:yyyy-MM-dd}");
            await scopeLock.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("account_reconciliation_run")}
                    (reconciliation_run_id, account_id, as_of_date, status,
                     total_checks, total_matched, total_breaks, break_amount_total,
                     requested_at, completed_at, requested_by)
                VALUES
                    (@reconciliation_run_id, @account_id, @as_of_date, @status,
                     @total_checks, @total_matched, @total_breaks, @break_amount_total,
                     @requested_at, @completed_at, @requested_by)
                ON CONFLICT (reconciliation_run_id) DO UPDATE SET reconciliation_run_id = EXCLUDED.reconciliation_run_id
                WHERE account_reconciliation_run.account_id = EXCLUDED.account_id
                RETURNING (xmax = 0)
                """;
            cmd.Parameters.AddWithValue("reconciliation_run_id", run.ReconciliationRunId);
            cmd.Parameters.AddWithValue("account_id", run.AccountId);
            cmd.Parameters.AddWithValue("as_of_date", run.AsOfDate);
            cmd.Parameters.AddWithValue("status", run.Status);
            cmd.Parameters.AddWithValue("total_checks", run.TotalChecks);
            cmd.Parameters.AddWithValue("total_matched", run.TotalMatched);
            cmd.Parameters.AddWithValue("total_breaks", run.TotalBreaks);
            cmd.Parameters.AddWithValue("break_amount_total", run.BreakAmountTotal);
            cmd.Parameters.AddWithValue("requested_at", run.RequestedAt);
            cmd.Parameters.AddWithValue("completed_at", run.CompletedAt.HasValue ? (object)run.CompletedAt.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("requested_by", run.RequestedBy);
            var inserted = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (inserted is not bool isNew)
                throw new UnauthorizedAccessException("The retained reconciliation run belongs to another account.");
            if (!isNew)
                return; // Replaying immutable history cannot reopen or supersede later observations.
        }

        foreach (var result in results)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO {Qualified("account_reconciliation_breaks")}
                    (result_id, reconciliation_run_id, break_type, check_label,
                     is_match, category, status, expected_amount, actual_amount,
                     variance, reason)
                VALUES
                    (@result_id, @reconciliation_run_id, @break_type, @check_label,
                     @is_match, @category, @status, @expected_amount, @actual_amount,
                     @variance, @reason)
                ON CONFLICT (result_id) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("result_id", result.ResultId);
            cmd.Parameters.AddWithValue("reconciliation_run_id", result.ReconciliationRunId);
            cmd.Parameters.AddWithValue("break_type", result.Category);
            cmd.Parameters.AddWithValue("check_label", result.CheckLabel);
            cmd.Parameters.AddWithValue("is_match", result.IsMatch);
            cmd.Parameters.AddWithValue("category", result.Category);
            cmd.Parameters.AddWithValue("status", result.Status);
            cmd.Parameters.AddWithValue("expected_amount", result.ExpectedAmount.HasValue ? (object)result.ExpectedAmount.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("actual_amount", result.ActualAmount.HasValue ? (object)result.ActualAmount.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("variance", result.Variance.HasValue ? (object)result.Variance.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("reason", result.Reason);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                throw new InvalidOperationException("The reconciliation result identity is already retained by another run.");
        }

        foreach (var result in results.Where(r => !string.Equals(r.Status, "Unverified", StringComparison.OrdinalIgnoreCase)))
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                -- A delayed older observation joins history without replacing newer authority.
                UPDATE {Qualified("account_reconciliation_breaks")} incoming
                SET superseded_by_result_id = authority.result_id,
                    resolved_at = CASE WHEN NOT incoming.is_match AND authority.is_match
                        THEN authority.completed_at ELSE NULL END
                FROM (
                    SELECT result_id, is_match, completed_at FROM (
                    SELECT candidate.result_id, candidate.is_match, candidate_run.requested_at,
                           coalesce(candidate_run.completed_at, candidate_run.requested_at) AS completed_at,
                           count(*) over (partition by candidate_run.requested_at) AS peers,
                           max(candidate_run.requested_at) over () AS latest
                    FROM {Qualified("account_reconciliation_breaks")} candidate
                    JOIN {Qualified("account_reconciliation_run")} candidate_run USING (reconciliation_run_id)
                    WHERE candidate_run.account_id = @account_id AND candidate_run.as_of_date = @as_of_date
                      AND candidate_run.requested_at > @requested_at
                      AND lower(candidate.category) = lower(@category)
                      AND (CASE WHEN lower(candidate.check_label) LIKE 'positioncount (%' THEN 'positioncount' ELSE lower(candidate.check_label) END) = lower(@check_label)
                      AND lower(candidate.status) <> 'unverified'
                    ) candidates WHERE requested_at = latest AND peers = 1
                ) authority
                WHERE incoming.result_id = @result_id;

                UPDATE {Qualified("account_reconciliation_breaks")} previous
                SET superseded_by_result_id = @result_id,
                    resolved_at = CASE WHEN NOT previous.is_match
                        AND lower(previous.status) <> 'unverified' AND @is_match
                        THEN @resolved_at ELSE NULL END
                FROM {Qualified("account_reconciliation_run")} previous_run
                WHERE previous.reconciliation_run_id = previous_run.reconciliation_run_id
                  AND previous_run.account_id = @account_id AND previous_run.as_of_date = @as_of_date
                  AND previous_run.requested_at < @requested_at
                  AND previous.reconciliation_run_id <> @run_id
                  AND NOT EXISTS (SELECT 1 FROM {Qualified("account_reconciliation_breaks")} incoming
                                  WHERE incoming.result_id = @result_id AND incoming.superseded_by_result_id IS NOT NULL)
                  AND previous.superseded_by_result_id IS NULL
                  AND lower(previous.category) = lower(@category)
                  AND (CASE WHEN lower(previous.check_label) LIKE 'positioncount (%' THEN 'positioncount' ELSE lower(previous.check_label) END) = lower(@check_label)
                """;
            cmd.Parameters.AddWithValue("requested_at", run.RequestedAt);
            cmd.Parameters.AddWithValue("result_id", result.ResultId);
            cmd.Parameters.AddWithValue("is_match", result.IsMatch);
            cmd.Parameters.AddWithValue("resolved_at", run.CompletedAt ?? run.RequestedAt);
            cmd.Parameters.AddWithValue("account_id", run.AccountId);
            cmd.Parameters.AddWithValue("as_of_date", run.AsOfDate);
            cmd.Parameters.AddWithValue("run_id", run.ReconciliationRunId);
            cmd.Parameters.AddWithValue("category", result.Category);
            cmd.Parameters.AddWithValue("check_label", result.CheckLabel.StartsWith("PositionCount (", StringComparison.OrdinalIgnoreCase) ? "PositionCount" : result.CheckLabel);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<AccountReconciliationRunDto>> GetReconciliationRunsAsync(
        Guid accountId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT reconciliation_run_id, account_id, as_of_date, status,
                   total_checks, total_matched, total_breaks, break_amount_total,
                   requested_at, completed_at, requested_by
            FROM {Qualified("account_reconciliation_run")}
            WHERE account_id = @account_id
            ORDER BY as_of_date DESC, requested_at DESC
            """;
        cmd.Parameters.AddWithValue("account_id", accountId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<AccountReconciliationRunDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new AccountReconciliationRunDto(
                ReconciliationRunId: reader.GetGuid(reader.GetOrdinal("reconciliation_run_id")),
                AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
                AsOfDate: reader.GetFieldValue<DateOnly>(reader.GetOrdinal("as_of_date")),
                Status: reader.GetString(reader.GetOrdinal("status")),
                TotalChecks: reader.GetInt32(reader.GetOrdinal("total_checks")),
                TotalMatched: reader.GetInt32(reader.GetOrdinal("total_matched")),
                TotalBreaks: reader.GetInt32(reader.GetOrdinal("total_breaks")),
                BreakAmountTotal: reader.GetDecimal(reader.GetOrdinal("break_amount_total")),
                RequestedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("requested_at")),
                CompletedAt: reader.IsDBNull(reader.GetOrdinal("completed_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("completed_at")),
                RequestedBy: reader.GetString(reader.GetOrdinal("requested_by"))));
        }
        return results;
    }

    public async Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsForAccountsAsync(
        IReadOnlyCollection<Guid> accountIds, bool openOnly = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        ct.ThrowIfCancellationRequested();
        var ids = accountIds.Distinct().ToArray();
        var tenant = _tenantScope.IsFailClosed ? RequireWriteTenant() : null;
        if (ids.Length == 0)
            return Array.Empty<AccountReconciliationResultDto>();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        if (_tenantScope.IsFailClosed)
        {
            // Validate the whole requested scope once; a mixed-tenant batch cannot return partial data.
            await using var owner = connection.CreateCommand();
            owner.CommandText = $"""
                SELECT count(*) FROM {Qualified("account_definition")}
                WHERE account_id = ANY(@account_ids) AND lower(trim(tenant_id)) = lower(trim(@tenant))
                """;
            owner.Parameters.AddWithValue("account_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
            owner.Parameters.AddWithValue("tenant", tenant!);
            if ((long)(await owner.ExecuteScalarAsync(ct).ConfigureAwait(false))! != ids.Length)
                throw new UnauthorizedAccessException("Every requested account must be owned by the caller's tenant.");
        }
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT result.result_id, result.reconciliation_run_id, result.check_label,
                   result.is_match, result.category, result.status, result.expected_amount, result.actual_amount,
                   result.variance, result.reason, result.superseded_by_result_id, result.resolved_at
            FROM {Qualified("account_reconciliation_breaks")} result
            JOIN {Qualified("account_reconciliation_run")} run USING (reconciliation_run_id)
            WHERE run.account_id = ANY(@account_ids)
              AND (NOT @open_only OR (result.superseded_by_result_id IS NULL AND NOT result.is_match
                                     AND lower(result.status) <> 'unverified'))
            """;
        cmd.Parameters.AddWithValue("account_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
        cmd.Parameters.AddWithValue("open_only", openOnly);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<AccountReconciliationResultDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            results.Add(ReadReconciliationResult(reader));
        return results;
    }

    public async Task<IReadOnlyList<AccountReconciliationResultDto>> GetReconciliationResultsAsync(
        Guid reconciliationRunId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        if (_tenantScope.IsFailClosed)
        {
            RequireWriteTenant();
            await using var ownerCommand = connection.CreateCommand();
            ownerCommand.CommandText = $"SELECT account_id FROM {Qualified("account_reconciliation_run")} WHERE reconciliation_run_id = @run_id";
            ownerCommand.Parameters.AddWithValue("run_id", reconciliationRunId);
            if (await ownerCommand.ExecuteScalarAsync(ct).ConfigureAwait(false) is not Guid accountId)
                throw new UnauthorizedAccessException("The reconciliation run has no retained account authority.");
            await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        }
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT result_id, reconciliation_run_id, check_label,
                   is_match, category, status, expected_amount, actual_amount,
                   variance, reason, superseded_by_result_id, resolved_at
            FROM {Qualified("account_reconciliation_breaks")}
            WHERE reconciliation_run_id = @reconciliation_run_id
            """;
        cmd.Parameters.AddWithValue("reconciliation_run_id", reconciliationRunId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<AccountReconciliationResultDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadReconciliationResult(reader));
        }
        return results;
    }

    private static AccountReconciliationResultDto ReadReconciliationResult(NpgsqlDataReader reader)
        => new AccountReconciliationResultDto(
                ResultId: reader.GetGuid(reader.GetOrdinal("result_id")),
                ReconciliationRunId: reader.GetGuid(reader.GetOrdinal("reconciliation_run_id")),
                CheckLabel: reader.GetString(reader.GetOrdinal("check_label")),
                IsMatch: reader.GetBoolean(reader.GetOrdinal("is_match")),
                Category: reader.GetString(reader.GetOrdinal("category")),
                Status: reader.GetString(reader.GetOrdinal("status")),
                ExpectedAmount: reader.IsDBNull(reader.GetOrdinal("expected_amount")) ? null : reader.GetDecimal(reader.GetOrdinal("expected_amount")),
                ActualAmount: reader.IsDBNull(reader.GetOrdinal("actual_amount")) ? null : reader.GetDecimal(reader.GetOrdinal("actual_amount")),
                Variance: reader.IsDBNull(reader.GetOrdinal("variance")) ? null : reader.GetDecimal(reader.GetOrdinal("variance")),
                Reason: reader.GetString(reader.GetOrdinal("reason")),
                SupersededByResultId: reader.IsDBNull(reader.GetOrdinal("superseded_by_result_id")) ? null : reader.GetGuid(reader.GetOrdinal("superseded_by_result_id")),
                ResolvedAt: reader.IsDBNull(reader.GetOrdinal("resolved_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("resolved_at")));

    // ── Sync history ──────────────────────────────────────────────────────────

    public async Task InsertSyncHistoryAsync(AccountSyncHistoryEntryDto entry, CancellationToken ct = default)
        => await UpsertSyncHistoryAsync(entry, ct).ConfigureAwait(false);

    public async Task<AccountSyncHistoryEntryDto> UpsertSyncHistoryAsync(AccountSyncHistoryEntryDto entry, CancellationToken ct = default)
    {
        RequireWriteTenant();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction, entry.AccountId, ct).ConfigureAwait(false);
        var retained = await InsertSyncHistoryAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return retained;
    }

    private async Task<AccountSyncHistoryEntryDto> InsertSyncHistoryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        AccountSyncHistoryEntryDto entry,
        CancellationToken ct)
    {
        await using (var owner = connection.CreateCommand())
        {
            owner.Transaction = transaction;
            owner.CommandText = $"SELECT account_id FROM {Qualified("account_sync_history")} WHERE sync_history_id = @id FOR UPDATE";
            owner.Parameters.AddWithValue("id", entry.SyncHistoryId);
            if (await owner.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid accountId && accountId != entry.AccountId)
                throw new UnauthorizedAccessException("The retained sync record belongs to another account.");
        }
        var correlated = !string.IsNullOrWhiteSpace(entry.CorrelationId);
        var conflictTarget = correlated
            ? "(account_id, lower(trim(capability)), lower(trim(correlation_id))) WHERE correlation_id IS NOT NULL AND trim(correlation_id) <> '' AND superseded_by_sync_history_id IS NULL"
            : "(sync_history_id)";
        // Terminal success outranks degradation/failure; delayed retries cannot restore Pending.
        static string Rank(string alias) => $"CASE {alias}.status WHEN 'Succeeded' THEN 3 WHEN 'Degraded' THEN 2 WHEN 'Pending' THEN 0 ELSE 1 END";
        var accepts = $"({Rank("EXCLUDED")} > {Rank("account_sync_history")} OR ({Rank("EXCLUDED")} = {Rank("account_sync_history")} AND (account_sync_history.completed_at IS NULL OR EXCLUDED.completed_at >= account_sync_history.completed_at)))";
        var columns = new[] { "status", "attempted_at", "provider_link_status", "provider_id", "external_account_id", "completed_at", "fresh_until", "failure_kind", "failure_message", "raw_evidence_path", "projection_evidence_path", "security_missing_count", "warnings" };
        var updates = string.Join(",\n", columns.Select(column => $"{column} = CASE WHEN {accepts} THEN EXCLUDED.{column} ELSE account_sync_history.{column} END"));
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Qualified("account_sync_history")}
                (sync_history_id, account_id, capability, status, provider_link_status,
                 provider_id, external_account_id, attempted_at, completed_at, fresh_until,
                 failure_kind, failure_message, correlation_id, requested_by,
                 raw_evidence_path, projection_evidence_path, security_missing_count, warnings)
            VALUES
                (@sync_history_id, @account_id, @capability, @status, @provider_link_status,
                 @provider_id, @external_account_id, @attempted_at, @completed_at, @fresh_until,
                 @failure_kind, @failure_message, @correlation_id, @requested_by,
                 @raw_evidence_path, @projection_evidence_path, @security_missing_count, @warnings::jsonb)
            ON CONFLICT {conflictTarget} DO UPDATE SET
                {updates}
            WHERE account_sync_history.account_id = EXCLUDED.account_id
              AND lower(trim(account_sync_history.capability)) = lower(trim(EXCLUDED.capability))
            RETURNING account_sync_history.*
            """;
        cmd.Parameters.AddWithValue("sync_history_id", entry.SyncHistoryId);
        cmd.Parameters.AddWithValue("account_id", entry.AccountId);
        cmd.Parameters.AddWithValue("capability", entry.Capability);
        cmd.Parameters.AddWithValue("status", entry.Status.ToString());
        cmd.Parameters.AddWithValue("provider_link_status", entry.ProviderLinkStatus.ToString());
        cmd.Parameters.AddWithValue("provider_id", (object?)entry.ProviderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("external_account_id", (object?)entry.ExternalAccountId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("attempted_at", entry.AttemptedAt);
        cmd.Parameters.AddWithValue("completed_at", entry.CompletedAt.HasValue ? (object)entry.CompletedAt.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("fresh_until", entry.FreshUntil.HasValue ? (object)entry.FreshUntil.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("failure_kind", entry.FailureKind.ToString());
        cmd.Parameters.AddWithValue("failure_message", (object?)entry.FailureMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("correlation_id", (object?)entry.CorrelationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("requested_by", (object?)entry.RequestedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("raw_evidence_path", (object?)entry.RawEvidencePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("projection_evidence_path", (object?)entry.ProjectionEvidencePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("security_missing_count", entry.SecurityMissingCount);
        cmd.Parameters.AddWithValue("warnings", JsonSerializer.Serialize(entry.Warnings, JsonOpts));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The retained sync record belongs to another account or capability.");
        return ReadSyncHistoryEntry(reader);
    }

    public async Task<IReadOnlyList<AccountSyncHistoryEntryDto>> GetSyncHistoryAsync(
        Guid accountId, string? capability, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var sb = new StringBuilder();
        sb.AppendLine($"""
            SELECT sync_history_id, account_id, capability, status, provider_link_status,
                   provider_id, external_account_id, attempted_at, completed_at, fresh_until,
                   failure_kind, failure_message, correlation_id, requested_by,
                   raw_evidence_path, projection_evidence_path, security_missing_count, warnings
            FROM {Qualified("account_sync_history")}
            WHERE account_id = @account_id AND superseded_by_sync_history_id IS NULL
            """);
        cmd.Parameters.AddWithValue("account_id", accountId);
        if (!string.IsNullOrWhiteSpace(capability))
        {
            sb.AppendLine("  AND lower(trim(capability)) = lower(trim(@capability))");
            cmd.Parameters.AddWithValue("capability", capability);
        }
        sb.AppendLine("  ORDER BY attempted_at DESC, completed_at DESC NULLS LAST");
        cmd.CommandText = sb.ToString();

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<AccountSyncHistoryEntryDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadSyncHistoryEntry(reader));
        }
        return results;
    }

    private static AccountSyncHistoryEntryDto ReadSyncHistoryEntry(NpgsqlDataReader reader)
    {
        var warningsJson = reader.IsDBNull(reader.GetOrdinal("warnings")) ? "[]" : reader.GetString(reader.GetOrdinal("warnings"));
        var warnings = JsonSerializer.Deserialize<List<string>>(warningsJson, JsonOpts) ?? [];
        return new AccountSyncHistoryEntryDto(
            SyncHistoryId: reader.GetGuid(reader.GetOrdinal("sync_history_id")),
            AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
            Capability: reader.GetString(reader.GetOrdinal("capability")),
            Status: Enum.Parse<AccountSyncStatusDto>(reader.GetString(reader.GetOrdinal("status"))),
            ProviderLinkStatus: Enum.Parse<AccountProviderLinkStatusDto>(reader.GetString(reader.GetOrdinal("provider_link_status"))),
            ProviderId: reader.IsDBNull(reader.GetOrdinal("provider_id")) ? null : reader.GetString(reader.GetOrdinal("provider_id")),
            ExternalAccountId: reader.IsDBNull(reader.GetOrdinal("external_account_id")) ? null : reader.GetString(reader.GetOrdinal("external_account_id")),
            AttemptedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("attempted_at")),
            CompletedAt: reader.IsDBNull(reader.GetOrdinal("completed_at")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("completed_at")),
            FreshUntil: reader.IsDBNull(reader.GetOrdinal("fresh_until")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("fresh_until")),
            FailureKind: Enum.Parse<AccountSyncFailureKindDto>(reader.GetString(reader.GetOrdinal("failure_kind"))),
            FailureMessage: reader.IsDBNull(reader.GetOrdinal("failure_message")) ? null : reader.GetString(reader.GetOrdinal("failure_message")),
            CorrelationId: reader.IsDBNull(reader.GetOrdinal("correlation_id")) ? null : reader.GetString(reader.GetOrdinal("correlation_id")),
            RequestedBy: reader.IsDBNull(reader.GetOrdinal("requested_by")) ? null : reader.GetString(reader.GetOrdinal("requested_by")),
            RawEvidencePath: reader.IsDBNull(reader.GetOrdinal("raw_evidence_path")) ? null : reader.GetString(reader.GetOrdinal("raw_evidence_path")),
            ProjectionEvidencePath: reader.IsDBNull(reader.GetOrdinal("projection_evidence_path")) ? null : reader.GetString(reader.GetOrdinal("projection_evidence_path")),
            SecurityMissingCount: reader.GetInt32(reader.GetOrdinal("security_missing_count")),
            Warnings: warnings);
    }

    // ── Margin snapshots ──────────────────────────────────────────────────────

    public async Task<Guid> UpsertMarginSnapshotAsync(MarginSnapshotDto snapshot, CancellationToken ct = default)
    {
        RequireWriteTenant();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction, snapshot.AccountId, ct).ConfigureAwait(false);
        var retainedId = await UpsertMarginSnapshotAsync(connection, transaction, snapshot, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return retainedId;
    }

    private async Task<Guid> UpsertMarginSnapshotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        MarginSnapshotDto snapshot,
        CancellationToken ct)
    {
        // Correlated retries retain their snapshot identity even when a provider corrects
        // the effective time. Move that identity before applying the effective-time upsert;
        // both statements commit in the caller's owner-checked transaction.
        await using (var move = connection.CreateCommand())
        {
            move.Transaction = transaction;
            move.CommandText = $"""
                UPDATE {Qualified("account_margin_snapshot")}
                SET effective_at = @effective_at
                WHERE margin_snapshot_id = @margin_snapshot_id AND account_id = @account_id
                """;
            move.Parameters.AddWithValue("effective_at", snapshot.EffectiveAt);
            move.Parameters.AddWithValue("margin_snapshot_id", snapshot.MarginSnapshotId);
            move.Parameters.AddWithValue("account_id", snapshot.AccountId);
            await move.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {Qualified("account_margin_snapshot")}
                (margin_snapshot_id, account_id, effective_at, recorded_at, currency,
                 margin_type, margin_call_status, initial_margin, maintenance_margin,
                 excess_liquidity, buying_power, sma, loan_balance, debit_balance,
                 credit_balance, collateral_value, marginable_securities_value,
                 non_marginable_securities_value, margin_utilization,
                 missing_requirement_count, missing_collateral_classification_count,
                 concentration_limit_breach_count, is_live_account, approved_for_live_margin,
                 requirements_json, warnings_json, provider_id, external_account_id,
                 fresh_until, agreement_evidence_path, snapshot_evidence_path, correlation_id)
            VALUES
                (@margin_snapshot_id, @account_id, @effective_at, @recorded_at, @currency,
                 @margin_type, @margin_call_status, @initial_margin, @maintenance_margin,
                 @excess_liquidity, @buying_power, @sma, @loan_balance, @debit_balance,
                 @credit_balance, @collateral_value, @marginable_securities_value,
                 @non_marginable_securities_value, @margin_utilization,
                 @missing_requirement_count, @missing_collateral_classification_count,
                 @concentration_limit_breach_count, @is_live_account, @approved_for_live_margin,
                 @requirements_json::jsonb, @warnings_json::jsonb, @provider_id, @external_account_id,
                 @fresh_until, @agreement_evidence_path, @snapshot_evidence_path, @correlation_id)
            ON CONFLICT (account_id, effective_at) DO UPDATE SET
                recorded_at                             = EXCLUDED.recorded_at,
                currency                                = EXCLUDED.currency,
                margin_type                             = EXCLUDED.margin_type,
                margin_call_status                      = EXCLUDED.margin_call_status,
                initial_margin                          = EXCLUDED.initial_margin,
                maintenance_margin                      = EXCLUDED.maintenance_margin,
                excess_liquidity                        = EXCLUDED.excess_liquidity,
                buying_power                            = EXCLUDED.buying_power,
                sma                                     = EXCLUDED.sma,
                loan_balance                            = EXCLUDED.loan_balance,
                debit_balance                           = EXCLUDED.debit_balance,
                credit_balance                          = EXCLUDED.credit_balance,
                collateral_value                        = EXCLUDED.collateral_value,
                marginable_securities_value             = EXCLUDED.marginable_securities_value,
                non_marginable_securities_value         = EXCLUDED.non_marginable_securities_value,
                margin_utilization                      = EXCLUDED.margin_utilization,
                missing_requirement_count               = EXCLUDED.missing_requirement_count,
                missing_collateral_classification_count = EXCLUDED.missing_collateral_classification_count,
                concentration_limit_breach_count        = EXCLUDED.concentration_limit_breach_count,
                is_live_account                         = EXCLUDED.is_live_account,
                approved_for_live_margin                = EXCLUDED.approved_for_live_margin,
                requirements_json                       = EXCLUDED.requirements_json,
                warnings_json                           = EXCLUDED.warnings_json,
                provider_id                             = EXCLUDED.provider_id,
                external_account_id                     = EXCLUDED.external_account_id,
                fresh_until                             = EXCLUDED.fresh_until,
                agreement_evidence_path                 = EXCLUDED.agreement_evidence_path,
                snapshot_evidence_path                  = EXCLUDED.snapshot_evidence_path,
                correlation_id                          = EXCLUDED.correlation_id
             WHERE {Qualified("account_margin_snapshot")}.margin_snapshot_id = EXCLUDED.margin_snapshot_id
                OR (EXCLUDED.correlation_id IS NOT NULL
                    AND lower({Qualified("account_margin_snapshot")}.correlation_id) = lower(EXCLUDED.correlation_id))
            RETURNING margin_snapshot_id
            """;
        cmd.Parameters.AddWithValue("margin_snapshot_id", snapshot.MarginSnapshotId);
        cmd.Parameters.AddWithValue("account_id", snapshot.AccountId);
        cmd.Parameters.AddWithValue("effective_at", snapshot.EffectiveAt);
        cmd.Parameters.AddWithValue("recorded_at", snapshot.RecordedAt);
        cmd.Parameters.AddWithValue("currency", snapshot.Currency);
        cmd.Parameters.AddWithValue("margin_type", snapshot.MarginType.ToString());
        cmd.Parameters.AddWithValue("margin_call_status", snapshot.MarginCallStatus.ToString());
        cmd.Parameters.AddWithValue("initial_margin", snapshot.InitialMargin.HasValue ? (object)snapshot.InitialMargin.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("maintenance_margin", snapshot.MaintenanceMargin.HasValue ? (object)snapshot.MaintenanceMargin.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("excess_liquidity", snapshot.ExcessLiquidity.HasValue ? (object)snapshot.ExcessLiquidity.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("buying_power", snapshot.BuyingPower.HasValue ? (object)snapshot.BuyingPower.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("sma", snapshot.SpecialMemorandumAccount.HasValue ? (object)snapshot.SpecialMemorandumAccount.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("loan_balance", snapshot.LoanBalance.HasValue ? (object)snapshot.LoanBalance.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("debit_balance", snapshot.DebitBalance.HasValue ? (object)snapshot.DebitBalance.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("credit_balance", snapshot.CreditBalance.HasValue ? (object)snapshot.CreditBalance.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("collateral_value", snapshot.CollateralValue.HasValue ? (object)snapshot.CollateralValue.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("marginable_securities_value", snapshot.MarginableSecuritiesValue.HasValue ? (object)snapshot.MarginableSecuritiesValue.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("non_marginable_securities_value", snapshot.NonMarginableSecuritiesValue.HasValue ? (object)snapshot.NonMarginableSecuritiesValue.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("margin_utilization", snapshot.MarginUtilization.HasValue ? (object)snapshot.MarginUtilization.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("missing_requirement_count", snapshot.MissingRequirementCount);
        cmd.Parameters.AddWithValue("missing_collateral_classification_count", snapshot.MissingCollateralClassificationCount);
        cmd.Parameters.AddWithValue("concentration_limit_breach_count", snapshot.ConcentrationLimitBreachCount);
        cmd.Parameters.AddWithValue("is_live_account", snapshot.IsLiveAccount);
        cmd.Parameters.AddWithValue("approved_for_live_margin", snapshot.ApprovedForLiveMargin);
        cmd.Parameters.AddWithValue("requirements_json", JsonSerializer.Serialize(snapshot.Requirements, JsonOpts));
        cmd.Parameters.AddWithValue("warnings_json", JsonSerializer.Serialize(snapshot.Warnings, JsonOpts));
        cmd.Parameters.AddWithValue("provider_id", (object?)snapshot.ProviderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("external_account_id", (object?)snapshot.ExternalAccountId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("fresh_until", snapshot.FreshUntil.HasValue ? (object)snapshot.FreshUntil.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("agreement_evidence_path", (object?)snapshot.AgreementEvidencePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("snapshot_evidence_path", (object?)snapshot.SnapshotEvidencePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("correlation_id", (object?)snapshot.CorrelationId ?? DBNull.Value);
        // A correlated first delivery that lost a concurrent race keeps the winner's identity
        // (the conflict update leaves margin_snapshot_id untouched); any other occupant is rejected.
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid retainedId
            ? retainedId
            : throw new InvalidOperationException("A different margin snapshot already exists at the requested effective time.");
    }

    public async Task<IReadOnlyList<MarginSnapshotDto>> GetMarginSnapshotsAsync(
        Guid accountId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(connection, transaction: null, accountId, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT margin_snapshot_id, account_id, effective_at, recorded_at, currency,
                   margin_type, margin_call_status, initial_margin, maintenance_margin,
                   excess_liquidity, buying_power, sma, loan_balance, debit_balance,
                   credit_balance, collateral_value, marginable_securities_value,
                   non_marginable_securities_value, margin_utilization,
                   missing_requirement_count, missing_collateral_classification_count,
                   concentration_limit_breach_count, is_live_account, approved_for_live_margin,
                   requirements_json, warnings_json, provider_id, external_account_id,
                   fresh_until, agreement_evidence_path, snapshot_evidence_path, correlation_id
            FROM {Qualified("account_margin_snapshot")}
            WHERE account_id = @account_id
            ORDER BY effective_at DESC, recorded_at DESC
            """;
        cmd.Parameters.AddWithValue("account_id", accountId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var results = new List<MarginSnapshotDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadMarginSnapshot(reader));
        }
        return results;
    }

    private static MarginSnapshotDto ReadMarginSnapshot(NpgsqlDataReader reader)
    {
        var reqJson = reader.IsDBNull(reader.GetOrdinal("requirements_json")) ? "[]" : reader.GetString(reader.GetOrdinal("requirements_json"));
        var warnJson = reader.IsDBNull(reader.GetOrdinal("warnings_json")) ? "[]" : reader.GetString(reader.GetOrdinal("warnings_json"));
        var requirements = JsonSerializer.Deserialize<List<MarginRequirementDto>>(reqJson, JsonOpts) ?? [];
        var warnings = JsonSerializer.Deserialize<List<string>>(warnJson, JsonOpts) ?? [];

        return new MarginSnapshotDto(
            MarginSnapshotId: reader.GetGuid(reader.GetOrdinal("margin_snapshot_id")),
            AccountId: reader.GetGuid(reader.GetOrdinal("account_id")),
            EffectiveAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("effective_at")),
            RecordedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("recorded_at")),
            Currency: reader.GetString(reader.GetOrdinal("currency")),
            MarginType: Enum.Parse<MarginModelTypeDto>(reader.GetString(reader.GetOrdinal("margin_type"))),
            MarginCallStatus: Enum.Parse<MarginCallStatusDto>(reader.GetString(reader.GetOrdinal("margin_call_status"))),
            InitialMargin: reader.IsDBNull(reader.GetOrdinal("initial_margin")) ? null : reader.GetDecimal(reader.GetOrdinal("initial_margin")),
            MaintenanceMargin: reader.IsDBNull(reader.GetOrdinal("maintenance_margin")) ? null : reader.GetDecimal(reader.GetOrdinal("maintenance_margin")),
            ExcessLiquidity: reader.IsDBNull(reader.GetOrdinal("excess_liquidity")) ? null : reader.GetDecimal(reader.GetOrdinal("excess_liquidity")),
            BuyingPower: reader.IsDBNull(reader.GetOrdinal("buying_power")) ? null : reader.GetDecimal(reader.GetOrdinal("buying_power")),
            SpecialMemorandumAccount: reader.IsDBNull(reader.GetOrdinal("sma")) ? null : reader.GetDecimal(reader.GetOrdinal("sma")),
            LoanBalance: reader.IsDBNull(reader.GetOrdinal("loan_balance")) ? null : reader.GetDecimal(reader.GetOrdinal("loan_balance")),
            DebitBalance: reader.IsDBNull(reader.GetOrdinal("debit_balance")) ? null : reader.GetDecimal(reader.GetOrdinal("debit_balance")),
            CreditBalance: reader.IsDBNull(reader.GetOrdinal("credit_balance")) ? null : reader.GetDecimal(reader.GetOrdinal("credit_balance")),
            CollateralValue: reader.IsDBNull(reader.GetOrdinal("collateral_value")) ? null : reader.GetDecimal(reader.GetOrdinal("collateral_value")),
            MarginableSecuritiesValue: reader.IsDBNull(reader.GetOrdinal("marginable_securities_value")) ? null : reader.GetDecimal(reader.GetOrdinal("marginable_securities_value")),
            NonMarginableSecuritiesValue: reader.IsDBNull(reader.GetOrdinal("non_marginable_securities_value")) ? null : reader.GetDecimal(reader.GetOrdinal("non_marginable_securities_value")),
            MarginUtilization: reader.IsDBNull(reader.GetOrdinal("margin_utilization")) ? null : reader.GetDecimal(reader.GetOrdinal("margin_utilization")),
            MissingRequirementCount: reader.GetInt32(reader.GetOrdinal("missing_requirement_count")),
            MissingCollateralClassificationCount: reader.GetInt32(reader.GetOrdinal("missing_collateral_classification_count")),
            ConcentrationLimitBreachCount: reader.GetInt32(reader.GetOrdinal("concentration_limit_breach_count")),
            IsLiveAccount: reader.GetBoolean(reader.GetOrdinal("is_live_account")),
            ApprovedForLiveMargin: reader.GetBoolean(reader.GetOrdinal("approved_for_live_margin")),
            Requirements: requirements,
            Warnings: warnings,
            ProviderId: reader.IsDBNull(reader.GetOrdinal("provider_id")) ? null : reader.GetString(reader.GetOrdinal("provider_id")),
            ExternalAccountId: reader.IsDBNull(reader.GetOrdinal("external_account_id")) ? null : reader.GetString(reader.GetOrdinal("external_account_id")),
            FreshUntil: reader.IsDBNull(reader.GetOrdinal("fresh_until")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("fresh_until")),
            AgreementEvidencePath: reader.IsDBNull(reader.GetOrdinal("agreement_evidence_path")) ? null : reader.GetString(reader.GetOrdinal("agreement_evidence_path")),
            SnapshotEvidencePath: reader.IsDBNull(reader.GetOrdinal("snapshot_evidence_path")) ? null : reader.GetString(reader.GetOrdinal("snapshot_evidence_path")),
            CorrelationId: reader.IsDBNull(reader.GetOrdinal("correlation_id")) ? null : reader.GetString(reader.GetOrdinal("correlation_id")));
    }
}
