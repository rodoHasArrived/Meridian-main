using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Meridian.Application.Composition;
using Meridian.Application.UI;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Storage.Migrations;
using Meridian.Storage.Reporting;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Meridian.Application.Setup;

/// <summary>One database store whose migration ledger can be inspected read-only.</summary>
/// <param name="Domain">Persistence domain id, matching <see cref="PersistenceStatusSnapshot"/>.</param>
/// <param name="Label">Operator-facing store name.</param>
/// <param name="ConnectionVariable">Environment variable that configures the store.</param>
/// <param name="Inspect">Read-only inspection, or <see langword="null"/> when the host registered no options for the store.</param>
public sealed record SetupSchemaInspectionSource(
    string Domain,
    string Label,
    string ConnectionVariable,
    Func<CancellationToken, Task<PostgresMigrationInspection>>? Inspect);

/// <summary>Result of inspecting one store, or why it could not be inspected.</summary>
public sealed record SetupSchemaInspectionEvidence(
    string Domain,
    string Label,
    string ConnectionVariable,
    bool Configured,
    PostgresMigrationInspection? Inspection,
    string? FailureReason);

/// <summary>Facts the upgrade assessor works from. A null member means it could not be read.</summary>
public sealed record SetupUpgradeEvidence(
    string ApplicationVersion,
    string ConfigurationPath,
    bool ConfigurationFileExists,
    string? ConfigurationLoadError,
    string DataRoot,
    bool DataRootExists,
    long? DataRootFreeBytes,
    bool DatabaseStartupPending,
    IReadOnlyList<SetupSchemaInspectionEvidence> Schemas);

/// <summary>
/// Explains whether this installation is ready for an application upgrade: whether its databases
/// carry migrations the host would refuse or that a different version applied, whether storage and
/// configuration are sound, and which recovery evidence Meridian does not hold. Read-only: it
/// inspects migration ledgers inside rolled-back read-only transactions and never upgrades,
/// migrates, backs up, or restores anything.
/// </summary>
public sealed class SetupUpgradeReadinessService
{
    internal static readonly TimeSpan DefaultInspectionTimeout = TimeSpan.FromSeconds(10);

    private readonly ConfigStore _configStore;
    private readonly IServiceProvider _services;
    private readonly Func<PersistenceStatusSnapshot> _persistence;
    private readonly Func<IServiceProvider, IReadOnlyList<SetupSchemaInspectionSource>> _sources;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;

    [ActivatorUtilitiesConstructor]
    public SetupUpgradeReadinessService(ConfigStore configStore, IServiceProvider services)
        : this(configStore, services, PersistenceConfigurationStatus.Evaluate, ResolveSources, DefaultInspectionTimeout, TimeProvider.System)
    {
    }

