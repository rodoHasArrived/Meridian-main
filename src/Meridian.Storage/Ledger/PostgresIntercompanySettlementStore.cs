using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Append-only, tenant-owned intercompany settlement instructions, netting permissions and netting runs (V_ledger_094).
/// Writes to one profile's instructions, one profile's permissions or one run serialize on a transaction-scoped advisory lock, so
/// the confirmed-amount and single-permission checks cannot race.
/// </summary>
public sealed class PostgresIntercompanySettlementStore : IIntercompanySettlementStore
{
    private const string Instruction = "instruction";
    private const string Permission = "netting-permission";
    private const string Run = "netting-run";
    private readonly LedgerJournalStoreOptions _options;
    private readonly IFundScopeTenantAccessor _tenants;
    private readonly string _table;

    public PostgresIntercompanySettlementStore(LedgerJournalStoreOptions options, IFundScopeTenantAccessor tenants)
    {
        _options = options;
        _tenants = tenants;
        if (!PostgresIdentifier.IsValid(options.SchemaName))
            throw new ArgumentException("Invalid ledger schema name.", nameof(options));
        _table = $"\"{options.SchemaName}\".\"intercompany_settlement_records\"";
    }

    public async Task<IntercompanySettlementInstructionDto?> GetInstructionAsync(Guid instructionId, string? companyId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var versions = await ReadAsync(connection, null, Instruction, "record_id=@id", command => command.Parameters.AddWithValue("id", instructionId),
            tenant, InstructionType, ct).ConfigureAwait(false);
        return versions.MaxBy(item => item.Version) is { } latest && latest.IsVisibleTo(companyId) ? latest : null;
    }

    public async Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListInstructionsAsync(Guid accountingArrangementId, string? companyId,
        CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var versions = await ReadAsync(connection, null, Instruction, "accounting_arrangement_id=@arrangement",
            command => command.Parameters.AddWithValue("arrangement", accountingArrangementId), tenant, InstructionType, ct).ConfigureAwait(false);
        return LatestInstructions(versions).Where(item => item.IsVisibleTo(companyId)).ToArray();
    }

    public async Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListNettingRunInstructionsAsync(Guid runId, string? companyId,
        CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var versions = await ReadAsync(connection, null, Instruction, "payload->>'nettingRunId'=@run",
            command => command.Parameters.AddWithValue("run", runId.ToString("D")), tenant, InstructionType, ct).ConfigureAwait(false);
        return LatestInstructions(versions).Where(item => item.IsVisibleTo(companyId)).ToArray();
    }

