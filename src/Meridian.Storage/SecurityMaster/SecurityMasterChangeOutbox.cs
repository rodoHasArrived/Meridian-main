using Meridian.Contracts.SecurityMaster;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.SecurityMaster;

/// <summary>One durable change record: a committed economic event of one security.</summary>
public sealed record SecurityMasterChangeRecord(
    Guid ChangeId,
    Guid SecurityId,
    long StreamVersion,
    string EventType,
    string Actor,
    DateTimeOffset RecordedAt,
    string? RestatementDecisionJson,
    DateTimeOffset? ProcessedAt);

/// <summary>
/// Review A4 / P4: the Security Master change outbox (migration 075). Every economic event append
/// writes a change record in the same transaction, so every write origin produces exactly one record
/// per event. Consumers claim with <c>FOR UPDATE SKIP LOCKED</c>, which cannot skip a late-committing
/// event the way a <c>global_sequence &gt; cursor</c> reader can.
/// </summary>
public interface ISecurityMasterChangeOutbox
{
    /// <summary>
    /// Claims up to <paramref name="batchSize"/> unprocessed records for <paramref name="consumer"/>.
    /// A claim older than <paramref name="claimTimeout"/> is treated as abandoned and reclaimable.
    /// </summary>
    Task<IReadOnlyList<SecurityMasterChangeRecord>> ClaimAsync(string consumer, int batchSize, TimeSpan claimTimeout, CancellationToken ct = default);

    /// <summary>Marks claimed records processed; only rows still claimed by <paramref name="consumer"/> change.</summary>
    Task<int> MarkProcessedAsync(string consumer, IReadOnlyCollection<Guid> changeIds, CancellationToken ct = default);

    /// <summary>
    /// Attaches a decision once, or confirms the same decision on retry. A different decision,
    /// wrong pending revision, missing row or late first write after a claim returns false.
    /// </summary>
    Task<bool> RecordRestatementDecisionAsync(Guid securityId, long streamVersion, string decisionJson, CancellationToken ct = default);

    /// <summary>The change records of one security, oldest first.</summary>
    Task<IReadOnlyList<SecurityMasterChangeRecord>> ListAsync(Guid securityId, CancellationToken ct = default);
}

/// <summary>Retain routing after the handlers succeed, before the final publication transaction.
/// A prepared decision remains unclaimable until the revision transitions to Published.</summary>
public interface ISecurityMasterRestatementRecovery
{
    Task<(long Version, string DecisionJson)?> FindPreparedAsync(Guid securityId, Guid revisionId, CancellationToken ct);
    Task<bool> PrepareAsync(Guid securityId, long streamVersion, string decisionJson, CancellationToken ct);
}

/// <summary>Backlog at the database clock. Pending workbench publications are counted separately.</summary>
public sealed record SecurityChangeBacklog(long Unprocessed, long Undecided, long PendingPublication,
    DateTimeOffset? OldestUndecidedAt, double? OldestUndecidedAgeSeconds);

/// <summary>Durable delivery of a direct edit's decision before opening its review case.</summary>
public interface ISecurityMasterChangeDelivery : ISecurityMasterChangeOutbox
{
    Task<SecurityChangeBacklog> ReadBacklogAsync(CancellationToken ct = default);
    Task<bool> SaveClaimedDecisionAsync(string consumer, Guid changeId, string decisionJson, CancellationToken ct = default);
}

/// <summary>PostgreSQL change outbox.</summary>
public sealed class PostgresSecurityMasterChangeOutbox : ISecurityMasterChangeDelivery, ISecurityMasterRestatementRecovery
{
    private const string Columns =
        "change_id, security_id, stream_version, event_type, actor, recorded_at, restatement_decision::text, processed_at";

    private readonly SecurityMasterOptions _options;

    public PostgresSecurityMasterChangeOutbox(SecurityMasterOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    private string Table => $"{_options.Schema}.security_master_change_outbox";

    /// <summary>Inserts the change record for one appended event inside the append's transaction.</summary>
    internal static async Task InsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        SecurityMasterEventEnvelope @event,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            insert into {schema}.security_master_change_outbox (change_id, security_id, stream_version, event_type, actor, restatement_decision)
            values (@change_id, @security_id, @stream_version, @event_type, @actor,
                case when @revision_id is null then null else jsonb_build_object('pendingRevisionId', @revision_id) end)
            on conflict (security_id, stream_version) do nothing;
            """;
        // A governed merge may commit before its publication handlers have all succeeded.
        // Persist pending ownership in the same transaction so a consumer cannot race review.
        command.Parameters.Add(new NpgsqlParameter("revision_id", NpgsqlDbType.Uuid)
        {
            Value = (object?)SecurityMasterEventPayloads.ApprovedRevisionId(@event.Metadata) ?? DBNull.Value
        });
        command.Parameters.AddWithValue("change_id", Guid.NewGuid());
        command.Parameters.AddWithValue("security_id", @event.SecurityId);
        command.Parameters.AddWithValue("stream_version", @event.StreamVersion);
        command.Parameters.AddWithValue("event_type", @event.EventType);
        command.Parameters.AddWithValue("actor", @event.Actor);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SecurityMasterChangeRecord>> ClaimAsync(string consumer, int batchSize, TimeSpan claimTimeout, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            with candidates as (
                select change_id
                from {Table}
                where processed_at is null
                  and restatement_decision ->> 'pendingRevisionId' is null
                  and (claimed_at is null or claimed_at < now() - @claim_timeout)
                -- Never let an expired batch of failed deliveries starve newer work.
                order by claimed_at nulls first, recorded_at, change_id
                limit @batch_size
                for update skip locked
            )
            update {Table} o
            set claimed_by = @consumer, claimed_at = now()
            from candidates c
            where o.change_id = c.change_id
            returning o.change_id, o.security_id, o.stream_version, o.event_type, o.actor, o.recorded_at,
                      o.restatement_decision::text, o.processed_at;
            """;
        command.Parameters.AddWithValue("consumer", consumer);
        command.Parameters.AddWithValue("batch_size", batchSize);
        command.Parameters.Add(new NpgsqlParameter("claim_timeout", NpgsqlDbType.Interval) { Value = claimTimeout });
        var rows = await ReadAsync(command, ct).ConfigureAwait(false);
        return rows.OrderBy(static row => row.RecordedAt).ThenBy(static row => row.SecurityId).ThenBy(static row => row.StreamVersion).ToArray();
    }

