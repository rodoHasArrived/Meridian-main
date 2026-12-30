using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Identity.Auth;
using Meridian.Storage.Archival;
using Meridian.Storage.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Meridian.Identity;

/// <summary>Configures the PostgreSQL connection and schema used for scoped access assignments.</summary>
public sealed class ScopedAccessStoreOptions
{
    public string ConnectionString { get; init; } = string.Empty;
    public string Schema { get; init; } = "identity_access";
}

/// <summary>Persists and retrieves scoped user access assignments and their mutations.</summary>
public interface IScopedAccessAssignmentStore
{
    Task<IReadOnlyList<UserAccessAssignmentDto>> ListAsync(CancellationToken ct = default);

    Task<UserAccessAssignmentDto?> GetAsync(Guid assignmentId, CancellationToken ct = default);

    Task<UserAccessAssignmentDto> CreateAsync(UserAccessAssignmentDto assignment, CancellationToken ct = default);

    Task<UserAccessAssignmentDto> ReplaceAsync(
        UserAccessAssignmentDto assignment,
        long expectedVersion,
        CancellationToken ct = default);
}

/// <summary>Stores scoped access assignments in a local JSON file.</summary>
public sealed class FileScopedAccessAssignmentStore : IScopedAccessAssignmentStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly object _gate = new();
    private readonly ILogger<FileScopedAccessAssignmentStore>? _logger;

    public FileScopedAccessAssignmentStore(string path, ILogger<FileScopedAccessAssignmentStore>? logger = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _logger = logger;
    }

    public Task<IReadOnlyList<UserAccessAssignmentDto>> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<UserAccessAssignmentDto>>(ReadSnapshot().Assignments);
    }

    public Task<UserAccessAssignmentDto?> GetAsync(Guid assignmentId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var assignment = ReadSnapshot().Assignments.FirstOrDefault(candidate => candidate.AssignmentId == assignmentId);
        return Task.FromResult(assignment);
    }

    public Task<UserAccessAssignmentDto> CreateAsync(UserAccessAssignmentDto assignment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var snapshot = ReadSnapshotLocked(forWrite: true);
            if (snapshot.Assignments.Any(candidate => candidate.AssignmentId == assignment.AssignmentId))
            {
                throw new InvalidOperationException($"Access assignment '{assignment.AssignmentId}' already exists.");
            }

            var next = snapshot.Assignments
                .Append(assignment)
                .OrderBy(candidate => candidate.PrincipalId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.ScopeKind)
                .ThenBy(candidate => candidate.ScopeId)
                .ThenBy(candidate => candidate.AssignmentId)
                .ToArray();

            SaveSnapshotLocked(new ScopedAccessAssignmentSnapshot(next), ct);
            return Task.FromResult(assignment);
        }
    }

    public Task<UserAccessAssignmentDto> ReplaceAsync(
        UserAccessAssignmentDto assignment,
        long expectedVersion,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var snapshot = ReadSnapshotLocked(forWrite: true);
            var assignments = snapshot.Assignments.ToList();
            var index = assignments.FindIndex(candidate => candidate.AssignmentId == assignment.AssignmentId);
            if (index < 0)
            {
                throw new KeyNotFoundException($"Access assignment '{assignment.AssignmentId}' was not found.");
            }

            if (assignments[index].Version != expectedVersion)
            {
                throw new InvalidOperationException(
                    $"Access assignment '{assignment.AssignmentId}' version conflict. Expected {expectedVersion}, found {assignments[index].Version}.");
            }

            assignments[index] = assignment;
            SaveSnapshotLocked(new ScopedAccessAssignmentSnapshot(assignments), ct);
            return Task.FromResult(assignment);
        }
    }

    private ScopedAccessAssignmentSnapshot ReadSnapshot()
    {
        lock (_gate)
        {
            return ReadSnapshotLocked();
        }
    }

    /// <param name="forWrite">
    /// True on mutation paths. Reads fail safe to an empty list on a corrupt file, but a write
    /// built on that empty list would replace every stored assignment, so writes refuse instead.
    /// </param>
    private ScopedAccessAssignmentSnapshot ReadSnapshotLocked(bool forWrite = false)
    {
        if (!File.Exists(_path))
        {
            return new ScopedAccessAssignmentSnapshot([]);
        }

        try
        {
            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<ScopedAccessAssignmentSnapshot>(json, JsonOptions)
                ?? new ScopedAccessAssignmentSnapshot([]);
        }
        catch (JsonException ex) when (forWrite)
        {
            _logger?.LogError(
                ex,
                "Refusing to write scoped access assignments: governance file at {Path} is corrupt. Manual data-integrity review required.",
                _path);
            throw new InvalidOperationException(
                "The scoped access assignment file is corrupt; refusing to overwrite it. Repair or restore the file first.", ex);
        }
        catch (JsonException ex)
        {
            // Fail safe (no assignments) so authorization keeps evaluating, but surface the
            // data-integrity problem instead of silently masking a corrupt governance file as
            // "no scoped access assignments exist".
            _logger?.LogError(
                ex,
                "Corrupt scoped-access-assignment governance file at {Path}; treating as no assignments. Manual data-integrity review required.",
                _path);
            return new ScopedAccessAssignmentSnapshot([]);
        }
    }

    private void SaveSnapshotLocked(ScopedAccessAssignmentSnapshot snapshot, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        AtomicFileWriter.WriteAsync(_path, json, ct).GetAwaiter().GetResult();
    }

    private sealed record ScopedAccessAssignmentSnapshot(IReadOnlyList<UserAccessAssignmentDto> Assignments);
}

