using System.Data;
using Meridian.Contracts.SecurityMaster;
using Npgsql;

namespace Meridian.Storage.SecurityMaster;

public sealed partial class PostgresSecurityMasterStore
{
    private const int ProjectionReadBatchSize = 500;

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

        // Only the mutation's own ID may see its uncommitted projection. Release its
        // serialized lease before reading any other IDs on an independent connection.
        var local = Array.FindIndex(ids, id => PostgresSecurityMasterMutation.IsActiveFor(_options, id));
        if (local >= 0)
        {
            var id = ids[local];
            if (await ReadMutationDetailAsync(id, ct).ConfigureAwait(false) is { } detail)
                results.Add(id, detail);
            if (ids.Length == 1)
                return results;
            ids = ids.Where(other => other != id).ToArray();
        }

        // READ COMMITTED takes a fresh snapshot per statement, even on one connection.
        // Keep terms, identifiers, alias revision stamps and aliases on the same snapshot.
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var projections = await ReadProjectionsAsync(connection, snapshot, ids, ct).ConfigureAwait(false);
        await snapshot.CommitAsync(ct).ConfigureAwait(false);

        foreach (var (id, projection) in projections)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(id, SecurityMasterDbMapper.ToDetail(projection));
        }
        return results;
    }

    /// <summary>
    /// Reads the projections of <paramref name="securityIds"/> in that order, omitting ids that no
    /// longer exist. Four queries per <see cref="ProjectionReadBatchSize"/> ids instead of four per id.
    /// The caller supplies one REPEATABLE READ transaction so every chunk reads the same snapshot.
    /// </summary>
    private async Task<IReadOnlyList<SecurityProjectionRecord>> ReadOrderedProjectionsAsync(
        NpgsqlConnection connection, NpgsqlTransaction snapshot, IReadOnlyCollection<Guid> securityIds, CancellationToken ct)
    {
        var results = new List<SecurityProjectionRecord>(securityIds.Count);
        foreach (var chunk in securityIds.Chunk(ProjectionReadBatchSize))
        {
            var projections = await ReadProjectionsAsync(connection, snapshot, chunk, ct).ConfigureAwait(false);
            foreach (var id in chunk)
            {
                if (projections.TryGetValue(id, out var projection))
                    results.Add(projection);
            }
        }
        return results;
    }

    /// <summary>Reads complete projections by id on the caller's snapshot; missing ids are absent.</summary>
    private async Task<Dictionary<Guid, SecurityProjectionRecord>> ReadProjectionsAsync(
        NpgsqlConnection connection, NpgsqlTransaction snapshot, Guid[] ids, CancellationToken ct)
    {
        var projections = new Dictionary<Guid, SecurityProjectionRecord>();
        await ReadAsync($"""
            select security_id, asset_class, status, display_name, currency,
                   primary_identifier_kind, primary_identifier_value, common_terms::text,
                   asset_specific_terms::text, provenance::text, version, effective_from, effective_to
            from {Qualified("securities")} where security_id = any(@ids);
            """, reader => projections.Add(reader.GetGuid(0), ReadCurrentProjection(reader))).ConfigureAwait(false);

        if (projections.Count == 0)
            return projections;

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

        foreach (var id in ids)
        {
            projections[id] = projections[id] with
            {
                Identifiers = identifiers[id],
                Aliases = new SecurityAliasSnapshot(aliases[id], revisions.GetValueOrDefault(id))
            };
        }
        return projections;

        async Task ReadAsync(string sql, Action<NpgsqlDataReader> consume)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = snapshot;
            command.CommandText = sql;
            command.Parameters.AddWithValue("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                consume(reader);
        }
    }

    private async Task<SecurityDetailDto?> ReadMutationDetailAsync(Guid id, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        // The caller owns a READ COMMITTED transaction. Every projection replacement and
        // standalone alias write touches the parent, even when its event version is unchanged.
        // Compare xmin only within this lease. Never replay the enclosing mutation.
        await using var stamp = lease.Connection.CreateCommand();
        stamp.Transaction = lease.Transaction;
        stamp.CommandText = $"select xmin from {Qualified("securities")} where security_id = @id";
        stamp.Parameters.AddWithValue("id", id);
        var before = await stamp.ExecuteScalarAsync(ct).ConfigureAwait(false);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (before is null)
                return null;
            var projection = await GetProjectionCoreAsync(lease.Connection, id, ct).ConfigureAwait(false);
            var after = await stamp.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (Equals(before, after))
                return projection is null ? null : SecurityMasterDbMapper.ToDetail(projection);
            before = after;
        }
        throw new SecurityMasterMutationConflictException(id);
    }
}
