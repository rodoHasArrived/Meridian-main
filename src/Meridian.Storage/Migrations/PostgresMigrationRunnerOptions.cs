using Npgsql;

namespace Meridian.Storage.Migrations;

/// <summary>
/// Configuration for <see cref="PostgresMigrationRunner"/>. Feature-specific migration runners
/// translate their own options into this shape so every schema shares one migration engine while
/// keeping its historical ledger table layout and script conventions.
/// </summary>
public sealed class PostgresMigrationRunnerOptions
{
    /// <summary>
    /// Feature-owned apply checks, run under the migration transaction and advisory lock only
    /// when a script will execute. The boolean identifies a database with migration receipts
    /// predating this run, so a fresh installation can be distinguished from an upgrade.
    /// </summary>
    internal Func<string, NpgsqlConnection, NpgsqlTransaction, bool, CancellationToken, Task>? BeforeScriptAsync { get; init; }

    /// <summary>
    /// Feature-specific precedence rules for historical scripts that share an ordinal.
    /// Inspection uses the same receipt snapshot as the startup check under the advisory lock.
    /// </summary>
    internal Func<IReadOnlyDictionary<string, string?>, string?>? CheckScriptOrder { get; init; }

    /// <summary>PostgreSQL connection string for the target database.</summary>
    public required string ConnectionString { get; init; }

    /// <summary>Schema that owns the feature's tables and migration ledger.</summary>
    public required string Schema { get; init; }

    /// <summary>
    /// Directory containing the feature's <c>*.sql</c> scripts, relative to
    /// <see cref="AppContext.BaseDirectory"/> (for example <c>Banking/Migrations</c>).
    /// </summary>
    public required string ScriptsSubdirectory { get; init; }

    /// <summary>Human-readable feature name used in error messages.</summary>
    public required string DisplayName { get; init; }

    /// <summary>
    /// Stable slug used to build the advisory-lock scope
    /// (<c>meridian.{LockScopeName}.migrations.{Schema}</c>) that serializes concurrent starters.
    /// </summary>
    public required string LockScopeName { get; init; }

    /// <summary>
    /// Setting name reported when <see cref="ConnectionString"/> is missing
    /// (for example <c>BankingStoreOptions.ConnectionString</c>).
    /// </summary>
    public required string ConnectionStringSettingName { get; init; }

    /// <summary>Migration ledger table name inside <see cref="Schema"/>.</summary>
    public string LedgerTableName { get; init; } = "schema_migrations";

    /// <summary>Primary-key column of the migration ledger.</summary>
    public string LedgerKeyColumn { get; init; } = "filename";

    /// <summary>
    /// When true, script filenames must begin with a unique numeric ordinal prefix that is stored
    /// alongside the filename (Security Master convention). Ordinal-tracked sets are append-only:
    /// the runner refuses to start when an unapplied script's ordinal is below the highest applied
    /// ordinal, so a retired or skipped number can never be filled in after later migrations ran.
    /// </summary>
    public bool TrackOrdinals { get; init; }

    /// <summary>
    /// When true, <c>__SCHEMA__</c> renders as a quoted identifier; otherwise the raw validated
    /// schema name is used. Existing schemas must keep their historical quoting so identifier
    /// case-folding does not change.
    /// </summary>
    public bool QuoteSchemaInScripts { get; init; }

    /// <summary>
    /// When true, a freshly created ledger declares its checksum column <c>not null</c>
    /// (Asset Operations convention).
    /// </summary>
    public bool ChecksumRequired { get; init; }

    /// <summary>Whether a missing scripts directory is an error or an empty migration set.</summary>
    public bool ThrowWhenScriptsDirectoryMissing { get; init; } = true;

    /// <summary>
    /// Applied script filenames that must run again on every startup. These scripts must be
    /// idempotent and are typically used for guarded backfills that can repair legacy rows after
    /// new ownership data becomes available.
    /// </summary>
    public IReadOnlySet<string> RepeatableMigrationFileNames { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// SHA-256 checksums of content an applied script had in an earlier build, by filename. A
    /// database that last started on such a build still upgrades under
    /// <see cref="MigrationDriftPolicy.Throw"/>: the script runs again and its checksum is updated.
    /// This records edits made before the set became append-only; do not add to it for new edits.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> EarlierScriptChecksums { get; init; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    /// <summary>
    /// When set, a historical receipt only authorizes a transition to the reviewed content for
    /// that filename. A missing target fails closed. Existing external runners retain their policy.
    /// </summary>
    internal IReadOnlyDictionary<string, IReadOnlySet<string>>? UpgradeTargetChecksums { get; init; }

    /// <summary>
    /// Shortest time one script may run. A longer or unlimited (0) <c>Command Timeout</c> in
    /// <see cref="ConnectionString"/> is kept.
    /// </summary>
    public TimeSpan ScriptTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Longest wait for a table lock before the run is refused. Every later query of that table waits
    /// behind the script meanwhile. A <c>lock_timeout</c> already set for the role, the database or in
    /// the connection string's <c>Options</c> is kept.
    /// </summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How a checksum mismatch on an already-applied script is handled.</summary>
    public MigrationDriftPolicy DriftPolicy { get; init; } = MigrationDriftPolicy.Throw;
}

/// <summary>Behavior when an applied migration script's content no longer matches its checksum.</summary>
public enum MigrationDriftPolicy
{
    /// <summary>
    /// Fail startup: applied scripts are immutable (append-only convention). Scripts listed in
    /// <see cref="PostgresMigrationRunnerOptions.RepeatableMigrationFileNames"/> still run at every
    /// start, and content listed in <see cref="PostgresMigrationRunnerOptions.EarlierScriptChecksums"/>
    /// is still upgraded.
    /// </summary>
    Throw,

    /// <summary>
    /// Re-apply a changed script and update the ledger checksum. Unchanged scripts run again only
    /// when their filename is listed in
    /// <see cref="PostgresMigrationRunnerOptions.RepeatableMigrationFileNames"/>.
    /// </summary>
    Reapply,
}