    internal SetupUpgradeReadinessService(
        ConfigStore configStore,
        IServiceProvider services,
        Func<PersistenceStatusSnapshot> persistence,
        Func<IServiceProvider, IReadOnlyList<SetupSchemaInspectionSource>> sources,
        TimeSpan timeout,
        TimeProvider time)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _timeout = timeout;
        _time = time ?? TimeProvider.System;
    }

    public async Task<SetupUpgradeReadinessDto> AssessAsync(CancellationToken ct = default)
    {
        var evidence = await CollectAsync(ct).ConfigureAwait(false);
        return SetupUpgradeReadinessAssessor.Build(evidence, _time.GetUtcNow());
    }

    internal async Task<SetupUpgradeEvidence> CollectAsync(CancellationToken ct)
    {
        PersistenceStatusSnapshot persistence;
        try
        {
            persistence = _persistence();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            persistence = new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, Array.Empty<string>(), Array.Empty<string>());
        }

        string? loadError = null;
        try
        {
            _configStore.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
        {
            loadError = ex.GetType().Name;
        }

        string dataRoot;
        try
        {
            dataRoot = Path.GetFullPath(_configStore.GetDataRoot());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            dataRoot = "(unreadable)";
        }

        var dataRootExists = Directory.Exists(dataRoot);
        long? freeBytes = null;
        if (dataRootExists)
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(dataRoot) ?? dataRoot);
                freeBytes = drive.IsReady ? drive.AvailableFreeSpace : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                freeBytes = null;
            }
        }

        var startupPending = false;
        var lifecycle = _services.GetService<Meridian.Application.Composition.Startup.IRuntimeReadinessService>();
        if (lifecycle is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            try
            {
                var snapshot = await lifecycle.EvaluateAsync(timeout.Token).ConfigureAwait(false);
                startupPending = snapshot.Checks.Any(check =>
                    check.Id.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
                    && check.Status == Meridian.Contracts.Lifecycle.LifecycleCheckStatus.Pending);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Lifecycle evidence is advisory here; schema inspection below is the primary source.
            }
        }

        var configured = new HashSet<string>(persistence.ConfiguredDomains, StringComparer.OrdinalIgnoreCase);
        var schemas = new List<SetupSchemaInspectionEvidence>();
        foreach (var source in _sources(_services))
        {
            ct.ThrowIfCancellationRequested();
            if (!configured.Contains(source.Domain))
            {
                schemas.Add(new SetupSchemaInspectionEvidence(source.Domain, source.Label, source.ConnectionVariable, false, null, null));
                continue;
            }

            if (source.Inspect is null)
            {
                schemas.Add(new SetupSchemaInspectionEvidence(source.Domain, source.Label, source.ConnectionVariable, true, null,
                    "the host did not register this store's options, so its migration ledger cannot be read"));
                continue;
            }

            schemas.Add(await InspectAsync(source, ct).ConfigureAwait(false));
        }

        return new SetupUpgradeEvidence(
            ApplicationVersion(),
            _configStore.ConfigPath,
            File.Exists(_configStore.ConfigPath),
            loadError,
            dataRoot,
            dataRootExists,
            freeBytes,
            startupPending,
            schemas);
    }

    private async Task<SetupSchemaInspectionEvidence> InspectAsync(SetupSchemaInspectionSource source, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            var inspection = await source.Inspect!(timeout.Token).ConfigureAwait(false);
            return new SetupSchemaInspectionEvidence(source.Domain, source.Label, source.ConnectionVariable, true, inspection, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(source, $"the inspection did not finish within {_timeout.TotalSeconds:0} seconds");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(source, DescribeFailure(ex));
        }
    }

    private static SetupSchemaInspectionEvidence Failed(SetupSchemaInspectionSource source, string reason) =>
        new(source.Domain, source.Label, source.ConnectionVariable, true, null, reason);

    /// <summary>
    /// Describes a connection or query failure without echoing the provider message, which can
    /// carry host names, user names, or connection-string fragments.
    /// </summary>
    internal static string DescribeFailure(Exception ex) => ex switch
    {
        PostgresException { SqlState: "28P01" or "28000" } => "the database rejected the credentials (authentication failed)",
        PostgresException { SqlState: "3D000" } => "the configured database does not exist",
        PostgresException { SqlState: "42501" } => "the configured role lacks permission to read the migration ledger",
        PostgresException postgres => $"the database returned error {postgres.SqlState}",
        NpgsqlException { InnerException: SocketException } or SocketException => "the database server could not be reached",
        NpgsqlException or TimeoutException => "the database server could not be reached or did not respond",
        DirectoryNotFoundException => "this installation is missing its bundled migration scripts",
        InvalidOperationException => "the store is not fully configured",
        _ => $"the inspection failed ({ex.GetType().Name})"
    };

    private static IReadOnlyList<SetupSchemaInspectionSource> ResolveSources(IServiceProvider services)
    {
        Func<CancellationToken, Task<PostgresMigrationInspection>>? Ledger()
        {
            var options = services.GetService<LedgerJournalStoreOptions>();
            return string.IsNullOrWhiteSpace(options?.ConnectionString) ? null : ct => new LedgerMigrationRunner(options).InspectAsync(ct);
        }

        Func<CancellationToken, Task<PostgresMigrationInspection>>? FundAccounts()
        {
            var options = services.GetService<FundAccountStoreOptions>();
            return string.IsNullOrWhiteSpace(options?.ConnectionString) ? null : ct => new FundAccountMigrationRunner(options).InspectAsync(ct);
        }

        Func<CancellationToken, Task<PostgresMigrationInspection>>? FundStructure()
        {
            var options = services.GetService<FundStructureStoreOptions>();
            return string.IsNullOrWhiteSpace(options?.ConnectionString) ? null : ct => new FundStructureMigrationRunner(options).InspectAsync(ct);
        }

        Func<CancellationToken, Task<PostgresMigrationInspection>>? SecurityMaster()
        {
            var options = services.GetService<SecurityMasterOptions>();
            return string.IsNullOrWhiteSpace(options?.ConnectionString) ? null : ct => new SecurityMasterMigrationRunner(options).InspectAsync(ct);
        }

        Func<CancellationToken, Task<PostgresMigrationInspection>>? Reporting()
        {
            var options = services.GetService<ReportingArtifactStoreOptions>();
            return string.IsNullOrWhiteSpace(options?.ConnectionString) ? null : ct => new ReportingMigrationRunner(options).InspectAsync(ct);
        }

        return
        [
            new("security-master", "Security Master", "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", SecurityMaster()),
            new("ledger", "Ledger", "MERIDIAN_LEDGER_CONNECTION_STRING", Ledger()),
            new("fund-accounts", "Fund accounts", "MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING", FundAccounts()),
            new("fund-structure", "Fund structure", "MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING", FundStructure()),
            new("reporting", "Reporting", "MERIDIAN_REPORTING_CONNECTION_STRING", Reporting())
        ];
    }

    private static string ApplicationVersion()
    {
        var assembly = typeof(SetupUpgradeReadinessService).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }
}

