using Meridian.Contracts.SecurityMaster;
using Npgsql;

namespace Meridian.Storage.SecurityMaster;

/// <summary>One recorded pool-factor observation (review C3).</summary>
public sealed record SecurityFactorObservationRecord(
    Guid ObservationId,
    Guid SecurityId,
    DateOnly EffectiveDate,
    decimal Factor,
    string Source,
    string? EvidenceRef,
    DateTimeOffset RecordedAt,
    string RecordedBy);

/// <summary>One immutable observation and its immediate predecessor on the same effective date.</summary>
public sealed record SecurityFactorTransition(SecurityFactorObservationRecord Observation, Guid? PriorObservationId, decimal? PriorFactor)
{
    public bool IsRestatement => PriorFactor is { } prior && prior != Observation.Factor;
}

/// <summary>Append-only pool-factor observations (migration 078).</summary>
public interface ISecurityFactorObservationStore
{
    Task<SecurityFactorObservationRecord> RecordAsync(
        Guid securityId, DateOnly effectiveDate, decimal factor, string source, string? evidenceRef, string actor, CancellationToken ct = default);

    /// <summary>Every observation of the security, oldest recording first.</summary>
    Task<IReadOnlyList<SecurityFactorObservationRecord>> ListAsync(Guid securityId, CancellationToken ct = default);

    /// <summary>Recording order, inclusive of startId. An unknown or foreign anchor returns no rows.</summary>
    async Task<IReadOnlyList<SecurityFactorTransition>> ReadTransitionsAsync(
        Guid securityId, Guid? startId, int take, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        var prior = new Dictionary<DateOnly, SecurityFactorObservationRecord>();
        var result = new List<SecurityFactorTransition>();
        var started = startId is null;
        foreach (var row in (await ListAsync(securityId, ct).ConfigureAwait(false)).OrderBy(r => r.RecordedAt).ThenBy(r => r.ObservationId))
        {
            ct.ThrowIfCancellationRequested();
            started |= row.ObservationId == startId;
            if (started)
            {
                prior.TryGetValue(row.EffectiveDate, out var previous);
                result.Add(new(row, previous?.ObservationId, previous?.Factor));
                if (result.Count == take)
                    break;
            }
            prior[row.EffectiveDate] = row;
        }
        return result;
    }

    /// <summary>The effective observation per date: the latest recorded one.</summary>
    Task<IReadOnlyList<SecurityFactorObservationRecord>> ListEffectiveAsync(Guid securityId, CancellationToken ct = default)
        => ListEffectiveAsync(securityId, knownAt: null, ct);

    /// <summary>
    /// The effective observation per date as known at <paramref name="knownAt"/>: the latest one recorded
    /// at or before it (review Priority 5, B1). A restatement recorded later is not yet known, so the
    /// earlier value stands. A null <paramref name="knownAt"/> reads every recording.
    /// </summary>
    async Task<IReadOnlyList<SecurityFactorObservationRecord>> ListEffectiveAsync(
        Guid securityId, DateTimeOffset? knownAt, CancellationToken ct = default)
        => (await ListAsync(securityId, ct).ConfigureAwait(false))
            .Where(observation => knownAt is not { } cutoff || observation.RecordedAt <= cutoff)
            .GroupBy(static observation => observation.EffectiveDate)
            .Select(static group => group.OrderBy(static o => o.RecordedAt).ThenBy(static o => o.ObservationId).Last())
            .OrderBy(static observation => observation.EffectiveDate)
            .ToArray();
}

/// <summary>Process-local factor observations.</summary>
public sealed class InMemorySecurityFactorObservationStore : ISecurityFactorObservationStore
{
    private readonly Dictionary<Guid, List<SecurityFactorObservationRecord>> _rows = new();
    private readonly Lock _gate = new();

    public Task<SecurityFactorObservationRecord> RecordAsync(
        Guid securityId, DateOnly effectiveDate, decimal factor, string source, string? evidenceRef, string actor, CancellationToken ct = default)
    {
        SecurityFactorObservationRules.Validate(securityId, effectiveDate, factor, source, actor);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!_rows.TryGetValue(securityId, out var rows))
                _rows[securityId] = rows = [];
            var now = DateTimeOffset.UtcNow;
            var stamp = rows.Count > 0 && rows[^1].RecordedAt >= now ? rows[^1].RecordedAt.AddTicks(1) : now;
            var record = new SecurityFactorObservationRecord(Guid.NewGuid(), securityId, effectiveDate, factor, source.Trim(), evidenceRef, stamp, actor);
            rows.Add(record);
            return Task.FromResult(record);
        }
    }

    public Task<IReadOnlyList<SecurityFactorObservationRecord>> ListAsync(Guid securityId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<SecurityFactorObservationRecord>>(_rows.GetValueOrDefault(securityId)?.ToArray() ?? []);
        }
    }
}

