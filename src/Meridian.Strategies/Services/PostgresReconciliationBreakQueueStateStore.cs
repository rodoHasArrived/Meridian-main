using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.Contracts.Workstation;
using static Meridian.Contracts.Text.TextPrimitives;
using Meridian.Storage.Migrations;
using Npgsql;
using NpgsqlTypes;
using RepositoryState = Meridian.Strategies.Services.ReconciliationBreakQueueRepository.RepositoryState;
using QueueSnapshot = Meridian.Strategies.Services.ReconciliationBreakQueueRepository.BreakQueueSnapshot;
using CommandReceipt = Meridian.Strategies.Services.ReconciliationBreakQueueRepository.CaseworkCommandReceipt;
using BulkReceipt = Meridian.Strategies.Services.ReconciliationBreakQueueRepository.BulkCaseworkReceipt;
using CloseScopeLock = Meridian.Strategies.Services.ReconciliationBreakQueueRepository.CloseScopeLockRecord;

namespace Meridian.Strategies.Services;

/// <summary>Connection settings for the PostgreSQL reconciliation break queue.</summary>
public sealed class ReconciliationBreakQueueStoreOptions
{
    public const string DefaultSchema = "reconciliation_casework";

    public required string ConnectionString { get; init; }

    public string Schema { get; init; } = DefaultSchema;
}

/// <summary>
/// PostgreSQL persistence for the reconciliation break queue with one row per break
/// (<c>reconciliation_break_items</c>), an append-only audit table, and tables for command
/// receipts, bulk results and receipts, bulk idempotency bindings, and close-scope locks.
/// </summary>
/// <remarks>
/// <para>
/// Concurrency posture: optimistic, per row. A commit runs in one transaction that first locks the
/// single <c>reconciliation_break_queue_state</c> row (so commits apply one at a time and audit
/// sequences stay contiguous), then writes each changed break with
/// <c>UPDATE ... WHERE row_version = @expected</c> (or an insert/delete with the same check) and
/// appends its audit events. A written row's version is the revision of the commit that wrote it, so
/// a case deleted and recreated never reuses a version an earlier mutation loaded. A zero row count, a duplicate key, or a dependency that changed since
/// load raises <see cref="ReconciliationBreakQueueConcurrencyException"/> and nothing is retained.
/// Break-scoped casework may commit after other writers changed other breaks; serialized mutations
/// (bulk casework, lineage, close checkpoints) require that nothing was committed since they
/// loaded. Close-scope coordination additionally holds a session advisory lock, which is the
/// cross-process equivalent of the file store's exclusive lock file.
/// </para>
/// <para>
/// Tenancy: each row carries the case's tenant and company; the shared repository applies
/// <see cref="ReconciliationBreakQueueScope.Owns"/> to every scoped read and mutation, exactly as
/// for the file store. Break ids stay unique across tenants (case-insensitively), as in the file
/// snapshot. Legacy unscoped cases (no tenant and company) are retained with null scope columns and
/// are never returned by a scoped query.
/// </para>
/// </remarks>
internal sealed partial class PostgresReconciliationBreakQueueStateStore : IReconciliationBreakQueueStateStore
{
    private const string CloseScopeLeaseScope = "meridian.reconciliation-break-queue.close-scope";
    private readonly string _connectionString;
    private readonly string _schema;
    private readonly JsonSerializerOptions _json;
    private readonly PostgresMigrationRunner _migrations;
    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    private volatile bool _migrated;
    private CachedRead? _cache;

    public PostgresReconciliationBreakQueueStateStore(
        ReconciliationBreakQueueStoreOptions options,
        JsonSerializerOptions jsonOptions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString);
        if (string.IsNullOrWhiteSpace(options.Schema) || !SchemaPattern().IsMatch(options.Schema))
        {
            throw new ArgumentException(
                "The reconciliation queue schema must be a lower-case PostgreSQL identifier.",
                nameof(options));
        }

