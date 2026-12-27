using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    public Task<StatementPublicationRun> PublishStatementAsync(StatementAccountScope scope, Guid runId, long expectedVersion,
        string actor, string? retryReason, CancellationToken ct) =>
        FinishStatementAsync(scope, runId, expectedVersion, actor, retryReason, failure: false, ct);

    public Task<StatementPublicationRun> FailStatementAsync(StatementAccountScope scope, Guid runId, long expectedVersion,
        string actor, string? retryReason, CancellationToken ct) =>
        FinishStatementAsync(scope, runId, expectedVersion, actor, retryReason, failure: true, ct);

    private async Task<StatementPublicationRun> FinishStatementAsync(StatementAccountScope scope, Guid runId,
        long expectedVersion, string actor, string? retryReason, bool failure, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (retryReason is not null && (string.IsNullOrWhiteSpace(retryReason) || retryReason.Length > 500))
            throw new ArgumentException("A retry requires a reason up to 500 characters.", nameof(retryReason));
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var current = await RequireStatementAccountAsync(db, tx, scope, true, ct).ConfigureAwait(false);
        var readSql = $"""
            SELECT {StatementColumns} FROM {Qualified("bank_statement_import")} i
            LEFT JOIN {Qualified("bank_statement_publication")} p USING(run_id)
            WHERE i.scope_key=@scope AND i.run_id=@run AND i.account_id=@account
              AND i.tenant_id=@tenant AND i.company_id=@company
            """;
        await using var lookup = StatementCommand(db, tx, scope, readSql + " FOR UPDATE OF i", ("run", runId));
        var retained = await ReadOneStatementAsync(lookup, ct).ConfigureAwait(false);
        // Acknowledge an identical submission after a lost COMMIT response. A stale explicit recovery
        // must refresh and must never overwrite a newer attempt.
        if (retained.Status == StatementPublicationStatus.Published && (failure || retryReason is null))
            return retained;
        if (retained.Version != expectedVersion ||
            retained.Status is not (StatementPublicationStatus.Staged or StatementPublicationStatus.Retryable) ||
            (retained.Status == StatementPublicationStatus.Retryable && retryReason is null))
            throw new InvalidOperationException("This statement has already changed. Refresh its publication status.");

        var outcome = StatementPublicationStatus.Retryable;
        string? code = "PublicationInterrupted";
        if (!failure)
        {
            var (plan, minorUnit) = await ReadStatementPlanAsync(db, tx, scope, retained, ct).ConfigureAwait(false);
            RequireStatementBank(current, plan);
            // An earlier version may have retained pence as pounds. That plan never gets a first receipt;
            // a delivery that already has one was returned above.
            var conflict = minorUnit || await HasConflictingStatementAsync(db, tx, plan, ct).ConfigureAwait(false);
            if (!conflict)
            {
                // A legacy batch may predate publication receipts. Adopt it only on exact header, line
                // membership and value agreement, reusing the same atomic insertion guard as bank feeds.
                await tx.SaveAsync("statement_projection", ct).ConfigureAwait(false);
                try
                {
                    var lines = plan.Rows.Where(r => r.Line is not null).Select(r => r.Line!).ToArray();
                    var batch = new BankStatementBatchDto(plan.BatchId, scope.AccountId, plan.StatementDate,
                        plan.BankName, lines.Length, DateTimeOffset.UtcNow, actor, plan.Revision, false);
                    await InsertBankStatementBatchAsync(db, tx, batch, lines, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
                {
                    await tx.RollbackAsync("statement_projection", ct).ConfigureAwait(false);
                    conflict = true;
                }
            }
            if (conflict)
            {
                outcome = StatementPublicationStatus.Conflict;
                code = minorUnit ? StatementSourceCurrency.MinorUnitFailure : "StatementRevisionConflict";
            }
            else
            {
                await InsertStatementReceiptAsync(db, tx, plan, runId, ct).ConfigureAwait(false);
                outcome = StatementPublicationStatus.Published;
                code = null;
            }
        }
        await using var update = StatementCommand(db, tx, scope, $"""
            UPDATE {Qualified("bank_statement_import")}
            SET status=@status,failure_code=@code,updated_at=clock_timestamp(),version=version+1
            WHERE scope_key=@scope AND run_id=@run AND version=@version
            """, ("status", outcome.ToString()), ("code", code), ("run", runId), ("version", expectedVersion));
        if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Statement publication lost its execution version.");
        await StatementEventAsync(db, tx, scope, runId, expectedVersion + 1, outcome, actor, retryReason, ct).ConfigureAwait(false);
        await using var final = StatementCommand(db, tx, scope, readSql, ("run", runId));
        var run = await ReadOneStatementAsync(final, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return run;
    }

    private async Task<(StatementPublicationPlan Plan, bool MinorUnit)> ReadStatementPlanAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        StatementAccountScope scope, StatementPublicationRun run, CancellationToken ct)
    {
        await using var cmd = StatementCommand(db, tx, scope, $"""
            SELECT normalized_plan,plan_digest,source_bytes,command_key FROM {Qualified("bank_statement_import")}
            WHERE run_id=@run AND scope_key=@scope
            """, ("run", run.RunId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new InvalidDataException("Statement evidence is missing.");
        var json = reader.GetString(0);
        var source = reader.GetFieldValue<byte[]>(2);
        if (Sha256Digest.ComputeUtf8(json) != reader.GetString(1) || Sha256Digest.Compute(source) != run.SourceDigest)
            throw new InvalidDataException("Retained statement evidence failed its digest check.");
        var plan = Decode<StatementPublicationPlan>(json);
        StatementPublicationValidation.Verify(plan);
        if (!plan.IsComplete || plan.Scope != scope || plan.CommandKey != reader.GetString(3) ||
            plan.SourceDigest != run.SourceDigest || plan.StatementDate != run.StatementDate ||
            plan.Revision != run.Revision || plan.Counts != run.Counts || plan.ProfileId != run.ProfileId ||
            plan.ProfileVersion != run.ProfileVersion || scope.Currency != run.Currency)
            throw new InvalidDataException("Statement identity or control totals changed after retention.");
        return (plan, StatementSourceCurrency.StatesMinorUnit(source, scope.Currency));
    }

    private async Task<bool> HasConflictingStatementAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        StatementPublicationPlan plan, CancellationToken ct)
    {
        await using var cmd = StatementCommand(db, tx, plan.Scope, $"""
            SELECT EXISTS (
                SELECT 1 FROM {Qualified("bank_statement_batch")} b
                WHERE b.account_id=@account AND b.statement_date=@date AND b.statement_revision=@revision
                  AND NOT b.transaction_feed AND b.batch_id<>@batch
            ) OR EXISTS (
                SELECT 1 FROM {Qualified("bank_statement_publication")}
                WHERE batch_id=@batch OR (account_id=@account AND statement_date=@date AND statement_revision=@revision)
            )
            """, ("date", plan.StatementDate), ("revision", plan.Revision), ("batch", plan.BatchId));
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private async Task InsertStatementReceiptAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        StatementPublicationPlan plan, Guid runId, CancellationToken ct)
    {
        var receipt = Guid.NewGuid();
        await using var cmd = StatementCommand(db, tx, plan.Scope, $"""
            INSERT INTO {Qualified("bank_statement_publication")}
                (receipt_id,run_id,batch_id,account_id,statement_date,statement_revision,currency,replaces_batch_id,closing_balance)
            SELECT @receipt,@run,@batch,@account,@date,@revision,@currency,
                (SELECT batch_id FROM {Qualified("bank_statement_batch")}
                 WHERE account_id=@account AND statement_date=@date AND NOT transaction_feed AND statement_revision<@revision
                 ORDER BY statement_revision DESC,batch_id LIMIT 1),@closing;

            -- Corrections may remove transactions or change booking dates. Revisit both sides of the revision.
            INSERT INTO {Qualified("financial_activity_impact")}
                (tenant_id,company_id,scope_key,account_id,currency,source_kind,receipt_id,source_version,affected_date,evidence)
            SELECT @tenant,@company,@scope,@account,@currency,'Statement',@receipt,@revision,d.affected,
                jsonb_build_object('batchId',@batch::uuid,'runId',@run::uuid,'revision',@revision::integer,
                                   'sourceDigest',@digest::text)
            FROM (
                SELECT @date::date AS affected
                UNION
                SELECT l.statement_date FROM {Qualified("bank_statement_line")} l
                JOIN {Qualified("bank_statement_batch")} b USING(batch_id,account_id)
                WHERE b.account_id=@account AND b.statement_date=@date AND NOT b.transaction_feed
            ) d
            """, ("receipt", receipt), ("run", runId), ("batch", plan.BatchId), ("date", plan.StatementDate),
            ("revision", plan.Revision), ("closing", plan.ClosingBalance), ("digest", plan.SourceDigest));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
