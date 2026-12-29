using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Persists the period transition and close evidence in the caller's transaction.
/// The store owns locking, version checks, the checkpoint and the commit.
/// </summary>
internal sealed class PostgresLedgerPeriodWriter(Func<string, string> qualify)
{
    internal async Task InsertPeriodAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerAccountingPeriod period,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {qualify("accounting_periods")} (
                period_id,
                ledger_book_id,
                fiscal_year,
                period_no,
                label,
                start_date,
                end_date,
                status,
                opened_at,
                closed_at,
                optimistic_version,
                updated_at,
                tenant_id)
            values (
                @period_id,
                @ledger_book_id,
                @fiscal_year,
                @period_no,
                @label,
                @start_date,
                @end_date,
                @status,
                @opened_at,
                @closed_at,
                @optimistic_version,
                now(),
                -- SEC-005 slice 4c-ii: resolve the period's partition tenant from the AUTHORITATIVE
                -- fund_profile_tenancy registry via its ledger book's fund, not the book's cached tenant_id
                -- column. A book saved before its fund was claimed has a null tenant_id (BindAsync does not
                -- backfill books), so copying b.tenant_id would leave a period created after the claim
                -- fail-open; joining the registry through b.fund_profile_id stamps it correctly. Only a
                -- genuinely unbound fund (no registry row) or absent book yields null and stays fail-open.
                (select t.tenant_id
                 from {qualify("ledger_books")} b
                 join {qualify("fund_profile_tenancy")} t
                   on t.fund_profile_id = lower(trim(b.fund_profile_id))
                 where b.ledger_book_id = @ledger_book_id));
            """;
        AddPeriodParameters(command, period);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task<int> UpdatePeriodAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerAccountingPeriod period,
        long expectedVersion,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            update {qualify("accounting_periods")}
            set fiscal_year = @fiscal_year,
                ledger_book_id = @ledger_book_id,
                period_no = @period_no,
                label = @label,
                start_date = @start_date,
                end_date = @end_date,
                status = @status,
                opened_at = @opened_at,
                closed_at = @closed_at,
                optimistic_version = @optimistic_version,
                updated_at = now(),
                -- SEC-005 slice 4c-ii: the book can change on this update — re-resolve the period's tenant
                -- from the authoritative registry via the (new) book's fund (not the book's cached tenant_id,
                -- which may be a stale null), and FILL a null while preserving an existing tenant when the
                -- fund is genuinely unbound, so a period moved onto a claimed fund stops being fail-open.
                tenant_id = coalesce(
                    (select t.tenant_id
                     from {qualify("ledger_books")} b
                     join {qualify("fund_profile_tenancy")} t
                       on t.fund_profile_id = lower(trim(b.fund_profile_id))
                     where b.ledger_book_id = @ledger_book_id),
                    tenant_id)
            where period_id = @period_id
              and optimistic_version = @expected_version;
            """;
        AddPeriodParameters(command, period);
        command.Parameters.AddWithValue("expected_version", expectedVersion);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task InsertCloseEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PeriodCloseEventRecord closeEvent,
        long periodVersion,
        CancellationToken ct,
        Guid? balanceCheckpointId = null,
        string? balanceCheckpointHash = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {qualify("period_close_events")} (
                event_id,
                period_id,
                prior_status,
                new_status,
                closed_by,
                notes,
                recorded_at,
                period_version,
                balance_checkpoint_id,
                balance_checkpoint_hash)
            values (
                @event_id,
                @period_id,
                @prior_status,
                @new_status,
                @closed_by,
                @notes,
                @recorded_at,
                @period_version,
                @checkpoint_id,
                @checkpoint_hash);
            """;
        command.Parameters.AddWithValue("event_id", closeEvent.EventId);
        command.Parameters.AddWithValue("period_id", closeEvent.PeriodId);
        command.Parameters.AddWithValue("prior_status", closeEvent.PriorStatus);
        command.Parameters.AddWithValue("new_status", closeEvent.NewStatus);
        command.Parameters.AddWithValue("closed_by", closeEvent.ClosedBy);
        command.Parameters.AddWithValue("notes", closeEvent.Notes);
        command.Parameters.AddWithValue("recorded_at", closeEvent.RecordedAt.UtcDateTime);
        command.Parameters.AddWithValue("period_version", periodVersion);
        command.Parameters.AddWithValue("checkpoint_id", (object?)balanceCheckpointId ?? DBNull.Value);
        command.Parameters.AddWithValue("checkpoint_hash", (object?)balanceCheckpointHash ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void AddPeriodParameters(NpgsqlCommand command, LedgerAccountingPeriod period)
    {
        command.Parameters.AddWithValue("period_id", period.PeriodId);
        command.Parameters.AddWithValue("ledger_book_id", (object?)period.LedgerBookId ?? DBNull.Value);
        command.Parameters.AddWithValue("fiscal_year", period.FiscalYear);
        command.Parameters.AddWithValue("period_no", period.PeriodNo);
        command.Parameters.AddWithValue("label", period.Label);
        command.Parameters.AddWithValue("start_date", period.StartDate);
        command.Parameters.AddWithValue("end_date", period.EndDate);
        command.Parameters.AddWithValue("status", period.Status);
        command.Parameters.AddWithValue("opened_at", period.OpenedAt.UtcDateTime);
        command.Parameters.AddWithValue("closed_at", (object?)period.ClosedAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("optimistic_version", period.Version);
    }
}
