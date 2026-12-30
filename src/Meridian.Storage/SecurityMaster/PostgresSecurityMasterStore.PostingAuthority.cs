using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.SecurityMaster;

public sealed partial class PostgresSecurityMasterStore
{
    /// <summary>Read the lifecycle under the same projection lock as the acquisition.</summary>
    internal async Task<bool> WasRetiredAtAcquisitionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid securityId, long version,
        DateOnly date, DateTimeOffset timestamp, CancellationToken ct)
    {
        var instant = SecurityRetirementHistory.AcquisitionInstant(date, timestamp);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select event_type, metadata, event_timestamp
            from {Qualified("security_events")}
            where security_id = @id and stream_version <= @version
              and event_type in ('SecurityDeactivated', 'SecurityRestored')
            order by stream_version desc
            """;
        command.Parameters.AddWithValue("id", securityId);
        command.Parameters.AddWithValue("version", version);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            using var metadata = System.Text.Json.JsonDocument.Parse(reader.GetString(1));
            var from = SecurityTermsValidTime.ReadValidFrom(metadata.RootElement) ?? reader.GetFieldValue<DateTimeOffset>(2);
            if (from <= instant)
                return reader.GetString(0) == "SecurityDeactivated";
        }
        return false;
    }

    /// <summary>Hold every hashed reference input stable through the journal transaction.</summary>
    internal async Task<SecurityProjectionRecord?> LockForLotPostingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid securityId, CancellationToken ct)
    {
        var configured = new NpgsqlConnectionStringBuilder(_options.ConnectionString);
        if (connection.Host != configured.Host || connection.Port != configured.Port || connection.Database != configured.Database)
            throw new LedgerValidationException("Atomic lot posting requires Security Master in the same PostgreSQL database.");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // FOR UPDATE also conflicts with the foreign-key key-share lock used by child inserts.
        // FOR SHARE on the parent alone neither prevents new aliases/identifiers nor locks the
        // existing child rows included in SecurityHash. Keep the parent-before-children ordering
        // shared by projection replacement and standalone alias writes.
        command.CommandText = $"select security_id from {Qualified("securities")} where security_id = @id for update;";
        command.Parameters.AddWithValue("id", securityId);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            return null;

        command.CommandText = $"select security_id from {Qualified("security_identifiers")} where security_id = @id order by identifier_kind, identifier_value, valid_from for share;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = $"select alias_id from {Qualified("security_aliases")} where security_id = @id order by alias_id for share;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return await GetProjectionCoreAsync(connection, securityId, ct).ConfigureAwait(false);
    }
}

/// <summary>Restore reopens acquisition only from its own effective instant.</summary>
public static class SecurityRetirementHistory
{
    // An accounting timestamp from another day is not evidence of an intraday trade.
    internal static DateTimeOffset AcquisitionInstant(DateOnly date, DateTimeOffset timestamp) =>
        DateOnly.FromDateTime(timestamp.UtcDateTime) == date
            ? timestamp : new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

    public static bool WasRetiredAtAcquisition(IEnumerable<SecurityMasterEventEnvelope> history,
        Guid securityId, long version, DateOnly date, DateTimeOffset timestamp)
    {
        var instant = AcquisitionInstant(date, timestamp);
        return history.Where(item => item.SecurityId == securityId && item.StreamVersion <= version
                && item.EventType is "SecurityDeactivated" or "SecurityRestored"
                && (SecurityTermsValidTime.ReadValidFrom(item.Metadata) ?? item.EventTimestamp) <= instant)
            .MaxBy(item => item.StreamVersion)?.EventType == "SecurityDeactivated";
    }
}
