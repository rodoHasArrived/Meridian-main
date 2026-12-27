using Meridian.Contracts.Integrations;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public partial interface IFinancialSyncStore
{
    Task<FinancialSyncRun> AssessAsync(FinancialSyncLease lease, FinancialImportPlan plan, CancellationToken ct);
    Task<IReadOnlySet<int>> ExclusionsAsync(FinancialSyncLease lease, CancellationToken ct);
    Task<FinancialSyncRun> DecideAsync(FinancialMonitorScope access, Guid runId, long version, FinancialReviewDecision decision, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore
{
    public async Task<FinancialSyncRun> AssessAsync(FinancialSyncLease lease, FinancialImportPlan plan, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        RequireFinancialScope(scope);
        var blocking = plan.Issues.Any(e => e.Blocking);
        if (!plan.Counts.Balanced || plan.Issues.Count(e => e.Blocking) != plan.Counts.Quarantined ||
            plan.Controls.Count != lease.Request.Accounts.Count ||
            plan.Controls.Any(c => !lease.Request.Accounts.Any(a => a.AccountId == c.AccountId && a.Currency == c.Currency)))
            throw new InvalidDataException("The financial plan is incomplete.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        if (!run.RetrievalComplete || run.Status != FinancialSyncStatus.Validating)
            throw LostLease();
        await using var cmd = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_sync_evaluation")}(run_id,version,attempt,plan)
              VALUES (@run,@version,@attempt,@plan::jsonb);
            INSERT INTO {Qualified("financial_import_exception")}(issue_id,run_id,version,evidence)
              SELECT (issue->>'issueId')::uuid,@run,@version,issue
              FROM jsonb_array_elements(@plan::jsonb->'issues') issue;
            INSERT INTO {Qualified("financial_sync_control_total")}(run_id,version,account_id,currency,evidence)
              SELECT @run,@version,(c->>'accountId')::uuid,c->>'currency',c
              FROM jsonb_array_elements(@plan::jsonb->'controls') c;
            UPDATE {Qualified("financial_sync_run")} SET status=@status,counts=@plan::jsonb->'counts',
              verification=@verification,version=@version,updated_at=clock_timestamp()
              WHERE run_id=@run AND scope_key=@scope AND @received=(SELECT sum(received)
                FROM {Qualified("financial_sync_page")} WHERE run_id=@run AND attempt=@attempt)
              RETURNING {RunFields}
            """, ("run", run.RunId), ("version", run.Version + 1), ("attempt", lease.Attempt), ("plan", Evidence(plan)),
            ("status", blocking ? "NeedsReview" : "Publishing"), ("verification", plan.Verification.ToString()),
            ("received", plan.Counts.Received));
        FinancialSyncRun assessed;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("Received counts do not match the selected attempt.");
            assessed = ReadRun(scope, reader);
        }
        if (blocking)
            await ReleaseAsync(db, tx, lease, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return assessed;
    }

    public async Task<IReadOnlySet<int>> ExclusionsAsync(FinancialSyncLease lease, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            SELECT (e.evidence->>'sourceOrdinal')::int FROM {Qualified("financial_import_exception_decision")} d
            JOIN {Qualified("financial_import_exception")} e USING(issue_id)
            JOIN {Qualified("financial_sync_evaluation")} v ON v.run_id=e.run_id AND v.version=e.version
            JOIN {Qualified("financial_sync_run")} r ON r.run_id=e.run_id
            WHERE r.scope_key=@scope AND r.run_id=@run AND v.attempt=@attempt AND d.decision->>'action'='Exclude'
            """, ("run", lease.RunId), ("attempt", lease.Attempt));
        var exclusions = new HashSet<int>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            exclusions.Add(reader.GetInt32(0));
        return exclusions;
    }

    public async Task<FinancialSyncRun> DecideAsync(FinancialMonitorScope access, Guid runId, long version,
        FinancialReviewDecision decision, CancellationToken ct)
    {
        var scope = access.Scope;
        RequireFinancialScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(decision.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(decision.Reason);
        if (decision.Reason.Length > 500 || decision.Reason.Any(char.IsControl))
            throw new ArgumentException("Use a short, single-line review reason.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        await using var read = SyncCommand(db, tx, scope, $"""
            SELECT {RunFields} FROM {Qualified("financial_sync_run")} WHERE scope_key=@scope AND run_id=@run FOR UPDATE
            """, ("run", runId));
        FinancialSyncRun run;
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException();
            run = ReadRun(scope, reader);
        }
        await using var issue = SyncCommand(db, tx, scope, $"""
            SELECT e.evidence::text,d.decision::text,e.version=(SELECT max(version)
              FROM {Qualified("financial_sync_evaluation")} WHERE run_id=@run)
            FROM {Qualified("financial_import_exception")} e
            LEFT JOIN {Qualified("financial_import_exception_decision")} d USING(issue_id)
            WHERE e.run_id=@run AND e.issue_id=@issue
            """, ("run", runId), ("issue", decision.IssueId));
        await using (var reader = await issue.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException();
            if (!reader.IsDBNull(1))
            {
                var original = Decode<FinancialReviewDecision>(reader.GetString(1));
                if (original == decision with { DecidedAt = original.DecidedAt })
                    return run;
                throw new InvalidOperationException("This issue already has a review decision.");
            }
            var evidence = Decode<FinancialImportIssue>(reader.GetString(0));
            if (version != run.Version || !reader.GetBoolean(2))
                throw new InvalidOperationException("The review evidence changed. Refresh before deciding.");
            var permitted = decision.Action switch
            {
                FinancialReviewAction.AcknowledgeVariance => run.Status == FinancialSyncStatus.Completed && evidence.Code == "balance-variance",
                FinancialReviewAction.Revalidate => run.Status == FinancialSyncStatus.NeedsReview && evidence.Blocking,
                // No observed cash amount can be waived. Unknown removal of an absent source requires an explicit disposition.
                FinancialReviewAction.Exclude => run.Status == FinancialSyncStatus.NeedsReview && evidence.Code == "unknown-removal",
                _ => false
            };
            if (!permitted)
                throw new InvalidOperationException("The selected action is unavailable for this issue.");
        }
        await using var save = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_import_exception_decision")}(issue_id,decision) VALUES (@issue,@decision::jsonb);
            UPDATE {Qualified("financial_sync_run")} SET updated_at=clock_timestamp(),version=version+1
              WHERE scope_key=@scope AND run_id=@run RETURNING {RunFields}
            """, ("issue", decision.IssueId), ("decision", Evidence(decision)), ("run", runId));
        await using (var reader = await save.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            run = ReadRun(scope, reader);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return run;
    }
}
