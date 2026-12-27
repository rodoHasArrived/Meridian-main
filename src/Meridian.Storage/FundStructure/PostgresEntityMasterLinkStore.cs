using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Ledger;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.FundStructure;

/// <summary>
/// Tenant-scoped append-only entity-master links and link proposals (fund-structure migration 010). Each
/// write takes a transaction advisory lock on the record it versions, so concurrent writers serialize and the
/// loser sees a version conflict.
/// </summary>
public sealed class PostgresEntityMasterLinkStore : IEntityMasterLinkStore
{
    private readonly FundStructureStoreOptions _options;
    private readonly IFundScopeTenantAccessor? _tenants;

    public PostgresEntityMasterLinkStore(FundStructureStoreOptions options, IFundScopeTenantAccessor? tenants = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!PostgresIdentifier.IsValid(options.Schema))
            throw new ArgumentException("Fund-structure schema is invalid.", nameof(options));
        _options = new() { ConnectionString = options.ConnectionString, Schema = options.Schema.ToLowerInvariant() };
        _tenants = tenants;
    }

    public async Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> GetLinkHistoryAsync(string tenantId, Guid fundStructureEntityId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, _tenants);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return await ReadLinksAsync(connection, null, tenant,
            "where tenant_id=@tenant and entity_id=@entity order by version", fundStructureEntityId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> ListCurrentLinksAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, _tenants);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var rows = await ReadLinksAsync(connection, null, tenant,
            "where tenant_id=@tenant order by entity_id, version", null, ct).ConfigureAwait(false);
        return rows.GroupBy(static item => item.FundStructureEntityId).Select(static group => group.MaxBy(static item => item.Version)!)
            .OrderBy(static item => item.FundStructureEntityId).ToArray();
    }

    public async Task<FundStructureEntityMasterLinkDto> AppendLinkAsync(FundStructureEntityMasterLinkDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = EntityMasterLinkStoreRules.Scope(next.TenantId, _tenants);
        EntityMasterLinkStoreRules.RequireTenant(tenant, next.TenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(connection, transaction, $"entity-master-link:{_options.Schema}:{tenant}:{next.FundStructureEntityId:D}", ct).ConfigureAwait(false);
        var current = (await ReadLinksAsync(connection, transaction, tenant,
            "where tenant_id=@tenant and entity_id=@entity order by version desc limit 1", next.FundStructureEntityId, ct).ConfigureAwait(false))
            .SingleOrDefault();
        if (EntityMasterLinkStoreRules.IsIdenticalRetry(current, next, expectedVersion))
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return current!;
        }

        if (next.MasterEntityId is { } master)
        {
            // Always taken after the entity lock, so two operators linking one master entity to two entities serialize here.
            await LockAsync(connection, transaction, $"entity-master-link-master:{_options.Schema}:{tenant}:{master:D}", ct).ConfigureAwait(false);
            EntityMasterLinkStoreRules.RequireUnclaimedMaster(
                await ReadLinksAsync(connection, transaction, tenant, "where tenant_id=@tenant order by entity_id, version", null, ct).ConfigureAwait(false), next);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = $"""
                insert into {_options.Schema}.legal_entity_master_link (tenant_id, entity_id, version, master_entity_id, payload)
                values (@tenant, @entity, @version, @master, @payload)
                """;
            insert.Parameters.AddWithValue("tenant", tenant);
            insert.Parameters.AddWithValue("entity", next.FundStructureEntityId);
            insert.Parameters.AddWithValue("version", next.Version);
            insert.Parameters.Add(new NpgsqlParameter("master", NpgsqlDbType.Uuid) { Value = (object?)next.MasterEntityId ?? DBNull.Value });
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, EntityMasterLinkStoreRules.Serialize(next));
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task<EntityMasterLinkProposalDto?> GetProposalAsync(string tenantId, Guid proposalId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, _tenants);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return await ReadProposalAsync(connection, null, tenant, proposalId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EntityMasterLinkProposalDto>> ListProposalsAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, _tenants);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select distinct on (proposal_id) payload::text, version from {_options.Schema}.entity_master_link_proposal
            where tenant_id=@tenant
            order by proposal_id, version desc
            """;
        command.Parameters.AddWithValue("tenant", tenant);
        var rows = new List<EntityMasterLinkProposalDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(DeserializeProposal(reader.GetString(0), reader.GetInt64(1), tenant));
        return rows.OrderBy(static item => item.ProposedAtUtc).ThenBy(static item => item.ProposalId).ToArray();
    }

    public async Task<EntityMasterLinkProposalDto> AppendProposalAsync(EntityMasterLinkProposalDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = EntityMasterLinkStoreRules.Scope(next.TenantId, _tenants);
        EntityMasterLinkStoreRules.RequireTenant(tenant, next.TenantId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockAsync(connection, transaction, $"entity-master-link-proposal:{_options.Schema}:{tenant}:{next.ProposalId:D}", ct).ConfigureAwait(false);
        var current = await ReadProposalAsync(connection, transaction, tenant, next.ProposalId, ct).ConfigureAwait(false);
        if (EntityMasterLinkStoreRules.IsIdenticalRetry(current, next, expectedVersion))
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return current!;
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = $"""
                insert into {_options.Schema}.entity_master_link_proposal (tenant_id, proposal_id, version, entity_id, status, payload)
                values (@tenant, @id, @version, @entity, @status, @payload)
                """;
            insert.Parameters.AddWithValue("tenant", tenant);
            insert.Parameters.AddWithValue("id", next.ProposalId);
            insert.Parameters.AddWithValue("version", next.Version);
            insert.Parameters.AddWithValue("entity", next.FundStructureEntityId);
            insert.Parameters.AddWithValue("status", next.Status.ToString());
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, EntityMasterLinkStoreRules.Serialize(next));
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    private async Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> ReadLinksAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string tenant, string clause, Guid? entityId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select payload::text, entity_id, version, master_entity_id from {_options.Schema}.legal_entity_master_link {clause}";
        command.Parameters.AddWithValue("tenant", tenant);
        if (entityId is { } id)
            command.Parameters.AddWithValue("entity", id);
        var rows = new List<FundStructureEntityMasterLinkDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var link = JsonSerializer.Deserialize(reader.GetString(0), EntityMasterLinkJsonContext.Default.FundStructureEntityMasterLinkDto)
                ?? throw new InvalidDataException("A retained entity-master link payload is empty.");
            EntityMasterLinkStoreRules.RequireTenant(tenant, link.TenantId);
            var master = reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3);
            if (link.FundStructureEntityId != reader.GetGuid(1) || link.Version != reader.GetInt64(2) || link.MasterEntityId != master)
                throw new InvalidDataException("An entity-master link payload contradicts its immutable database identity.");
            rows.Add(link);
        }

        return rows;
    }

    private async Task<EntityMasterLinkProposalDto?> ReadProposalAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string tenant,
        Guid proposalId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select payload::text, version from {_options.Schema}.entity_master_link_proposal where tenant_id=@tenant and proposal_id=@id order by version desc limit 1";
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("id", proposalId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        var proposal = DeserializeProposal(reader.GetString(0), reader.GetInt64(1), tenant);
        if (proposal.ProposalId != proposalId)
            throw new InvalidDataException("An entity-master link proposal payload contradicts its immutable database identity.");
        return proposal;
    }

    private static EntityMasterLinkProposalDto DeserializeProposal(string json, long version, string tenant)
    {
        var proposal = JsonSerializer.Deserialize(json, EntityMasterLinkJsonContext.Default.EntityMasterLinkProposalDto)
            ?? throw new InvalidDataException("A retained entity-master link proposal payload is empty.");
        EntityMasterLinkStoreRules.RequireTenant(tenant, proposal.TenantId);
        if (proposal.Version != version)
            throw new InvalidDataException("An entity-master link proposal payload contradicts its immutable database version.");
        return proposal;
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string scope, CancellationToken ct)
    {
        await using var guard = connection.CreateCommand();
        guard.Transaction = transaction;
        guard.CommandText = "select pg_advisory_xact_lock(hashtextextended(@scope, 0))";
        guard.Parameters.AddWithValue("scope", scope);
        await guard.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }
}
