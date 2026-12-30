using Meridian.Storage.Migrations;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Applies the PostgreSQL migrations used by the ledger journal store.
/// </summary>
public sealed class LedgerMigrationRunner
{
    private readonly PostgresMigrationRunner _runner;

    public LedgerMigrationRunner(LedgerJournalStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _runner = new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = options.ConnectionString,
            Schema = options.SchemaName,
            ScriptsSubdirectory = Path.Combine("Ledger", "Migrations"),
            DisplayName = "Ledger",
            LockScopeName = "ledger",
            ConnectionStringSettingName = $"{nameof(LedgerJournalStoreOptions)}.{nameof(options.ConnectionString)}",
            // Feature-prefixed ledger so a shared schema can never collide with another
            // feature's migration table layout.
            LedgerTableName = "ledger_journal_schema_migrations",
            // Later scripts replace triggers, checks and indexes that earlier ones created, so
            // running an edited old script again would restore outdated posting controls.
            DriftPolicy = MigrationDriftPolicy.Throw,
            EarlierScriptChecksums = LedgerEarlierMigrationVersions.Checksums,
            UpgradeTargetChecksums = LedgerEarlierMigrationVersions.Targets,
            RepeatableMigrationFileNames = new HashSet<string>(StringComparer.Ordinal)
            {
                // V020/V021 remain immutable first-install history. Their replacement runs
                // ordered attribution after the audit schema exists, preserving protected facts.
                "V_ledger_038__audit_safe_tenant_attribution.sql",
            },
        });
    }

    public Task EnsureMigratedAsync(CancellationToken ct = default) => _runner.EnsureMigratedAsync(ct);

    /// <summary>Read-only comparison of bundled scripts with the applied ledger. Never migrates.</summary>
    public Task<PostgresMigrationInspection> InspectAsync(CancellationToken ct = default) => _runner.InspectAsync(ct);
}
