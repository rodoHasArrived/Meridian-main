using Meridian.Contracts.Integrations;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    private const string ActivityConsumer = "reconciliation";
    private const int ActivityAttempts = 5;

    public async Task<FinancialActivityClaim?> ClaimActivityAsync(FinancialMonitorScope access, CancellationToken ct)
    {
        RequireFinancialScope(access.Scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        // Bound crash loops too. A worker may have died before recording its final failure.
        await using var cmd = SyncCommand(db, tx, access.Scope, $"""
            UPDATE {Qualified("financial_activity_delivery")} d SET status='Exhausted',failure_code='worker-expired'
            FROM {Qualified("financial_sync_receipt")} r
            WHERE r.scope_key=@scope AND r.receipt_id=d.receipt_id AND d.consumer=@consumer
              AND d.status='Leased' AND d.attempts>=@max AND d.available_at<=clock_timestamp();

            WITH candidate AS (
              SELECT o.receipt_id,o.account_id,o.currency
              FROM {Qualified("financial_sync_outbox")} o
              JOIN {Qualified("financial_sync_receipt")} r USING(receipt_id)
              LEFT JOIN {Qualified("financial_activity_delivery")} prior
                 ON (prior.receipt_id,prior.account_id,prior.currency,prior.consumer) =
                    (o.receipt_id,o.account_id,o.currency,@consumer)
              WHERE r.scope_key=@scope AND o.delivered_at IS NULL
                AND (prior.receipt_id IS NULL OR (prior.status IN ('Leased','Retry')
                  AND prior.available_at<=clock_timestamp() AND prior.attempts<@max))
              ORDER BY r.checkpoint_version,o.account_id,o.currency LIMIT 1 FOR UPDATE OF o SKIP LOCKED
            )
            INSERT INTO {Qualified("financial_activity_delivery")} AS delivery
                (receipt_id,account_id,currency,consumer,attempts,claim_id,status,available_at)
              SELECT receipt_id,account_id,currency,@consumer,1,@claim,'Leased',clock_timestamp()+interval '2 minutes'
              FROM candidate
              ON CONFLICT(receipt_id,account_id,currency,consumer) DO UPDATE SET
                 attempts=delivery.attempts+1,claim_id=@claim,status='Leased',available_at=EXCLUDED.available_at
              WHERE delivery.status IN ('Leased','Retry') AND delivery.available_at<=clock_timestamp() AND delivery.attempts<@max
              RETURNING receipt_id,account_id,currency,claim_id,attempts,available_at
            """, ("consumer", ActivityConsumer), ("max", ActivityAttempts), ("claim", Guid.NewGuid()));
        FinancialActivityClaim? claim = null;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                claim = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                    reader.GetGuid(3), reader.GetInt32(4), reader.GetFieldValue<DateTimeOffset>(5));
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return claim;
    }

    public async Task CompleteActivityAsync(FinancialMonitorScope access, FinancialActivityClaim claim, CancellationToken ct)
    {
        var scope = access.Scope;
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        await using var read = ActivityCommand(db, tx, scope, claim, $"""
            SELECT o.event::text,r.run_id,r.checkpoint_version,d.status
            FROM {Qualified("financial_sync_outbox")} o
            JOIN {Qualified("financial_sync_receipt")} r USING(receipt_id)
            JOIN {Qualified("financial_activity_delivery")} d USING(receipt_id,account_id,currency)
            WHERE r.scope_key=@scope AND d.receipt_id=@receipt AND d.account_id=@account AND d.currency=@currency
              AND d.consumer=@consumer AND d.claim_id=@claim
              AND (d.status='Delivered' OR (d.status='Leased' AND d.available_at>clock_timestamp()))
            FOR UPDATE OF o,d
            """);
        FinancialActivityChanged activity;
        long version;
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("The financial delivery claim expired or was replaced.");
            if (reader.GetString(3) == "Delivered")
                return;
            activity = Decode<FinancialActivityChanged>(reader.GetString(0));
            version = reader.GetInt64(2);
            if (activity.Event != nameof(FinancialActivityChanged) || activity.SchemaVersion != 1 ||
                activity.AccountId != claim.AccountId || activity.Currency != claim.Currency ||
                activity.ReceiptId != claim.ReceiptId || activity.RunId != reader.GetGuid(1) ||
                !activity.ReconciliationReviewRequired || activity.AffectedDates is not { Count: > 0 } ||
                activity.AffectedDates.Contains(DateOnly.MinValue) || activity.Changes is null ||
                activity.Changes.Any(c => c is null || c.LineId == Guid.Empty || c.Revision < 1 || !Enum.IsDefined(c.Operation)))
                throw new InvalidDataException("Invalid financial activity envelope.");
        }

        var binding = access.Accounts.SingleOrDefault(a => a.AccountId == claim.AccountId && a.Currency == claim.Currency)
            ?? throw new UnauthorizedAccessException("A current bank mapping is required.");
        await LockFinancialAccountsAsync(db, tx, new(scope, claim.ClaimId, ActivityConsumer, "", "", [binding]), ct).ConfigureAwait(false);
        await VerifyActivityRevisionsAsync(db, tx, scope, activity, ct).ConfigureAwait(false);
        await using var mark = ActivityCommand(db, tx, scope, claim, $"""
            INSERT INTO {Qualified("financial_activity_impact")}
             (tenant_id,company_id,scope_key,account_id,currency,source_kind,receipt_id,source_version,affected_date,evidence)
             SELECT @tenant,@company,@scope,@account,@currency,'BankFeed',@receipt,@version,day,@event::jsonb
             FROM unnest(@dates::date[]) day ON CONFLICT DO NOTHING;
            UPDATE {Qualified("financial_sync_outbox")} SET delivered_at=clock_timestamp()
             WHERE receipt_id=@receipt AND account_id=@account AND currency=@currency AND delivered_at IS NULL;
            UPDATE {Qualified("financial_activity_delivery")} SET status='Delivered',completed_at=clock_timestamp(),failure_code=NULL
             WHERE receipt_id=@receipt AND account_id=@account AND currency=@currency AND consumer=@consumer
               AND status='Leased' AND claim_id=@claim AND available_at>clock_timestamp() RETURNING claim_id
            """);
        mark.Parameters.AddWithValue("tenant", scope.TenantId);
        mark.Parameters.AddWithValue("company", scope.CompanyId);
        mark.Parameters.AddWithValue("version", version);
        // The retained outbox owns the revision list. Do not multiply it by the number of days in a backfill.
        mark.Parameters.AddWithValue("event", Evidence(new { activity.Event, activity.SchemaVersion, activity.RunId }));
        mark.Parameters.AddWithValue("dates", activity.AffectedDates.Distinct().ToArray());
        if (await mark.ExecuteScalarAsync(ct).ConfigureAwait(false) is not Guid)
            throw new InvalidOperationException("The delivery claim expired before completion.");
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task VerifyActivityRevisionsAsync(NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncScope scope,
        FinancialActivityChanged activity, CancellationToken ct)
    {
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT r.evidence::text FROM {Qualified("financial_transaction_revision")} r
            JOIN {Qualified("financial_source_transaction")} s USING(scope_key,source_key)
            WHERE r.scope_key=@scope AND r.run_id=@run AND s.account_id=@account;
            SELECT b.account_id,b.currency,b.as_of_date
            FROM {Qualified("financial_sync_receipt")} r
            CROSS JOIN LATERAL jsonb_array_elements_text(r.evidence->'balances') AS snapshot(id)
            LEFT JOIN {Qualified("account_balance_snapshot")} b ON b.snapshot_id=snapshot.id::uuid
            WHERE r.scope_key=@scope AND r.run_id=@run
            """, ("run", activity.RunId), ("account", activity.AccountId));
        var expected = activity.Changes.ToHashSet();
        var days = new HashSet<DateOnly>();
        if (expected.Count != activity.Changes.Count)
            throw new InvalidDataException("Duplicate activity revisions.");
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var item = Decode<FinancialTransactionRevision>(reader.GetString(0));
            if (!expected.Remove(new(item.LineId, item.Revision, item.Observation.Operation)))
                throw new InvalidDataException("Financial activity does not cover the published revision.");
            if (item.PreviousDate is { } prior)
                days.Add(prior);
            if (item.Observation.BookingDate is { } date)
                days.Add(date);
        }
        if (expected.Count > 0)
            throw new InvalidDataException("Unpublished activity revision.");
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0))
                throw new InvalidDataException("Missing balance snapshot.");
            if (reader.GetGuid(0) != activity.AccountId)
                continue;
            if (reader.GetString(1) != activity.Currency)
                throw new InvalidDataException("Unexpected balance currency.");
            days.Add(reader.GetFieldValue<DateOnly>(2));
        }
        if (days.Count != activity.AffectedDates.Count || !days.SetEquals(activity.AffectedDates))
            throw new InvalidDataException("Activity dates do not match the receipt.");
    }

    public async Task FailActivityAsync(FinancialMonitorScope access, FinancialActivityClaim claim,
        bool invalidEvidence, CancellationToken ct)
    {
        RequireFinancialScope(access.Scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        await using var cmd = ActivityCommand(db, tx, access.Scope, claim, $"""
            UPDATE {Qualified("financial_activity_delivery")} d
            SET status=CASE WHEN @invalid OR attempts>=@max THEN 'Exhausted' ELSE 'Retry' END,
                failure_code=CASE WHEN @invalid THEN 'invalid-evidence' ELSE 'delivery-interrupted' END,
                available_at=clock_timestamp()+interval '15 seconds' * (1 << (attempts-1))
            FROM {Qualified("financial_sync_receipt")} r
            WHERE r.scope_key=@scope AND d.receipt_id=r.receipt_id AND d.receipt_id=@receipt AND d.account_id=@account
              AND d.currency=@currency AND d.consumer=@consumer AND d.claim_id=@claim AND d.status='Leased'
              AND d.available_at>clock_timestamp()
            """);
        cmd.Parameters.AddWithValue("invalid", invalidEvidence);
        cmd.Parameters.AddWithValue("max", ActivityAttempts);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task RetryActivityAsync(FinancialMonitorScope access, Guid runId, long version, FinancialDeliveryRetry retry,
        string actor, CancellationToken ct)
    {
        var scope = access.Scope;
        RequireFinancialScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(retry.Reason);
        if (retry.Reason.Length > 500 || retry.Reason.Any(char.IsControl))
            throw new ArgumentException("Enter a single-line review reason up to 500 characters.");
        var binding = access.Accounts.SingleOrDefault(a => a.AccountId == retry.AccountId && a.Currency == retry.Currency)
            ?? throw new UnauthorizedAccessException("A current bank mapping is required.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        await LockFinancialAccountsAsync(db, tx, new(scope, runId, actor, "", "", [binding]), ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, tx, scope, $"""
            UPDATE {Qualified("financial_activity_delivery")} d
            SET retries=retries || jsonb_build_object('actor',@actor,'reason',@reason,'at',clock_timestamp(),
                'attempts',d.attempts,'failure',d.failure_code),attempts=0,status='Retry',available_at=clock_timestamp()
            FROM {Qualified("financial_sync_run")} r
            WHERE r.scope_key=@scope AND r.run_id=@run AND r.version=@version AND r.receipt_id=d.receipt_id
              AND d.consumer=@consumer AND d.account_id=@account AND d.currency=@currency
              AND jsonb_array_length(d.retries)=@cycle AND d.status='Exhausted'
              AND d.failure_code IN ('worker-expired','delivery-interrupted')
            """, ("actor", actor), ("reason", retry.Reason.Trim()), ("run", runId), ("version", version),
            ("consumer", ActivityConsumer), ("account", binding.AccountId), ("currency", binding.Currency), ("cycle", retry.Cycle));
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Refresh delivery evidence before recovery.");
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlCommand ActivityCommand(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialSyncScope scope, FinancialActivityClaim claim, string sql) =>
        SyncCommand(db, tx, scope, sql, ("consumer", ActivityConsumer), ("claim", claim.ClaimId),
            ("receipt", claim.ReceiptId), ("account", claim.AccountId), ("currency", claim.Currency));
}
