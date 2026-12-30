using Meridian.Storage.Migrations;

namespace Meridian.Storage.FundAccounts;

/// <summary>
/// Applies the PostgreSQL migrations used by fund account persistence.
/// </summary>
public sealed class FundAccountMigrationRunner
{
    private readonly PostgresMigrationRunner _runner;

    public FundAccountMigrationRunner(FundAccountStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _runner = new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = options.ConnectionString,
            Schema = options.Schema,
            ScriptsSubdirectory = Path.Combine("FundAccounts", "Migrations"),
            DisplayName = "Fund accounts",
            LockScopeName = "fund_accounts",
            ConnectionStringSettingName = $"{nameof(FundAccountStoreOptions)}.{nameof(options.ConnectionString)}",
            // Feature-prefixed ledger so a shared schema can never collide with another
            // feature's migration table layout.
            LedgerTableName = "fund_account_schema_migrations",
            DriftPolicy = MigrationDriftPolicy.Throw,
            EarlierScriptChecksums = FundAccountEarlierMigrationVersions.Checksums,
            UpgradeTargetChecksums = FundAccountEarlierMigrationVersions.Targets,
        });
    }

    public Task EnsureMigratedAsync(CancellationToken ct = default) => _runner.EnsureMigratedAsync(ct);

    /// <summary>Read-only comparison of bundled scripts with the applied ledger. Never migrates.</summary>
    public Task<PostgresMigrationInspection> InspectAsync(CancellationToken ct = default) => _runner.InspectAsync(ct);
}