    public async Task<SecurityChangeBacklog> ReadBacklogAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select count(*),
                   count(*) filter (where restatement_decision is null),
                   count(*) filter (where restatement_decision ->> 'pendingRevisionId' is not null),
                   min(recorded_at) filter (where restatement_decision is null),
                   extract(epoch from (now() - min(recorded_at) filter (where restatement_decision is null)))::float8
            from {Table} where processed_at is null;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetDateTime(3),
            reader.IsDBNull(4) ? null : reader.GetDouble(4));
    }

    public async Task<bool> SaveClaimedDecisionAsync(string consumer, Guid changeId, string decisionJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        ArgumentException.ThrowIfNullOrWhiteSpace(decisionJson);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // A publication's pending marker or retained decision may never be overwritten.
        command.CommandText = $"""
            update {Table}
            set restatement_decision = @decision
            where change_id = @id and claimed_by = @consumer and processed_at is null
              and restatement_decision is null
              and @decision ->> 'changeId' = change_id::text
              and not (@decision ?| array['revisionId', 'pendingRevisionId'])
              and jsonb_typeof(@decision -> 'restatementRequired') = 'boolean';
            """;
        command.Parameters.AddWithValue("consumer", consumer);
        command.Parameters.AddWithValue("id", changeId);
        command.Parameters.Add(new NpgsqlParameter("decision", NpgsqlDbType.Jsonb) { Value = decisionJson });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<int> MarkProcessedAsync(string consumer, IReadOnlyCollection<Guid> changeIds, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        if (changeIds.Count == 0)
        {
            return 0;
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            update {Table}
            set processed_at = now()
            where change_id = any(@ids) and claimed_by = @consumer and processed_at is null;
            """;
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = changeIds.ToArray() });
        command.Parameters.AddWithValue("consumer", consumer);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<(long Version, string DecisionJson)?> FindPreparedAsync(Guid securityId, Guid revisionId, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = lease.Transaction;
        command.CommandText = $"""
            select stream_version, (restatement_decision -> 'preparedDecision')::text
            from {Table}
            where security_id = @security_id
              and restatement_decision ->> 'pendingRevisionId' = @revision_id
              and restatement_decision ? 'preparedDecision';
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        command.Parameters.AddWithValue("revision_id", revisionId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        var result = (reader.GetInt64(0), reader.GetString(1));
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"Multiple prepared changes for revision '{revisionId:D}'.");
        return result;
    }

    public async Task<bool> PrepareAsync(Guid securityId, long streamVersion, string decisionJson, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = lease.Transaction;
        command.CommandText = $"""
            update {Table}
            set restatement_decision = restatement_decision || jsonb_build_object('preparedDecision', @decision)
            where security_id = @security_id and stream_version = @stream_version
              and processed_at is null and claimed_at is null
              and restatement_decision ->> 'pendingRevisionId' = @decision ->> 'revisionId'
              and (restatement_decision -> 'preparedDecision' is null or restatement_decision -> 'preparedDecision' = @decision);
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        command.Parameters.AddWithValue("stream_version", streamVersion);
        command.Parameters.Add(new NpgsqlParameter("decision", NpgsqlDbType.Jsonb) { Value = decisionJson });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<bool> RecordRestatementDecisionAsync(Guid securityId, long streamVersion, string decisionJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decisionJson);
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = lease.Transaction;
        command.CommandText = $"""
            update {Table}
            set restatement_decision = @decision
            where security_id = @security_id and stream_version = @stream_version
              and (@decision ->> 'pendingRevisionId') is null
              and jsonb_typeof(@decision -> 'restatementRequired') = 'boolean'
              and (restatement_decision = @decision or (
                   processed_at is null and claimed_at is null
                   and (restatement_decision -> 'preparedDecision' is null or (restatement_decision -> 'preparedDecision') - 'candidates' = @decision)
                   and ((restatement_decision is null and not (@decision ? 'revisionId'))
                        or restatement_decision ->> 'pendingRevisionId' = @decision ->> 'revisionId')));
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        command.Parameters.AddWithValue("stream_version", streamVersion);
        command.Parameters.Add(new NpgsqlParameter("decision", NpgsqlDbType.Jsonb) { Value = decisionJson });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<IReadOnlyList<SecurityMasterChangeRecord>> ListAsync(Guid securityId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select {Columns} from {Table} where security_id = @security_id order by stream_version;";
        command.Parameters.AddWithValue("security_id", securityId);
        return await ReadAsync(command, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<SecurityMasterChangeRecord>> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var rows = new List<SecurityMasterChangeRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new SecurityMasterChangeRecord(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : new DateTimeOffset(reader.GetDateTime(7), TimeSpan.Zero)));
        }

        return rows;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("SecurityMasterOptions.ConnectionString is not configured.");
        }

        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }
}
