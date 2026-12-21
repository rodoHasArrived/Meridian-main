using System.Text.Json;
using Meridian.Contracts.Integrations;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    private readonly IFinancialCursorProtector? _cursorProtector;
    private IFinancialCursorProtector Cursors => _cursorProtector ??
        throw new InvalidOperationException("A durable financial cursor key ring is required.");

    private static readonly TimeSpan SyncLeaseDuration = TimeSpan.FromMinutes(2);

    private void RequireFinancialScope(FinancialSyncScope scope)
    {
        _ = scope.Key;
        if (ResolveCallerTenant() != scope.TenantId)
            throw new UnauthorizedAccessException("The financial stream is outside the caller's scope.");
    }

    private static NpgsqlCommand SyncCommand(NpgsqlConnection connection, NpgsqlTransaction? tx,
        FinancialSyncScope scope, string sql, params (string Name, object? Value)[] args)
    {
        var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("scope", scope.Key);
        foreach (var (name, value) in args)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string Evidence<T>(T value) => JsonSerializer.Serialize(value, JsonOpts);
    private static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOpts) ??
        throw new InvalidDataException("Financial evidence is incomplete.");

    private const string RunFields = """
        run_id, status, started_at, updated_at, attempt, page_count, retrieval_complete,
        receipt_id, failure_code, counts::text, verification, version
        """;

    private static FinancialSyncRun ReadRun(FinancialSyncScope scope, NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), scope.ItemId, scope.ConnectionId, scope.Environment, scope.Stream,
            Enum.Parse<FinancialSyncStatus>(reader.GetString(1)), reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.IsDBNull(8) ? null : reader.GetString(8),
            Decode<FinancialImportCounts>(reader.GetString(9)), Enum.Parse<FinancialVerification>(reader.GetString(10)), reader.GetInt64(11));

    public async Task<FinancialSyncRun?> FindAsync(FinancialSyncScope scope, Guid runId, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = SyncCommand(db, null, scope, $"""
            SELECT {RunFields} FROM {Qualified("financial_sync_run")} WHERE scope_key=@scope AND run_id=@run
            """, ("run", runId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRun(scope, reader) : null;
    }

    public async Task<IReadOnlyList<FinancialSyncRun>> ListAsync(FinancialMonitorScope access, int offset, int limit, CancellationToken ct)
    {
        RequireFinancialScope(access.Scope);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await CheckFinancialAccessAsync(db, tx, access, ct).ConfigureAwait(false);
        var scope = access.Scope;
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT {RunFields} FROM {Qualified("financial_sync_run")} WHERE scope_key=@scope
            ORDER BY started_at DESC, run_id DESC LIMIT @take OFFSET @skip
            """, ("take", Math.Clamp(limit, 1, 100)), ("skip", offset));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<FinancialSyncRun>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(ReadRun(scope, reader));
        return result;
    }

    private async Task<FinancialSyncCheckpoint> LockCheckpointAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        FinancialSyncScope scope, CancellationToken ct)
    {
        RequireFinancialScope(scope);
        await using var cmd = SyncCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("financial_sync_checkpoint")}(scope_key, tenant_id, company_id, scope)
            VALUES (@scope,@tenant,@company,@payload::jsonb) ON CONFLICT DO NOTHING;
            SELECT version, cursor FROM {Qualified("financial_sync_checkpoint")}
            WHERE scope_key=@scope AND tenant_id=@tenant AND company_id=@company FOR UPDATE
            """, ("tenant", scope.TenantId), ("company", scope.CompanyId), ("payload", Evidence(scope)));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("The retained checkpoint belongs to another scope.");
        return new(reader.GetInt64(0), reader.IsDBNull(1) ? null : Cursors.Unprotect(scope.Key, (byte[])reader[1]));
    }

    public async Task<FinancialSyncClaim> BeginAsync(FinancialSyncRequest request, FinancialRecovery? recovery, CancellationToken ct)
    {
        var scope = request.Scope;
        RequireFinancialScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.BindingVersion);
        if (request.CommandId == Guid.Empty)
            throw new ArgumentException("A command ID is required.");
        _ = Cursors;
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var checkpoint = await LockCheckpointAsync(db, tx, scope, ct).ConfigureAwait(false);
        await ExtendFinancialAccessAsync(db, tx, request, ct).ConfigureAwait(false);
        var runs = Qualified("financial_sync_run");
        var leases = Qualified("financial_sync_lease");
        var attempts = Qualified("financial_sync_attempt");
        var worker = Guid.NewGuid();
        var id = recovery?.RunId ?? Guid.NewGuid();
        var revalidate = recovery?.Revalidate == true;
        var refetch = recovery?.RefetchReason is not null;
        if (refetch && (revalidate || string.IsNullOrWhiteSpace(recovery!.RefetchReason) ||
            recovery.RefetchReason.Length > 500 || recovery.RefetchReason.Any(char.IsControl)))
            throw new ArgumentException("A short, single-line reason is required to fetch corrected evidence.");
        var lookup = recovery is null ? "command_id=@id" : "run_id=@id";
        FinancialSyncRun? existing = null;
        await using (var find = SyncCommand(db, tx, scope, $"""
            SELECT {RunFields}, request::text FROM {runs} WHERE scope_key=@scope AND {lookup} FOR UPDATE
            """, ("id", recovery?.RunId ?? request.CommandId)))
        await using (var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existing = ReadRun(scope, reader);
                var original = Decode<FinancialSyncRequest>(reader.GetString(12));
                if (recovery is null)
                {
                    if (original.Fingerprint != request.Fingerprint)
                        throw new InvalidOperationException("Command ID belongs to a different synchronization request.");
                    return new(existing, null);
                }
                if (existing.Version != recovery.ExpectedVersion || existing.Status == FinancialSyncStatus.Completed ||
                    (refetch || revalidate) != (existing.Status == FinancialSyncStatus.NeedsReview))
                    throw new InvalidOperationException("This recovery action is stale or unavailable.");
                request = request with { CommandId = original.CommandId, Fingerprint = original.Fingerprint };
            }
            else if (recovery is not null)
                throw new UnauthorizedAccessException("Unknown financial run.");
        }

        // The checkpoint lock serializes every claimant. Review holds the entire item, even across commands.
        await using (var check = SyncCommand(db, tx, scope, $"""
            SELECT EXISTS(SELECT FROM {leases} WHERE scope_key=@scope AND expires_at>clock_timestamp())
                OR EXISTS(SELECT FROM {runs} WHERE scope_key=@scope AND status='NeedsReview' AND run_id<>@id)
            """, ("id", id)))
            if ((bool)(await check.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
                throw new InvalidOperationException("The stream is busy or awaiting review.");

        await using (var expire = SyncCommand(db, tx, scope, $"""
            UPDATE {attempts} a SET outcome='Interrupted' FROM {runs} r WHERE r.scope_key=@scope
              AND r.run_id=a.run_id AND a.attempt=r.attempt AND a.outcome IS NULL;
            UPDATE {runs} SET status='Retryable',failure_code='lease-expired',version=version+1,updated_at=clock_timestamp()
              WHERE scope_key=@scope AND status IN ('Fetching','Staged','Validating','Publishing');
            """))
            await expire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var number = (existing?.Attempt ?? 0) + (revalidate ? 0 : 1);
        FinancialSyncRun run;
        var sql = existing is null
            ? $"""
              INSERT INTO {runs}(scope_key,run_id,command_id,request,status,attempt)
              VALUES (@scope,@id,@command,@request::jsonb,'Fetching',@attempt)
              """
            : $"""
              UPDATE {runs} SET request=@request::jsonb,status=@status,attempt=@attempt,
                 page_count=CASE WHEN @reuse THEN page_count ELSE 0 END, retrieval_complete=@reuse,
                 counts=jsonb_build_object(),verification='Unavailable',stream_response=NULL,
                 version=version+1,updated_at=clock_timestamp(),failure_code=NULL
              WHERE scope_key=@scope AND run_id=@id
              """;
        await using (var claim = SyncCommand(db, tx, scope, sql + " RETURNING " + RunFields,
            ("command", request.CommandId), ("id", id), ("request", Evidence(request)), ("attempt", number),
            ("status", revalidate ? "Validating" : "Fetching"), ("reuse", revalidate)))
        await using (var reader = await claim.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            run = ReadRun(scope, reader);
        }
        await using var take = SyncCommand(db, tx, scope, $"""
            INSERT INTO {leases} AS l(scope_key,run_id,worker_id,fence,expires_at)
            VALUES (@scope,@id,@worker,1,clock_timestamp()+@duration)
            ON CONFLICT(scope_key) DO UPDATE SET worker_id=@worker,run_id=@id,fence=l.fence+1,
              expires_at=clock_timestamp()+@duration RETURNING fence
            """, ("id", id), ("worker", worker), ("duration", SyncLeaseDuration));
        var fence = (long)(await take.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        var lease = new FinancialSyncLease(request, id, worker, fence, number, checkpoint);
        if (existing is not null)
        {
            await using var prior = SyncCommand(db, tx, scope, $"""
                SELECT checkpoint_version FROM {attempts} WHERE run_id=@run AND attempt=@attempt
                """, ("run", id), ("attempt", existing.Attempt));
            if ((long?)await prior.ExecuteScalarAsync(ct).ConfigureAwait(false) != checkpoint.Version)
                throw new InvalidOperationException("A later publication superseded this attempt.");
        }
        if (!revalidate)
            await AddAttemptAsync(db, tx, lease, ct, recovery?.RefetchReason?.Trim()).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new(run, lease);
    }

    private async Task AddAttemptAsync(NpgsqlConnection db, NpgsqlTransaction tx, FinancialSyncLease lease, CancellationToken ct, string? reason = null)
    {
        await using var cmd = SyncCommand(db, tx, lease.Request.Scope, $"""
            INSERT INTO {Qualified("financial_sync_attempt")}(run_id,attempt,checkpoint_version,requested_by,refetch_reason)
              VALUES (@run,@attempt,@version,@actor,@reason)
            """, ("run", lease.RunId), ("attempt", lease.Attempt), ("version", lease.Checkpoint.Version),
            ("actor", lease.Request.Actor), ("reason", reason));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
