using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;
using Npgsql;
using Meridian.Contracts.Integrity;

namespace Meridian.FinancialOperations.OperationsContinuity;

/// <summary>
/// Persists operations workflows and audit evidence in PostgreSQL with transactional commit
/// support.
/// </summary>
public sealed class PostgresOperationsContinuityStore :
    IOperationsContinuityRepository,
    IOperationsWorkflowAuditStore,
    IOperationsContinuityWorkflowStartCommitStore,
    IOperationsContinuityTransactionalCommitStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly LedgerJournalStoreOptions _options;
    private readonly ITransactionalLedgerJournalStore _ledgerJournalStore;
    private readonly IOperationsStatusDerivationService _statusDerivation;

    // SEC-005 slice 4c: ambient caller-tenant resolver. Optional so existing construction sites (tests,
    // non-web hosts) keep compiling and stay fail-open; the workstation host injects an
    // IHttpContextAccessor-backed implementation. Null (no tenant in scope) => reads are not scoped.
    private readonly IFundScopeTenantAccessor? _tenantAccessor;

    // W9-GOV-008 criterion 2: how strictly to enforce that scope. Defaults to the deployment-boundary
    // posture so existing construction sites keep their behaviour; the host injects the configured one.
    private readonly TenantScopeEnforcementOptions _tenantScope;

    public PostgresOperationsContinuityStore(
        LedgerJournalStoreOptions options,
        ITransactionalLedgerJournalStore ledgerJournalStore,
        IOperationsStatusDerivationService statusDerivation,
        IFundScopeTenantAccessor? tenantAccessor = null,
        TenantScopeEnforcementOptions? tenantScope = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ledgerJournalStore = ledgerJournalStore ?? throw new ArgumentNullException(nameof(ledgerJournalStore));
        _statusDerivation = statusDerivation ?? throw new ArgumentNullException(nameof(statusDerivation));
        _tenantAccessor = tenantAccessor;
        _tenantScope = tenantScope ?? TenantScopeEnforcementOptions.DeploymentBoundary;
    }

    // SEC-005 slice 4c: the caller's tenant for the current ambient scope, or null.
    private string? ResolveCallerTenant() => _tenantAccessor?.ResolveCallerTenant();

    // Rejected, not emptied: an empty result is indistinguishable from a genuinely empty workflow set.
    // A background job holding retained authority declares it via FundScopeTenantAuthority.
    private void RejectUnscopedRead(string? callerTenantId)
    {
        if (TenantReadPredicate.ShouldRejectRead(callerTenantId, _tenantScope.Mode))
        {
            throw new TenantScopeRejectedException("operations-continuity workflows");
        }
    }

    public async Task SaveAsync(OperationsContinuityWorkflow workflow, CancellationToken ct = default)
    {
        RequireMutationTenant();
        ArgumentNullException.ThrowIfNull(workflow);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        await UpsertWorkflowAsync(connection, transaction, workflow, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<OperationsContinuityWorkflow?> GetAsync(Guid workflowId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select workflow_json::text
            from {Qualified("operations_continuity_workflows")}
            where workflow_id = @workflow_id
            """;
        command.Parameters.AddWithValue("workflow_id", workflowId);
        // SEC-005 slice 4c: scope by the workflow's stamped tenant_id so a foreign workflow GUID resolves
        // to not-found rather than leaking the workflow. Under the deployment-boundary posture an unbound
        // workflow still resolves; under fail-closed it does not, and a tenantless caller is refused.
        var callerTenant = ResolveCallerTenant();
        RejectUnscopedRead(callerTenant);
        if (TenantReadPredicate.ShouldFilter(callerTenant))
        {
            command.CommandText += TenantReadPredicate.FilterClause("tenant_id", _tenantScope.Mode);
            command.Parameters.AddWithValue(
                TenantReadPredicate.ParameterName,
                TenantReadPredicate.NormalizeParameter(callerTenant!));
        }

        var json = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return json is null ? null : DeserializeWorkflow(json, workflowId);
    }

    public async Task<IReadOnlyList<OperationsContinuityWorkflow>> ListAsync(
        Guid? fundAccountId = null,
        string? periodId = null,
        OperationsWorkflowStatusDto? status = null,
        CancellationToken ct = default,
        Guid? ledgerBookId = null)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select workflow_id,
                   workflow_json::text
            from {Qualified("operations_continuity_workflows")}
            where coalesce(workflow_json ->> 'purpose', 'Close') = 'Close'
            """;

        if (fundAccountId.HasValue)
        {
            command.CommandText += " and fund_account_id = @fund_account_id";
            command.Parameters.AddWithValue("fund_account_id", fundAccountId.Value);
        }

        if (!string.IsNullOrWhiteSpace(periodId))
        {
            command.CommandText += " and period_id = @period_id";
            command.Parameters.AddWithValue("period_id", periodId.Trim());
        }

        if (ledgerBookId.HasValue)
        {
            command.CommandText += " and workflow_json ->> 'ledgerBookId' = @ledger_book_id";
            command.Parameters.AddWithValue("ledger_book_id", ledgerBookId.Value.ToString("D"));
        }

        if (status.HasValue)
        {
            command.CommandText += " and derived_status = @derived_status";
            command.Parameters.AddWithValue("derived_status", status.Value.ToString());
        }

        // SEC-005 slice 4c: scope by the workflow's stamped tenant_id, closing the slice-3b residual where
        // the close-cockpit / workflow-summary reach this store by fund_account_id / ledgerBookId without a
        // fund_profile_id. Applied only for a tenant-scoped caller; under the deployment-boundary posture
        // an unbound workflow still passes, so single-company-per-deployment behavior is unchanged.
        var callerTenant = ResolveCallerTenant();
        RejectUnscopedRead(callerTenant);
        if (TenantReadPredicate.ShouldFilter(callerTenant))
        {
            command.CommandText += TenantReadPredicate.FilterClause("tenant_id", _tenantScope.Mode);
            command.Parameters.AddWithValue(
                TenantReadPredicate.ParameterName,
                TenantReadPredicate.NormalizeParameter(callerTenant!));
        }

        command.CommandText += " order by updated_at_utc desc, workflow_id;";

        var results = new List<OperationsContinuityWorkflow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(DeserializeWorkflow(reader.GetString(1), reader.GetGuid(0)));
        }

        return results;
    }

    public async Task<OperationsWorkflowAuditDto> AppendAsync(
        OperationsWorkflowAuditDraft draft,
        CancellationToken ct = default)
    {
        RequireMutationTenant();
        ArgumentNullException.ThrowIfNull(draft);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        var audit = await AppendAuditAsync(connection, transaction, draft, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return audit;
    }

    public async Task<IReadOnlyList<OperationsWorkflowAuditDto>> GetTimelineAsync(Guid workflowId, CancellationToken ct = default)
    {
        RequireMutationTenant();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await EnsureRetainedWorkflowAuthorityAsync(connection, null, workflowId, false, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select audit_json::text
            from {Qualified("operations_continuity_audit")}
            where workflow_id = @workflow_id;
            """;
        command.Parameters.AddWithValue("workflow_id", workflowId);

        var retained = new List<OperationsWorkflowAuditDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            retained.Add(DeserializeAudit(reader.GetString(0), workflowId));
        }

        var results = OperationsWorkflowAuditHashing.InChainOrder(retained);

        if (results.Any(entry => entry.WorkflowId != workflowId))
        {
            throw new InvalidDataException(
                $"Operations continuity audit history for workflow '{workflowId}' contains an event for a different workflow.");
        }

        if (results.Count > 0 &&
            !OperationsWorkflowAuditHashing.TryValidateChain(results, out var blockerCode, out var message))
        {
            throw new InvalidDataException(
                $"Operations continuity audit history for workflow '{workflowId}' is invalid ({blockerCode}): {message}");
        }

        return results;
    }

    public async Task<OperationsContinuityTransactionalCommitResult> CommitWorkflowStartAsync(
        OperationsContinuityWorkflow workflow,
        OperationsWorkflowAuditDraft auditDraft,
        CancellationToken ct = default)
    {
        RequireMutationTenant();
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(auditDraft);
        if (workflow.WorkflowId != auditDraft.WorkflowId)
            throw new ArgumentException("Workflow and audit draft identities must match.", nameof(auditDraft));

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        await UpsertWorkflowAsync(connection, transaction, workflow, ct).ConfigureAwait(false);
        var audit = await AppendAuditAsync(connection, transaction,
            OperationsWorkflowChecklistSnapshots.ForCommit(auditDraft, workflow), ct).ConfigureAwait(false);
        workflow.Touch(audit.OccurredAtUtc);
        await UpsertWorkflowAsync(connection, transaction, workflow, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new OperationsContinuityTransactionalCommitResult(workflow, audit);
    }

    public async Task<OperationsContinuityTransactionalCommitResult> CommitWorkflowTransitionAsync(
        OperationsContinuityWorkflow workflow,
        OperationsWorkflowAuditDraft auditDraft,
        bool persistWorkflowState,
        CancellationToken ct = default)
    {
        RequireMutationTenant();
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(auditDraft);
        if (workflow.WorkflowId != auditDraft.WorkflowId)
        {
            throw new ArgumentException("Workflow and audit draft identities must match.", nameof(auditDraft));
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        await EnsureLedgerBookTenantResolvableAsync(connection, transaction, workflow, ct).ConfigureAwait(false);
        var audit = await AppendAuditAsync(connection, transaction,
            persistWorkflowState ? OperationsWorkflowChecklistSnapshots.ForCommit(auditDraft, workflow) : auditDraft, ct).ConfigureAwait(false);
        if (persistWorkflowState)
        {
            workflow.Touch(audit.OccurredAtUtc);
            await UpsertWorkflowAsync(connection, transaction, workflow, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new OperationsContinuityTransactionalCommitResult(workflow, audit);
    }

    public async Task<OperationsContinuityTransactionalCommitResult> CommitLedgerPostingAsync(
        OperationsContinuityWorkflow workflow,
        OperationsWorkflowAuditDraft auditDraft,
        LedgerJournalEntryWrite journalEntry,
        CancellationToken ct = default)
    {
        RequireMutationTenant();
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(auditDraft);
        ArgumentNullException.ThrowIfNull(journalEntry);
        if (workflow.WorkflowId != auditDraft.WorkflowId)
            throw new ArgumentException("Workflow and audit draft identities must match.", nameof(auditDraft));

        using var admission = await LedgerPostingAdmission
            .EnterAsync(_options.ConnectionString, LedgerPostingAdmission.LongestWait, ct).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        // Reject an unresolved book before a transactional ledger append can create any related writes.
        await EnsureLedgerBookTenantResolvableAsync(connection, transaction, workflow, ct).ConfigureAwait(false);
        await using var postingAuthority = await _ledgerJournalStore.AcquirePostingAuthorityAsync(connection, transaction, [journalEntry], ct).ConfigureAwait(false);
        await _ledgerJournalStore.AppendAsync(connection, transaction, journalEntry, ct).ConfigureAwait(false);
        var audit = await AppendAuditAsync(connection, transaction,
            OperationsWorkflowChecklistSnapshots.ForCommit(auditDraft, workflow), ct).ConfigureAwait(false);
        workflow.Touch(audit.OccurredAtUtc);
        await UpsertWorkflowAsync(connection, transaction, workflow, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new OperationsContinuityTransactionalCommitResult(workflow, audit);
    }

    private async Task<OperationsWorkflowAuditDto> AppendAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OperationsWorkflowAuditDraft draft,
        CancellationToken ct)
    {
        await EnsureRetainedWorkflowAuthorityAsync(connection, transaction, draft.WorkflowId, false, ct).ConfigureAwait(false);
        await AcquireWorkflowAuditLockAsync(connection, transaction, draft.WorkflowId, ct).ConfigureAwait(false);
        var (previousHash, previousOccurredAt) = await LoadPreviousAuditAsync(connection, transaction, draft.WorkflowId, ct).ConfigureAwait(false);
        var audit = OperationsWorkflowAuditHashing.CreateNext(draft, previousHash, previousOccurredAt, DateTimeOffset.UtcNow);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("operations_continuity_audit")} (
                audit_id,
                occurred_at_utc,
                workflow_id,
                fund_account_id,
                period_id,
                event_type,
                from_state,
                to_state,
                gate,
                from_gate_status,
                to_gate_status,
                actor,
                rationale,
                correlation_id,
                references_json,
                previous_hash,
                current_hash,
                audit_json)
            values (
                @audit_id,
                @occurred_at_utc,
                @workflow_id,
                @fund_account_id,
                @period_id,
                @event_type,
                @from_state,
                @to_state,
                @gate,
                @from_gate_status,
                @to_gate_status,
                @actor,
                @rationale,
                @correlation_id,
                cast(@references_json as jsonb),
                @previous_hash,
                @current_hash,
                cast(@audit_json as jsonb));
            """;
        command.Parameters.AddWithValue("audit_id", audit.AuditId);
        command.Parameters.AddWithValue("occurred_at_utc", audit.OccurredAtUtc.UtcDateTime);
        command.Parameters.AddWithValue("workflow_id", audit.WorkflowId);
        command.Parameters.AddWithValue("fund_account_id", audit.FundAccountId);
        command.Parameters.AddWithValue("period_id", audit.PeriodId);
        command.Parameters.AddWithValue("event_type", audit.EventType);
        command.Parameters.AddWithValue("from_state", audit.FromState.ToString());
        command.Parameters.AddWithValue("to_state", audit.ToState.ToString());
        command.Parameters.AddWithValue("gate", (object?)audit.Gate?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("from_gate_status", (object?)audit.FromGateStatus?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("to_gate_status", (object?)audit.ToGateStatus?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("actor", audit.Actor);
        command.Parameters.AddWithValue("rationale", (object?)audit.Rationale ?? DBNull.Value);
        command.Parameters.AddWithValue("correlation_id", (object?)audit.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("references_json", JsonSerializer.Serialize(audit.References, JsonOptions));
        command.Parameters.AddWithValue("previous_hash", (object?)audit.PreviousHash ?? DBNull.Value);
        command.Parameters.AddWithValue("current_hash", audit.CurrentHash);
        command.Parameters.AddWithValue("audit_json", JsonSerializer.Serialize(audit, JsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return audit;
    }

    private static async Task AcquireWorkflowAuditLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid workflowId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select pg_advisory_xact_lock(@workflow_lock_key);";
        command.Parameters.AddWithValue("workflow_lock_key", CreateWorkflowAuditLockKey(workflowId));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static long CreateWorkflowAuditLockKey(Guid workflowId)
    {
        var hash = Sha256Digest.ComputeBytes(workflowId.ToByteArray());
        return BinaryPrimitives.ReadInt64BigEndian(hash.AsSpan(0, sizeof(long)));
    }

    // The last event is the one no other event follows. The latest timestamp is not proof: a clock set
    // back dates a later event earlier, and linking to the wrong event is refused by the unique index.
    private async Task<(string? Hash, DateTimeOffset? OccurredAtUtc)> LoadPreviousAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid workflowId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select latest.current_hash, latest.audit_json ->> 'occurredAtUtc'
            from {Qualified("operations_continuity_audit")} latest
            where latest.workflow_id = @workflow_id
              and not exists (
                  select 1 from {Qualified("operations_continuity_audit")} successor
                  where successor.workflow_id = latest.workflow_id
                    and successor.previous_hash = latest.current_hash)
            order by latest.occurred_at_utc desc, latest.audit_id desc
            limit 1
            for update of latest;
            """;
        command.Parameters.AddWithValue("workflow_id", workflowId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? (reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
            : (null, null);
    }

    private async Task UpsertWorkflowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OperationsContinuityWorkflow workflow,
        CancellationToken ct)
    {
        // Keep the tenant-resolution precondition at the write seam so all workflow upserts, including
        // transactional workflow starts, reject book-scoped workflows that cannot be tenant-stamped.
        await EnsureLedgerBookTenantResolvableAsync(connection, transaction, workflow, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("operations_continuity_workflows")} (
                workflow_id,
                fund_account_id,
                period_id,
                security_master_snapshot_id,
                broker_source,
                derived_status,
                version,
                created_at_utc,
                updated_at_utc,
                workflow_json,
                updated_at,
                tenant_id)
            values (
                @workflow_id,
                @fund_account_id,
                @period_id,
                @security_master_snapshot_id,
                @broker_source,
                @derived_status,
                @version,
                @created_at_utc,
                @updated_at_utc,
                cast(@workflow_json as jsonb),
                now(),
                -- SEC-005 slice 4c: partition tenant = the fund's AUTHORITATIVE owner, resolved for a
                -- book-scoped workflow through the ledger book's fund into the fund_profile_tenancy registry
                -- (NOT the book's cached tenant_id column, which is a stale null for a book saved before its
                -- fund was claimed — mirroring InsertPeriodAsync). The caller-tenant fallback applies ONLY to
                -- a genuinely book-less workflow (allowed by OperationsStartWorkflowRequestDto): the
                -- @caller_tenant_stamp parameter is bound to null whenever a ledger book is present, so a
                -- book-scoped workflow can never be stamped with a caller tenant that differs from the fund's
                -- registry owner. A book-scoped workflow whose fund is genuinely unbound resolves null and
                -- stays fail-open until the fund is claimed and the workflow is next saved. Under
                -- one-company-per-deployment every path resolves to the single tenant, so behavior is unchanged.
                coalesce(
                    (select t.tenant_id
                     from {Qualified("ledger_books")} b
                     join {Qualified("fund_profile_tenancy")} t
                       on t.fund_profile_id = lower(trim(b.fund_profile_id))
                     where b.ledger_book_id = @tenant_ledger_book_id),
                    @caller_tenant_stamp))
            on conflict (workflow_id) do update
            set fund_account_id = excluded.fund_account_id,
                period_id = excluded.period_id,
                security_master_snapshot_id = excluded.security_master_snapshot_id,
                broker_source = excluded.broker_source,
                derived_status = excluded.derived_status,
                version = excluded.version,
                created_at_utc = excluded.created_at_utc,
                updated_at_utc = excluded.updated_at_utc,
                workflow_json = excluded.workflow_json,
                updated_at = now(),
                -- Preserve an already-stamped owner (first-owner-wins) but fill a null from the re-resolved
                -- book tenant, so a workflow first saved while its book was unbound is stamped on a later save.
                tenant_id = coalesce(operations_continuity_workflows.tenant_id, excluded.tenant_id)
            where operations_continuity_workflows.version < excluded.version
              and (not @require_tenant or lower(trim(operations_continuity_workflows.tenant_id)) = lower(@mutation_tenant));
            """;
        command.Parameters.AddWithValue("workflow_id", workflow.WorkflowId);
        command.Parameters.AddWithValue("fund_account_id", workflow.FundAccountId);
        command.Parameters.AddWithValue("period_id", workflow.PeriodId);
        command.Parameters.AddWithValue("security_master_snapshot_id", (object?)workflow.SecurityMasterSnapshotId ?? DBNull.Value);
        command.Parameters.AddWithValue("broker_source", workflow.BrokerSource);
        command.Parameters.AddWithValue("derived_status", _statusDerivation.Derive(workflow).ToString());
        command.Parameters.AddWithValue("version", workflow.Version);
        command.Parameters.AddWithValue("created_at_utc", workflow.CreatedAtUtc.UtcDateTime);
        command.Parameters.AddWithValue("updated_at_utc", workflow.UpdatedAtUtc.UtcDateTime);
        command.Parameters.AddWithValue("workflow_json", JsonSerializer.Serialize(workflow, JsonOptions));
        command.Parameters.AddWithValue("tenant_ledger_book_id", (object?)workflow.LedgerBookId ?? DBNull.Value);
        // Trust-on-first-use fallback tenant for a genuinely BOOK-LESS workflow only: the resolved tenant of
        // the operator performing the write. Bound to null whenever a ledger book is present, so a
        // book-scoped workflow always derives its tenant from the authoritative fund registry (see the stamp
        // SQL) and can never be mis-stamped with a caller tenant that differs from the fund's owner. The
        // pre-insert ledger-book tenant guard rejects unresolved book scopes before they can persist a
        // tenantless fail-open workflow. Null for a background/non-request writer, which stays fail-open
        // only for genuinely book-less workflows. Trimmed to match the write-side stamp.
        var callerTenantStamp = ResolveCallerTenant();
        var bookLessCallerTenant = workflow.LedgerBookId is null && !string.IsNullOrWhiteSpace(callerTenantStamp)
            ? (object)callerTenantStamp.Trim()
            : DBNull.Value;
        command.Parameters.AddWithValue("caller_tenant_stamp", bookLessCallerTenant);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", callerTenantStamp?.Trim() ?? string.Empty);

        var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (affected != 1)
        {
            await EnsureRetainedWorkflowAuthorityAsync(connection, transaction, workflow.WorkflowId, false, ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"Operations continuity workflow '{workflow.WorkflowId}' was not saved because the stored version is newer or equal.");
        }
    }

    private async Task EnsureLedgerBookTenantResolvableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OperationsContinuityWorkflow workflow,
        CancellationToken ct)
    {
        var caller = RequireMutationTenant();
        await EnsureRetainedWorkflowAuthorityAsync(connection, transaction, workflow.WorkflowId, true, ct).ConfigureAwait(false);
        if (workflow.LedgerBookId is null)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select t.tenant_id, b.tenant_id
            from {Qualified("ledger_books")} b
            join {Qualified("fund_profile_tenancy")} t
              on t.fund_profile_id = lower(trim(b.fund_profile_id))
            where b.ledger_book_id = @tenant_ledger_book_id
            for share of b, t
            """;
        command.Parameters.AddWithValue("tenant_ledger_book_id", workflow.LedgerBookId.Value);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var found = await reader.ReadAsync(ct).ConfigureAwait(false);
        var tenantId = found && !reader.IsDBNull(0) ? reader.GetString(0) : null;
        if (_tenantScope.IsFailClosed && (string.IsNullOrWhiteSpace(tenantId) || reader.IsDBNull(1) ||
            !string.Equals(tenantId.Trim(), caller, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(reader.GetString(1).Trim(), caller, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("The workflow's ledger book must belong to the caller's tenant.");
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new InvalidOperationException(
                $"Operations continuity workflow '{workflow.WorkflowId}' cannot be saved because ledger book '{workflow.LedgerBookId.Value}' does not resolve to a claimed fund tenant.");
        }
    }

    private string? RequireMutationTenant()
    {
        var tenant = ResolveCallerTenant()?.Trim();
        if (_tenantScope.IsFailClosed && (string.IsNullOrWhiteSpace(tenant) ||
            tenant.Equals("all", StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("A tenant-scoped caller is required for workflow mutations and audit history.");
        return tenant;
    }

    private async Task EnsureRetainedWorkflowAuthorityAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid workflowId, bool allowMissing, CancellationToken ct)
    {
        if (!_tenantScope.IsFailClosed)
            return;
        var caller = RequireMutationTenant();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select tenant_id from {Qualified("operations_continuity_workflows")} where workflow_id = @id for share";
        command.Parameters.AddWithValue("id", workflowId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (allowMissing)
                return;
            throw new UnauthorizedAccessException("The retained workflow is unavailable to this tenant.");
        }
        if (reader.IsDBNull(0) || !string.Equals(reader.GetString(0).Trim(), caller, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The retained workflow does not belong to this tenant.");
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("LedgerJournalStoreOptions.ConnectionString is not configured.");
        }

        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private string Qualified(string table)
        => $"{ValidateIdentifier(_options.SchemaName, nameof(_options.SchemaName))}.{ValidateIdentifier(table, nameof(table))}";

    private static OperationsContinuityWorkflow DeserializeWorkflow(string json, Guid workflowId)
        => JsonSerializer.Deserialize<OperationsContinuityWorkflow>(json, JsonOptions)
           ?? throw new InvalidOperationException($"Unable to deserialize operations continuity workflow '{workflowId}'.");

    private static OperationsWorkflowAuditDto DeserializeAudit(string json, Guid workflowId)
        => JsonSerializer.Deserialize<OperationsWorkflowAuditDto>(json, JsonOptions)
           ?? throw new InvalidOperationException($"Unable to deserialize operations continuity audit event for workflow '{workflowId}'.");

    private static string ValidateIdentifier(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{parameterName} is required.");
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                throw new InvalidOperationException($"{parameterName} contains an invalid identifier character.");
            }
        }

        return value;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
