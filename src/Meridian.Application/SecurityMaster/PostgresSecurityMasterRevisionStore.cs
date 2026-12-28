using Meridian.Contracts.Tenancy;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Npgsql;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Durable, Postgres-backed revision-lifecycle store. This is the authority a publish consults to
/// confirm a revision was actually approved through the governed gate, so the guarantee must survive
/// process recycles: an arbitrary revision id can never trigger downstream publish side effects, even
/// across restarts or multiple instances. State transitions are compare-and-set at the database so
/// concurrent or out-of-order lifecycle calls are rejected rather than silently advancing the revision.
/// </summary>
public sealed partial class PostgresSecurityMasterRevisionStore : ISecurityMasterRevisionStore, ISecurityMasterMutationParticipant
{
    private const string RevisionsTable = "security_master_revisions";

    private const string RevisionColumns =
        "revision_id, security_id, state, actor, created_at, updated_at, workflow_id, " +
        "field_path, field_effective_from, field_justification, fund_profile_id, " +
        "field_value, field_value_recorded, base_version, field_base_value, field_base_recorded, " +
        "drafted_by, submitted_by, repair_batch_id, repair_evidence_id, repair_evidence_sha256, reviewed_impact_receipt_id, reviewed_canonical_version, candidate_decision, import_member, identifier_withdrawal_reason";

    private readonly SecurityMasterOptions _options;

    public SecurityMasterOptions MutationOptions => _options;

