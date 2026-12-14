using System.Text.RegularExpressions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.Ledger;

/// <summary>Append-only obligation horizon setting versions (ledger migration 088), serialized per setting.</summary>
public sealed class PostgresIntercompanyObligationHorizonStore : IIntercompanyObligationHorizonStore
{
    private readonly LedgerJournalStoreOptions _options;
    private readonly IFundScopeTenantAccessor _tenants;
    private readonly string _table;

    public PostgresIntercompanyObligationHorizonStore(LedgerJournalStoreOptions options, IFundScopeTenantAccessor tenants)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _tenants = tenants ?? throw new ArgumentNullException(nameof(tenants));
        if (!Regex.IsMatch(options.SchemaName, "^[a-zA-Z_][a-zA-Z0-9_]*$"))
            throw new ArgumentException("Invalid ledger schema name.", nameof(options));
        _table = $"\"{options.SchemaName}\".\"intercompany_obligation_horizon_settings\"";
    }

    public async Task<IntercompanyObligationHorizonSettingDto?> GetAsync(string tenantId, Guid settingId, CancellationToken ct = default)
    {
        var tenant = Scope(tenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var found = await LatestAsync(connection, null, "tenant_id=@tenant and setting_id=@id", command =>
        {
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("id", settingId);
        }, ct).ConfigureAwait(false);
        return found.FirstOrDefault();
    }

    public async Task<IReadOnlyList<IntercompanyObligationHorizonSettingDto>> ListAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = Scope(tenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return await LatestAsync(connection, null, "tenant_id=@tenant",
            command => command.Parameters.AddWithValue("tenant", tenant), ct).ConfigureAwait(false);
    }

    public async Task<IntercompanyObligationHorizonSettingDto> AppendAsync(IntercompanyObligationHorizonSettingDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = Scope(next.TenantId);
        IntercompanyObligationHorizonStoreRules.RequireTenant(tenant, next);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var fence = connection.CreateCommand())
        {
            fence.Transaction = transaction;
            fence.CommandText = "select pg_advisory_xact_lock(hashtextextended(@key, 0))";
            fence.Parameters.AddWithValue("key", $"intercompany-obligation-horizon:{_options.SchemaName}:{next.SettingId:D}");
            await fence.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var current = (await LatestAsync(connection, transaction, "setting_id=@id",
            command => command.Parameters.AddWithValue("id", next.SettingId), ct).ConfigureAwait(false)).FirstOrDefault();
        if (current is not null)
            IntercompanyObligationHorizonStoreRules.RequireTenant(tenant, current);
        if (IntercompanyObligationHorizonStoreRules.IsIdenticalRetry(current, next, expectedVersion))
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return current!;
        }
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = $"insert into {_table} (setting_id,version,tenant_id,company_id,expiry_horizon_days,status,payload) values (@id,@version,@tenant,@company,@days,@status,@payload)";
            insert.Parameters.AddWithValue("id", next.SettingId);
            insert.Parameters.AddWithValue("version", next.Version);
            insert.Parameters.AddWithValue("tenant", tenant);
            insert.Parameters.AddWithValue("company", (object?)next.CompanyId ?? DBNull.Value);
            insert.Parameters.AddWithValue("days", next.ExpiryHorizonDays);
            insert.Parameters.AddWithValue("status", next.Status.ToString());
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, IntercompanyObligationHorizonStoreRules.Serialize(next));
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    private async Task<IReadOnlyList<IntercompanyObligationHorizonSettingDto>> LatestAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string filter, Action<NpgsqlCommand> bind, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select distinct on (setting_id) payload::text, version, setting_id from {_table} where {filter} order by setting_id, version desc";
        bind(command);
        var result = new List<IntercompanyObligationHorizonSettingDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var setting = IntercompanyObligationHorizonStoreRules.Deserialize(reader.GetString(0));
            if (setting.Version != reader.GetInt64(1) || setting.SettingId != reader.GetGuid(2))
                throw new InvalidDataException("A horizon-setting payload contradicts its immutable database identity.");
            result.Add(setting);
        }
        return result;
    }

    private string Scope(string tenantId)
    {
        var tenant = IntercompanyObligationHorizonStoreRules.Tenant(tenantId);
        if (_tenants.ResolveCallerTenant() is { Length: > 0 } active && IntercompanyObligationHorizonStoreRules.Tenant(active) != tenant)
            throw new UnauthorizedAccessException("The caller is scoped to a different tenant.");
        return tenant;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }
}