        _connectionString = options.ConnectionString;
        _schema = options.Schema;
        _json = jsonOptions ?? throw new ArgumentNullException(nameof(jsonOptions));
        _migrations = new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = options.ConnectionString,
            Schema = options.Schema,
            ScriptsSubdirectory = Path.Combine("Reconciliation", "Migrations"),
            DisplayName = "Reconciliation casework",
            LockScopeName = "reconciliation_casework",
            ConnectionStringSettingName = "MERIDIAN_RECONCILIATION_CONNECTION_STRING",
            LedgerTableName = "reconciliation_casework_schema_migrations"
        });
    }

    /// <summary>Test seam: runs after a commit computed its changes and before it opens its transaction.</summary>
    internal Func<CancellationToken, Task>? BeforeCommitAsync { get; set; }

    public string LegacyAuditLocation => $"{_schema}.reconciliation_break_audit";

    public bool TracksCommittedState => true;

    public async ValueTask<bool> IsCurrentAsync(object? loadedStamp, CancellationToken ct)
    {
        if (loadedStamp is not Baseline { Stale: false } baseline)
        {
            return false;
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT revision FROM {_schema}.reconciliation_break_queue_state WHERE state_id = 1";
        var revision = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return revision is long value && value == baseline.Revision;
    }

    public async Task<ReconciliationBreakQueueStoredState> ReadAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(IsolationLevel.RepeatableRead, ct)
            .ConfigureAwait(false);
        var head = await ReadHeadAsync(connection, transaction, forUpdate: false, ct).ConfigureAwait(false);
        var cached = _cache;
        if (cached is not null && cached.Baseline.Revision == head.Revision)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new ReconciliationBreakQueueStoredState(cached.Snapshot, LegacyAuditPresent: false, cached.Baseline);
        }

        var items = new List<ReconciliationBreakQueueItem>();
        var itemVersions = new Dictionary<string, long>(StringComparer.Ordinal);
        await ReadRowsAsync(connection, transaction,
            $"SELECT break_key, row_version, payload::text FROM {_schema}.reconciliation_break_items ORDER BY break_key",
            reader =>
            {
                var key = reader.GetString(0);
                var item = Deserialize<ReconciliationBreakQueueItem>(reader.GetString(2), "case", key);
                if (!string.Equals(BreakKey(item.BreakId), key, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Reconciliation case row '{key}' retained a payload for a different break id.");
                }

                itemVersions.Add(key, reader.GetInt64(1));
                items.Add(item);
            }, ct).ConfigureAwait(false);

        var audit = new List<ReconciliationBreakQueueAuditEvent>();
        await ReadRowsAsync(connection, transaction,
            $"SELECT audit_sequence, payload::text FROM {_schema}.reconciliation_break_audit ORDER BY audit_sequence",
            reader =>
            {
                var sequence = reader.GetInt64(0);
                var auditEvent = Deserialize<ReconciliationBreakQueueAuditEvent>(
                    reader.GetString(1), "audit event", sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (auditEvent.Sequence != sequence)
                {
                    throw new InvalidDataException(
                        $"Reconciliation audit row {sequence} retained an event with sequence {auditEvent.Sequence}.");
                }

                audit.Add(auditEvent);
            }, ct).ConfigureAwait(false);

        var commandReceipts = await ReadPayloadsAsync<CommandReceipt>(connection, transaction,
            "reconciliation_break_command_receipts", "command_key", "casework receipt", ct).ConfigureAwait(false);
        var bulkResults = await ReadPayloadsAsync<ReconciliationBulkCaseworkResult>(connection, transaction,
            "reconciliation_break_bulk_results", "bulk_action_key", "bulk result", ct).ConfigureAwait(false);
        var bulkReceipts = await ReadPayloadsAsync<BulkReceipt>(connection, transaction,
            "reconciliation_break_bulk_receipts", "bulk_action_key", "bulk receipt", ct).ConfigureAwait(false);

        var idempotency = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await ReadRowsAsync(connection, transaction,
            $"SELECT idempotency_key, bulk_action_id FROM {_schema}.reconciliation_break_bulk_idempotency ORDER BY idempotency_key_norm",
            reader => idempotency.Add(reader.GetString(0), reader.GetString(1)), ct).ConfigureAwait(false);

        var locks = new List<CloseScopeLock>();
        var lockVersions = new Dictionary<string, long>(StringComparer.Ordinal);
        await ReadRowsAsync(connection, transaction,
            $"SELECT scope_key, row_version, payload::text FROM {_schema}.reconciliation_break_close_scope_locks ORDER BY scope_key",
            reader =>
            {
                var key = reader.GetString(0);
                var record = Deserialize<CloseScopeLock>(reader.GetString(2), "close-scope lock", key);
                if (!string.Equals(record.ScopeKey, key, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Reconciliation close-scope lock row '{key}' retained a payload for a different scope.");
                }

                lockVersions.Add(key, reader.GetInt64(1));
                locks.Add(record);
            }, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        var snapshot = new QueueSnapshot(items, audit, bulkResults, idempotency, commandReceipts, bulkReceipts, locks)
        {
            SchemaVersion = ReconciliationBreakQueueRepository.CurrentSnapshotSchemaVersion
        };
        var baseline = new Baseline(
            head.Revision,
            head.AuditSequence,
            head.CloseScopeRevision,
            Stale: false,
            itemVersions,
            lockVersions,
            Content: null);
        _cache = new CachedRead(snapshot, baseline);
        return new ReconciliationBreakQueueStoredState(snapshot, LegacyAuditPresent: false, baseline);
    }

    public Task<TextReader?> OpenLegacyAuditAsync(CancellationToken ct) => Task.FromResult<TextReader?>(null);

    public async Task<IAsyncDisposable> AcquireMutationLeaseAsync(
        ReconciliationBreakQueueLeaseKind kind,
        CancellationToken ct)
    {
        if (kind != ReconciliationBreakQueueLeaseKind.CloseScope)
        {
            // Ordinary mutations are protected by the optimistic commit checks, not by a lease.
            return NoLease.Instance;
        }

        var connection = await OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_advisory_lock(hashtextextended(@scope, 0))";
            command.Parameters.AddWithValue("scope", $"{CloseScopeLeaseScope}:{_schema}");
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return new AdvisoryLease(connection, $"{CloseScopeLeaseScope}:{_schema}");
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public object? AttachCommittedState(object? stamp, RepositoryState state)
        => stamp is Baseline baseline ? baseline with { Content = state } : stamp;

    public async Task<object?> CommitAsync(ReconciliationBreakQueueCommit commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (commit.LoadedStamp is not Baseline { Content: { } loaded } baseline || commit.Current is null)
        {
            throw new InvalidOperationException(
                "A PostgreSQL reconciliation queue commit requires the state it was loaded from.");
        }

        var diff = CommitDiff.Create(baseline, loaded, commit.Current);
        if (diff.IsEmpty)
        {
            return baseline with { Content = commit.Current };
        }

        if (BeforeCommitAsync is { } beforeCommit)
        {
            await beforeCommit(ct).ConfigureAwait(false);
        }

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = await connection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                .ConfigureAwait(false);
            var head = await ReadHeadAsync(connection, transaction, forUpdate: true, ct).ConfigureAwait(false);
            var interleaved = baseline.Stale || head.Revision != baseline.Revision;
            if (interleaved)
            {
                await EnsureCommitStillValidAsync(connection, transaction, commit, baseline, head, diff, ct)
                    .ConfigureAwait(false);
            }

            var writes = new CommitWrites();
            var auditSequence = head.AuditSequence;
            var renumbered = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var auditEvent in diff.Audit)
            {
                auditSequence++;
                var retained = auditEvent;
                if (auditEvent.Sequence != auditSequence)
                {
                    // A concurrent break-scoped commit took the tentative sequence numbers.
                    renumbered[auditEvent.EventId] = auditSequence;
                    retained = auditEvent with { Sequence = auditSequence };
                }

                AddAuditInsert(writes, retained);
            }

            // Every row a commit writes takes that commit's queue revision as its version. The
            // revision only grows, so a case deleted and recreated never reuses a version an
            // earlier mutation loaded, and that stale mutation's concurrency check fails.
            var rowVersion = head.Revision + 1;
            AddItemWrites(writes, diff, rowVersion);
            AddKeyedWrites(writes, diff.CommandReceipts, receipt => RestateAuditEvidence(receipt, renumbered),
                "reconciliation_break_command_receipts", "command_key",
                (command, key, receipt) =>
                {
                    command.Parameters.AddWithValue("id", receipt.CommandId);
                    command.Parameters.AddWithValue("break_id", receipt.BreakId);
                    command.Parameters.AddWithValue("tenant", (object?)receipt.AccessScope?.TenantId ?? DBNull.Value);
                    command.Parameters.AddWithValue("company", (object?)receipt.AccessScope?.CompanyId ?? DBNull.Value);
                },
                "command_id, break_id, tenant_id, company_id", "@id, @break_id, @tenant, @company");
            AddKeyedWrites(writes, diff.BulkResults, static result => result,
                "reconciliation_break_bulk_results", "bulk_action_key",
                (command, key, result) => command.Parameters.AddWithValue("id", result.BulkActionId),
                "bulk_action_id", "@id");
            AddKeyedWrites(writes, diff.BulkReceipts, static receipt => receipt,
                "reconciliation_break_bulk_receipts", "bulk_action_key",
                (command, key, receipt) =>
                {
                    command.Parameters.AddWithValue("id", receipt.BulkActionId);
                    command.Parameters.AddWithValue("tenant", (object?)receipt.AccessScope?.TenantId ?? DBNull.Value);
                    command.Parameters.AddWithValue("company", (object?)receipt.AccessScope?.CompanyId ?? DBNull.Value);
                },
                "bulk_action_id, tenant_id, company_id", "@id, @tenant, @company");
            AddIdempotencyWrites(writes, diff);
            AddLockWrites(writes, diff, rowVersion);

            var closeScopeRevision = head.CloseScopeRevision + (diff.Locks.IsEmpty ? 0 : 1);
            var stateUpdate = writes.Add(
                $"""
                UPDATE {_schema}.reconciliation_break_queue_state
                SET revision = @revision, audit_sequence = @audit_sequence,
                    close_scope_revision = @close_scope_revision, updated_at = now()
                WHERE state_id = 1
                """,
                "queue state");
            stateUpdate.Parameters.AddWithValue("revision", head.Revision + 1);
            stateUpdate.Parameters.AddWithValue("audit_sequence", auditSequence);
            stateUpdate.Parameters.AddWithValue("close_scope_revision", closeScopeRevision);

            await writes.ExecuteAsync(connection, transaction, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);

            return new Baseline(
                head.Revision + 1,
                auditSequence,
                closeScopeRevision,
                Stale: interleaved,
                diff.NextItemVersions(rowVersion),
                diff.NextLockVersions(rowVersion),
                commit.Current);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UniqueViolation
                                               or PostgresErrorCodes.SerializationFailure
                                               or PostgresErrorCodes.DeadlockDetected)
        {
            throw new ReconciliationBreakQueueConcurrencyException(
                "A concurrent reconciliation queue commit retained a conflicting row first.", ex);
        }
    }

    private async Task EnsureCommitStillValidAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ReconciliationBreakQueueCommit commit,
        Baseline baseline,
        QueueHead head,
        CommitDiff diff,
        CancellationToken ct)
    {
        switch (commit.Isolation)
        {
            case ReconciliationBreakQueueCommitIsolation.BreakScoped:
                if (head.CloseScopeRevision != baseline.CloseScopeRevision)
                {
                    throw Conflict("a close-scope lock changed after this casework loaded its state");
                }

                if (diff.HasQueueWideChanges)
                {
                    throw Conflict("break-scoped casework changed queue-wide state while another writer committed");
                }

                var keys = commit.DependentBreakIds.Select(BreakKey).Concat(diff.WrittenBreakKeys)
                    .ToHashSet(StringComparer.Ordinal);
                var actual = new Dictionary<string, long>(StringComparer.Ordinal);
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        $"SELECT break_key, row_version FROM {_schema}.reconciliation_break_items WHERE break_key = ANY(@keys)";
                    command.Parameters.AddWithValue("keys", keys.ToArray());
                    await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        actual[reader.GetString(0)] = reader.GetInt64(1);
                    }
                }

                foreach (var key in keys)
                {
                    var expected = baseline.ItemVersions.TryGetValue(key, out var version) ? version : (long?)null;
                    var found = actual.TryGetValue(key, out var current) ? current : (long?)null;
                    if (expected != found)
                    {
                        throw Conflict($"reconciliation case '{key}' changed after this casework loaded it");
                    }
                }

                return;

            case ReconciliationBreakQueueCommitIsolation.CloseScopeScoped:
                if (diff.HasCaseworkChanges)
                {
                    throw Conflict("a close-scope commit changed casework while another writer committed");
                }

                // Lock rows are version-checked by the writes; the exclusive close-scope lease
                // guarantees no other close-scope writer is active.
                return;

            default:
                throw Conflict("another reconciliation queue writer committed after this mutation loaded its state");
        }
    }

    private void AddAuditInsert(CommitWrites writes, ReconciliationBreakQueueAuditEvent auditEvent)
    {
        var command = writes.Add(
            $"""
            INSERT INTO {_schema}.reconciliation_break_audit
                (audit_sequence, event_key, event_id, break_id, tenant_id, company_id, event_type, occurred_at, payload)
            VALUES (@sequence, @key, @event_id, @break_id, @tenant, @company, @event_type, @occurred_at, @payload)
            """,
            $"audit event '{auditEvent.EventId}'");
        command.Parameters.AddWithValue("sequence", auditEvent.Sequence);
        command.Parameters.AddWithValue("key", NormalizeKey(auditEvent.EventId));
        command.Parameters.AddWithValue("event_id", auditEvent.EventId);
        command.Parameters.AddWithValue("break_id", auditEvent.BreakId);
        command.Parameters.AddWithValue("tenant", (object?)NormalizeOptional(auditEvent.TenantId) ?? DBNull.Value);
        command.Parameters.AddWithValue("company", (object?)NormalizeOptional(auditEvent.CompanyId) ?? DBNull.Value);
        command.Parameters.AddWithValue("event_type", auditEvent.EventType);
        command.Parameters.AddWithValue("occurred_at", auditEvent.OccurredAt.ToUniversalTime());
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Json, JsonSerializer.Serialize(auditEvent, _json));
    }

    private void AddItemWrites(CommitWrites writes, CommitDiff diff, long rowVersion)
    {
        foreach (var item in diff.ItemInserts)
        {
            var command = writes.Add(
                $"""
                INSERT INTO {_schema}.reconciliation_break_items
                    (break_key, break_id, tenant_id, company_id, tenant_key, company_key, status, row_version, payload, updated_at)
                VALUES (@key, @break_id, @tenant, @company, @tenant_key, @company_key, @status, @row_version, @payload, now())
                ON CONFLICT (break_key) DO NOTHING
                """,
                $"new reconciliation case '{item.BreakId}'");
            BindItem(command, item);
            command.Parameters.AddWithValue("row_version", rowVersion);
        }

        foreach (var (item, expected) in diff.ItemUpdates)
        {
            var command = writes.Add(
                $"""
                UPDATE {_schema}.reconciliation_break_items
                SET break_id = @break_id, tenant_id = @tenant, company_id = @company, tenant_key = @tenant_key,
                    company_key = @company_key, status = @status, payload = @payload,
                    row_version = @row_version, updated_at = now()
                WHERE break_key = @key AND row_version = @expected
                """,
                $"reconciliation case '{item.BreakId}' at version {expected}");
            BindItem(command, item);
            command.Parameters.AddWithValue("row_version", rowVersion);
            command.Parameters.AddWithValue("expected", expected);
        }

        foreach (var (key, expected) in diff.ItemTouches)
        {
            // Audit-only casework (replays, refusals) still advances the case row so a concurrent
            // decision based on that case's audit stream cannot commit unnoticed.
            var command = writes.Add(
                $"""
                UPDATE {_schema}.reconciliation_break_items
                SET row_version = @row_version, updated_at = now()
                WHERE break_key = @key AND row_version = @expected
                """,
                $"reconciliation case '{key}' at version {expected}");
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("expected", expected);
            command.Parameters.AddWithValue("row_version", rowVersion);
        }

        foreach (var (key, expected) in diff.ItemDeletes)
        {
            var command = writes.Add(
                $"DELETE FROM {_schema}.reconciliation_break_items WHERE break_key = @key AND row_version = @expected",
                $"deleted reconciliation case '{key}' at version {expected}");
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("expected", expected);
        }
    }

    private void BindItem(NpgsqlBatchCommand command, ReconciliationBreakQueueItem item)
    {
        var tenant = NormalizeOptional(item.TenantId);
        var company = NormalizeOptional(item.CompanyId);
        command.Parameters.AddWithValue("key", BreakKey(item.BreakId));
        command.Parameters.AddWithValue("break_id", item.BreakId);
        command.Parameters.AddWithValue("tenant", (object?)tenant ?? DBNull.Value);
        command.Parameters.AddWithValue("company", (object?)company ?? DBNull.Value);
        command.Parameters.AddWithValue("tenant_key", (object?)tenant?.ToUpperInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("company_key", (object?)company?.ToUpperInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("status", item.Status.ToString());
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Json, JsonSerializer.Serialize(item, _json));
    }

    private void AddKeyedWrites<T>(
        CommitWrites writes,
        KeyedChanges<T> changes,
        Func<T, T> prepare,
        string table,
        string keyColumn,
        Action<NpgsqlBatchCommand, string, T> bindColumns,
        string columnList,
        string valueList)
        where T : class
    {
        foreach (var (key, value) in changes.Added)
        {
            var retained = prepare(value);
            var command = writes.Add(
                $"""
                INSERT INTO {_schema}.{table} ({keyColumn}, {columnList}, payload)
                VALUES (@key, {valueList}, @payload)
                ON CONFLICT ({keyColumn}) DO NOTHING
                """,
                $"{table} row '{key}'");
            command.Parameters.AddWithValue("key", NormalizeKey(key));
            bindColumns(command, key, retained);
            command.Parameters.AddWithValue("payload", NpgsqlDbType.Json, JsonSerializer.Serialize(retained, _json));
        }

        foreach (var (key, value) in changes.Changed)
        {
            var retained = prepare(value);
            var command = writes.Add(
                $"UPDATE {_schema}.{table} SET payload = @payload WHERE {keyColumn} = @key",
                $"{table} row '{key}'");
            command.Parameters.AddWithValue("key", NormalizeKey(key));
            command.Parameters.AddWithValue("payload", NpgsqlDbType.Json, JsonSerializer.Serialize(retained, _json));
        }

        foreach (var key in changes.Removed)
        {
            var command = writes.Add(
                $"DELETE FROM {_schema}.{table} WHERE {keyColumn} = @key",
                $"{table} row '{key}'");
            command.Parameters.AddWithValue("key", NormalizeKey(key));
        }
    }

    private void AddIdempotencyWrites(CommitWrites writes, CommitDiff diff)
    {
        foreach (var (key, bulkActionId) in diff.Idempotency.Added)
        {
            var command = writes.Add(
                $"""
                INSERT INTO {_schema}.reconciliation_break_bulk_idempotency (idempotency_key_norm, idempotency_key, bulk_action_id)
                VALUES (@key, @idempotency_key, @bulk_action_id)
                ON CONFLICT (idempotency_key_norm) DO NOTHING
                """,
                $"bulk idempotency key '{key}'");
            command.Parameters.AddWithValue("key", NormalizeKey(key));
            command.Parameters.AddWithValue("idempotency_key", key);
            command.Parameters.AddWithValue("bulk_action_id", bulkActionId);
        }

        foreach (var (key, bulkActionId) in diff.Idempotency.Changed)
        {
            var command = writes.Add(
                $"UPDATE {_schema}.reconciliation_break_bulk_idempotency SET bulk_action_id = @bulk_action_id WHERE idempotency_key_norm = @key",
                $"bulk idempotency key '{key}'");
            command.Parameters.AddWithValue("key", NormalizeKey(key));
            command.Parameters.AddWithValue("bulk_action_id", bulkActionId);
        }

        foreach (var key in diff.Idempotency.Removed)
        {
            var command = writes.Add(
                $"DELETE FROM {_schema}.reconciliation_break_bulk_idempotency WHERE idempotency_key_norm = @key",
                $"bulk idempotency key '{key}'");
            command.Parameters.AddWithValue("key", NormalizeKey(key));
        }
    }

    private void AddLockWrites(CommitWrites writes, CommitDiff diff, long rowVersion)
    {
        foreach (var (key, record) in diff.Locks.Added)
        {
            var command = writes.Add(
                $"""
                INSERT INTO {_schema}.reconciliation_break_close_scope_locks (scope_key, row_version, payload, updated_at)
                VALUES (@key, @row_version, @payload, now())
                ON CONFLICT (scope_key) DO NOTHING
                """,
                $"close-scope lock '{key}'");
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("row_version", rowVersion);
            command.Parameters.AddWithValue("payload", NpgsqlDbType.Json, JsonSerializer.Serialize(record, _json));
        }

        foreach (var (key, record) in diff.Locks.Changed)
        {
            var expected = diff.Baseline.LockVersions[key];
            var command = writes.Add(
                $"""
                UPDATE {_schema}.reconciliation_break_close_scope_locks
                SET payload = @payload, row_version = @row_version, updated_at = now()
                WHERE scope_key = @key AND row_version = @expected
                """,
                $"close-scope lock '{key}' at version {expected}");
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("expected", expected);
            command.Parameters.AddWithValue("row_version", rowVersion);
            command.Parameters.AddWithValue("payload", NpgsqlDbType.Json, JsonSerializer.Serialize(record, _json));
        }

        foreach (var key in diff.Locks.Removed)
        {
            var expected = diff.Baseline.LockVersions[key];
            var command = writes.Add(
                $"DELETE FROM {_schema}.reconciliation_break_close_scope_locks WHERE scope_key = @key AND row_version = @expected",
                $"close-scope lock '{key}' at version {expected}");
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("expected", expected);
        }
    }

    /// <summary>Restates a receipt's audit evidence description after its event was renumbered.</summary>
    private static CommandReceipt RestateAuditEvidence(CommandReceipt receipt, IReadOnlyDictionary<string, long> renumbered)
    {
        if (renumbered.Count == 0 || receipt.Outcome is not { } outcome)
        {
            return receipt;
        }

        const string auditEvidencePrefix = "audit:";
        var changed = false;
        var evidence = outcome.Evidence.Select(entry =>
        {
            if (!string.Equals(entry.Kind, "reconciliation-audit-event", StringComparison.Ordinal)
                || !entry.EvidenceId.StartsWith(auditEvidencePrefix, StringComparison.Ordinal)
                || !renumbered.TryGetValue(entry.EvidenceId[auditEvidencePrefix.Length..], out var sequence))
            {
                return entry;
            }

            changed = true;
            return entry with
            {
                Description = ReconciliationBreakQueueRepository.DescribeRetainedAuditEvidence(
                    entry.EvidenceId[auditEvidencePrefix.Length..], sequence)
            };
        }).ToArray();
        return changed ? receipt with { Outcome = outcome with { Evidence = evidence } } : receipt;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (!_migrated)
        {
            await _migrationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_migrated)
                {
                    await _migrations.EnsureMigratedAsync(ct).ConfigureAwait(false);
                    _migrated = true;
                }
            }
            finally
            {
                _migrationGate.Release();
            }
        }

        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<QueueHead> ReadHeadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool forUpdate,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"SELECT revision, audit_sequence, close_scope_revision FROM {_schema}.reconciliation_break_queue_state WHERE state_id = 1"
            + (forUpdate ? " FOR UPDATE" : string.Empty);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidDataException(
                $"Reconciliation queue schema '{_schema}' is missing its queue state row.");
        }

        return new QueueHead(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task ReadRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        Action<NpgsqlDataReader> read,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            read(reader);
        }
    }

    private async Task<List<T>> ReadPayloadsAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string table,
        string keyColumn,
        string label,
        CancellationToken ct)
    {
        var rows = new List<T>();
        await ReadRowsAsync(connection, transaction,
            $"SELECT {keyColumn}, payload::text FROM {_schema}.{table} ORDER BY {keyColumn}",
            reader => rows.Add(Deserialize<T>(reader.GetString(1), label, reader.GetString(0))), ct).ConfigureAwait(false);
        return rows;
    }

    private T Deserialize<T>(string payload, string label, string key)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload, _json)
                ?? throw new InvalidDataException($"Reconciliation {label} row '{key}' retained a null payload.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Reconciliation {label} row '{key}' retained a malformed payload.", ex);
        }
    }

    private static ReconciliationBreakQueueConcurrencyException Conflict(string reason)
        => new($"Reconciliation queue commit was rejected because {reason}.");

    /// <summary>Case-insensitive identity matching the repository's <see cref="StringComparer.OrdinalIgnoreCase"/> maps.</summary>
    internal static string NormalizeKey(string value) => value.ToUpperInvariant();

    internal static string BreakKey(string breakId) => NormalizeKey(breakId);

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex SchemaPattern();

    private sealed record QueueHead(long Revision, long AuditSequence, long CloseScopeRevision);

    private sealed record CachedRead(QueueSnapshot Snapshot, Baseline Baseline);

    /// <summary>The committed version a mutation was decided against, with the row versions it read.</summary>
    private sealed record Baseline(
        long Revision,
        long AuditHead,
        long CloseScopeRevision,
        bool Stale,
        IReadOnlyDictionary<string, long> ItemVersions,
        IReadOnlyDictionary<string, long> LockVersions,
        RepositoryState? Content);

    private sealed class CommitWrites
    {
        private readonly NpgsqlBatch _batch = new();
        private readonly List<string> _descriptions = [];

        public NpgsqlBatchCommand Add(string sql, string description)
        {
            var command = new NpgsqlBatchCommand(sql);
            _batch.BatchCommands.Add(command);
            _descriptions.Add(description);
            return command;
        }

        public async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
        {
            await using var batch = _batch;
            batch.Connection = connection;
            batch.Transaction = transaction;
            await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            for (var index = 0; index < batch.BatchCommands.Count; index++)
            {
                if (batch.BatchCommands[index].RecordsAffected != 1)
                {
                    throw Conflict($"{_descriptions[index]} was changed or retained by another writer");
                }
            }
        }
    }

    private sealed record KeyedChanges<T>(
        IReadOnlyList<(string Key, T Value)> Added,
        IReadOnlyList<(string Key, T Value)> Changed,
        IReadOnlyList<string> Removed)
    {
        public bool IsEmpty => Added.Count == 0 && Changed.Count == 0 && Removed.Count == 0;

        public static KeyedChanges<T> Create(
            IReadOnlyDictionary<string, T> baseline,
            IReadOnlyDictionary<string, T> current,
            Func<T, T, bool> same)
        {
            var added = new List<(string, T)>();
            var changed = new List<(string, T)>();
            foreach (var (key, value) in current)
            {
                if (!baseline.TryGetValue(key, out var prior))
                {
                    added.Add((key, value));
                }
                else if (!same(prior, value))
                {
                    changed.Add((key, value));
                }
            }

            var removed = baseline.Keys.Where(key => !current.ContainsKey(key)).ToArray();
            return new KeyedChanges<T>(added, changed, removed);
        }
    }

    /// <summary>The rows a mutation changed relative to the state it loaded.</summary>
    private sealed class CommitDiff
    {
        private CommitDiff(Baseline baseline)
        {
            Baseline = baseline;
        }

        public Baseline Baseline { get; }

        public List<ReconciliationBreakQueueItem> ItemInserts { get; } = [];

        public List<(ReconciliationBreakQueueItem Item, long Expected)> ItemUpdates { get; } = [];

        public List<(string Key, long Expected)> ItemTouches { get; } = [];

        public List<(string Key, long Expected)> ItemDeletes { get; } = [];

        public IReadOnlyList<ReconciliationBreakQueueAuditEvent> Audit { get; private set; } = [];

        public KeyedChanges<CommandReceipt> CommandReceipts { get; private set; } = null!;

        public KeyedChanges<ReconciliationBulkCaseworkResult> BulkResults { get; private set; } = null!;

        public KeyedChanges<BulkReceipt> BulkReceipts { get; private set; } = null!;

        public KeyedChanges<string> Idempotency { get; private set; } = null!;

        public KeyedChanges<CloseScopeLock> Locks { get; private set; } = null!;

        public IEnumerable<string> WrittenBreakKeys
            => ItemInserts.Select(static item => BreakKey(item.BreakId))
                .Concat(ItemUpdates.Select(static entry => BreakKey(entry.Item.BreakId)))
                .Concat(ItemTouches.Select(static entry => entry.Key))
                .Concat(ItemDeletes.Select(static entry => entry.Key));

        public bool HasCaseworkChanges
            => ItemInserts.Count > 0 || ItemUpdates.Count > 0 || ItemTouches.Count > 0 || ItemDeletes.Count > 0
               || !CommandReceipts.IsEmpty || !BulkResults.IsEmpty || !BulkReceipts.IsEmpty || !Idempotency.IsEmpty;

        /// <summary>Changes a break-scoped decision cannot make safely while other writers commit.</summary>
        public bool HasQueueWideChanges
            => CommandReceipts.Changed.Count > 0 || CommandReceipts.Removed.Count > 0
               || !BulkResults.IsEmpty || !BulkReceipts.IsEmpty || !Idempotency.IsEmpty || !Locks.IsEmpty;

        public bool IsEmpty
            => !HasCaseworkChanges && Audit.Count == 0 && Locks.IsEmpty;

        public static CommitDiff Create(Baseline baseline, RepositoryState loaded, RepositoryState current)
        {
            var diff = new CommitDiff(baseline);
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, item) in current.Items)
            {
                if (!loaded.Items.TryGetValue(key, out var prior))
                {
                    diff.ItemInserts.Add(item);
                    written.Add(BreakKey(item.BreakId));
                }
                else if (!ReferenceEquals(prior, item))
                {
                    var dbKey = BreakKey(prior.BreakId);
                    diff.ItemUpdates.Add((item, RequireVersion(baseline, dbKey)));
                    written.Add(dbKey);
                }
            }

            foreach (var (key, prior) in loaded.Items)
            {
                if (!current.Items.ContainsKey(key))
                {
                    var dbKey = BreakKey(prior.BreakId);
                    diff.ItemDeletes.Add((dbKey, RequireVersion(baseline, dbKey)));
                    written.Add(dbKey);
                }
            }

            if (current.AuditEvents.Count < loaded.AuditEvents.Count
                || Enumerable.Range(0, loaded.AuditEvents.Count)
                    .Any(index => !ReferenceEquals(loaded.AuditEvents[index], current.AuditEvents[index])))
            {
                throw new InvalidOperationException(
                    "Retained reconciliation audit evidence is append-only and cannot be rewritten.");
            }

            diff.Audit = current.AuditEvents.Skip(loaded.AuditEvents.Count).ToArray();
            foreach (var auditEvent in diff.Audit)
            {
                var key = BreakKey(auditEvent.BreakId);
                if (baseline.ItemVersions.TryGetValue(key, out var version) && written.Add(key))
                {
                    diff.ItemTouches.Add((key, version));
                }
            }

            diff.CommandReceipts = KeyedChanges<CommandReceipt>.Create(loaded.CommandReceipts, current.CommandReceipts, ReferenceEquals);
            diff.BulkResults = KeyedChanges<ReconciliationBulkCaseworkResult>.Create(loaded.BulkResults, current.BulkResults, ReferenceEquals);
            diff.BulkReceipts = KeyedChanges<BulkReceipt>.Create(loaded.BulkReceipts, current.BulkReceipts, ReferenceEquals);
            diff.Idempotency = KeyedChanges<string>.Create(
                loaded.BulkResultIdsByIdempotencyKey, current.BulkResultIdsByIdempotencyKey,
                static (left, right) => string.Equals(left, right, StringComparison.Ordinal));
            diff.Locks = KeyedChanges<CloseScopeLock>.Create(loaded.CloseScopeLocks, current.CloseScopeLocks, ReferenceEquals);
            foreach (var (key, _) in diff.Locks.Changed)
            {
                _ = RequireLockVersion(baseline, key);
            }

            foreach (var key in diff.Locks.Removed)
            {
                _ = RequireLockVersion(baseline, key);
            }

            return diff;
        }

        public IReadOnlyDictionary<string, long> NextItemVersions(long rowVersion)
        {
            var versions = new Dictionary<string, long>(Baseline.ItemVersions, StringComparer.Ordinal);
            foreach (var item in ItemInserts)
            {
                versions[BreakKey(item.BreakId)] = rowVersion;
            }

            foreach (var (item, expected) in ItemUpdates)
            {
                versions[BreakKey(item.BreakId)] = rowVersion;
            }

            foreach (var (key, _) in ItemTouches)
            {
                versions[key] = rowVersion;
            }

            foreach (var (key, _) in ItemDeletes)
            {
                versions.Remove(key);
            }

            return versions;
        }

        public IReadOnlyDictionary<string, long> NextLockVersions(long rowVersion)
        {
            var versions = new Dictionary<string, long>(Baseline.LockVersions, StringComparer.Ordinal);
            foreach (var (key, _) in Locks.Added)
            {
                versions[key] = rowVersion;
            }

            foreach (var (key, _) in Locks.Changed)
            {
                versions[key] = rowVersion;
            }

            foreach (var key in Locks.Removed)
            {
                versions.Remove(key);
            }

            return versions;
        }

        private static long RequireVersion(Baseline baseline, string key)
            => baseline.ItemVersions.TryGetValue(key, out var version)
                ? version
                : throw new InvalidOperationException(
                    $"Reconciliation case '{key}' has no loaded row version to update.");

        private static long RequireLockVersion(Baseline baseline, string key)
            => baseline.LockVersions.TryGetValue(key, out var version)
                ? version
                : throw new InvalidOperationException(
                    $"Reconciliation close-scope lock '{key}' has no loaded row version to update.");
    }

    private sealed class NoLease : IAsyncDisposable
    {
        public static readonly NoLease Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AdvisoryLease(NpgsqlConnection connection, string scope) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock(hashtextextended(@scope, 0))";
                command.Parameters.AddWithValue("scope", scope);
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                // Closing the session releases the lock even when the explicit unlock failed.
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