/// <summary>PostgreSQL factor observations (migration 078).</summary>
public sealed class PostgresSecurityFactorObservationStore : ISecurityFactorObservationStore
{
    private readonly SecurityMasterOptions _options;

    public PostgresSecurityFactorObservationStore(SecurityMasterOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    private string Table => $"{_options.Schema}.security_factor_observations";

    public async Task<SecurityFactorObservationRecord> RecordAsync(
        Guid securityId, DateOnly effectiveDate, decimal factor, string source, string? evidenceRef, string actor, CancellationToken ct = default)
    {
        SecurityFactorObservationRules.Validate(securityId, effectiveDate, factor, source, actor);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Acquire in a separate statement so READ COMMITTED sees the preceding writer's commit.
        // Transaction start time (now()) could otherwise predate a writer we just waited for.
        await using (var gate = new NpgsqlCommand("select pg_advisory_xact_lock(hashtextextended(@stream, 0))", connection, transaction))
        {
            gate.Parameters.AddWithValue("stream", $"{Table}:{securityId:D}");
            await gate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand($"""
            insert into {Table} (observation_id, security_id, effective_date, factor, source, evidence_ref, recorded_by, recorded_at)
            select @id, @security, @date, @factor, @source, @evidence, @by,
                   greatest(clock_timestamp(), max(recorded_at) + interval '1 microsecond')
            from {Table} where security_id = @security
            returning observation_id, security_id, effective_date, factor, source, evidence_ref, recorded_at, recorded_by;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("security", securityId);
        command.Parameters.AddWithValue("date", effectiveDate);
        command.Parameters.AddWithValue("factor", factor);
        command.Parameters.AddWithValue("source", source.Trim());
        command.Parameters.Add(new NpgsqlParameter("evidence", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)evidenceRef ?? DBNull.Value });
        command.Parameters.AddWithValue("by", actor);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var row = Map(reader);
        await reader.CloseAsync().ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return row;
    }

    public async Task<IReadOnlyList<SecurityFactorTransition>> ReadTransitionsAsync(
        Guid securityId, Guid? startId, int take, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            with page as (
                select observation_id, security_id, effective_date, factor, source, evidence_ref, recorded_at, recorded_by
                from {Table}
                where security_id = @security and (@start is null or (recorded_at, observation_id) >=
                    (select recorded_at, observation_id from {Table} where security_id = @security and observation_id = @start))
                order by recorded_at, observation_id limit @take
            )
            select p.*, previous.observation_id, previous.factor from page p
            left join lateral (
                select observation_id, factor from {Table}
                where security_id = p.security_id and effective_date = p.effective_date
                  and (recorded_at, observation_id) < (p.recorded_at, p.observation_id)
                order by recorded_at desc, observation_id desc limit 1
            ) previous on true
            order by p.recorded_at, p.observation_id;
            """, connection);
        command.Parameters.AddWithValue("security", securityId);
        command.Parameters.Add(new NpgsqlParameter("start", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)startId ?? DBNull.Value });
        command.Parameters.AddWithValue("take", take);
        var rows = new List<SecurityFactorTransition>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(new(Map(reader), reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetDecimal(9)));
        return rows;
    }

    public async Task<IReadOnlyList<SecurityFactorObservationRecord>> ListAsync(Guid securityId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            select observation_id, security_id, effective_date, factor, source, evidence_ref, recorded_at, recorded_by
            from {Table} where security_id = @security order by recorded_at, observation_id;
            """, connection);
        command.Parameters.AddWithValue("security", securityId);
        var rows = new List<SecurityFactorObservationRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(Map(reader));
        return rows;
    }

    private static SecurityFactorObservationRecord Map(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2), reader.GetDecimal(3), reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5), new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero), reader.GetString(7));

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
            throw new InvalidOperationException("SecurityMasterOptions.ConnectionString is not configured.");
        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }
}

internal static class SecurityFactorObservationRules
{
    public static void Validate(Guid securityId, DateOnly effectiveDate, decimal factor, string source, string actor)
    {
        if (securityId == Guid.Empty || effectiveDate == default)
            throw new ArgumentException("A security ID and effective date are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (factor is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "A pool factor lies in [0, 1].");
        if (decimal.Round(factor, 12) != factor)
            throw new ArgumentOutOfRangeException(nameof(factor), "A pool factor must be representable at 12 decimal places.");
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
    }
}