    public async Task<IntercompanySettlementInstructionDto> AppendInstructionAsync(IntercompanySettlementInstructionDto next, long expectedVersion,
        IReadOnlyCollection<Guid>? reflectedInstructionIds = null, CancellationToken ct = default)
    {
        var tenant = RequireOwnTenant(next.TenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await LockAsync(connection, transaction, $"intercompany-settlement:{tenant}:{next.AccountingArrangementId:D}", ct).ConfigureAwait(false);
        var profileVersions = await ReadAsync(connection, transaction, Instruction, "accounting_arrangement_id=@arrangement",
            command => command.Parameters.AddWithValue("arrangement", next.AccountingArrangementId), tenant, InstructionType, ct).ConfigureAwait(false);
        var versions = profileVersions.Where(item => item.InstructionId == next.InstructionId).ToArray();
        if (IntercompanySettlementStoreRules.CheckInstruction(versions, LatestInstructions(profileVersions), next, expectedVersion, reflectedInstructionIds))
            return versions.Single(item => item.Version == next.Version);
        await InsertAsync(connection, transaction, Instruction, next.InstructionId, next.Version, tenant, next.CompanyId,
            next.IsCrossCompany ? next.PartyOneCompanyId : null, next.IsCrossCompany ? next.PartyTwoCompanyId : null,
            next.AccountingArrangementId, next.ConfirmationId, IntercompanySettlementStoreRules.Serialize(next), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<IntercompanyNettingPermissionDto?> GetNettingPermissionAsync(Guid permissionId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return (await ReadAsync(connection, null, Permission, "record_id=@id", command => command.Parameters.AddWithValue("id", permissionId),
            tenant, PermissionType, ct).ConfigureAwait(false)).MaxBy(item => item.Version);
    }

    public async Task<IReadOnlyList<IntercompanyNettingPermissionDto>> ListNettingPermissionsAsync(Guid accountingArrangementId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return LatestPermissions(await ReadAsync(connection, null, Permission, "accounting_arrangement_id=@arrangement",
            command => command.Parameters.AddWithValue("arrangement", accountingArrangementId), tenant, PermissionType, ct).ConfigureAwait(false));
    }

    public async Task<IntercompanyNettingPermissionDto> AppendNettingPermissionAsync(IntercompanyNettingPermissionDto next, long expectedVersion,
        CancellationToken ct = default)
    {
        var tenant = RequireOwnTenant(next.TenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await LockAsync(connection, transaction, $"intercompany-netting-permission:{tenant}:{next.AccountingArrangementId:D}", ct).ConfigureAwait(false);
        var profile = await ReadAsync(connection, transaction, Permission, "accounting_arrangement_id=@arrangement",
            command => command.Parameters.AddWithValue("arrangement", next.AccountingArrangementId), tenant, PermissionType, ct).ConfigureAwait(false);
        var versions = profile.Where(item => item.PermissionId == next.PermissionId).ToArray();
        if (IntercompanySettlementStoreRules.CheckPermission(versions, LatestPermissions(profile), next, expectedVersion))
            return versions.Single(item => item.Version == next.Version);
        await InsertAsync(connection, transaction, Permission, next.PermissionId, next.Version, tenant, next.CompanyId, null, null,
            next.AccountingArrangementId, null, IntercompanySettlementStoreRules.Serialize(next), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<IntercompanyNettingRunDto?> GetNettingRunAsync(Guid runId, string? companyId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return (await ReadAsync(connection, null, Run, "record_id=@id", command => command.Parameters.AddWithValue("id", runId), tenant, RunType, ct)
            .ConfigureAwait(false)).SingleOrDefault(item => string.Equals(item.CompanyId, companyId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IntercompanyNettingRunDto> SaveNettingRunAsync(IntercompanyNettingRunDto run, CancellationToken ct = default)
    {
        var tenant = RequireOwnTenant(run.TenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await LockAsync(connection, transaction, $"intercompany-netting-run:{tenant}:{run.RunId:D}", ct).ConfigureAwait(false);
        var retained = (await ReadAsync(connection, transaction, Run, "record_id=@id", command => command.Parameters.AddWithValue("id", run.RunId),
            tenant, RunType, ct).ConfigureAwait(false)).SingleOrDefault();
        if (IntercompanySettlementStoreRules.CheckRun(retained, run))
            return retained!;
        await InsertAsync(connection, transaction, Run, run.RunId, 1, tenant, run.CompanyId, null, null, null, null,
            IntercompanySettlementStoreRules.Serialize(run), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return run;
    }

    private static IReadOnlyList<IntercompanySettlementInstructionDto> LatestInstructions(IEnumerable<IntercompanySettlementInstructionDto> versions)
        => IntercompanySettlementStoreRules.Latest(versions, item => item.InstructionId, item => item.Version, item => item.Events[0].RecordedAt);

    private static IReadOnlyList<IntercompanyNettingPermissionDto> LatestPermissions(IEnumerable<IntercompanyNettingPermissionDto> versions)
        => IntercompanySettlementStoreRules.Latest(versions, item => item.PermissionId, item => item.Version, item => item.Events[0].RecordedAt);

    private async Task<IReadOnlyList<T>> ReadAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction, string kind, string predicate,
        Action<NpgsqlCommand> bind, string tenant, JsonTypeInfo<T> type, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select payload from {_table} where record_kind=@kind and tenant_id=@tenant and {predicate} order by record_id, version;";
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("tenant", tenant);
        bind(command);
        var values = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            values.Add(JsonSerializer.Deserialize(reader.GetString(0), type) ?? throw new InvalidOperationException("Invalid retained intercompany settlement record."));
        return values;
    }

    private async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string kind, Guid id, long version, string tenant,
        string? company, string? partyOneCompany, string? partyTwoCompany, Guid? arrangement, Guid? confirmation, string payload, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            insert into {_table} (record_kind,record_id,version,tenant_id,company_id,party_one_company_id,party_two_company_id,
                accounting_arrangement_id,confirmation_id,payload)
            values (@kind,@id,@version,@tenant,@company,@partyOneCompany,@partyTwoCompany,@arrangement,@confirmation,@payload);
            """;
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("company", NpgsqlDbType.Text, (object?)company ?? DBNull.Value);
        command.Parameters.AddWithValue("partyOneCompany", NpgsqlDbType.Text, (object?)partyOneCompany ?? DBNull.Value);
        command.Parameters.AddWithValue("partyTwoCompany", NpgsqlDbType.Text, (object?)partyTwoCompany ?? DBNull.Value);
        command.Parameters.AddWithValue("arrangement", NpgsqlDbType.Uuid, (object?)arrangement ?? DBNull.Value);
        command.Parameters.AddWithValue("confirmation", NpgsqlDbType.Uuid, (object?)confirmation ?? DBNull.Value);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, payload);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key, CancellationToken ct)
    {
        await using var fence = connection.CreateCommand();
        fence.Transaction = transaction;
        fence.CommandText = "select pg_advisory_xact_lock(hashtextextended(@key, 0));";
        fence.Parameters.AddWithValue("key", key);
        await fence.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static JsonTypeInfo<IntercompanySettlementInstructionDto> InstructionType => IntercompanySettlementJsonContext.Default.IntercompanySettlementInstructionDto;
    private static JsonTypeInfo<IntercompanyNettingPermissionDto> PermissionType => IntercompanySettlementJsonContext.Default.IntercompanyNettingPermissionDto;
    private static JsonTypeInfo<IntercompanyNettingRunDto> RunType => IntercompanySettlementJsonContext.Default.IntercompanyNettingRunDto;

    private string RequireOwnTenant(string tenantId)
    {
        var tenant = RequireTenant();
        if (!string.Equals(tenantId, tenant, StringComparison.Ordinal))
            throw new TenantScopeRejectedException("intercompany settlement record for another tenant");
        return tenant;
    }

    private string RequireTenant()
    {
        var tenant = _tenants.ResolveCallerTenant() ?? FundScopeTenantAuthority.CurrentTenantId;
        if (!TenantReadPredicate.IsResolvedTenant(tenant))
            throw new TenantScopeRejectedException("intercompany settlement without a concrete tenant");
        return tenant!.Trim();
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(_options.ConnectionString);
        try
        { await connection.OpenAsync(ct).ConfigureAwait(false); return connection; }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }
}
