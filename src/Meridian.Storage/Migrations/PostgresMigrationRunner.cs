using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.Migrations;

/// <summary>
/// Shared PostgreSQL SQL-file migration runner used by every feature schema in Meridian.Storage.
/// Applies <c>*.sql</c> scripts from a directory under <see cref="AppContext.BaseDirectory"/> in
/// filename order, records applied scripts (with a SHA-256 checksum) in a durable per-schema
/// migration ledger, and serializes concurrent starters with a transaction-scoped advisory lock.
/// The whole run executes inside a single transaction so a failing script never leaves the schema
/// half-migrated.
/// </summary>
public sealed class PostgresMigrationRunner
{
    private readonly PostgresMigrationRunnerOptions _options;

    public PostgresMigrationRunner(PostgresMigrationRunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        ValidateIdentifier(options.Schema, nameof(options.Schema));
        ValidateIdentifier(options.LedgerTableName, nameof(options.LedgerTableName));
        ValidateIdentifier(options.LedgerKeyColumn, nameof(options.LedgerKeyColumn));
    }

    public async Task EnsureMigratedAsync(CancellationToken ct = default)
    {
        var scripts = GetMigrationScripts();

        await using var connection = await OpenConnectionAsync(ct, forScripts: true).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using (var migrationLock = connection.CreateCommand())
        {
            migrationLock.Transaction = transaction;
            migrationLock.CommandText =
                "select pg_advisory_xact_lock(hashtextextended(@migration_scope, 0));";
            migrationLock.Parameters.AddWithValue(
                "migration_scope",
                $"meridian.{_options.LockScopeName}.migrations.{_options.Schema}");
            await migrationLock.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // Only after the advisory lock: waiting for another starter's long migration is expected,
            // while a script waiting for a table lock makes every later reader of that table wait too.
            migrationLock.CommandText =
                "select set_config('lock_timeout', @lock_timeout, true) where current_setting('lock_timeout') = '0';";
            migrationLock.Parameters.Clear();
            migrationLock.Parameters.AddWithValue("lock_timeout",
                $"{(long)_options.LockTimeout.TotalMilliseconds}ms");
            await migrationLock.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMigrationLedgerAsync(connection, transaction, ct).ConfigureAwait(false);
        // One read for the whole run. The advisory lock above keeps other starters out, and this run
        // records each script only once, so the rows cannot change under it.
        var appliedChecksums = await GetAppliedChecksumsAsync(connection, transaction, ct).ConfigureAwait(false);
        var isUpgrade = _options.BeforeScriptAsync is not null && appliedChecksums.Count > 0;
        if (_options.CheckScriptOrder?.Invoke(appliedChecksums) is { } orderRefusal)
        {
            throw new InvalidOperationException(orderRefusal);
        }

        if (_options.TrackOrdinals)
        {
            var appliedOrdinals = await GetAppliedOrdinalsAsync(connection, transaction, ct).ConfigureAwait(false);
            var refusal = FindUnappliedScriptBelowHighestApplied(
                scripts.Select(static script => (script.FileName, script.Ordinal)).ToList(),
                appliedOrdinals,
                _options.DisplayName);
            if (refusal is not null)
            {
                throw new InvalidOperationException(refusal);
            }
        }

        foreach (var script in scripts)
        {
            var sql = await File.ReadAllTextAsync(script.Path, ct).ConfigureAwait(false);
            var checksum = Sha256Digest.ComputeUtf8(sql);

            if (appliedChecksums.TryGetValue(script.FileName, out var appliedChecksum))
            {
                var action = ResolveAppliedMigrationAction(
                    MatchLineEndings(appliedChecksum, checksum, sql),
                    checksum,
                    _options.DriftPolicy,
                    _options.RepeatableMigrationFileNames.Contains(script.FileName),
                    IsApprovedUpgrade(script.FileName, appliedChecksum, checksum));
                switch (action)
                {
                    case AppliedMigrationAction.Skip:
                        continue;
                    case AppliedMigrationAction.UpdateChecksum:
                        // Row recorded before checksums were tracked: adopt the current content as the
                        // canonical version so future drift is detected, without re-running the script.
                        await UpdateChecksumAsync(connection, transaction, script.FileName, checksum, ct)
                            .ConfigureAwait(false);
                        continue;
                    case AppliedMigrationAction.Throw:
                        throw new InvalidOperationException(
                            $"{_options.DisplayName} migration '{script.FileName}' has changed since it was applied. " +
                            "Applied migrations are never edited: restore the original file and put the change in a new migration.");
                    case AppliedMigrationAction.ExecuteAndUpdateChecksum:
                        // Explicitly repeatable migrations run on every startup. Recognized earlier
                        // content, and any changed script in Reapply mode, also runs so the revised
                        // idempotent behavior takes effect.
                        await BeforeScriptAsync(script.FileName, connection, transaction, isUpgrade, ct).ConfigureAwait(false);
                        await ExecuteScriptAsync(connection, transaction, script.FileName, sql, ct).ConfigureAwait(false);
                        await UpdateChecksumAsync(connection, transaction, script.FileName, checksum, ct)
                            .ConfigureAwait(false);
                        continue;
                    default:
                        throw new InvalidOperationException($"Unsupported applied migration action '{action}'.");
                }
            }

            await BeforeScriptAsync(script.FileName, connection, transaction, isUpgrade, ct).ConfigureAwait(false);
            await ExecuteScriptAsync(connection, transaction, script.FileName, sql, ct).ConfigureAwait(false);
            await RecordMigrationAsync(connection, transaction, script, checksum, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task ResetSchemaAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // Render with the same quoting migrations use: an unquoted mixed-case name case-folds in
        // PostgreSQL, so quoting here would drop a different schema than migrations created.
        command.CommandText = $"drop schema if exists {RenderedSchema} cascade;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Compares the bundled scripts with the migration ledger without changing anything: no schema
    /// or ledger is created, no lock is taken, no script runs, and the reads execute inside a
    /// <c>read only</c> transaction that is rolled back. Use it to explain what the next host start
    /// (or an upgrade) would apply; the governed migration path remains <see cref="EnsureMigratedAsync"/>.
    /// </summary>
    public async Task<PostgresMigrationInspection> InspectAsync(CancellationToken ct = default)
    {
        var scripts = GetMigrationScripts();
        var scriptSql = new List<(string FileName, string Sql, int Ordinal)>(scripts.Count);
        foreach (var script in scripts)
        {
            scriptSql.Add((script.FileName, await File.ReadAllTextAsync(script.Path, ct).ConfigureAwait(false), script.Ordinal));
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await using (var readOnly = connection.CreateCommand())
            {
                readOnly.Transaction = transaction;
                readOnly.CommandText = "set transaction read only;";
                await readOnly.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            bool ledgerExists;
            await using (var exists = connection.CreateCommand())
            {
                exists.Transaction = transaction;
                // information_schema hides tables the role cannot read. Discover the relation
                // independently of grants so a denied SELECT is not reported as a fresh store.
                exists.CommandText = """
                    select exists(select 1 from pg_catalog.pg_class c
                        join pg_catalog.pg_namespace n on n.oid = c.relnamespace
                        where n.nspname = @schema and c.relname = @table);
                    """;
                // Unquoted identifiers fold to lower case in PostgreSQL; quoted schemas keep their case.
                exists.Parameters.AddWithValue("schema", _options.QuoteSchemaInScripts ? _options.Schema : _options.Schema.ToLowerInvariant());
                exists.Parameters.AddWithValue("table", _options.LedgerTableName.ToLowerInvariant());
                ledgerExists = (bool)(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            }

            var applied = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (ledgerExists)
            {
                await using var read = connection.CreateCommand();
                read.Transaction = transaction;
                read.CommandText = $"select {_options.LedgerKeyColumn}, checksum from {LedgerTable};";
                await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    applied[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
            }

            var equivalent = new List<string>();
            var bundled = scriptSql.Select(script =>
            {
                var checksum = Sha256Digest.ComputeUtf8(script.Sql);
                if (applied.TryGetValue(script.FileName, out var recorded) && recorded is not null
                    && recorded != checksum && MatchLineEndings(recorded, checksum, script.Sql) == checksum)
                {
                    equivalent.Add(script.FileName);
                    checksum = recorded;
                }
                return (script.FileName, checksum, script.Ordinal);
            }).ToList();
            return CompareWithLedger(bundled, applied, ledgerExists) with { EquivalentLineEndings = equivalent };
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Pure comparison behind <see cref="InspectAsync"/>, using the same rules as
    /// <see cref="EnsureMigratedAsync"/>: a null recorded checksum is adopted rather than treated as
    /// drift, repeatable scripts are expected to change, recognized earlier content is upgraded
    /// rather than refused, and ordinal-tracked sets refuse an unapplied script below the highest
    /// applied one.
    /// </summary>
    internal PostgresMigrationInspection CompareWithLedger(
        IReadOnlyList<(string FileName, string Checksum, int Ordinal)> bundled,
        IReadOnlyDictionary<string, string?> applied,
        bool ledgerExists)
    {
        var pending = new List<string>();
        var changed = new List<string>();
        var hasUnrecognizedChange = false;
        foreach (var script in bundled)
        {
            if (!applied.TryGetValue(script.FileName, out var recorded))
            {
                pending.Add(script.FileName);
                continue;
            }

            var repeatable = _options.RepeatableMigrationFileNames.Contains(script.FileName);
            if (!repeatable && recorded is not null && !string.Equals(recorded, script.Checksum, StringComparison.Ordinal))
            {
                changed.Add(script.FileName);
                hasUnrecognizedChange |= !IsApprovedUpgrade(script.FileName, recorded, script.Checksum);
            }
        }

        var bundledNames = bundled.Select(static script => script.FileName).ToHashSet(StringComparer.Ordinal);
        var unknown = applied.Keys
            .Where(name => !bundledNames.Contains(name))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        var ordinalRefusal = _options.CheckScriptOrder?.Invoke(applied);
        if (ordinalRefusal is null && _options.TrackOrdinals)
        {
            var appliedOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var name in applied.Keys)
            {
                var separator = name.IndexOf('_');
                var prefix = separator > 0 ? name[..separator] : name;
                if (int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
                {
                    appliedOrdinals[name] = ordinal;
                }
            }

            ordinalRefusal = FindUnappliedScriptBelowHighestApplied(
                bundled.Select(static script => (script.FileName, script.Ordinal)).ToList(),
                appliedOrdinals,
                _options.DisplayName);
        }

        return new PostgresMigrationInspection(
            _options.DisplayName,
            _options.Schema,
            ledgerExists,
            bundled.Count,
            applied.Count,
            pending,
            changed,
            ChangedScriptsBlockStartup: _options.DriftPolicy == MigrationDriftPolicy.Throw && hasUnrecognizedChange,
            unknown,
            ordinalRefusal)
        {
            MissingChecksums = bundled.Where(script => applied.TryGetValue(script.FileName, out var value) && value is null)
                .Select(script => script.FileName).ToArray()
        };
    }

    private string RenderedSchema
        => _options.QuoteSchemaInScripts ? QuoteIdentifier(_options.Schema) : _options.Schema;

    private string LedgerTable => $"{RenderedSchema}.{_options.LedgerTableName}";

    private Task BeforeScriptAsync(string fileName, NpgsqlConnection connection,
        NpgsqlTransaction transaction, bool isUpgrade, CancellationToken ct)
        => _options.BeforeScriptAsync?.Invoke(fileName, connection, transaction, isUpgrade, ct)
           ?? Task.CompletedTask;

    private async Task<IReadOnlyDictionary<string, int>> GetAppliedOrdinalsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select {_options.LedgerKeyColumn}, ordinal from {LedgerTable};";

        var applied = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            applied[reader.GetString(0)] = reader.GetInt32(1);
        }

        return applied;
    }

    /// <summary>
    /// Ordinal-tracked migration sets are append-only: a script that has not been applied must sort
    /// after every applied one. An unapplied script whose ordinal is below the highest applied
    /// ordinal (a reused retired ordinal, a back-filled gap, or a branch that merged an older
    /// number) would run out of order against a schema that already moved past it, so the run is
    /// refused before any script executes. Returns the refusal message, or <see langword="null"/>
    /// when the run may proceed.
    /// </summary>
    internal static string? FindUnappliedScriptBelowHighestApplied(
        IReadOnlyList<(string FileName, int Ordinal)> scripts,
        IReadOnlyDictionary<string, int> appliedOrdinalsByFileName,
        string displayName)
    {
        if (appliedOrdinalsByFileName.Count == 0)
        {
            return null;
        }

        var highest = appliedOrdinalsByFileName
            .OrderByDescending(static entry => entry.Value)
            .ThenByDescending(static entry => entry.Key, StringComparer.Ordinal)
            .First();

        var offenders = scripts
            .Where(script => script.Ordinal < highest.Value
                             && !appliedOrdinalsByFileName.ContainsKey(script.FileName))
            .Select(static script => script.FileName)
            .ToList();

        if (offenders.Count == 0)
        {
            return null;
        }

        return $"{displayName} migration ordinals are append-only: unapplied " +
               $"{(offenders.Count == 1 ? "migration" : "migrations")} " +
               string.Join(", ", offenders.Select(static name => $"'{name}'")) +
               $" sort below the highest applied migration '{highest.Key}' (ordinal {highest.Value:D3}). " +
               "Renumber the new migration above the highest applied ordinal; never reuse a retired " +
               "ordinal (see database/migration-reservations.json).";
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct, bool forScripts = false)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException(
                $"{_options.ConnectionStringSettingName} is not configured.");
        }

        var connection = new NpgsqlConnection(
            forScripts ? ScriptConnectionString(_options.ConnectionString, _options.ScriptTimeout) : _options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    /// <summary>
    /// Command Timeout is chosen for the feature's queries. A script that moves a whole table needs
    /// longer, and one that times out rolls back and fails again at every start. A longer or unlimited
    /// setting is kept. The connection is not pooled, because no query would ever reuse it.
    /// </summary>
    internal static string ScriptConnectionString(string connectionString, TimeSpan scriptTimeout)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        if (builder.CommandTimeout != 0)
            builder.CommandTimeout = Math.Max(builder.CommandTimeout, (int)Math.Ceiling(scriptTimeout.TotalSeconds));
        return builder.ConnectionString;
    }

    private async Task EnsureMigrationLedgerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken ct)
    {
        var ordinalColumn = _options.TrackOrdinals ? "ordinal integer not null," : string.Empty;
        var checksumNullability = _options.ChecksumRequired ? "not null" : "null";

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            create schema if not exists {RenderedSchema};
            create table if not exists {LedgerTable} (
                {ordinalColumn}
                {_options.LedgerKeyColumn} text primary key,
                checksum text {checksumNullability},
                applied_at timestamptz not null default now()
            );
            alter table {LedgerTable} add column if not exists checksum text;
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The recorded checksum of every applied script; null where none was recorded.</summary>
    private async Task<IReadOnlyDictionary<string, string?>> GetAppliedChecksumsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select {_options.LedgerKeyColumn}, checksum from {LedgerTable};";

        var applied = new Dictionary<string, string?>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            applied[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        return applied;
    }

    private async Task ExecuteScriptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string fileName,
        string sql,
        CancellationToken ct)
    {
        var rendered = sql.Replace("__SCHEMA__", RenderedSchema, StringComparison.Ordinal);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = rendered;
        try
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} migration '{fileName}' could not lock a table that another session is using. " +
                "Nothing was changed. Stop the other writers and long-running readers, then start again.", exception);
        }
        catch (NpgsqlException exception) when (exception.InnerException is TimeoutException)
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} migration '{fileName}' did not finish within {command.CommandTimeout} seconds. " +
                $"Nothing was changed. Raise Command Timeout in {_options.ConnectionStringSettingName} (0 means unlimited), then start again.",
                exception);
        }
    }

    private bool IsApprovedUpgrade(string fileName, string? appliedChecksum, string bundledChecksum)
        => appliedChecksum is not null
           && _options.EarlierScriptChecksums.TryGetValue(fileName, out var earlier)
           && earlier.Contains(appliedChecksum)
           && (_options.UpgradeTargetChecksums is not { } targets
               || (targets.TryGetValue(fileName, out var reviewed) && reviewed.Contains(bundledChecksum)));

    /// <summary>
    /// Returns <paramref name="currentChecksum"/> when the recorded checksum is the same script with
    /// other line endings, otherwise the recorded checksum. A Windows checkout can bundle CRLF copies
    /// of scripts another build applied with LF; the SQL is the same, so it is not drift.
    /// </summary>
    internal static string? MatchLineEndings(string? appliedChecksum, string currentChecksum, string sql)
    {
        if (appliedChecksum is null || string.Equals(appliedChecksum, currentChecksum, StringComparison.Ordinal))
        {
            return appliedChecksum;
        }

        var lf = sql.Replace("\r\n", "\n", StringComparison.Ordinal);
        return string.Equals(appliedChecksum, Sha256Digest.ComputeUtf8(lf), StringComparison.Ordinal)
               || string.Equals(appliedChecksum,
                   Sha256Digest.ComputeUtf8(lf.Replace("\n", "\r\n", StringComparison.Ordinal)), StringComparison.Ordinal)
            ? currentChecksum
            : appliedChecksum;
    }

    internal static AppliedMigrationAction ResolveAppliedMigrationAction(
        string? appliedChecksum,
        string currentChecksum,
        MigrationDriftPolicy driftPolicy,
        bool isRepeatableMigration = false,
        bool isEarlierVersion = false)
    {
        if (isRepeatableMigration)
        {
            return AppliedMigrationAction.ExecuteAndUpdateChecksum;
        }

        if (appliedChecksum is null)
        {
            return AppliedMigrationAction.UpdateChecksum;
        }

        if (string.Equals(appliedChecksum, currentChecksum, StringComparison.Ordinal))
        {
            return AppliedMigrationAction.Skip;
        }

        return driftPolicy == MigrationDriftPolicy.Reapply || isEarlierVersion
            ? AppliedMigrationAction.ExecuteAndUpdateChecksum
            : AppliedMigrationAction.Throw;
    }

    private async Task RecordMigrationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MigrationScript script,
        string checksum,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (_options.TrackOrdinals)
        {
            command.CommandText =
                $"insert into {LedgerTable} (ordinal, {_options.LedgerKeyColumn}, checksum) values (@ordinal, @key, @checksum);";
            command.Parameters.AddWithValue("ordinal", script.Ordinal);
        }
        else
        {
            command.CommandText =
                $"insert into {LedgerTable} ({_options.LedgerKeyColumn}, checksum) values (@key, @checksum);";
        }

        command.Parameters.AddWithValue("key", script.FileName);
        command.Parameters.AddWithValue("checksum", checksum);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpdateChecksumAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string fileName,
        string checksum,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"update {LedgerTable} set checksum = @checksum where {_options.LedgerKeyColumn} = @key;";
        command.Parameters.AddWithValue("key", fileName);
        command.Parameters.AddWithValue("checksum", checksum);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private IReadOnlyList<MigrationScript> GetMigrationScripts()
    {
        var migrationDirectory = Path.Combine(AppContext.BaseDirectory, _options.ScriptsSubdirectory);
        if (!Directory.Exists(migrationDirectory))
        {
            if (_options.ThrowWhenScriptsDirectoryMissing)
            {
                throw new DirectoryNotFoundException(
                    $"{_options.DisplayName} migration directory was not found at '{migrationDirectory}'.");
            }

            return [];
        }

        var scripts = Directory
            .GetFiles(migrationDirectory, "*.sql", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => new MigrationScript(
                path,
                Path.GetFileName(path),
                _options.TrackOrdinals ? ParseOrdinal(Path.GetFileName(path)) : 0))
            .ToList();

        if (_options.TrackOrdinals)
        {
            var seenOrdinals = new Dictionary<int, string>();
            foreach (var script in scripts)
            {
                if (!seenOrdinals.TryAdd(script.Ordinal, script.FileName))
                {
                    throw new InvalidOperationException(
                        $"Duplicate {_options.DisplayName} migration ordinal {script.Ordinal:D3}: " +
                        $"'{seenOrdinals[script.Ordinal]}' and '{script.FileName}' share the same ordinal. " +
                        "Migration ordinals must be unique so apply order is deterministic.");
                }
            }
        }

        return scripts;
    }

    private int ParseOrdinal(string fileName)
    {
        var separatorIndex = fileName.IndexOf('_');
        var prefix = separatorIndex > 0 ? fileName[..separatorIndex] : fileName;
        if (!int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
        {
            throw new InvalidOperationException(
                $"{_options.DisplayName} migration '{fileName}' does not begin with a numeric ordinal prefix.");
        }

        return ordinal;
    }

    private static string QuoteIdentifier(string value) => $"\"{value}\"";

    private static void ValidateIdentifier(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("PostgreSQL identifiers cannot be empty.", parameterName);
        }

        PostgresIdentifier.Require(value, parameterName);
    }

    internal enum AppliedMigrationAction
    {
        Skip,
        UpdateChecksum,
        Throw,
        ExecuteAndUpdateChecksum,
    }

    private readonly record struct MigrationScript(string Path, string FileName, int Ordinal);
}