/// <summary>Pure, deterministic translation of upgrade evidence into checks and a verdict.</summary>
public static class SetupUpgradeReadinessAssessor
{
    /// <summary>Matches the host data-root readiness threshold below which it reports failing.</summary>
    public const long CriticalFreeBytes = 2L * 1024 * 1024 * 1024;

    private const string DatabaseDocumentation = SetupAssistantPlanner.DatabaseDocumentation;
    private const string UpgradeDocumentation = "docs/operators/setup-assistant.md";

    public static SetupUpgradeReadinessDto Build(SetupUpgradeEvidence evidence, DateTimeOffset evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        var checks = new List<SetupUpgradeCheckDto>
        {
            ConfigurationCheck(evidence),
            StorageCheck(evidence)
        };
        checks.AddRange(evidence.Schemas.Select(schema => SchemaCheck(schema, evidence.DatabaseStartupPending)));
        checks.Add(DatabaseBackupCheck(evidence));
        checks.Add(DataDirectoryBackupCheck(evidence));

        var status = checks.Any(check => check.Status == SetupUpgradeCheckStatus.Blocking)
            ? SetupUpgradeReadinessStatus.Blocked
            : checks.Any(check => check.Status == SetupUpgradeCheckStatus.Attention)
                ? SetupUpgradeReadinessStatus.NeedsAttention
                : SetupUpgradeReadinessStatus.TechnicallyPossibleRecoveryUnverified;

        var blocking = checks.Count(check => check.Status == SetupUpgradeCheckStatus.Blocking);
        var attention = checks.Count(check => check.Status == SetupUpgradeCheckStatus.Attention);
        var unverified = checks.Count(check => check.Status == SetupUpgradeCheckStatus.Unverified);
        var summary = status switch
        {
            SetupUpgradeReadinessStatus.Blocked =>
                $"Do not upgrade yet: {blocking} {Plural(blocking, "condition")} would stop the host or put data at risk.",
            SetupUpgradeReadinessStatus.NeedsAttention =>
                $"No blockers, but {attention} {Plural(attention, "item")} {(attention == 1 ? "needs" : "need")} attention before upgrading.",
            _ => $"No technical blockers found. {unverified} recovery {Plural(unverified, "condition")} {(unverified == 1 ? "is" : "are")} not established by Meridian, so this is not a statement that the installation can be recovered."
        };

        return new SetupUpgradeReadinessDto(
            evaluatedAtUtc,
            evidence.ApplicationVersion,
            status,
            summary,
            checks,
            [
                "This assessment only reads. Meridian never runs an upgrade, migration, backup, or restore from it.",
                "The host applies bundled migrations at its next start; the Windows installer keeps your data directory and one previous application version for rollback, but rolling the application back does not roll a database back."
            ]);
    }

