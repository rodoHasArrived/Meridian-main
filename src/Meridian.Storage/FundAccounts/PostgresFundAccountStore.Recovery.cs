using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed record FinancialTrigger(Guid CommandId, int Claim, FinancialRecovery? Recovery);

public partial interface IFinancialSyncStore
{
    Task RecordStreamResponseAsync(FinancialSyncScope scope, FinancialSyncRun run, PlaidSyncResult result, CancellationToken ct);
    Task<PlaidSyncResult> ReplayStreamResponseAsync(FinancialSyncScope scope, FinancialSyncRun run,
        PlaidSyncRequest request, CancellationToken ct);
    Task<bool> HasBaselineAsync(FinancialSyncScope scope, CancellationToken ct);
    Task EstablishBaselineAsync(FinancialSyncRequest request, IReadOnlyList<FinancialTransactionRevision> baseline,
        string? verifiedCursor, string decision, string digest, CancellationToken ct);
    Task<bool> EnqueueVerifiedWebhookAsync(FinancialSyncScope scope, string eventId, CancellationToken ct);
    Task<FinancialTrigger?> ClaimTriggerAsync(FinancialSyncScope scope, int intervalMinutes, CancellationToken ct);
    Task FinishTriggerAsync(FinancialSyncScope scope, FinancialTrigger trigger, bool retry, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore
{
    // This supplements the atomic cash receipt with independent stream outcomes. It never
    // changes the run version, checkpoint or bank projection, and is reset only on a new attempt.
    public async Task RecordStreamResponseAsync(FinancialSyncScope scope, FinancialSyncRun run,
        PlaidSyncResult result, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        if (result.ItemId != scope.ItemId || result.TransactionSync?.RunId != run.RunId || result.TransactionSync.ReceiptId != run.ReceiptId)
            throw new InvalidDataException("The response does not describe this synchronization.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            UPDATE {Qualified("financial_sync_run")} SET stream_response=@response::jsonb
              WHERE scope_key=@scope AND run_id=@run AND version=@version AND stream_response IS NULL
            """, ("run", run.RunId), ("version", run.Version), ("response", Evidence(result)));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<PlaidSyncResult> ReplayStreamResponseAsync(FinancialSyncScope scope, FinancialSyncRun run,
        PlaidSyncRequest request, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            SELECT r.stream_response::text,ARRAY(
              SELECT s.account_id FROM jsonb_array_elements_text(c.evidence->'balances') AS b(id)
              JOIN {Qualified("account_balance_snapshot")} s ON s.snapshot_id=b.id::uuid)
            FROM {Qualified("financial_sync_run")} r LEFT JOIN {Qualified("financial_sync_receipt")} c USING(scope_key,run_id)
            WHERE r.scope_key=@scope AND r.run_id=@run AND r.version=@version
            """, ("run", run.RunId), ("version", run.Version));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("The synchronization changed during replay.");
        if (!reader.IsDBNull(0))
            return Decode<PlaidSyncResult>(reader.GetString(0));

        // A crash may separate financial commit from recording the independent stream response.
        // Report only durable evidence, and never repeat identity or investment operations.
        var balances = reader.GetFieldValue<Guid[]>(1);
        var outcomes = new Dictionary<string, FinancialSyncStatus> { ["transactions"] = run.Status };
        if (request.SyncBalances)
            outcomes["balances"] = FinancialSyncStatus.NeedsReview;
        if (request.SyncIdentity)
            outcomes["identity"] = FinancialSyncStatus.NeedsReview;
        if (request.SyncInvestments)
            outcomes["investments"] = FinancialSyncStatus.NeedsReview;
        return new(scope.ItemId, balances.Length, run.ReceiptId.HasValue ? run.Counts.Posted : 0, 0, 0, 0, run.UpdatedAt,
            ["Replayed retained transaction evidence. Check any independent streams without a recorded result."])
        {
            BalanceOutcomes = balances.Select(id => new PlaidBalanceOutcomeDto(id, PlaidBalanceOutcomeStatusDto.Recorded)).ToArray(),
            TransactionSync = new(run.RunId, run.Status, run.ReceiptId, run.Counts, run.Verification, run.FailureCode),
            StreamOutcomes = outcomes
        };
    }

    public async Task<bool> HasBaselineAsync(FinancialSyncScope scope, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            SELECT 1 FROM {Qualified("financial_sync_migration_receipt")} WHERE scope_key=@scope
            """);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    public async Task EstablishBaselineAsync(FinancialSyncRequest request, IReadOnlyList<FinancialTransactionRevision> baseline,
        string? verifiedCursor, string decision, string digest, CancellationToken ct)
    {
        var scope = request.Scope;
        RequireFinancialScope(scope);
        if (!Sha256Digest.IsCanonical(digest) || (decision == "VerifiedHistory") != !string.IsNullOrWhiteSpace(verifiedCursor) ||
            (decision == "Fresh" && baseline.Count != 0) || baseline.Any(r => r.Revision != 1 ||
                !request.Accounts.Any(a => a.AccountId == r.AccountId && a.ExternalAccountId == r.Observation.ExternalAccountId)))
            throw new InvalidDataException("Invalid migration evidence.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var checkpoint = await LockCheckpointAsync(db, tx, scope, ct).ConfigureAwait(false);
        await ExtendFinancialAccessAsync(db, tx, request, ct).ConfigureAwait(false);
        await using var prior = SyncCommand(db, tx, scope, $"""
            SELECT evidence_digest FROM {Qualified("financial_sync_migration_receipt")} WHERE scope_key=@scope
            """);
        if (await prior.ExecuteScalarAsync(ct).ConfigureAwait(false) is string previous)
        {
            if (previous != digest)
                throw new InvalidOperationException("This connection already has a different baseline.");
            return;
        }
        if (checkpoint.Version != 0 || checkpoint.Cursor is not null)
            throw new InvalidOperationException("The financial checkpoint has already advanced.");
        await LockFinancialAccountsAsync(db, tx, request, ct).ConfigureAwait(false);
        await AppendRevisionsAsync(db, tx, scope, null, baseline, ct).ConfigureAwait(false);
        var itemKey = Sha256Digest.ComputeUtf8(Evidence(new[] { scope.ProviderId, scope.Environment, scope.ItemId }));
        await using var save = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_sync_migration_receipt")}(scope_key,item_key,evidence_digest,decision,baseline_count,actor)
              VALUES (@scope,@item,@digest,@decision,@count,@actor);
            UPDATE {Qualified("financial_sync_checkpoint")} SET cursor=@cursor::bytea
              WHERE scope_key=@scope AND version=0
            """, ("item", itemKey), ("digest", digest), ("decision", decision), ("count", baseline.Count),
            ("actor", request.Actor), ("cursor", verifiedCursor is null ? null : Cursors.Protect(scope.Key, verifiedCursor)));
        await save.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    // Verified webhooks have no ambient user. This insert-only seam never looks up or returns financial state.
    public async Task<bool> EnqueueVerifiedWebhookAsync(FinancialSyncScope scope, string eventId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        var id = new Guid(Sha256Digest.ComputeBytesUtf8($"webhook:{scope.Key}:{eventId}")[..16]);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            INSERT INTO {Qualified("financial_sync_trigger")}(scope_key,command_id,trigger_kind)
              VALUES (@scope,@id,'webhook') ON CONFLICT DO NOTHING
            """, ("id", id));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<FinancialTrigger?> ClaimTriggerAsync(FinancialSyncScope scope, int intervalMinutes, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var triggers = Qualified("financial_sync_trigger");
        if (intervalMinutes > 0)
        {
            await using var schedule = SyncCommand(db, tx, scope, $"""
                WITH due AS (
                    INSERT INTO {Qualified("financial_sync_schedule")} AS s(scope_key,next_due)
                    VALUES (@scope,clock_timestamp()+@interval) ON CONFLICT(scope_key) DO UPDATE
                      SET next_due=clock_timestamp()+@interval WHERE s.next_due<=clock_timestamp() RETURNING scope_key
                )
                INSERT INTO {triggers}(scope_key,command_id,trigger_kind)
                SELECT scope_key,@id,'schedule' FROM due WHERE NOT EXISTS
                  (SELECT FROM {triggers} WHERE scope_key=@scope AND finished_at IS NULL AND trigger_kind='schedule')
                """, ("interval", TimeSpan.FromMinutes(intervalMinutes)), ("id", Guid.NewGuid()));
            await schedule.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var claim = SyncCommand(db, tx, scope, $"""
            WITH candidate AS (
              SELECT command_id FROM {triggers}
              WHERE scope_key=@scope AND due_at<=clock_timestamp() AND finished_at IS NULL
                AND NOT EXISTS (SELECT FROM {Qualified("financial_sync_lease")} l WHERE l.scope_key=@scope AND l.expires_at>clock_timestamp())
                AND NOT EXISTS (SELECT FROM {Qualified("financial_sync_run")} r WHERE r.scope_key=@scope AND r.status='NeedsReview')
              ORDER BY due_at,command_id LIMIT 1 FOR UPDATE SKIP LOCKED
            ), owned AS (
              UPDATE {triggers} t SET claims=claims+1,due_at=clock_timestamp()+interval '3 minutes'
              FROM candidate c WHERE t.scope_key=@scope AND c.command_id=t.command_id RETURNING t.*
            )
            SELECT o.command_id,o.claims,r.run_id,r.version,r.status,
              EXISTS(SELECT FROM {Qualified("financial_sync_lease")} l WHERE l.scope_key=@scope AND l.expires_at>clock_timestamp())
            FROM owned o LEFT JOIN {Qualified("financial_sync_run")} r USING(scope_key,command_id)
            """);
        FinancialTrigger? result = null;
        await using (var reader = await claim.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                FinancialRecovery? recovery = null;
                if (!reader.IsDBNull(2) && !reader.GetBoolean(5) &&
                    reader.GetString(4) is "Retryable" or "Fetching" or "Staged" or "Validating" or "Publishing")
                    recovery = new(reader.GetGuid(2), reader.GetInt64(3), false);
                result = new(reader.GetGuid(0), reader.GetInt32(1), recovery);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task FinishTriggerAsync(FinancialSyncScope scope, FinancialTrigger trigger, bool retry, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            UPDATE {Qualified("financial_sync_trigger")} SET
              finished_at=CASE WHEN @retry AND claims<5 THEN NULL ELSE clock_timestamp() END,
              due_at=clock_timestamp()+interval '1 minute'*claims
            WHERE scope_key=@scope AND command_id=@id AND claims=@claim AND finished_at IS NULL
            """, ("retry", retry), ("id", trigger.CommandId), ("claim", trigger.Claim));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
