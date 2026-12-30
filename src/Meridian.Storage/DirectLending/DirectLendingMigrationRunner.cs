using Meridian.Contracts.DirectLending;
using Meridian.Storage.Migrations;

namespace Meridian.Storage.DirectLending;

/// <summary>
/// Applies the PostgreSQL schema migrations used by direct lending.
/// </summary>
public sealed class DirectLendingMigrationRunner
{
    private readonly PostgresMigrationRunner _runner;

    public DirectLendingMigrationRunner(DirectLendingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _runner = new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = options.ConnectionString,
            Schema = options.Schema,
            ScriptsSubdirectory = Path.Combine("DirectLending", "Migrations"),
            DisplayName = "Direct lending",
            LockScopeName = "direct_lending",
            ConnectionStringSettingName = $"{nameof(DirectLendingOptions)}.{nameof(options.ConnectionString)}",
            // Feature-prefixed ledger: Direct Lending shares the Security Master schema by
            // default, whose ordinal-tracking schema_migrations table is incompatible.
            LedgerTableName = "direct_lending_schema_migrations",
            DriftPolicy = MigrationDriftPolicy.Throw,
            EarlierScriptChecksums = DirectLendingEarlierMigrationVersions.Checksums,
            UpgradeTargetChecksums = DirectLendingEarlierMigrationVersions.Targets,
            CheckScriptOrder = CheckScriptOrder,
        });
    }

    private static string? CheckScriptOrder(IReadOnlyDictionary<string, string?> applied)
    {
        // Every released predecessor of operations predates the duplicate-index cleanup.
        // Replaying operations after it would silently recreate all five retired indexes.
        const string operations = "005_direct_lending_operations.sql";
        const string cleanup = "015_duplicate_indexes.sql";
        if (applied.ContainsKey(cleanup) &&
            (!applied.TryGetValue(operations, out var receipt) ||
             (receipt is not null && DirectLendingEarlierMigrationVersions.Checksums[operations].Contains(receipt))))
        {
            return $"Direct lending cannot run {operations} after {cleanup}. Verify the applied migration history.";
        }

        return null;
    }

    /// <summary>Compares bundled scripts with the migration ledger without applying them.</summary>
    public Task<PostgresMigrationInspection> InspectAsync(CancellationToken ct = default) => _runner.InspectAsync(ct);

    public Task EnsureMigratedAsync(CancellationToken ct = default) => _runner.EnsureMigratedAsync(ct);
}
