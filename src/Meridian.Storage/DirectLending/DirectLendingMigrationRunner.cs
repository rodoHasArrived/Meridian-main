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
            DriftPolicy = MigrationDriftPolicy.Reapply,
        });
    }

    /// <summary>Compares bundled scripts with the migration ledger without applying them.</summary>
    public Task<PostgresMigrationInspection> InspectAsync(CancellationToken ct = default) => _runner.InspectAsync(ct);

    public Task EnsureMigratedAsync(CancellationToken ct = default) => _runner.EnsureMigratedAsync(ct);
}
