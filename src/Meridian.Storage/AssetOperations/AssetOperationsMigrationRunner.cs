using Meridian.Contracts.AssetOperations;
using Meridian.Storage.Migrations;

namespace Meridian.Storage.AssetOperations;

/// <summary>
/// Applies and resets the PostgreSQL schema migrations owned by asset operations.
/// </summary>
public sealed class AssetOperationsMigrationRunner
{
    private readonly PostgresMigrationRunner _runner;

    public AssetOperationsMigrationRunner(AssetOperationsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _runner = new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = options.ConnectionString,
            Schema = options.Schema,
            ScriptsSubdirectory = Path.Combine("AssetOperations", "Migrations"),
            DisplayName = "Asset Operations",
            LockScopeName = "asset_operations",
            ConnectionStringSettingName = $"{nameof(AssetOperationsOptions)}.{nameof(options.ConnectionString)}",
            LedgerTableName = "asset_operations_schema_migrations",
            LedgerKeyColumn = "migration_id",
            QuoteSchemaInScripts = true,
            ChecksumRequired = true,
        });
    }

    /// <summary>Compares bundled scripts with the migration ledger without applying them.</summary>
    public Task<PostgresMigrationInspection> InspectAsync(CancellationToken ct = default) => _runner.InspectAsync(ct);

    public Task EnsureMigratedAsync(CancellationToken ct = default) => _runner.EnsureMigratedAsync(ct);

    public Task ResetSchemaAsync(CancellationToken ct = default) => _runner.ResetSchemaAsync(ct);
}
