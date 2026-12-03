using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Meridian.TestSupport;

/// <summary>
/// A pre-migrated PostgreSQL database that integration tests clone with
/// <c>CREATE DATABASE ... TEMPLATE</c> instead of re-running every migration per test.
/// </summary>
/// <remarks>
/// Migrated function bodies embed their literal schema name, so a migrated schema cannot be copied
/// under a new name. A whole-database clone keeps the template's fixed schema names and gets its
/// isolation from the database instead.
/// </remarks>
/// <param name="Prefix">Short lowercase identifier for the template family, for example <c>ledger_full</c>.</param>
/// <param name="ContentHash">Hash of everything that shapes the migrated schema; a change produces a new template.</param>
/// <param name="MigrateAsync">Migrates an empty database, given its connection string.</param>
public sealed record PostgresDatabaseTemplate(
    string Prefix,
    string ContentHash,
    Func<string, CancellationToken, Task> MigrateAsync)
{
    /// <summary>Process-wide switch. Set to <c>false</c> to keep every test on the per-schema migration path.</summary>
    public const string EnabledEnvironmentVariable = "MERIDIAN_TEST_POSTGRES_TEMPLATES";

    /// <summary>Prefix of per-test clone databases, which are dropped when their server is disposed.</summary>
    public const string CloneDatabasePrefix = "meridian_t_";

    private const string TemplateDatabasePrefix = "meridian_tpl_";
    private const string InsufficientPrivilege = "42501";
    // A rename onto a name that already exists fails with duplicate_database. When two builders
    // rename onto the same name at the same moment, the loser can instead hit the catalog's unique
    // index on pg_database.datname (unique_violation). Only the rename treats either as "lost".
    private const string DuplicateDatabase = "42P04";
    private const string UniqueViolation = "23505";

    private static readonly ConcurrentDictionary<string, Lazy<Task<bool>>> Builds = new(StringComparer.Ordinal);

    /// <summary>The database name the template is stored under.</summary>
    public string DatabaseName => BuildDatabaseName(Prefix, ContentHash);

    /// <summary>Builds <c>meridian_tpl_{prefix}_{first 12 hash characters}</c> and validates it as a safe identifier.</summary>
    public static string BuildDatabaseName(string prefix, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        if (contentHash.Length < 12)
            throw new ArgumentException("The content hash must have at least 12 characters.", nameof(contentHash));

        var name = $"{TemplateDatabasePrefix}{prefix}_{contentHash[..12].ToLowerInvariant()}";
        ValidateIdentifier(name);
        return name;
    }

    /// <summary>
    /// Hashes the file names and bytes of every <c>*.sql</c> file in <paramref name="directories"/>,
    /// plus <paramref name="extraInputs"/> (for example a layout version or an assembly MVID).
    /// </summary>
    public static string ComputeContentHash(IEnumerable<string> directories, params string[] extraInputs)
    {
        ArgumentNullException.ThrowIfNull(directories);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var input in extraInputs)
            AppendField(hash, input);

        foreach (var directory in directories)
        {
            AppendField(hash, Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)));
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"Template migration directory '{directory}' does not exist.");

            foreach (var file in Directory.GetFiles(directory, "*.sql").Order(StringComparer.Ordinal))
            {
                AppendField(hash, Path.GetFileName(file));
                hash.AppendData(File.ReadAllBytes(file));
                AppendField(hash, string.Empty);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Whether <see cref="EnabledEnvironmentVariable"/> turns templates off.</summary>
    public static bool IsDisabledByEnvironment(Func<string, string?>? environmentReader = null)
    {
        var read = environmentReader ?? (name => Environment.GetEnvironmentVariable(name));
        var value = read(EnabledEnvironmentVariable);
        return string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value?.Trim(), "0", StringComparison.Ordinal);
    }

    /// <summary>
    /// Clones the template into a new database on the server behind
    /// <paramref name="sourceConnectionString"/>, building the template first if it is missing.
    /// Returns <see langword="null"/> when the role lacks <c>CREATEDB</c>, so callers fall back
    /// to per-schema migration.
    /// </summary>
    internal async Task<string?> TryCreateCloneAsync(string sourceConnectionString, CancellationToken ct)
    {
        if (!await EnsureBuiltAsync(sourceConnectionString, ct).ConfigureAwait(false))
            return null;

        var clone = CloneDatabasePrefix + Guid.NewGuid().ToString("N");
        await ExecuteAsync(sourceConnectionString,
            $"CREATE DATABASE \"{clone}\" TEMPLATE \"{DatabaseName}\"", ct).ConfigureAwait(false);
        return clone;
    }

    /// <summary>Clears pooled connections to <paramref name="databaseName"/> and drops it.</summary>
    internal static async Task DropDatabaseAsync(string sourceConnectionString, string databaseName, CancellationToken ct = default)
    {
        ValidateIdentifier(databaseName);
        using (var pooled = new NpgsqlConnection(WithDatabase(sourceConnectionString, databaseName)))
            NpgsqlConnection.ClearPool(pooled);

        await ExecuteAsync(sourceConnectionString,
            $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", ct).ConfigureAwait(false);
    }

    /// <summary>Returns <paramref name="connectionString"/> pointed at <paramref name="databaseName"/>.</summary>
    public static string WithDatabase(string connectionString, string databaseName)
        => new NpgsqlConnectionStringBuilder(connectionString) { Database = databaseName }.ConnectionString;

    private Task<bool> EnsureBuiltAsync(string sourceConnectionString, CancellationToken ct)
    {
        var server = new NpgsqlConnectionStringBuilder(sourceConnectionString) { Database = null };
        var key = $"{server.ConnectionString}|{DatabaseName}";
        var build = Builds.GetOrAdd(key, _ => new Lazy<Task<bool>>(
            () => BuildAsync(sourceConnectionString, CancellationToken.None)));

        // A transient failure must not poison every later test in the process.
        return AwaitBuildAsync(key, build, ct);
    }

    private static async Task<bool> AwaitBuildAsync(string key, Lazy<Task<bool>> build, CancellationToken ct)
    {
        try
        {
            return await build.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        catch when (build.IsValueCreated && build.Value.IsFaulted)
        {
            Builds.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(key, build));
            throw;
        }
    }

    private async Task<bool> BuildAsync(string sourceConnectionString, CancellationToken ct)
    {
        if (await DatabaseExistsAsync(sourceConnectionString, DatabaseName, ct).ConfigureAwait(false))
            return true;

        // Build under a private name and rename at the end, so a concurrent process never clones
        // a half-migrated template and the race settles on whichever rename lands first.
        var building = $"{DatabaseName}_b{Guid.NewGuid():N}"[..(DatabaseName.Length + 10)];
        try
        {
            await ExecuteAsync(sourceConnectionString, $"CREATE DATABASE \"{building}\"", ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == InsufficientPrivilege)
        {
            return false;
        }

        try
        {
            var buildingConnectionString = WithDatabase(sourceConnectionString, building);
            await MigrateAsync(buildingConnectionString, ct).ConfigureAwait(false);
            using (var pooled = new NpgsqlConnection(buildingConnectionString))
                NpgsqlConnection.ClearPool(pooled);
        }
        catch
        {
            await DropDatabaseAsync(sourceConnectionString, building, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        try
        {
            await ExecuteAsync(sourceConnectionString,
                $"ALTER DATABASE \"{building}\" RENAME TO \"{DatabaseName}\"", ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState is DuplicateDatabase or UniqueViolation)
        {
            // Another builder published this template first; clone theirs.
            await DropDatabaseAsync(sourceConnectionString, building, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await DropDatabaseAsync(sourceConnectionString, building, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        await ExecuteAsync(sourceConnectionString,
            $"ALTER DATABASE \"{DatabaseName}\" IS_TEMPLATE true", ct).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> DatabaseExistsAsync(string connectionString, string databaseName, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "select exists(select 1 from pg_database where datname = @name)";
        command.Parameters.AddWithValue("name", databaseName);
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void AppendField(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }

    internal static void ValidateIdentifier(string identifier)
    {
        if (identifier.Length is 0 or > 63 ||
            !identifier.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
        {
            throw new ArgumentException($"Unsafe database identifier: '{identifier}'", nameof(identifier));
        }
    }
}
