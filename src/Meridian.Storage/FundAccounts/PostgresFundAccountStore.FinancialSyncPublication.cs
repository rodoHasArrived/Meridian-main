using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed record FinancialFeedDelivery(BankStatementBatchDto Batch, IReadOnlyList<BankStatementLineDto> Lines);

public sealed record FinancialStatementAnchor(Guid BatchId, DateOnly Date, decimal Balance);

public partial interface IFinancialSyncStore
{
    Task<IReadOnlyList<FinancialStatementAnchor>> StatementAnchorsAsync(FinancialSyncScope scope, FinancialAccountBinding account, CancellationToken ct);
    Task VerifyAccountsAsync(FinancialSyncRequest request, CancellationToken ct);
    Task<FinancialSyncRun> PublishAsync(FinancialSyncLease lease, FinancialImportPlan plan,
        IReadOnlyList<FinancialFeedDelivery> deliveries, IReadOnlyList<AccountBalanceSnapshotDto> balances, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore
{
    public async Task<IReadOnlyList<FinancialStatementAnchor>> StatementAnchorsAsync(FinancialSyncScope scope,
        FinancialAccountBinding account, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await RequireAccountOwnerAsync(db, null, account.AccountId, ct).ConfigureAwait(false);
        return await ReadAnchorsAsync(db, null, scope, account, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<FinancialStatementAnchor>> ReadAnchorsAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        FinancialSyncScope scope, FinancialAccountBinding account, CancellationToken ct)
    {
        // Rank whole statements before looking at individual lines. Never substitute an earlier
        // running balance, lower revision, older date or feed row for a missing terminal balance.
        await using var cmd = SyncCommand(db, tx, scope, $"""
            WITH ranked AS (
              SELECT batch_id,statement_date,line_count,
                dense_rank() OVER (ORDER BY statement_date DESC) AS recency,
                rank() OVER (PARTITION BY statement_date ORDER BY statement_revision DESC) AS authority,
                count(*) OVER (PARTITION BY statement_date,statement_revision) AS contenders
              FROM {Qualified("bank_statement_batch")} WHERE account_id=@account AND NOT transaction_feed
            )
            SELECT b.batch_id,b.statement_date,(array_agg(l.running_balance ORDER BY l.line_sequence DESC))[1]
            FROM ranked b JOIN {Qualified("bank_statement_line")} l ON l.batch_id=b.batch_id AND l.account_id=@account
            WHERE b.recency<=2 AND b.authority=1 AND b.contenders=1
            GROUP BY b.batch_id,b.statement_date,b.line_count
            HAVING count(*)=b.line_count AND count(DISTINCT l.line_sequence)=b.line_count
              AND min(l.line_sequence)>0 AND bool_and(l.currency=@currency)
            ORDER BY b.statement_date DESC
            """, ("account", account.AccountId), ("currency", account.Currency));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<FinancialStatementAnchor>(2);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            if (!reader.IsDBNull(2))
                result.Add(new(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1), reader.GetDecimal(2)));
        return result;
    }

    public async Task VerifyAccountsAsync(FinancialSyncRequest request, CancellationToken ct)
    {
        RequireFinancialScope(request.Scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockFinancialAccountsAsync(db, tx, request, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task LockFinancialAccountsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialSyncRequest request, CancellationToken ct)
    {
        if (request.Accounts.Count == 0 || request.Accounts.Select(a => a.AccountId).Distinct().Count() != request.Accounts.Count)
            throw new InvalidDataException("A financial stream requires unique account bindings.");
        foreach (var account in request.Accounts.OrderBy(a => a.AccountId))
        {
            // Match the advisory lock used by ordinary feed ingestion. Never rely on optional legacy tenant admission.
            await using var cmd = SyncCommand(db, tx, request.Scope, $"""
                SELECT pg_advisory_xact_lock(hashtextextended(@lock,0));
                SELECT account_id FROM {Qualified("account_definition")}
                WHERE tenant_id=@tenant AND account_id=@id AND entity_id=@entity AND base_currency=@currency
                  AND is_active AND account_type='Bank' AND operational_status='Active' FOR SHARE
                """, ("lock", $"{_options.Schema}|bank-feed|{account.AccountId:N}"), ("tenant", request.Scope.TenantId),
                ("id", account.AccountId), ("entity", account.EntityId), ("currency", account.Currency));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.NextResultAsync(ct).ConfigureAwait(false) || !await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("The bank account is unavailable in this financial scope.");
        }
    }

    public async Task<FinancialSyncRun> PublishAsync(FinancialSyncLease lease, FinancialImportPlan plan,
        IReadOnlyList<FinancialFeedDelivery> deliveries, IReadOnlyList<AccountBalanceSnapshotDto> balances, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        RequireFinancialScope(scope);
        var previous = await FindAsync(scope, lease.RunId, ct).ConfigureAwait(false);
        if (previous?.Status == FinancialSyncStatus.Completed)
            return previous;
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        if (run.Status != FinancialSyncStatus.Publishing || !run.RetrievalComplete || !plan.Counts.Balanced ||
            plan.Counts.Quarantined != 0 || plan.Issues.Any(i => i.Blocking))
            throw new InvalidOperationException("Only approved, complete evidence can publish.");

        await using var approved = SyncCommand(db, tx, scope, $"""
            SELECT p.next_cursor FROM {Qualified("financial_sync_evaluation")} v
            JOIN {Qualified("financial_sync_page")} p USING(run_id,attempt)
            WHERE v.run_id=@run AND v.version=@version AND v.attempt=@attempt AND v.plan=@plan::jsonb
              AND p.ordinal=@last AND NOT p.has_more
            """, ("run", run.RunId), ("version", run.Version), ("attempt", run.Attempt), ("plan", Evidence(plan)), ("last", run.PageCount));
        if (await approved.ExecuteScalarAsync(ct).ConfigureAwait(false) is not byte[] cursor)
            throw new InvalidOperationException("The reviewed plan or terminal page changed.");

        CheckProjection(lease, plan, deliveries, balances);
        await LockFinancialAccountsAsync(db, tx, lease.Request, ct).ConfigureAwait(false);
        foreach (var control in plan.Controls.Where(c => c.Verification != FinancialVerification.Unavailable))
        {
            var target = lease.Request.Accounts.Single(a => a.AccountId == control.AccountId);
            var anchors = await ReadAnchorsAsync(db, tx, scope, target, ct).ConfigureAwait(false);
            if (anchors is not [var closing, var opening] || closing.BatchId != control.ClosingBatchId ||
                opening.BatchId != control.OpeningBatchId || closing.Balance != control.ObservedClosing ||
                opening.Balance != control.Opening || opening.Date.AddDays(1) != control.From || closing.Date != control.Through)
                throw new InvalidOperationException("Statement evidence changed before publication.");
        }
        await AppendRevisionsAsync(db, tx, scope, run.RunId, plan.Revisions, ct).ConfigureAwait(false);
        foreach (var delivery in deliveries.OrderBy(d => d.Batch.AccountId))
            await InsertBankStatementBatchAsync(db, tx, delivery.Batch, delivery.Lines, ct).ConfigureAwait(false);
        foreach (var balance in balances)
            await InsertBalanceSnapshotAsync(db, tx, balance, ct).ConfigureAwait(false);

        var receipt = Guid.NewGuid();
        var nextVersion = lease.Checkpoint.Version + 1;
        await using var record = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_sync_receipt")}(receipt_id,scope_key,run_id,checkpoint_version,evidence)
            VALUES (@receipt,@scope,@run,@version,@evidence::jsonb)
            """, ("receipt", receipt), ("run", run.RunId), ("version", nextVersion),
            ("evidence", Evidence(new
            {
                run.Attempt,
                run.Version,
                plan.Counts,
                plan.Verification,
                Batches = deliveries.Select(d => d.Batch.BatchId),
                Balances = balances.Select(b => b.SnapshotId)
            })));
        await record.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        foreach (var target in lease.Request.Accounts)
        {
            var revisions = plan.Revisions.Where(r => r.AccountId == target.AccountId).ToArray();
            var affected = revisions.SelectMany(r => new[] { r.PreviousDate, r.Observation.BookingDate })
                .OfType<DateOnly>().Concat(balances.Where(b => b.AccountId == target.AccountId).Select(b => b.AsOfDate))
                .Distinct().Order().ToArray();
            if (affected.Length == 0 && revisions.Length == 0)
                continue;
            var message = new
            {
                Event = "FinancialActivityChanged",
                RunId = run.RunId,
                ReceiptId = receipt,
                target.AccountId,
                target.Currency,
                AffectedDates = affected,
                ReconciliationReviewRequired = true,
                Changes = revisions.Select(r => new { r.LineId, r.Revision, r.Observation.Operation })
            };
            await using var notify = SyncCommand(db, tx, scope, $"""
                INSERT INTO {Qualified("financial_sync_outbox")}(receipt_id,account_id,currency,event)
                VALUES (@receipt,@id,@currency,@message::jsonb)
                """, ("receipt", receipt), ("id", target.AccountId), ("currency", target.Currency), ("message", Evidence(message)));
            await notify.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var advance = SyncCommand(db, tx, scope, $"""
            UPDATE {Qualified("financial_sync_checkpoint")} SET version=version+1,cursor=@cursor,
              last_run_id=@run,last_success_at=clock_timestamp() WHERE scope_key=@scope AND version=@version
            """, ("cursor", cursor), ("run", run.RunId), ("version", lease.Checkpoint.Version));
        if (await advance.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw LostLease();
        await using var complete = SyncCommand(db, tx, scope, $"""
            UPDATE {Qualified("financial_sync_run")} SET receipt_id=@receipt, status='Completed', version=version+1,
              updated_at=clock_timestamp() WHERE scope_key=@scope AND run_id=@run RETURNING {RunFields}
            """, ("receipt", receipt), ("run", run.RunId));
        FinancialSyncRun result;
        await using (var reader = await complete.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            result = ReadRun(scope, reader);
        }
        await ReleaseAsync(db, tx, lease, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private static void CheckProjection(FinancialSyncLease lease, FinancialImportPlan plan,
        IReadOnlyList<FinancialFeedDelivery> deliveries, IReadOnlyList<AccountBalanceSnapshotDto> balances)
    {
        var targets = lease.Request.Accounts.ToDictionary(a => a.AccountId);
        var final = plan.Revisions.GroupBy(r => r.SourceKey).Select(g => g.MaxBy(r => r.Revision)!).ToArray();
        var posted = final.Where(r => r.Observation.IsPosted).ToDictionary(r => r.LineId);
        var removed = final.Where(r => !r.Observation.IsPosted &&
            (r.Revision > 1 || r.Observation.Operation is FinancialOperation.Removed or FinancialOperation.Superseded))
            .ToDictionary(r => r.LineId);
        if (plan.Revisions.Any(r => !targets.TryGetValue(r.AccountId, out var a) || a.ExternalAccountId != r.Observation.ExternalAccountId) ||
            deliveries.Select(d => d.Batch.AccountId).Distinct().Count() != deliveries.Count ||
            balances.Select(b => b.AccountId).Distinct().Count() != balances.Count ||
            balances.Any(b => !targets.TryGetValue(b.AccountId, out var a) || b.Currency != a.Currency ||
                b.ExternalReference != a.ExternalAccountId || !BankStatementLineDto.CanRetainAmount(b.CashBalance)))
            throw new InvalidDataException("The publication does not match the financial account scope.");
        foreach (var (batch, lines) in deliveries)
        {
            if (batch.BankName != "Plaid" || batch.IsTransactionFeed != true || batch.FeedDelivery is null ||
                batch.LineCount != lines.Count || !targets.ContainsKey(batch.AccountId) || batch.LoadedBy != lease.Request.Actor)
                throw new InvalidDataException("Invalid feed delivery.");
            foreach (var line in lines)
            {
                if (!posted.Remove(line.LineId, out var revision) || line.AccountId != revision.AccountId ||
                    batch.AccountId != line.AccountId || batch.BatchId != line.BatchId || line.ClosingBalance is not null ||
                    line.TransactionDate != revision.Observation.BookingDate || line.ValueDate != line.TransactionDate ||
                    line.Amount != -revision.Observation.ProviderAmount || line.Currency != revision.Observation.Currency ||
                    line.Reference != revision.Observation.TransactionId || line.Currency != targets[line.AccountId].Currency)
                    throw new InvalidDataException("A posted financial line differs from its evidence.");
            }
            foreach (var id in batch.FeedDelivery.RemovedLineIds)
                if (!removed.Remove(id, out var revision) || revision.AccountId != batch.AccountId)
                    throw new InvalidDataException("Unexpected feed removal.");
        }
        if (posted.Count != 0 || removed.Count != 0)
            throw new InvalidDataException("Financial activity is missing from the publication.");
    }
}
