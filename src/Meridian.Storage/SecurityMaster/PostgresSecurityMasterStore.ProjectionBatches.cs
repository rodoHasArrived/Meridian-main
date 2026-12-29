using System.Data;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

public sealed partial class PostgresSecurityMasterStore
{
    private static readonly string[] KindsThatNeverPair = Enum.GetValues<SecurityIdentifierKind>()
        .Where(SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing)
        .Select(static kind => kind.ToString().ToLowerInvariant())
        .ToArray();

    private static readonly string[] StatusesOtherThanActive = Enum.GetNames<SecurityStatusDto>()
        .Except([nameof(SecurityStatusDto.Active)]).ToArray();

    public async Task<IReadOnlyList<SecurityProjectionRecord>> GetProjectionsAsync(
        IReadOnlyCollection<Guid> securityIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(securityIds);
        var results = new List<SecurityProjectionRecord>(securityIds.Count);
        var committed = new List<Guid>(securityIds.Count);
        foreach (var id in securityIds.Distinct())
        {
            // A security being written on this flow is visible only on that write's own connection.
            if (!PostgresSecurityMasterMutation.IsActiveFor(_options, id))
                committed.Add(id);
            else if (await GetProjectionAsync(id, ct).ConfigureAwait(false) is { } local)
                results.Add(local);
        }
        if (committed.Count == 0)
            return results;

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        results.AddRange(await ReadOrderedProjectionsAsync(connection, snapshot, committed, ct).ConfigureAwait(false));
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        return results;
    }

    public async Task<IReadOnlyList<SecurityProjectionRecord>> LoadPossibleIdentifierClaimantsAsync(
        DateTimeOffset asOf, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        // The key must be coarser than SecurityIdentifierNormalizer, never finer: it drops every
        // separator for every kind, ignores the provider namespace, and is hashed. A false match
        // costs one projection read. A missed match would close a real conflict. For the same reason it
        // starts from the raw alias and primary values that detection normalizes, not the stored columns.
        // Case changes last and only for ASCII, because the database's upper() depends on its locale and
        // turns a dotless i into I. Long s is the one other letter .NET upper-cases into ASCII.
        // Owners are counted in a window and other statuses are excluded by name because the planner
        // then estimates enough rows. A self-join or lower(status) made it pick nested loops.
        command.CommandText =
            $"""
            with claims as (
                select i.security_id, lower(i.identifier_kind collate "C") as kind,
                       coalesce(nullif(btrim(i.normalized_identifier_value), ''), i.identifier_value) as value
                from {Qualified("security_identifiers")} i
                where i.valid_to is null or i.valid_to > @as_of
                union all
                select a.security_id, lower(a.alias_kind collate "C"), a.alias_value
                from {Qualified("security_aliases")} a
                where a.is_enabled and (a.valid_to is null or a.valid_to > @as_of)
                union all
                select p.security_id, lower(p.primary_identifier_kind collate "C"), p.primary_identifier_value
                from {Qualified("securities")} p
            ), keyed as (
                select distinct c.security_id,
                       hashtextextended(c.kind || ':' || upper(regexp_replace(translate(c.value, @long_s, 'S'),
                           case when c.kind = 'valoren' then '[^0-9]' else '[^A-Za-z0-9]' end, '', 'g') collate "C"), 0) as key
                from claims c
                join {Qualified("securities")} s on s.security_id = c.security_id
                where s.status <> all(@other_statuses) and c.kind <> all(@kinds_that_never_pair)
            )
            select s.security_id
            from {Qualified("securities")} s
            where s.security_id in (
                select shared.security_id
                from (select k.security_id, count(*) over (partition by k.key) as owners from keyed k) shared
                where shared.owners > 1)
            order by s.display_name;
            """;
        command.Parameters.AddWithValue("as_of", asOf.UtcDateTime);
        command.Parameters.AddWithValue("long_s", "\u017F");
        command.Parameters.AddWithValue("other_statuses", StatusesOtherThanActive);
        command.Parameters.AddWithValue("kinds_that_never_pair", KindsThatNeverPair);

        var ids = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                ids.Add(reader.GetGuid(0));
        }

        var results = await ReadOrderedProjectionsAsync(connection, snapshot, ids, ct).ConfigureAwait(false);
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        return results;
    }
}