/// <summary>Stores scoped access assignments in PostgreSQL using the configured identity schema.</summary>
public sealed class PostgresScopedAccessAssignmentStore : IScopedAccessAssignmentStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ScopedAccessStoreOptions _options;

    public PostgresScopedAccessAssignmentStore(ScopedAccessStoreOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public Task EnsureMigratedAsync(CancellationToken ct = default) =>
        AppContext.TryGetSwitch("Meridian.Identity.UseProvisionedAssignmentService", out var provisioned) && provisioned
            ? VerifyProvisionedServiceAsync(ct)
            : MigrationRunner().EnsureMigratedAsync(ct);

    // Both hosts use this store during startup. A restricted service must never
    // try the owner's DDL or silently proceed if the policy rollout is incomplete.
    private async Task VerifyProvisionedServiceAsync(CancellationToken ct)
    {
        var inspection = await InspectMigrationsAsync(ct).ConfigureAwait(false);
        if (!inspection.IsCurrent)
        {
            throw new InvalidOperationException(
                "The identity directory needs owner migration or checksum review before startup.");
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select session_user = current_user
               and {Q("require_assignment_service")}()
               and not exists (select 1 from {Q("identity_access_schema_migrations")} where checksum is null)
               and not exists (select 1 from pg_catalog.pg_auth_members m
                               join pg_catalog.pg_roles u on u.oid in (m.roleid, m.member)
                               where u.rolname = session_user)
               and pg_catalog.row_security_active(c.oid)
               and pg_catalog.has_table_privilege(c.oid, 'SELECT')
               and pg_catalog.has_table_privilege(c.oid, 'INSERT')
               and pg_catalog.has_table_privilege(c.oid, 'UPDATE')
               and not pg_catalog.has_table_privilege(c.oid, 'DELETE, TRUNCATE, TRIGGER')
               and not pg_catalog.has_schema_privilege(n.oid, 'CREATE')
               and (select count(*) from pg_catalog.pg_policy p where p.polrelid = c.oid) = 2
               and exists (select 1 from pg_catalog.pg_policy p
                           where p.polrelid = c.oid and p.polname = 'assignment_directory_boundary'
                             and not p.polpermissive and p.polcmd = '*' and p.polroles = array[0::oid]
                             and p.polqual is not null and p.polwithcheck is not null)
               and exists (select 1 from pg_catalog.pg_policy p
                           where p.polrelid = c.oid and p.polname = 'assignment_directory_service'
                             and p.polpermissive and p.polcmd = '*' and p.polroles = array[0::oid]
                             and p.polqual is not null and p.polwithcheck is not null)
            from pg_catalog.pg_class c
            join pg_catalog.pg_namespace n on n.oid = c.relnamespace
            where n.nspname = @schema and c.relname = 'user_access_assignment'
            """;
        command.Parameters.AddWithValue("schema", _options.Schema);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
        {
            throw new InvalidOperationException(
                "The scoped assignment login, checksums, privileges or row policies are not ready for service.");
        }
    }

    /// <summary>Reads only the migration ledger, never the access assignments.</summary>
    public Task<PostgresMigrationInspection> InspectMigrationsAsync(CancellationToken ct = default) =>
        MigrationRunner().InspectAsync(ct);

    private PostgresMigrationRunner MigrationRunner()
    {
        // The DDL lives in Migrations/*.sql (copied to
        // IdentityAccess/Migrations in the output) and runs through the shared runner:
        // one transaction, advisory-lock serialization, and a checksum ledger. Reapply
        // drift policy preserves the historical re-run-every-startup semantics.
        return new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = _options.ConnectionString,
            Schema = _options.Schema,
            ScriptsSubdirectory = Path.Combine("IdentityAccess", "Migrations"),
            DisplayName = "Identity scoped access",
            LockScopeName = "identity_scoped_access",
            ConnectionStringSettingName = $"{nameof(ScopedAccessStoreOptions)}.{nameof(_options.ConnectionString)}",
            LedgerTableName = "identity_access_schema_migrations",
            QuoteSchemaInScripts = true,
            DriftPolicy = MigrationDriftPolicy.Reapply,
        });
    }

    public async Task<IReadOnlyList<UserAccessAssignmentDto>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {Q("user_access_assignment")} ORDER BY principal_id, scope_kind, scope_id, effective_from";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<UserAccessAssignmentDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    public async Task<UserAccessAssignmentDto?> GetAsync(Guid assignmentId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {Q("user_access_assignment")} WHERE assignment_id = @assignment_id";
        command.Parameters.AddWithValue("assignment_id", assignmentId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<UserAccessAssignmentDto> CreateAsync(UserAccessAssignmentDto assignment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = BuildUpsertCommand(connection, assignment);
        command.CommandText += " ON CONFLICT (assignment_id) DO NOTHING";
        var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (rows == 0)
        {
            throw new InvalidOperationException($"Access assignment '{assignment.AssignmentId}' already exists.");
        }

        return assignment;
    }

    public async Task<UserAccessAssignmentDto> ReplaceAsync(
        UserAccessAssignmentDto assignment,
        long expectedVersion,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = BuildUpdateCommand(connection, assignment, expectedVersion);
        var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (rows > 0)
        {
            return assignment;
        }

        var current = await GetAsync(assignment.AssignmentId, ct).ConfigureAwait(false);
        if (current is null)
        {
            throw new KeyNotFoundException($"Access assignment '{assignment.AssignmentId}' was not found.");
        }

        throw new InvalidOperationException(
            $"Access assignment '{assignment.AssignmentId}' version conflict. Expected {expectedVersion}, found {current.Version}.");
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("ScopedAccessStoreOptions.ConnectionString is not configured.");
        }

        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private NpgsqlCommand BuildUpsertCommand(NpgsqlConnection connection, UserAccessAssignmentDto assignment)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {Q("user_access_assignment")} (
                assignment_id, principal_id, principal_kind, scope_kind, scope_id, role,
                role_profile_name, permission_names, permission_mask, effective_from, effective_to,
                granted_by, rationale, correlation_id, version, created_at_utc, updated_at_utc,
                revoked_by, revoked_at_utc, revocation_reason, last_audit_id,
                approval_limit_amount, approval_limit_currency, segregation_of_duties_rule)
            VALUES (
                @assignment_id, @principal_id, @principal_kind, @scope_kind, @scope_id, @role,
                @role_profile_name, @permission_names::jsonb, @permission_mask, @effective_from, @effective_to,
                @granted_by, @rationale, @correlation_id, @version, @created_at_utc, @updated_at_utc,
                @revoked_by, @revoked_at_utc, @revocation_reason, @last_audit_id,
                @approval_limit_amount, @approval_limit_currency, @segregation_of_duties_rule)
            """;
        AddParameters(command, assignment);
        return command;
    }

    private NpgsqlCommand BuildUpdateCommand(NpgsqlConnection connection, UserAccessAssignmentDto assignment, long expectedVersion)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {Q("user_access_assignment")}
            SET principal_id = @principal_id,
                principal_kind = @principal_kind,
                scope_kind = @scope_kind,
                scope_id = @scope_id,
                role = @role,
                role_profile_name = @role_profile_name,
                permission_names = @permission_names::jsonb,
                permission_mask = @permission_mask,
                effective_from = @effective_from,
                effective_to = @effective_to,
                granted_by = @granted_by,
                rationale = @rationale,
                correlation_id = @correlation_id,
                version = @version,
                created_at_utc = @created_at_utc,
                updated_at_utc = @updated_at_utc,
                revoked_by = @revoked_by,
                revoked_at_utc = @revoked_at_utc,
                revocation_reason = @revocation_reason,
                last_audit_id = @last_audit_id,
                approval_limit_amount = @approval_limit_amount,
                approval_limit_currency = @approval_limit_currency,
                segregation_of_duties_rule = @segregation_of_duties_rule
            WHERE assignment_id = @assignment_id AND version = @expected_version
            """;
        AddParameters(command, assignment);
        command.Parameters.AddWithValue("expected_version", expectedVersion);
        return command;
    }

    private static void AddParameters(NpgsqlCommand command, UserAccessAssignmentDto assignment)
    {
        command.Parameters.AddWithValue("assignment_id", assignment.AssignmentId);
        command.Parameters.AddWithValue("principal_id", assignment.PrincipalId);
        command.Parameters.AddWithValue("principal_kind", assignment.PrincipalKind.ToString());
        command.Parameters.AddWithValue("scope_kind", assignment.ScopeKind.ToString());
        command.Parameters.AddWithValue("scope_id", assignment.ScopeId.HasValue ? assignment.ScopeId.Value : DBNull.Value);
        command.Parameters.AddWithValue("role", assignment.Role);
        command.Parameters.AddWithValue("role_profile_name", (object?)assignment.RoleProfileName ?? DBNull.Value);
        command.Parameters.AddWithValue("permission_names", JsonSerializer.Serialize(assignment.PermissionNames, JsonOptions));
        command.Parameters.AddWithValue("permission_mask", assignment.PermissionMask);
        command.Parameters.AddWithValue("effective_from", assignment.EffectiveFrom);
        command.Parameters.AddWithValue("effective_to", assignment.EffectiveTo.HasValue ? assignment.EffectiveTo.Value : DBNull.Value);
        command.Parameters.AddWithValue("granted_by", assignment.GrantedBy);
        command.Parameters.AddWithValue("rationale", assignment.Rationale);
        command.Parameters.AddWithValue("correlation_id", assignment.CorrelationId);
        command.Parameters.AddWithValue("version", assignment.Version);
        command.Parameters.AddWithValue("created_at_utc", assignment.CreatedAtUtc);
        command.Parameters.AddWithValue("updated_at_utc", assignment.UpdatedAtUtc);
        command.Parameters.AddWithValue("revoked_by", (object?)assignment.RevokedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("revoked_at_utc", assignment.RevokedAtUtc.HasValue ? assignment.RevokedAtUtc.Value : DBNull.Value);
        command.Parameters.AddWithValue("revocation_reason", (object?)assignment.RevocationReason ?? DBNull.Value);
        command.Parameters.AddWithValue("last_audit_id", (object?)assignment.LastAuditId ?? DBNull.Value);
        command.Parameters.AddWithValue("approval_limit_amount", assignment.ApprovalLimitAmount.HasValue ? assignment.ApprovalLimitAmount.Value : DBNull.Value);
        command.Parameters.AddWithValue("approval_limit_currency", (object?)assignment.ApprovalLimitCurrency ?? DBNull.Value);
        command.Parameters.AddWithValue("segregation_of_duties_rule", (object?)assignment.SegregationOfDutiesRule ?? DBNull.Value);
    }

    private static UserAccessAssignmentDto Read(NpgsqlDataReader reader)
        => new(
            reader.GetGuid(reader.GetOrdinal("assignment_id")),
            reader.GetString(reader.GetOrdinal("principal_id")),
            Enum.Parse<AccessPrincipalKindDto>(reader.GetString(reader.GetOrdinal("principal_kind"))),
            Enum.Parse<AccessScopeKindDto>(reader.GetString(reader.GetOrdinal("scope_kind"))),
            reader.IsDBNull(reader.GetOrdinal("scope_id")) ? null : reader.GetGuid(reader.GetOrdinal("scope_id")),
            reader.GetString(reader.GetOrdinal("role")),
            reader.IsDBNull(reader.GetOrdinal("role_profile_name")) ? null : reader.GetString(reader.GetOrdinal("role_profile_name")),
            JsonSerializer.Deserialize<IReadOnlyList<string>>(reader.GetString(reader.GetOrdinal("permission_names")), JsonOptions) ?? [],
            reader.GetInt64(reader.GetOrdinal("permission_mask")),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("effective_from")),
            reader.IsDBNull(reader.GetOrdinal("effective_to")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("effective_to")),
            reader.GetString(reader.GetOrdinal("granted_by")),
            reader.GetString(reader.GetOrdinal("rationale")),
            reader.GetString(reader.GetOrdinal("correlation_id")),
            reader.GetInt64(reader.GetOrdinal("version")),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at_utc")),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("updated_at_utc")),
            reader.IsDBNull(reader.GetOrdinal("revoked_by")) ? null : reader.GetString(reader.GetOrdinal("revoked_by")),
            reader.IsDBNull(reader.GetOrdinal("revoked_at_utc")) ? null : reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("revoked_at_utc")),
            reader.IsDBNull(reader.GetOrdinal("revocation_reason")) ? null : reader.GetString(reader.GetOrdinal("revocation_reason")),
            reader.IsDBNull(reader.GetOrdinal("last_audit_id")) ? null : reader.GetString(reader.GetOrdinal("last_audit_id")),
            reader.IsDBNull(reader.GetOrdinal("approval_limit_amount")) ? null : reader.GetDecimal(reader.GetOrdinal("approval_limit_amount")),
            reader.IsDBNull(reader.GetOrdinal("approval_limit_currency")) ? null : reader.GetString(reader.GetOrdinal("approval_limit_currency")),
            reader.IsDBNull(reader.GetOrdinal("segregation_of_duties_rule")) ? null : reader.GetString(reader.GetOrdinal("segregation_of_duties_rule")));

    private string Q(string table) => $"{QuoteIdentifier(_options.Schema)}.{QuoteIdentifier(table)}";

    private static string QuoteIdentifier(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
