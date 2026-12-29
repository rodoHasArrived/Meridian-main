using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.TestSupport;

namespace Meridian.Tests.Storage;

/// <summary>
/// The pre-migrated database that ledger integration tests clone instead of migrating per test:
/// the ledger schema plus the Security Master and Asset Operations schemas that lot-reference and
/// amortization fixtures need, each migrated by its production runner.
/// </summary>
internal static class LedgerTestTemplate
{
    public const string LedgerSchema = "ledger";
    public const string SecuritySchema = "lot_security";
    public const string PositionsSchema = "lot_positions";

    // Bump when the template's schema set or the options it migrates with change.
    private const string LayoutVersion = "ledger-full-v1";

    public static PostgresDatabaseTemplate Template { get; } = new(
        "ledger_full",
        PostgresDatabaseTemplate.ComputeContentHash(
            [
                Path.Combine(AppContext.BaseDirectory, "Ledger", "Migrations"),
                Path.Combine(AppContext.BaseDirectory, "SecurityMaster", "Migrations"),
                Path.Combine(AppContext.BaseDirectory, "AssetOperations", "Migrations")
            ],
            [
                LayoutVersion,
                // Runner code can change the migrated shape too; deterministic builds keep the MVID
                // stable until that code changes.
                .. new[] { typeof(LedgerMigrationRunner), typeof(SecurityMasterMigrationRunner), typeof(AssetOperationsMigrationRunner) }
                    .Select(static type => type.Assembly.ManifestModule.ModuleVersionId.ToString("N"))
                    .Distinct()
                    .Order(StringComparer.Ordinal)
            ]),
        MigrateAsync);

    public static SecurityMasterOptions SecurityOptions(string connectionString, string schema) =>
        new() { ConnectionString = connectionString, Schema = schema, PreloadProjectionCache = false };

    public static AssetOperationsOptions PositionOptions(string connectionString, string schema) =>
        new() { ConnectionString = connectionString, Schema = schema };

    private static async Task MigrateAsync(string connectionString, CancellationToken ct)
    {
        await new LedgerMigrationRunner(new LedgerJournalStoreOptions
        {
            ConnectionString = connectionString,
            SchemaName = LedgerSchema
        }).EnsureMigratedAsync(ct).ConfigureAwait(false);
        await new SecurityMasterMigrationRunner(SecurityOptions(connectionString, SecuritySchema))
            .EnsureMigratedAsync(ct).ConfigureAwait(false);
        await new AssetOperationsMigrationRunner(PositionOptions(connectionString, PositionsSchema))
            .EnsureMigratedAsync(ct).ConfigureAwait(false);
    }
}