    private static SetupUpgradeCheckDto ConfigurationCheck(SetupUpgradeEvidence evidence)
    {
        if (evidence.ConfigurationLoadError is not null)
        {
            return Check("configuration", "configuration", "Host configuration file", SetupUpgradeCheckStatus.Blocking,
                $"The configuration file at {evidence.ConfigurationPath} could not be read ({evidence.ConfigurationLoadError}). An upgraded host would start from the same unreadable file.",
                [],
                Remediate("Correct or restore the configuration file before upgrading. Setup never rewrites it.", "Open Settings", "/settings", [evidence.ConfigurationPath], false, null));
        }

        return evidence.ConfigurationFileExists
            ? Check("configuration", "configuration", "Host configuration file", SetupUpgradeCheckStatus.Passed,
                $"The configuration file at {evidence.ConfigurationPath} loads. Upgrades keep it in place.", [], null)
            : Check("configuration", "configuration", "Host configuration file", SetupUpgradeCheckStatus.Attention,
                $"No configuration file exists at {evidence.ConfigurationPath}; the host runs on built-in defaults, and defaults can change between versions.",
                [],
                Remediate("Save settings once from Settings so the values you rely on are recorded before upgrading.", "Open Settings", "/settings", [evidence.ConfigurationPath], false, null));
    }

    private static SetupUpgradeCheckDto StorageCheck(SetupUpgradeEvidence evidence)
    {
        var remediation = Remediate(
            "Free space on the drive that holds the data directory, or point DataRoot at a larger drive. Changing DataRoot does not move existing data.",
            "Open Diagnostics", "/settings/diagnostics", ["DataRoot"], true, null);

        if (!evidence.DataRootExists)
        {
            return Check("data-root-space", "storage", "Data directory space", SetupUpgradeCheckStatus.Blocking,
                $"The data directory {evidence.DataRoot} does not exist.", [], remediation);
        }

        if (evidence.DataRootFreeBytes is not { } free)
        {
            return Check("data-root-space", "storage", "Data directory space", SetupUpgradeCheckStatus.Unverified,
                $"Free space on the drive holding {evidence.DataRoot} could not be read.", [], remediation);
        }

        var gib = free / (1024d * 1024 * 1024);
        return free < CriticalFreeBytes
            ? Check("data-root-space", "storage", "Data directory space", SetupUpgradeCheckStatus.Blocking,
                $"Only {gib:0.0} GiB is free on the drive holding {evidence.DataRoot}; the host reports its data root as failing below 2 GiB.", [], remediation)
            : Check("data-root-space", "storage", "Data directory space", SetupUpgradeCheckStatus.Passed,
                $"{gib:0.0} GiB is free on the drive holding {evidence.DataRoot}.", [], null);
    }

