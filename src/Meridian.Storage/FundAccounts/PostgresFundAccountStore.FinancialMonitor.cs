using System.Data;
using Meridian.Contracts.Integrations;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed record FinancialConnectionHealth(DateTimeOffset? LastPublishedAt, DateTimeOffset? NextDueAt, bool InProgress, long CheckpointVersion,
    FinancialDeliveryHealth? Delivery = null);

public partial interface IFinancialSyncStore
{
    Task<FinancialConnectionHealth> HealthAsync(FinancialMonitorScope access, CancellationToken ct);
    Task<FinancialRunDetail?> DetailAsync(FinancialMonitorScope access, Guid runId, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore
{
    // A checkpoint covers the entire item. A later mapping may add a missing account for
    // revalidation, but cannot silently transfer the item's history to another account.
    private async Task ExtendFinancialAccessAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialSyncRequest request, CancellationToken ct)
    {
        await using var cmd = SyncCommand(db, tx, request.Scope, $"""
            INSERT INTO {Qualified("financial_sync_account_scope")} AS retained (scope_key,accounts)
              VALUES (@scope,@accounts::jsonb) ON CONFLICT (scope_key) DO UPDATE SET accounts=EXCLUDED.accounts
              WHERE retained.accounts <@ EXCLUDED.accounts
            """, ("accounts", Evidence(request.Accounts)));
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new UnauthorizedAccessException("The original account mappings are required.");
    }

    private async Task CheckFinancialAccessAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialMonitorScope access, CancellationToken ct)
    {
        await using var cmd = SyncCommand(db, tx, access.Scope, $"""
            SELECT accounts <@ @accounts::jsonb FROM {Qualified("financial_sync_account_scope")} WHERE scope_key=@scope FOR SHARE
            """, ("accounts", Evidence(access.Accounts)));
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is false)
            throw new UnauthorizedAccessException("The original account mappings are required.");
    }

    public async Task<FinancialConnectionHealth> HealthAsync(FinancialMonitorScope access, CancellationToken ct)
    {
        var scope = access.Scope;
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT (SELECT last_success_at FROM {Qualified("financial_sync_checkpoint")} WHERE scope_key=@scope),
                (SELECT next_due FROM {Qualified("financial_sync_schedule")} WHERE scope_key=@scope),
                EXISTS(SELECT FROM {Qualified("financial_sync_lease")} WHERE scope_key=@scope AND expires_at>clock_timestamp()),
                COALESCE((SELECT version FROM {Qualified("financial_sync_checkpoint")} WHERE scope_key=@scope),0),
                COUNT(*) FILTER (WHERE d.status IS DISTINCT FROM 'Exhausted'),
                COUNT(*) FILTER (WHERE d.status='Exhausted'),
                (SELECT COUNT(DISTINCT (account_id,currency,affected_date)) FROM {Qualified("financial_activity_impact")}
                 WHERE scope_key=@scope AND review_status='Required'),
                (array_agg(r.run_id ORDER BY (d.failure_code='invalid-evidence'),r.checkpoint_version)
                   FILTER (WHERE d.status='Exhausted'))[1]
            FROM {Qualified("financial_sync_outbox")} o JOIN {Qualified("financial_sync_receipt")} r USING(receipt_id)
            LEFT JOIN {Qualified("financial_activity_delivery")} d ON d.receipt_id=o.receipt_id AND d.account_id=o.account_id
              AND d.currency=o.currency AND d.consumer='reconciliation'
            WHERE r.scope_key=@scope AND o.delivered_at IS NULL
            """);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new(reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0),
            reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1), reader.GetBoolean(2), reader.GetInt64(3),
            new(reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetGuid(7)));
    }

    public async Task<FinancialRunDetail?> DetailAsync(FinancialMonitorScope access, Guid runId, CancellationToken ct)
    {
        var scope = access.Scope;
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT {RunFields} FROM {Qualified("financial_sync_run")} WHERE scope_key=@scope AND run_id=@run;
            SELECT a.attempt, a.checkpoint_version,a.started_at,a.outcome,a.requested_by,a.refetch_reason,
                (SELECT count(*)::int FROM {Qualified("financial_sync_page")} p WHERE p.run_id=a.run_id AND p.attempt=a.attempt)
              FROM {Qualified("financial_sync_attempt")} a WHERE run_id=@run ORDER BY attempt;
            SELECT attempt,ordinal,request_id,received,has_more,digest FROM {Qualified("financial_sync_page")}
              WHERE run_id=@run ORDER BY attempt,ordinal;
            SELECT e.evidence::text,d.decision::text,e.version=(SELECT max(version) FROM {Qualified("financial_sync_evaluation")}
                WHERE run_id=@run AND attempt=(SELECT attempt FROM {Qualified("financial_sync_run")} WHERE run_id=@run)) IS TRUE
              FROM {Qualified("financial_import_exception")} e
              LEFT JOIN {Qualified("financial_import_exception_decision")} d USING(issue_id)
              WHERE e.run_id=@run ORDER BY e.version,e.issue_id;
            SELECT evidence::text FROM {Qualified("financial_sync_control_total")} WHERE run_id=@run AND version=
              (SELECT max(version) FROM {Qualified("financial_sync_evaluation")} WHERE run_id=@run
                AND attempt=(SELECT attempt FROM {Qualified("financial_sync_run")} WHERE run_id=@run)) ORDER BY account_id,currency;
            SELECT evidence::text FROM {Qualified("financial_transaction_revision")}
              WHERE scope_key=@scope AND run_id=@run ORDER BY source_key,revision;
            SELECT account_id,currency,jsonb_array_length(retries),failure_code,attempts
              FROM {Qualified("financial_activity_delivery")} d JOIN {Qualified("financial_sync_receipt")} r USING(receipt_id)
              WHERE r.scope_key=@scope AND r.run_id=@run AND d.consumer='reconciliation' AND d.status='Exhausted'
              ORDER BY account_id,currency
            """, ("run", runId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        var run = ReadRun(scope, reader);
        var attempts = new List<FinancialSyncAttempt>();
        var pages = new List<FinancialSyncPageEvidence>();
        var issues = new List<FinancialImportIssue>();
        var decisions = new List<FinancialReviewDecision>();
        var totals = new List<FinancialControlTotal>();
        var revisions = new List<FinancialRevisionSummary>();
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            attempts.Add(new(runId, reader.GetInt32(0), reader.GetInt64(1), reader.GetFieldValue<DateTimeOffset>(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(6), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            pages.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3), reader.GetBoolean(4), reader.GetString(5)));
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var issue = Decode<FinancialImportIssue>(reader.GetString(0));
            if (!reader.IsDBNull(1))
                decisions.Add(Decode<FinancialReviewDecision>(reader.GetString(1)));
            issues.Add(issue with { Resolved = !reader.GetBoolean(2) || !reader.IsDBNull(1) });
        }
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            totals.Add(Decode<FinancialControlTotal>(reader.GetString(0)));
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var revision = Decode<FinancialTransactionRevision>(reader.GetString(0));
            var observation = revision.Observation;
            revisions.Add(new(revision.AccountId, revision.Revision, observation.Operation, revision.PreviousDate,
                observation.BookingDate, observation.Currency, observation.IsPosted ? -observation.ProviderAmount : null));
        }
        var failed = new List<FinancialDeliveryFailure>();
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            failed.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                reader.IsDBNull(3) ? "unknown" : reader.GetString(3), reader.GetInt32(4)));
        await reader.CloseAsync().ConfigureAwait(false);
        var detail = new FinancialRunDetail(run, attempts, pages, issues, totals, decisions, revisions) { FailedDeliveries = failed };
        return await WithAssessmentsAsync(db, tx, access, detail, ct).ConfigureAwait(false);
    }
}
