using System.Data;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.Ledger;

// Full audit checks with retained results, and the shorter check a posting can make between them.
public sealed partial class PostgresLedgerJournalStore : ILedgerAuditCheckStore
{
    private const string AuditCheckColumns = """
        check_id, trigger_kind, requested_by, started_at_utc, completed_at_utc, succeeded,
        chained_events, failure_kind, failed_sequence, detail
        """;

    /// <inheritdoc />
    public async Task<LedgerAuditCheckResult> RunLedgerAuditCheckAsync(
        LedgerAuditCheckTrigger trigger, string? requestedBy, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        DateTimeOffset startedAt;
        LedgerValidationException failure;
        // One snapshot sees the head, the chain and the ledger at the same moment, so the head needs
        // no lock and postings do not wait for the scan. The scan has no time limit of its own.
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false))
        {
            startedAt = await ReadTransactionStartAsync(connection, transaction, ct).ConfigureAwait(false);
            try
            {
                var head = await VerifyLedgerAuditAsync(connection, transaction, lockHead: false, commandTimeoutSeconds: 0, ct).ConfigureAwait(false);
                var passed = await InsertAuditCheckAsync(connection, transaction, trigger, requestedBy, startedAt,
                    head.NextSequence - 1, failure: null, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return passed;
            }
            catch (LedgerValidationException ex) when (IsAuditIntegrityFailure(ex))
            {
                failure = ex;
            }
        }

        return await RetainFailedAuditCheckAsync(connection, trigger, requestedBy, startedAt, failure).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LedgerAuditCheckResult?> GetLatestLedgerAuditCheckAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadLatestAuditCheckAsync(connection, transaction: null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LedgerAuditCheckProgress> GetLedgerAuditCheckProgressAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var latest = await ReadLatestAuditCheckAsync(connection, transaction: null, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select count(*) from {Qualified("ledger_event_audit_events")}
            where chain_sequence > @covered and subject_kind = 'journal';
            """;
        command.Parameters.AddWithValue("covered", latest?.ChainedEvents ?? 0);
        return new LedgerAuditCheckProgress(latest, (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
    }

    /// <summary>The check a posting makes, which <see cref="LedgerJournalStoreOptions.PostingAuditCheck"/> selects.</summary>
    private Task<LedgerAuditHead> LockAndCheckLedgerAuditForPostingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        => _options.PostingAuditCheck == LedgerPostingAuditCheck.NewestLink
            ? LockAndVerifyNewestAuditLinkAsync(connection, transaction, ct)
            : LockAndVerifyLedgerAuditAsync(connection, transaction, ct);

    private async Task<LedgerAuditHead> LockAndVerifyNewestAuditLinkAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        var (head, _) = await ReadLedgerAuditHeadAsync(connection, transaction, lockHead: true, ct).ConfigureAwait(false);
        if (await ReadLatestAuditCheckAsync(connection, transaction, ct).ConfigureAwait(false) is { Succeeded: false } failed)
        {
            throw AuditIntegrityFailure(
                $"Posting is blocked because full check {failed.CheckId} failed. Investigate it, then run a check that passes. It reported: {failed.Detail}",
                failed.FailedSequence, failed.ChainedEvents, kind: failed.FailureKind);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select chain_sequence, subject_kind, subject_id, subject_version, action, actor,
                   recorded_at_utc, fact_snapshot, close_event_id, close_event_snapshot,
                   payload_hash, previous_hash, entry_hash
            from {Qualified("ledger_event_audit_events")} where chain_sequence >= @newest order by chain_sequence limit 2;
            """;
        var newest = head.NextSequence - 1;
        command.Parameters.AddWithValue("newest", newest);
        long found = 0;
        string? retainedHash = null;
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                found++;
                var sequence = reader.GetInt64(0);
                var computedPayloadHash = ComputeRetainedLedgerAuditPayloadHash(reader);
                var payloadHash = reader.GetString(10);
                var previousHash = reader.IsDBNull(11) ? null : reader.GetString(11);
                retainedHash = reader.GetString(12);
                if (sequence != newest || computedPayloadHash != payloadHash
                    || AccountingAuditChain.ComputeEntryHash(sequence, previousHash, payloadHash) != retainedHash)
                    throw AuditIntegrityFailure($"Ledger audit event {sequence} has been mutated, removed, or reordered.",
                        sequence, kind: LedgerEventAuditFailureKinds.EventMutated);
            }
        }

        if (found != Math.Min(newest, 1) || retainedHash != head.LastHash)
            throw AuditIntegrityFailure("The ledger audit suffix and retained head disagree.",
                newest > 0 ? newest : null, kind: LedgerEventAuditFailureKinds.HeadDisagreement);
        return head;
    }

    /// <summary>
    /// The full check an accounting-period change makes. Its result is retained: with the change when
    /// it passes, and on its own when it fails, because the change is then rolled back.
    /// </summary>
    private async Task<LedgerAuditHead> VerifyLedgerAuditForPeriodChangeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string? requestedBy, CancellationToken ct)
    {
        var startedAt = await ReadTransactionStartAsync(connection, transaction, ct).ConfigureAwait(false);
        try
        {
            var head = await LockAndVerifyLedgerAuditAsync(connection, transaction, ct).ConfigureAwait(false);
            await InsertAuditCheckAsync(connection, transaction, LedgerAuditCheckTrigger.PeriodChange, requestedBy,
                startedAt, head.NextSequence - 1, failure: null, ct).ConfigureAwait(false);
            return head;
        }
        catch (LedgerValidationException ex) when (IsAuditIntegrityFailure(ex))
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            await RetainFailedAuditCheckAsync(connection, LedgerAuditCheckTrigger.PeriodChange, requestedBy, startedAt, ex).ConfigureAwait(false);
            throw;
        }
    }

    // Results are ordered by this time, so it comes from the database clock that every host shares.
    private static async Task<DateTimeOffset> ReadTransactionStartAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select transaction_timestamp();";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    // A chain written under hashing rules this build does not implement could not be checked, which
    // is not evidence of a changed ledger.
    private static bool IsAuditIntegrityFailure(LedgerValidationException ex)
        => ex.Data[LedgerEventAuditFailureData.FailureKind] is string kind
           && kind != LedgerEventAuditFailureKinds.UnsupportedSchemaVersion;

    // Not cancellable: once a break is known, posting must be blocked.
    private async Task<LedgerAuditCheckResult> RetainFailedAuditCheckAsync(NpgsqlConnection connection,
        LedgerAuditCheckTrigger trigger, string? requestedBy, DateTimeOffset startedAt, LedgerValidationException failure)
    {
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        var result = await InsertAuditCheckAsync(connection, transaction, trigger, requestedBy, startedAt,
            failure.Data[LedgerEventAuditFailureData.ChainedEventsVerified] as long? ?? 0, failure, CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    private async Task<LedgerAuditCheckResult> InsertAuditCheckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerAuditCheckTrigger trigger, string? requestedBy, DateTimeOffset startedAt, long chainedEvents,
        LedgerValidationException? failure, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            insert into {Qualified("ledger_audit_checks")}
                (trigger_kind, requested_by, started_at_utc, completed_at_utc, succeeded, chained_events,
                 failure_kind, failed_sequence, detail)
            values (@trigger, @requested_by, @started_at, clock_timestamp(), @succeeded, @chained_events,
                    @failure_kind, @failed_sequence, @detail)
            returning {AuditCheckColumns};
            """;
        command.Parameters.AddWithValue("trigger", trigger.ToString());
        command.Parameters.AddWithValue("requested_by", NpgsqlDbType.Text,
            string.IsNullOrWhiteSpace(requestedBy) ? DBNull.Value : requestedBy.Trim());
        command.Parameters.AddWithValue("started_at", startedAt);
        command.Parameters.AddWithValue("succeeded", failure is null);
        command.Parameters.AddWithValue("chained_events", chainedEvents);
        command.Parameters.AddWithValue("failure_kind", NpgsqlDbType.Text,
            failure?.Data[LedgerEventAuditFailureData.FailureKind] ?? DBNull.Value);
        command.Parameters.AddWithValue("failed_sequence", NpgsqlDbType.Bigint,
            failure?.Data[LedgerEventAuditFailureData.FailedSequence] ?? DBNull.Value);
        command.Parameters.AddWithValue("detail", NpgsqlDbType.Text, (object?)failure?.Message ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return ReadAuditCheck(reader);
    }

    private async Task<LedgerAuditCheckResult?> ReadLatestAuditCheckAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        // The check that started last saw the newest ledger. A slower one that started before a break
        // can pass after the break was reported, and must not unblock posting.
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select {AuditCheckColumns} from {Qualified("ledger_audit_checks")}
            order by started_at_utc desc, check_id desc limit 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAuditCheck(reader) : null;
    }

    private static LedgerAuditCheckResult ReadAuditCheck(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        Enum.Parse<LedgerAuditCheckTrigger>(reader.GetString(1)),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        reader.GetFieldValue<DateTimeOffset>(4),
        reader.GetBoolean(5),
        reader.GetInt64(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetInt64(8),
        reader.IsDBNull(9) ? null : reader.GetString(9));
}
