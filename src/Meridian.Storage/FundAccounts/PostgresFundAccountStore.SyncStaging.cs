using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    // Fixed lock order across claim, staging, publication and failure. No provider I/O under these locks.
    private async Task<FinancialSyncRun> LockWorkerAsync(NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncLease lease, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        var checkpoint = await LockCheckpointAsync(db, tx, scope, ct).ConfigureAwait(false);
        if (checkpoint != lease.Checkpoint)
            throw LostLease();
        await using var cmd = SyncCommand(db, tx, scope, $"""
            UPDATE {Qualified("financial_sync_lease")} SET expires_at=clock_timestamp()+@duration
              WHERE scope_key=@scope AND run_id=@run AND worker_id=@owner AND fence=@fence AND expires_at>clock_timestamp()
              RETURNING fence
            """, ("run", lease.RunId), ("owner", lease.WorkerId), ("fence", lease.Fence), ("duration", SyncLeaseDuration));
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long)
            throw LostLease();
        await using var current = SyncCommand(db, tx, scope, $"""
            SELECT {RunFields} FROM {Qualified("financial_sync_run")} WHERE scope_key=@scope AND run_id=@run
              AND attempt=@attempt AND request=@request::jsonb FOR UPDATE
            """, ("run", lease.RunId), ("attempt", lease.Attempt), ("request", Evidence(lease.Request)));
        await using var reader = await current.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRun(scope, reader) : throw LostLease();
    }

    private static InvalidOperationException LostLease() => new("The financial synchronization lease is stale.");

    private async Task ReleaseAsync(NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncLease lease, CancellationToken ct)
    {
        await using var cmd = SyncCommand(db, tx, lease.Request.Scope, $"""
            UPDATE {Qualified("financial_sync_lease")} SET expires_at=clock_timestamp()
            WHERE scope_key=@scope AND worker_id=@owner AND fence=@fence AND expires_at>clock_timestamp()
            """, ("owner", lease.WorkerId), ("fence", lease.Fence));
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw LostLease();
    }

    public async Task RenewAsync(FinancialSyncLease lease, CancellationToken ct)
    {
        RequireFinancialScope(lease.Request.Scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<FinancialSyncLease> RestartAsync(FinancialSyncLease lease, CancellationToken ct)
    {
        RequireFinancialScope(lease.Request.Scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var active = await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        if (active.Status != FinancialSyncStatus.Fetching)
            throw LostLease();
        await using var cmd = SyncCommand(db, tx, lease.Request.Scope, $"""
            UPDATE {Qualified("financial_sync_attempt")} SET outcome='Superseded' WHERE run_id=@run AND attempt=@attempt;
            UPDATE {Qualified("financial_sync_run")} SET attempt=attempt+1,page_count=0,updated_at=clock_timestamp(),
                version=version+1 WHERE scope_key=@scope AND run_id=@run
            """, ("run", lease.RunId), ("attempt", lease.Attempt));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var next = lease with { Attempt = lease.Attempt + 1 };
        await AddAttemptAsync(db, tx, next, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    public async Task StageAsync(FinancialSyncLease lease, FinancialSyncPage page, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        RequireFinancialScope(scope);
        var meta = page.Evidence;
        if (meta.Attempt != lease.Attempt || meta.Received != page.Records.Count || meta.Ordinal < 1 ||
            string.IsNullOrWhiteSpace(page.NextCursor) || !Sha256Digest.IsCanonical(meta.Digest) || !page.MatchesDigest())
            throw new InvalidDataException("Page evidence does not match its attempt.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        if (meta.Ordinal <= run.PageCount)
        {
            await using var prior = SyncCommand(db, tx, scope, $"""
                SELECT digest,next_cursor FROM {Qualified("financial_sync_page")}
                WHERE run_id=@run AND attempt=@attempt AND ordinal=@ordinal
                """, ("run", lease.RunId), ("attempt", lease.Attempt), ("ordinal", meta.Ordinal));
            await using var reader = await prior.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetString(0) == meta.Digest &&
                Cursors.Unprotect(scope.Key, (byte[])reader[1]) == page.NextCursor)
                return;
            throw new InvalidOperationException("A staged page cannot be replaced.");
        }
        if (run.Status != FinancialSyncStatus.Fetching || meta.Ordinal != run.PageCount + 1)
            throw new InvalidOperationException("Page is out of sequence or the retrieval already ended.");
        await using var cmd = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_sync_page")}(run_id,attempt,ordinal,request_id,received,has_more,digest,next_cursor)
              VALUES (@run,@attempt,@ordinal,@request,@received,@more,@digest,@cursor);
            INSERT INTO {Qualified("financial_sync_staged_record")}(run_id,attempt,page,ordinal,evidence)
              SELECT @run,@attempt,@ordinal,i,value FROM jsonb_array_elements(@records::jsonb) WITH ORDINALITY r(value,i);
            UPDATE {Qualified("financial_sync_run")} SET page_count=@ordinal,retrieval_complete=NOT @more,
              updated_at=clock_timestamp(),version=version+1,status=CASE WHEN @more THEN 'Fetching' ELSE 'Staged' END
              WHERE scope_key=@scope AND run_id=@run;
            UPDATE {Qualified("financial_sync_attempt")} SET outcome='Retrieved'
              WHERE run_id=@run AND attempt=@attempt AND NOT @more
            """, ("run", lease.RunId), ("attempt", lease.Attempt), ("ordinal", meta.Ordinal), ("request", meta.RequestId),
            ("received", meta.Received), ("more", meta.HasMore), ("digest", meta.Digest),
            ("cursor", Cursors.Protect(scope.Key, page.NextCursor)), ("records", Evidence(page.Records)));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FinancialSyncPage>> ReadStagedAsync(FinancialSyncLease lease, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        if (!run.RetrievalComplete || run.Status is not (FinancialSyncStatus.Staged or FinancialSyncStatus.Validating))
            throw new InvalidOperationException("Only a complete retrieval can enter validation.");
        var pages = new List<FinancialSyncPage>();
        await using var cmd = SyncCommand(db, tx, scope, $"""
            UPDATE {Qualified("financial_sync_run")} SET status='Validating',version=version+1,updated_at=clock_timestamp()
              WHERE scope_key=@scope AND run_id=@run;
            SELECT p.ordinal,p.request_id,p.received,p.has_more,p.digest,p.next_cursor,
                COALESCE((SELECT jsonb_agg(r.evidence ORDER BY r.ordinal)
                  FROM {Qualified("financial_sync_staged_record")} r
                  WHERE (r.run_id,r.attempt,r.page)=(p.run_id,p.attempt,p.ordinal)),'[]')::text
            FROM {Qualified("financial_sync_page")} p WHERE run_id=@run AND attempt=@attempt ORDER BY p.ordinal
            """, ("run", lease.RunId), ("attempt", lease.Attempt));
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var meta = new FinancialSyncPageEvidence(lease.Attempt, reader.GetInt32(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2), reader.GetBoolean(3), reader.GetString(4));
                var observations = Decode<FinancialObservation[]>(reader.GetString(6));
                if (meta.Received != observations.Length || meta.Ordinal != pages.Count + 1 || meta.HasMore != (meta.Ordinal < run.PageCount))
                    throw new InvalidDataException("Staged evidence is incomplete.");
                var page = new FinancialSyncPage(meta, observations, Cursors.Unprotect(scope.Key, (byte[])reader[5]));
                if (!page.MatchesDigest())
                    throw new InvalidDataException("Staged page evidence changed.");
                pages.Add(page);
            }
        }
        if (pages.Count != run.PageCount || pages.Count == 0)
            throw new InvalidDataException("Missing staged pages.");
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return pages;
    }

    public async Task<FinancialSyncRun> FailAsync(FinancialSyncLease lease, FinancialSyncStatus status, string code, CancellationToken ct)
    {
        var scope = lease.Request.Scope;
        RequireFinancialScope(scope);
        if (status is not (FinancialSyncStatus.Retryable or FinancialSyncStatus.Cancelled or FinancialSyncStatus.Blocked) ||
            code.Length is 0 or > 64 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("Expected a safe failure category.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var current = await LockWorkerAsync(db, tx, lease, ct).ConfigureAwait(false);
        if (!FinancialSyncLifecycle.Allows(current.Status, status))
            throw LostLease();
        await using var cmd = SyncCommand(db, tx, scope, $"""
            UPDATE {Qualified("financial_sync_attempt")} SET outcome=@code WHERE run_id=@run AND attempt=@attempt;
            UPDATE {Qualified("financial_sync_run")} SET status=@status,failure_code=@code,updated_at=clock_timestamp(),
              version=version+1 WHERE scope_key=@scope AND run_id=@run RETURNING {RunFields}
            """, ("run", lease.RunId), ("attempt", lease.Attempt), ("code", code), ("status", status.ToString()));
        FinancialSyncRun failed;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            failed = ReadRun(scope, reader);
        }
        await ReleaseAsync(db, tx, lease, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return failed;
    }
}