    internal static SetupUpgradeCheckDto SchemaCheck(SetupSchemaInspectionEvidence schema, bool startupPending)
    {
        var id = $"schema-{schema.Domain}";
        var label = $"{schema.Label} database schema";

        if (!schema.Configured)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.NotApplicable,
                $"No {schema.Label} database is configured. This store runs in memory, so there is no schema to upgrade and its data does not survive a restart.",
                [], null);
        }

        var logRemediation = Remediate(
            $"Correct the {schema.ConnectionVariable} connection or the database permissions, then assess again. Setup does not change connection settings.",
            "Open Diagnostics", "/settings/diagnostics", [schema.ConnectionVariable, "MERIDIAN_DATABASE_URL"], true, DatabaseDocumentation);

        if (schema.Inspection is not { } inspection)
        {
            var reason = schema.FailureReason ?? "the inspection did not return a result";
            return Check(id, "database", label, SetupUpgradeCheckStatus.Unverified,
                startupPending
                    ? $"Database startup is still running, and the {schema.Label} migration ledger could not be read: {reason}."
                    : $"The {schema.Label} connection is configured, but its migration ledger could not be read: {reason}. Connectivity and schema compatibility are unknown.",
                [], logRemediation);
        }

        if (inspection.ScriptsUnknownToThisVersion.Count > 0)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Blocking,
                $"The {schema.Label} database records {inspection.ScriptsUnknownToThisVersion.Count} {Plural(inspection.ScriptsUnknownToThisVersion.Count, "migration")} this version does not ship. It was migrated by a different, probably newer, Meridian version; running this version against it is unsupported.",
                inspection.ScriptsUnknownToThisVersion,
                Remediate("Install the Meridian version that migrated this database (or newer). Do not downgrade, and do not delete migration records.", null, null, [], false, UpgradeDocumentation));
        }

        if (inspection.OrdinalRefusal is not null)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Blocking,
                inspection.OrdinalRefusal, inspection.PendingScripts, logRemediation);
        }

        if (inspection.ChangedScripts.Count > 0)
        {
            return inspection.ChangedScriptsBlockStartup
                ? Check(id, "database", label, SetupUpgradeCheckStatus.Blocking,
                    $"{inspection.ChangedScripts.Count} applied {schema.Label} {Plural(inspection.ChangedScripts.Count, "migration")} no longer {(inspection.ChangedScripts.Count == 1 ? "matches" : "match")} the recorded content. The host refuses to start against this schema until that is resolved.",
                    inspection.ChangedScripts, logRemediation)
                : Check(id, "database", label, SetupUpgradeCheckStatus.Attention,
                    $"{inspection.ChangedScripts.Count} applied {schema.Label} {Plural(inspection.ChangedScripts.Count, "migration")} changed and will be re-applied at the next host start.",
                    inspection.ChangedScripts, BackupFirst(schema));
        }

        if (!inspection.LedgerExists)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Attention,
                $"The {schema.Label} database is reachable but has never been migrated. The host creates the schema and applies {inspection.BundledScriptCount} {Plural(inspection.BundledScriptCount, "migration")} at its next start.",
                inspection.PendingScripts, BackupFirst(schema));
        }

        if (inspection.PendingScripts.Count > 0)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Attention,
                $"{inspection.PendingScripts.Count} bundled {schema.Label} {Plural(inspection.PendingScripts.Count, "migration")} {(inspection.PendingScripts.Count == 1 ? "is" : "are")} not applied. The host applies {(inspection.PendingScripts.Count == 1 ? "it" : "them")} at its next start; take a backup first.",
                inspection.PendingScripts, BackupFirst(schema));
        }

        return Check(id, "database", label, SetupUpgradeCheckStatus.Passed,
            $"All {inspection.BundledScriptCount} bundled {schema.Label} {Plural(inspection.BundledScriptCount, "migration")} are applied, with matching content, in schema '{inspection.Schema}'.",
            [], null);
    }

    private static SetupUpgradeCheckDto DatabaseBackupCheck(SetupUpgradeEvidence evidence)
    {
        var configured = evidence.Schemas.Where(schema => schema.Configured).Select(schema => schema.Label).ToArray();
        if (configured.Length == 0)
        {
            return Check("database-backup", "recovery", "Database backup", SetupUpgradeCheckStatus.NotApplicable,
                "No database is configured, so there is no database to back up.", [], null);
        }

        return Check("database-backup", "recovery", "Database backup", SetupUpgradeCheckStatus.Unverified,
            "Meridian does not take or record PostgreSQL backups, so it cannot confirm that these databases can be restored. Confirm a recent, restorable backup outside Meridian before upgrading.",
            configured,
            Remediate("Back up each configured database with your PostgreSQL tooling (for example pg_dump) and test a restore to a scratch database. Meridian never restores over existing data.",
                null, null, [], false, DatabaseDocumentation));
    }

    private static SetupUpgradeCheckDto DataDirectoryBackupCheck(SetupUpgradeEvidence evidence) =>
        Check("data-directory-backup", "recovery", "Data directory backup", SetupUpgradeCheckStatus.Unverified,
            $"Meridian does not record backups of {evidence.DataRoot}. The Windows installer leaves this directory in place during upgrades, but that does not protect it against loss.",
            [],
            Remediate("Copy the data directory and the configuration file somewhere safe while the host is stopped. Provider credentials in the encrypted store are tied to this machine and user, so plan to re-enter them after a restore elsewhere.",
                null, null, ["DataRoot"], false, null));

    private static SetupRemediationDto BackupFirst(SetupSchemaInspectionEvidence schema) =>
        Remediate($"Back up the {schema.Label} database, then restart the host to apply migrations through its governed startup path. Setup does not run migrations.",
            null, null, [schema.ConnectionVariable], true, DatabaseDocumentation);

    private static SetupUpgradeCheckDto Check(
        string id,
        string category,
        string label,
        SetupUpgradeCheckStatus status,
        string detail,
        IReadOnlyList<string> items,
        SetupRemediationDto? remediation) =>
        new(id, category, label, status, detail, items, remediation);

    private static SetupRemediationDto Remediate(
        string summary,
        string? actionLabel,
        string? route,
        IReadOnlyList<string> keys,
        bool requiresRestart,
        string? documentation) =>
        new(summary, actionLabel, route, keys, requiresRestart, documentation);

    private static string Plural(int count, string noun) => count == 1 ? noun : noun + "s";
}
