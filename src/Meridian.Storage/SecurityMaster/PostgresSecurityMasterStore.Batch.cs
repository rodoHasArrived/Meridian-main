using Meridian.Contracts.SecurityMaster;
using Npgsql;

namespace Meridian.Storage.SecurityMaster;

public sealed partial class PostgresSecurityMasterStore
{
    public async Task<IReadOnlyDictionary<Guid, SecurityDetailDto>> GetCurrentDetailsAsync(
        IReadOnlyCollection<Guid> securityIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(securityIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(securityIds.Count, ICurrentSecurityBatchReader.MaxBatchSize);
        ct.ThrowIfCancellationRequested();
        var results = new Dictionary<Guid, SecurityDetailDto>();
        var ids = securityIds.Distinct().ToArray();
        if (ids.Length == 0)
            return results;

        // Only the mutation's own ID may observe its uncommitted projection. Preserve the
        // existing per-ID connection ownership and serialized lease for mixed-scope reads.
        if (ids.Any(id => PostgresSecurityMasterMutation.IsActiveFor(_options, id)))
        {
            foreach (var id in ids)
            {
                if (await GetDetailAsync(id, ct).ConfigureAwait(false) is { } detail)
                    results.Add(id, detail);
            }
            return results;
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var projections = new Dictionary<Guid, SecurityProjectionRecord>();
        await ReadAsync($"""
            select security_id, asset_class, status, display_name, currency,
                   primary_identifier_kind, primary_identifier_value, common_terms::text,
                   asset_specific_terms::text, provenance::text, version, effective_from, effective_to
            from {Qualified("securities")} where security_id = any(@ids);
            """, reader => projections.Add(reader.GetGuid(0), ReadCurrentProjection(reader))).ConfigureAwait(false);

        if (projections.Count == 0)
            return results;

        var identifiers = projections.Keys.ToDictionary(id => id, _ => new List<SecurityIdentifierDto>());
        var aliases = projections.Keys.ToDictionary(id => id, _ => new List<SecurityAliasDto>());
        var revisions = new Dictionary<Guid, long>();
        ids = projections.Keys.ToArray();
        await ReadAsync($"""
            select identifier_kind, identifier_value, is_primary, valid_from, valid_to, provider,
                   normalized_identifier_value, normalized_provider, security_id
            from {Qualified("security_identifiers")} where security_id = any(@ids)
            order by security_id, is_primary desc, identifier_kind, identifier_value;
            """, reader => identifiers[reader.GetGuid(8)].Add(ReadCurrentIdentifier(reader))).ConfigureAwait(false);

        // As in LoadAliasesAsync, never attach a newer revision stamp to older alias rows.
        await ReadAsync($"""
            select security_id, count(*) from {Qualified("security_alias_revisions")}
            where security_id = any(@ids) group by security_id;
            """, reader => revisions.Add(reader.GetGuid(0), reader.GetInt64(1))).ConfigureAwait(false);

        await ReadAsync($"""
            select alias_id, alias_kind, alias_value, provider, scope, reason,
                   created_by, created_at, valid_from, valid_to, is_enabled, security_id
            from {Qualified("security_aliases")} where security_id = any(@ids)
            order by security_id, alias_kind, alias_value;
            """, reader =>
        {
            var id = reader.GetGuid(11);
            aliases[id].Add(ReadCurrentAlias(reader, id));
        }).ConfigureAwait(false);

        foreach (var (id, projection) in projections)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(id, SecurityMasterDbMapper.ToDetail(projection with
            {
                Identifiers = identifiers[id],
                Aliases = new SecurityAliasSnapshot(aliases[id], revisions.GetValueOrDefault(id))
            }));
        }
        return results;

        async Task ReadAsync(string sql, Action<NpgsqlDataReader> consume)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                consume(reader);
        }
    }
}