    public PostgresSecurityMasterRevisionStore(SecurityMasterOptions options)
    {
        _options = options;
    }

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(Guid securityId, string actor, CancellationToken ct = default)
        => PostgresSecurityMasterMutation.ExecuteAsync(_options, securityId,
            () => CreateDraftCoreAsync(securityId, actor, fieldPath: null, fieldEffectiveFrom: null, fieldJustification: null, fundProfileId: null, fieldValue: null, ct), ct);

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId,
        string actor,
        string fieldPath,
        DateTimeOffset fieldEffectiveFrom,
        string fieldJustification,
        string? fundProfileId = null,
        SecurityMasterRevisionFieldValue? fieldValue = null,
        CancellationToken ct = default)
        => PostgresSecurityMasterMutation.ExecuteAsync(_options, securityId,
            () => CreateDraftCoreAsync(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification, fundProfileId, fieldValue, ct), ct);

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId,
        string actor,
        string fieldPath,
        DateTimeOffset fieldEffectiveFrom,
        string fieldJustification,
        string? fundProfileId,
        SecurityMasterRevisionFieldValue? fieldValue,
        SecurityMasterRevisionFieldBase fieldBase,
        CancellationToken ct = default)
        => PostgresSecurityMasterMutation.ExecuteAsync(_options, securityId,
            () => CreateDraftCoreAsync(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification, fundProfileId, fieldValue, ct, fieldBase), ct);

    public Task<SecurityMasterRevisionRecord> CreateDraftAsync(
        Guid securityId, string actor, string fieldPath, DateTimeOffset fieldEffectiveFrom,
        string fieldJustification, string? fundProfileId, SecurityMasterRevisionFieldValue fieldValue,
        SecurityMasterRevisionFieldBase fieldBase, SecurityMasterRevisionDraftContext context,
        CancellationToken ct = default)
        => PostgresSecurityMasterMutation.ExecuteAsync(_options, securityId,
            () => CreateDraftCoreAsync(securityId, actor, fieldPath, fieldEffectiveFrom, fieldJustification,
                fundProfileId, fieldValue, ct, fieldBase, context), ct);

    private async Task<SecurityMasterRevisionRecord> CreateDraftCoreAsync(
        Guid securityId,
        string actor,
        string? fieldPath,
        DateTimeOffset? fieldEffectiveFrom,
        string? fieldJustification,
        string? fundProfileId,
        SecurityMasterRevisionFieldValue? fieldValue,
        CancellationToken ct,
        SecurityMasterRevisionFieldBase? fieldBase = null,
        SecurityMasterRevisionDraftContext? context = null)
    {
        var now = DateTimeOffset.UtcNow;
        var record = new SecurityMasterRevisionRecord(
            RevisionId: Guid.NewGuid(),
            SecurityId: securityId,
            State: SecurityMasterRevisionStateDto.Draft,
            Actor: actor,
            CreatedAt: now,
            UpdatedAt: now,
            WorkflowId: null,
            FieldPath: fieldPath,
            FieldEffectiveFrom: fieldEffectiveFrom,
            FieldJustification: fieldJustification,
            FundProfileId: string.IsNullOrWhiteSpace(fundProfileId) ? null : fundProfileId.Trim(),
            FieldValue: fieldValue?.Value,
            FieldValueRecorded: fieldValue is not null,
            BaseVersion: fieldBase?.BaseVersion,
            FieldBaseSnapshot: fieldBase?.FieldSnapshot)
        {
            DraftedBy = actor,
            CandidateDecision = fieldValue?.CandidateDecision,
            ImportMember = fieldValue?.ImportMember,
            RepairBatchId = context?.RepairBatchId,
            RepairEvidenceId = context?.EvidenceId,
            RepairEvidenceSha256 = context?.EvidenceSha256
        };

        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            insert into {Qualified(RevisionsTable)} (
                revision_id, security_id, state, actor, created_at, updated_at, workflow_id,
                field_path, field_effective_from, field_justification, fund_profile_id,
                field_value, field_value_recorded, base_version, field_base_value, field_base_recorded,
                drafted_by, repair_batch_id, repair_evidence_id, repair_evidence_sha256, candidate_decision, import_member)
            values (
                @revision_id, @security_id, @state, @actor, @created_at, @updated_at, @workflow_id,
                @field_path, @field_effective_from, @field_justification, @fund_profile_id,
                @field_value, @field_value_recorded, @base_version, @field_base_value, @field_base_recorded,
                @drafted_by, @repair_batch_id, @repair_evidence_id, @repair_evidence_sha256, @candidate_decision, @import_member);
            """;
        command.Parameters.AddWithValue("revision_id", record.RevisionId);
        command.Parameters.AddWithValue("security_id", record.SecurityId);
        command.Parameters.AddWithValue("state", record.State.ToString());
        command.Parameters.AddWithValue("actor", record.Actor);
        command.Parameters.AddWithValue("created_at", record.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("updated_at", record.UpdatedAt.UtcDateTime);
        command.Parameters.AddWithValue("workflow_id", (object?)record.WorkflowId ?? DBNull.Value);
        command.Parameters.AddWithValue("field_path", (object?)record.FieldPath ?? DBNull.Value);
        command.Parameters.AddWithValue("field_effective_from", (object?)record.FieldEffectiveFrom?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("field_justification", (object?)record.FieldJustification ?? DBNull.Value);
        command.Parameters.AddWithValue("fund_profile_id", (object?)record.FundProfileId ?? DBNull.Value);
        command.Parameters.AddWithValue("field_value", (object?)record.FieldValue ?? DBNull.Value);
        command.Parameters.AddWithValue("field_value_recorded", record.FieldValueRecorded);
        command.Parameters.AddWithValue("base_version", (object?)record.BaseVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("field_base_value", (object?)record.FieldBaseSnapshot ?? DBNull.Value);
        command.Parameters.AddWithValue("field_base_recorded", record.FieldBaseRecorded);

        command.Parameters.AddWithValue("drafted_by", actor);
        command.Parameters.AddWithValue("repair_batch_id", (object?)record.RepairBatchId ?? DBNull.Value);
        command.Parameters.AddWithValue("repair_evidence_id", (object?)record.RepairEvidenceId ?? DBNull.Value);
        command.Parameters.AddWithValue("repair_evidence_sha256", (object?)record.RepairEvidenceSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("candidate_decision", NpgsqlTypes.NpgsqlDbType.Jsonb, record.CandidateDecision is null
            ? DBNull.Value : JsonSerializer.Serialize(record.CandidateDecision, CandidateDecisionJsonContext.Default.SecurityMasterCandidateDecision));
        command.Parameters.AddWithValue("import_member", NpgsqlTypes.NpgsqlDbType.Jsonb, record.ImportMember is null
            ? DBNull.Value : JsonSerializer.Serialize(record.ImportMember, CandidateDecisionJsonContext.Default.SecurityImportMember));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return record;
    }

    /// <summary>Serialize the last publication check with withdrawal of a blocked replacement or restore.</summary>
    internal async Task LockApprovedRevisionAsync(Guid securityId, Guid revisionId, CancellationToken ct)
    {
        if (!PostgresSecurityMasterMutation.IsActiveFor(_options, securityId))
            throw new InvalidOperationException("A revision lock requires the current security mutation.");
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"""
            select state from {Qualified(RevisionsTable)}
            where revision_id = @revision and security_id = @security for update;
            """;
        command.Parameters.AddWithValue("revision", revisionId);
        command.Parameters.AddWithValue("security", securityId);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not "Approved")
            throw new SecurityMasterRevisionStateException(revisionId, "the revision is no longer approved for publication.");
    }

    public async Task<SecurityMasterRevisionRecord?> GetAsync(Guid revisionId, CancellationToken ct = default)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select {RevisionColumns}
            from {Qualified(RevisionsTable)}
            where revision_id = @revision_id;
            """;
        command.Parameters.AddWithValue("revision_id", revisionId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MapRevision(reader) : null;
    }

    public async Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListBySecurityAsync(
        Guid securityId, CancellationToken ct = default)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select {RevisionColumns}
            from {Qualified(RevisionsTable)}
            where security_id = @security_id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);

        var revisions = new List<SecurityMasterRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            revisions.Add(MapRevision(reader));
        }

        return revisions;
    }

    public Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListByStatesAsync(
        IReadOnlyCollection<SecurityMasterRevisionStateDto> states, int limit, CancellationToken ct = default)
        => ListRevisionsAsync(states, limit, null, null, scopeImports: false, ct);

    /// <summary>
    /// Apply batch ownership in SQL and check each distinct fund once across the candidate pages.
    /// A page of another tenant's work cannot displace the reader's oldest visible revisions.
    /// </summary>
    public async Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListForReviewAsync(
        IReadOnlyCollection<SecurityMasterRevisionStateDto> states, int limit, Guid? securityId,
        SecurityMasterImpactScope? scope, IFundProfileTenancyRegistry? ownership, CancellationToken ct = default)
    {
        var visible = new List<SecurityMasterRevisionRecord>();
        var funds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        SecurityMasterRevisionRecord? cursor = null;
        var count = Math.Clamp(limit, 1, 1000);
        var pageSize = Math.Max(count, 64);
        while (visible.Count < count)
        {
            var candidates = await ListRevisionsAsync(states, pageSize, securityId, scope, scopeImports: true,
                ct, cursor).ConfigureAwait(false);
            foreach (var row in candidates)
            {
                if (!string.IsNullOrWhiteSpace(row.FundProfileId))
                {
                    if (!funds.TryGetValue(row.FundProfileId, out var authorized))
                    {
                        authorized = await SecurityMasterReviewOwnership.AllowsAsync(ownership, scope, row.FundProfileId, ct)
                            .ConfigureAwait(false);
                        funds.Add(row.FundProfileId, authorized);
                    }
                    if (!authorized)
                        continue;
                }
                visible.Add(row);
                if (visible.Count == count)
                    break;
            }
            if (candidates.Count < pageSize)
                break;
            cursor = candidates[^1];
        }
        return visible;
    }

    private async Task<IReadOnlyList<SecurityMasterRevisionRecord>> ListRevisionsAsync(
        IReadOnlyCollection<SecurityMasterRevisionStateDto> states, int limit, Guid? securityId,
        SecurityMasterImpactScope? scope, bool scopeImports, CancellationToken ct, SecurityMasterRevisionRecord? after = null)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (states.Count == 0)
        {
            return [];
        }

        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText =
            $"""
            select {RevisionColumns}
            from {Qualified(RevisionsTable)}
            where state = any(@states)
              and (@security_id is null or security_id = @security_id)
              and (@cursor_time is null or (updated_at, revision_id) > (@cursor_time, @cursor_id))
              and (not @scope_imports or import_member is null or exists (
                select 1 from {Qualified("security_master_import_batches")} b
                where b.batch_id = (import_member ->> 'BatchId')::uuid and b.tenant_id = @tenant
                    and b.company_id is not distinct from @company))
            order by updated_at, revision_id
            limit @limit;
            """;
        command.Parameters.Add(new Npgsql.NpgsqlParameter("states", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
        {
            Value = states.Select(static state => state.ToString()).ToArray()
        });
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        command.Parameters.AddWithValue("security_id", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)securityId ?? DBNull.Value);
        command.Parameters.AddWithValue("cursor_time", NpgsqlTypes.NpgsqlDbType.TimestampTz, (object?)after?.UpdatedAt.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("cursor_id", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)after?.RevisionId ?? DBNull.Value);
        command.Parameters.AddWithValue("scope_imports", scopeImports);
        command.Parameters.AddWithValue("tenant", NpgsqlTypes.NpgsqlDbType.Text, (object?)scope?.TenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("company", NpgsqlTypes.NpgsqlDbType.Text, (object?)scope?.CompanyId ?? DBNull.Value);

        var revisions = new List<SecurityMasterRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            revisions.Add(MapRevision(reader));
        }

        return revisions;
    }

    public async Task<SecurityMasterRevisionRecord> TransitionAsync(
        Guid revisionId, SecurityMasterRevisionStateDto expected, SecurityMasterRevisionStateDto next,
        string actor, Guid? workflowIdForSubmit = null, CancellationToken ct = default)
    {
        var revision = await GetAsync(revisionId, ct).ConfigureAwait(false)
            ?? throw new SecurityMasterRevisionStateException(revisionId, "no such revision.");
        return await PostgresSecurityMasterMutation.ExecuteAsync(_options, revision.SecurityId,
            () => TransitionCoreAsync(revisionId, expected, next, actor, workflowIdForSubmit, ct), ct).ConfigureAwait(false);
    }

    public async Task<SecurityMasterRevisionRecord> WithdrawBlockedIdentifierAsync(
        Guid revisionId, string actor, string reason,
        SecurityMasterRevisionStateDto expected = SecurityMasterRevisionStateDto.Approved, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (expected is not (SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved))
            throw new SecurityMasterRevisionStateException(revisionId, "only a pending identifier change or restore can be withdrawn.");
        var revision = await GetAsync(revisionId, ct).ConfigureAwait(false);
        if (revision is null || !SecurityLifecycleProposal.IsWithdrawalCandidate(revision))
            throw new SecurityMasterRevisionStateException(revisionId, "only identifier changes and restores can be withdrawn.");
        return await PostgresSecurityMasterMutation.ExecuteAsync(_options, revision.SecurityId,
            () => TransitionCoreAsync(revisionId, expected, SecurityMasterRevisionStateDto.Rejected,
                actor, null, ct, reason.Trim()), ct).ConfigureAwait(false);
    }

    private async Task<SecurityMasterRevisionRecord> TransitionCoreAsync(
        Guid revisionId,
        SecurityMasterRevisionStateDto expected,
        SecurityMasterRevisionStateDto next,
        string actor,
        Guid? workflowIdForSubmit = null,
        CancellationToken ct = default,
        string? withdrawalReason = null)
    {
        // Bind the submitting workflow only on the Draft→Submitted transition; other transitions
        // preserve the existing binding so approval can be restricted to the same lane.
        var bindWorkflow = next == SecurityMasterRevisionStateDto.Submitted && workflowIdForSubmit.HasValue;

        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();

        // Compare-and-set at the database: the row transitions only when its current state still
        // matches the expected state, so a concurrent or out-of-order transition matches zero rows.
        command.CommandText =
            $"""
            update {Qualified(RevisionsTable)}
            set state = @next,
                actor = @actor,
                identifier_withdrawal_reason = coalesce(@withdrawal_reason, identifier_withdrawal_reason),
                updated_at = @updated_at,
                workflow_id = case when @bind_workflow then @workflow_id::uuid else workflow_id end,
                submitted_by = case when @next = 'Submitted' then coalesce(submitted_by, @actor) else submitted_by end
            where revision_id = @revision_id and state = @expected
            returning {RevisionColumns};
            """;
        command.Parameters.AddWithValue("withdrawal_reason", NpgsqlTypes.NpgsqlDbType.Text, (object?)withdrawalReason ?? DBNull.Value);
        command.Parameters.AddWithValue("next", next.ToString());
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow.UtcDateTime);
        command.Parameters.AddWithValue("bind_workflow", bindWorkflow);
        command.Parameters.AddWithValue("workflow_id", (object?)workflowIdForSubmit ?? DBNull.Value);
        command.Parameters.AddWithValue("revision_id", revisionId);
        command.Parameters.AddWithValue("expected", expected.ToString());

        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return MapRevision(reader);
            }
        }

        // Zero rows updated: report whether the revision is missing or simply in a different state.
        // Reuse the held connection lease; opening another enlisted lease here would wait on
        // ourselves when passport readers share this mutation's connection.
        command.CommandText = $"select {RevisionColumns} from {Qualified(RevisionsTable)} where revision_id = @revision_id;";
        await using var currentReader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var current = await currentReader.ReadAsync(ct).ConfigureAwait(false) ? MapRevision(currentReader) : null;
        throw current is null
            ? new SecurityMasterRevisionStateException(revisionId, $"no such revision (expected state {expected}).")
            : new SecurityMasterRevisionStateException(revisionId, $"expected state {expected} but the revision is {current.State}.");
    }

    private static SecurityMasterRevisionRecord MapRevision(DbDataReader reader) => new(
        RevisionId: reader.GetGuid(0),
        SecurityId: reader.GetGuid(1),
        State: SecurityMasterEnumReads.ParseOrFallback(reader.GetString(2), SecurityMasterRevisionStateDto.Unknown),
        Actor: reader.GetString(3),
        CreatedAt: new DateTimeOffset(reader.GetDateTime(4), TimeSpan.Zero),
        UpdatedAt: new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero),
        WorkflowId: reader.IsDBNull(6) ? null : reader.GetGuid(6),
        FieldPath: reader.IsDBNull(7) ? null : reader.GetString(7),
        FieldEffectiveFrom: reader.IsDBNull(8) ? null : new DateTimeOffset(reader.GetDateTime(8), TimeSpan.Zero),
        FieldJustification: reader.IsDBNull(9) ? null : reader.GetString(9),
        FundProfileId: reader.IsDBNull(10) ? null : reader.GetString(10),
        FieldValue: reader.IsDBNull(11) ? null : reader.GetString(11),
        FieldValueRecorded: !reader.IsDBNull(12) && reader.GetBoolean(12),
        // A base is read back only when the row recorded one, so a legacy row stays base-less.
        BaseVersion: !reader.IsDBNull(15) && reader.GetBoolean(15) && !reader.IsDBNull(13) ? reader.GetInt64(13) : null,
        FieldBaseSnapshot: !reader.IsDBNull(15) && reader.GetBoolean(15) && !reader.IsDBNull(14) ? reader.GetString(14) : null)
    {
        DraftedBy = reader.IsDBNull(16) ? null : reader.GetString(16),
        SubmittedBy = reader.IsDBNull(17) ? null : reader.GetString(17),
        RepairBatchId = reader.IsDBNull(18) ? null : reader.GetGuid(18),
        RepairEvidenceId = reader.IsDBNull(19) ? null : reader.GetString(19),
        RepairEvidenceSha256 = reader.IsDBNull(20) ? null : reader.GetString(20),
        ReviewedImpactReceiptId = reader.IsDBNull(21) ? null : reader.GetString(21),
        ReviewedCanonicalVersion = reader.IsDBNull(22) ? null : reader.GetInt64(22),
        CandidateDecision = reader.IsDBNull(23) ? null : JsonSerializer.Deserialize(reader.GetString(23),
            CandidateDecisionJsonContext.Default.SecurityMasterCandidateDecision),
        ImportMember = reader.IsDBNull(24) ? null : JsonSerializer.Deserialize(reader.GetString(24),
            CandidateDecisionJsonContext.Default.SecurityImportMember),
        IdentifierWithdrawalReason = reader.IsDBNull(25) ? null : reader.GetString(25)
    };

    private string Qualified(string table) => $"{_options.Schema}.{table}";
}

[JsonSerializable(typeof(SecurityMasterCandidateDecision))]
[JsonSerializable(typeof(SecurityImportMember))]
[JsonSerializable(typeof(SecurityImportManifest))]
internal sealed partial class CandidateDecisionJsonContext : JsonSerializerContext;
