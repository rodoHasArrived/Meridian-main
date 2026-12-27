using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using NpgsqlTypes;

namespace Meridian.Application.SecurityMaster;

public sealed partial class PostgresSecurityMasterRevisionStore
{
    internal async Task<SecurityImportManifest> RetainImportAsync(
        SecurityImportManifest manifest, SecurityMasterImpactScope scope, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"""
            insert into {Qualified("security_master_import_batches")} (batch_id, tenant_id, company_id, manifest)
            values (@id, @tenant, @company, @manifest) on conflict (batch_id) do nothing;
            """;
        BindImportScope(command, manifest.BatchId, scope);
        command.Parameters.AddWithValue("manifest", NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(manifest, CandidateDecisionJsonContext.Default.SecurityImportManifest));
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            return manifest;

        // An interrupted submission can resume only the same maker, file, roster and accounting scope.
        var retained = await ReadImportAsync(command, ct).ConfigureAwait(false);
        if (retained is null || retained with { Rows = manifest.Rows } != manifest
            || !retained.Rows.SequenceEqual(manifest.Rows))
            throw new SecurityImportConflictException("This batch ID is already in use. Open the original batch or start a new preview.");
        return retained;
    }

    internal async Task<SecurityImportManifest?> GetImportAsync(
        Guid batchId, SecurityMasterImpactScope scope, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        BindImportScope(command, batchId, scope);
        return await ReadImportAsync(command, ct).ConfigureAwait(false);
    }

    private static void BindImportScope(Npgsql.NpgsqlCommand command, Guid id, SecurityMasterImpactScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.TenantId);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", scope.TenantId);
        command.Parameters.AddWithValue("company", NpgsqlDbType.Text, (object?)scope.CompanyId ?? DBNull.Value);
    }

    private async Task<SecurityImportManifest?> ReadImportAsync(Npgsql.NpgsqlCommand command, CancellationToken ct)
    {
        command.CommandText = $"""
            select manifest::text from {Qualified("security_master_import_batches")}
            where batch_id = @id and tenant_id = @tenant and company_id is not distinct from @company;
            """;
        var json = (string?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return json is null ? null : JsonSerializer.Deserialize(json, CandidateDecisionJsonContext.Default.SecurityImportManifest)
            ?? throw new InvalidOperationException("Invalid security import manifest.");
    }

    internal async Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListImportAsync(
        Guid batchId, SecurityMasterImpactScope scope, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"""
            select {RevisionColumns} from {Qualified(RevisionsTable)}
            where import_member is not null and import_member ->> 'BatchId' = @batch
                and exists (select 1 from {Qualified("security_master_import_batches")}
                    where batch_id = @id and tenant_id = @tenant and company_id is not distinct from @company)
            order by (import_member ->> 'SourceRowNumber')::integer limit 501;
            """;
        BindImportScope(command, batchId, scope);
        command.Parameters.AddWithValue("batch", batchId.ToString("D"));
        var rows = new List<SecurityMasterRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(MapRevision(reader));
        return rows;
    }
}
