using System.Runtime.CompilerServices;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>All eligible events and alias revisions must be from a single read snapshot.</summary>
public interface IRecordedSecuritySnapshotSource
{
    bool SupportsSnapshot(ISecurityMasterEventStore events);

    IAsyncEnumerable<(SecurityMasterEventEnvelope Event, IReadOnlyList<SecurityAliasDto> Aliases)> ReadRecordedStatesAsync(
        ISecurityMasterEventStore events, DateTimeOffset cutoff, CancellationToken ct = default);
}

public sealed partial class PostgresSecurityMasterStore : IRecordedSecuritySnapshotSource
{
    public bool SupportsSnapshot(ISecurityMasterEventStore events)
        => events is PostgresSecurityMasterEventStore postgres && postgres.SharesDatabase(_options);

    public async IAsyncEnumerable<(SecurityMasterEventEnvelope Event, IReadOnlyList<SecurityAliasDto> Aliases)> ReadRecordedStatesAsync(
        ISecurityMasterEventStore events, DateTimeOffset cutoff, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!SupportsSnapshot(events))
            throw new NotSupportedException("A single database is required for a recorded identifier snapshot.");

        // One statement gives all identifiers the same MVCC snapshot. Project only each
        // stream's highest eligible version, without joining through current membership.
        // Retirements are filtered AFTER resolving the last eligible alias revision.
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            with eligible as (
                select distinct on (security_id) *
                from {Qualified("security_events")}
                where event_timestamp <= @recorded_as_of
                order by security_id, stream_version desc
            ), aliases as (
                {RecordedAliasRevisionsSql(forOneSecurity: false)}
            )
            select e.global_sequence, e.security_id, e.stream_version, e.event_type,
                   e.event_timestamp, e.actor, e.correlation_id, e.causation_id, e.payload::text,
                   e.metadata::text, e.payload_type, e.payload_version,
                   a.alias_id, a.alias_kind, a.alias_value, a.provider, a.scope, a.reason,
                   a.created_by, a.created_at, a.valid_from, a.valid_to, a.is_enabled
            from eligible e left join aliases a on a.security_id = e.security_id and not a.is_retired
            order by e.security_id, a.alias_kind, a.alias_value, a.alias_id;
            """;
        command.Parameters.AddWithValue("recorded_as_of", cutoff.UtcDateTime);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        SecurityMasterEventEnvelope? current = null;
        var aliases = new List<SecurityAliasDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (current?.SecurityId != reader.GetGuid(1))
            {
                if (current is not null)
                {
                    yield return (current, aliases);
                    aliases = [];
                }
                current = PostgresSecurityMasterEventStore.ReadEvent(reader);
            }
            if (!reader.IsDBNull(12))
                aliases.Add(ReadRecordedAlias(reader, current.SecurityId, 12));
        }
        if (current is not null)
            yield return (current, aliases);
    }
}
