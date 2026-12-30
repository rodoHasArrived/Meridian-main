using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Startup;
using Meridian.Application.UI;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Lifecycle;
using Meridian.Identity;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Banking;
using Meridian.Storage.DirectLending;
using Meridian.Storage.MoneyMarket;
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
    IReadOnlyList<SetupSchemaInspectionEvidence> Schemas)
{
    public bool HostDatabaseFailure { get; init; }
    public bool LifecycleUnavailable { get; init; }
    public bool InventoryUnavailable { get; init; }
    public string? EffectiveDataRoot { get; init; }
    public bool EffectiveRootExists { get; init; }
    public long? EffectiveRootFreeBytes { get; init; }
}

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
        ct.ThrowIfCancellationRequested();
        var inventoryUnavailable = false;
        PersistenceStatusSnapshot? persistence = null;
        IReadOnlyList<SetupSchemaInspectionSource> sources = [];
        try
        {
            persistence = _persistence();
            sources = _sources(_services);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            inventoryUnavailable = true;
            // An unavailable inventory is different from an empty one. Keep any known
            // domains for recovery planning even when the host options cannot be resolved.
        }

        string? loadError = null;
        string dataRoot;
        try
        {
            var config = _configStore.Load();
            dataRoot = Path.GetFullPath(_configStore.GetDataRoot(config));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            loadError = ex.GetType().Name;
            dataRoot = "(unreadable)";
        }

        var dataRootExists = loadError is null && Directory.Exists(dataRoot);
        var effective = SetupAssistantService.EffectiveDataRoot(_services);
        var effectiveExists = effective is not null && Directory.Exists(effective);

        var startupPending = false;
        var databaseFailure = false;
        var lifecycleUnavailable = false;
        var lifecycle = _services.GetService<IRuntimeReadinessService>();
        if (lifecycle is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            try
            {
                var snapshot = await lifecycle.EvaluateAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                var database = snapshot.Checks.FirstOrDefault(check => check.Id.Equals("postgresql", StringComparison.OrdinalIgnoreCase));
                startupPending = database?.Status == LifecycleCheckStatus.Pending;
                databaseFailure = database?.Status == LifecycleCheckStatus.Failing;
                lifecycleUnavailable = database is null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lifecycleUnavailable = true;
            }
        }

        var configured = new HashSet<string>(persistence?.ConfiguredDomains ?? [], StringComparer.OrdinalIgnoreCase);
        var schemas = new List<SetupSchemaInspectionEvidence>();
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (!configured.Remove(source.Domain))
            {
                // A retained runtime binding disagrees with the current environment. Do
                // not probe an unrequested target or silently drop it from backup scope.
                var bound = source.Inspect is not null;
                schemas.Add(new SetupSchemaInspectionEvidence(source.Domain, source.Label, source.ConnectionVariable, bound, null,
                    bound ? "the running store and the host environment disagree about this connection" : null));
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

        foreach (var domain in configured)
        {
            // Keep future persistence domains visible until they gain an inspector.
            schemas.Add(new SetupSchemaInspectionEvidence(domain, domain,
                string.Empty, true, null, "no migration inspection is available"));
        }

        ct.ThrowIfCancellationRequested();
        return new SetupUpgradeEvidence(
            ApplicationVersion(),
            _configStore.ConfigPath,
            File.Exists(_configStore.ConfigPath),
            loadError,
            dataRoot,
            dataRootExists,
            dataRootExists ? DataRootReadiness.AvailableFreeBytes(dataRoot) : null,
            startupPending,
            schemas)
        {
            InventoryUnavailable = inventoryUnavailable,
            HostDatabaseFailure = databaseFailure,
            LifecycleUnavailable = lifecycleUnavailable,
            EffectiveDataRoot = effective,
            EffectiveRootExists = effectiveExists,
            EffectiveRootFreeBytes = effectiveExists ? DataRootReadiness.AvailableFreeBytes(effective!) : null
        };
    }

    private async Task<SetupSchemaInspectionEvidence> InspectAsync(SetupSchemaInspectionSource source, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            var inspection = await source.Inspect!(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return new SetupSchemaInspectionEvidence(source.Domain, source.Label, source.ConnectionVariable, true, inspection, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(source, $"the inspection did not finish within {_timeout.TotalSeconds:0.###} seconds");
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

    internal static IReadOnlyList<SetupSchemaInspectionSource> ResolveSources(IServiceProvider services)
    {
        // Bind the exact options and runner used by each store at startup, including
        // feature-specific ledger names, schema quoting and migration drift policies.
        SetupSchemaInspectionSource Source<T>(string id, string label, string variable,
            Func<T, string?> connection, Func<T, CancellationToken, Task<PostgresMigrationInspection>> inspect) where T : class
        {
            var options = services.GetService<T>();
            return new(id, label, variable, options is null || string.IsNullOrWhiteSpace(connection(options))
                ? null
                : ct => inspect(options, ct));
        }

        return
        [
            Source<SecurityMasterOptions>("security-master", "Security Master", "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING",
                o => o.ConnectionString, (o, ct) => new SecurityMasterMigrationRunner(o).InspectAsync(ct)),
            Source<LedgerJournalStoreOptions>("ledger", "Ledger", "MERIDIAN_LEDGER_CONNECTION_STRING",
                o => o.ConnectionString, (o, ct) => new LedgerMigrationRunner(o).InspectAsync(ct)),
            Source<FundAccountStoreOptions>("fund-accounts", "Fund accounts", "MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING",
                o => o.ConnectionString, (o, ct) => new FundAccountMigrationRunner(o).InspectAsync(ct)),
            Source<FundStructureStoreOptions>("fund-structure", "Fund structure", "MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING",
                o => o.ConnectionString, (o, ct) => new FundStructureMigrationRunner(o).InspectAsync(ct)),
            Source<ReportingArtifactStoreOptions>("reporting", "Reporting", "MERIDIAN_REPORTING_CONNECTION_STRING",
                o => o.ConnectionString, (o, ct) => new ReportingMigrationRunner(o).InspectAsync(ct)),
            Source<DirectLendingOptions>("direct-lending", "Direct lending", DirectLendingStartup.ConnectionStringVariable,
                o => o.ConnectionString, (o, ct) => new DirectLendingMigrationRunner(o).InspectAsync(ct)),
            Source<AssetOperationsOptions>("asset-operations", "Asset operations", AssetOperationsStartup.ConnectionStringVariable,
                o => o.ConnectionString, (o, ct) => new AssetOperationsMigrationRunner(o).InspectAsync(ct)),
            Source<BankingStoreOptions>("banking", "Banking", BankingStartup.ConnectionStringVariable,
                o => o.ConnectionString, (o, ct) => new BankingMigrationRunner(o).InspectAsync(ct)),
            Source<MoneyMarketStoreOptions>("money-market", "Money market", MoneyMarketStartup.ConnectionStringVariable,
                o => o.ConnectionString, (o, ct) => new MoneyMarketMigrationRunner(o).InspectAsync(ct)),
            Source<ScopedAccessStoreOptions>("scoped-access", "Scoped access", "MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING",
                o => o.ConnectionString, (o, ct) => new PostgresScopedAccessAssignmentStore(o).InspectMigrationsAsync(ct))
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
    public const long CriticalFreeBytes = DataRootReadiness.CriticalFreeBytes;

    private const string DatabaseDocumentation = SetupAssistantPlanner.DatabaseDocumentation;
    private const string RecoveryDocumentation = "docs/operators/failover-and-recovery.md";
    private const string UpgradeDocumentation = "docs/operators/setup-assistant.md";

    public static SetupUpgradeReadinessDto Build(SetupUpgradeEvidence evidence, DateTimeOffset evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        var checks = new List<SetupUpgradeCheckDto>
        {
            ConfigurationCheck(evidence),
            StorageCheck(evidence.DataRoot, evidence.DataRootExists, evidence.DataRootFreeBytes)
        };
        AddRuntimeStorageChecks(evidence, checks);
        if (evidence.HostDatabaseFailure || evidence.LifecycleUnavailable)
        {
            checks.Add(Check("database-host", "database", "Host database readiness",
                evidence.HostDatabaseFailure ? SetupUpgradeCheckStatus.Blocking : SetupUpgradeCheckStatus.Unverified,
                evidence.HostDatabaseFailure
                    ? "The host reports a PostgreSQL failure. Individual migration ledgers cannot confirm the required persistence configuration."
                    : "The host database readiness check could not be read.",
                [], Remediate("Review the host persistence requirements and check startup diagnostics before reassessing.",
                    "Open Diagnostics", "/settings/diagnostics", [], false, DatabaseDocumentation)));
        }
        if (evidence.InventoryUnavailable || evidence.DatabaseStartupPending)
        {
            checks.Add(Check("database-inventory", "database", "Database inventory",
                SetupUpgradeCheckStatus.Unverified,
                evidence.InventoryUnavailable
                    ? "The host could not identify the configured databases. Backup scope is unknown."
                    : "Database startup is still running. The migration ledgers may change during this assessment.",
                [], Remediate("Check host diagnostics and assess again after startup completes.",
                    "Open Diagnostics", "/settings/diagnostics", [], false, DatabaseDocumentation)));
        }
        checks.AddRange(evidence.Schemas.Select(schema => SchemaCheck(schema, evidence.DatabaseStartupPending)));
        checks.Add(DatabaseBackupCheck(evidence));
        checks.Add(DataDirectoryBackupCheck(evidence));

        var blocking = checks.Count(check => check.Status == SetupUpgradeCheckStatus.Blocking);
        var attention = checks.Count(check => check.Status == SetupUpgradeCheckStatus.Attention
            || (check.Category != "recovery" && check.Status == SetupUpgradeCheckStatus.Unverified));
        var unverified = checks.Count(check => check.Category == "recovery" && check.Status == SetupUpgradeCheckStatus.Unverified);
        var status = blocking > 0
            ? SetupUpgradeReadinessStatus.Blocked
            : attention > 0
                ? SetupUpgradeReadinessStatus.NeedsAttention
                : SetupUpgradeReadinessStatus.TechnicallyPossibleRecoveryUnverified;

        var summary = status switch
        {
            SetupUpgradeReadinessStatus.Blocked =>
                $"Do not upgrade yet: {blocking} {Plural(blocking, "condition")} would stop the host or put data at risk.",
            SetupUpgradeReadinessStatus.NeedsAttention =>
                $"{attention} {Plural(attention, "item")} {(attention == 1 ? "needs" : "need")} attention before upgrading.",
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

    private static void AddRuntimeStorageChecks(SetupUpgradeEvidence evidence, List<SetupUpgradeCheckDto> checks)
    {
        var active = evidence.EffectiveDataRoot;
        if (active is not null && SetupDataRootService.SamePath(active, evidence.DataRoot))
            return;

        checks.Add(Check("data-root-activation", "storage", "Running data directory",
            active is null ? SetupUpgradeCheckStatus.Unverified : SetupUpgradeCheckStatus.Attention,
            active is null
                ? "The host could not confirm the data directory in use. A saved path alone cannot identify what to protect."
                : $"The host uses {active}. The saved directory is {evidence.DataRoot}. A restart can switch stores without moving any records.",
            [], Remediate("Confirm the running and saved locations with the host operator. Protect retained data in both before a restart, then reassess.",
                "Open Diagnostics", "/settings/diagnostics", ["DataRoot"], false, RecoveryDocumentation)));
        if (active is not null)
            checks.Add(StorageCheck(active, evidence.EffectiveRootExists, evidence.EffectiveRootFreeBytes, running: true));
    }

    private static SetupUpgradeCheckDto StorageCheck(string path, bool exists, long? capacity, bool running = false)
    {
        var id = running ? "running-data-root-space" : "data-root-space";
        var label = running ? "Running directory space" : "Saved directory space";
        var remediation = Remediate(
            "Free space on the drive that holds the data directory, or point DataRoot at a larger drive. Changing DataRoot does not move existing data.",
            "Open Diagnostics", "/settings/diagnostics", ["DataRoot"], true, null);

        if (!exists)
        {
            return Check(id, "storage", label, SetupUpgradeCheckStatus.Blocking,
                $"The data directory {path} is missing or inaccessible.", [], remediation);
        }

        if (capacity is not { } free)
        {
            return Check(id, "storage", label, SetupUpgradeCheckStatus.Unverified,
                $"Free space on the drive holding {path} could not be read.", [], remediation);
        }

        var gib = free / (1024d * 1024 * 1024);
        return free < CriticalFreeBytes
            ? Check(id, "storage", label, SetupUpgradeCheckStatus.Blocking,
                $"Only {gib:0.0} GiB is free on the drive holding {path}; the host reports degraded storage below 2 GiB.", [], remediation)
            : Check(id, "storage", label, SetupUpgradeCheckStatus.Passed,
                $"{gib:0.0} GiB is free on the drive holding {path}.", [], null);
    }

    internal static SetupUpgradeCheckDto SchemaCheck(SetupSchemaInspectionEvidence schema, bool startupPending)
    {
        var id = $"schema-{schema.Domain}";
        var label = $"{schema.Label} database schema";

        if (!schema.Configured)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.NotApplicable,
                $"No {schema.Label} database is configured. This check cannot establish retention for file or in-memory stores.",
                [], null);
        }

        if (string.IsNullOrEmpty(schema.ConnectionVariable))
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Unverified,
                $"The host reports {schema.Label} persistence but has no migration inspection for it.",
                [], Remediate("Have the host operator confirm schema compatibility and include this store in the recovery plan.",
                    "Open Diagnostics", "/settings/diagnostics", [], false, UpgradeDocumentation));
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

        if (inspection.BundledScriptCount == 0)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Unverified,
                $"The database responded but no bundled {schema.Label} scripts were found for comparison.", [],
                Remediate("Verify the installed migration files against the release package, then assess again.",
                    null, null, [], false, UpgradeDocumentation));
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

        if (inspection.MissingChecksums.Count > 0)
        {
            var missing = string.Join(", ", inspection.MissingChecksums);
            var drift = inspection.ChangedScripts.Count == 0 ? string.Empty
                : $" Changed scripts ({string.Join(", ", inspection.ChangedScripts)}) "
                    + (inspection.ChangedScriptsBlockStartup ? "block startup." : "will be re-applied at startup.");
            return Check(id, "database", label,
                inspection.ChangedScriptsBlockStartup ? SetupUpgradeCheckStatus.Blocking : SetupUpgradeCheckStatus.Unverified,
                $"The {schema.Label} ledger lacks checksums for {missing}. Startup adoption cannot verify the original content.{drift}",
                [.. inspection.MissingChecksums, .. inspection.ChangedScripts],
                inspection.ChangedScriptsBlockStartup ? logRemediation : BackupFirst(schema));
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
                $"The {schema.Label} database is reachable but has no visible migration ledger. The host creates the schema and applies {inspection.BundledScriptCount} {Plural(inspection.BundledScriptCount, "migration")} at its next start.",
                inspection.PendingScripts, BackupFirst(schema));
        }

        if (inspection.PendingScripts.Count > 0)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Attention,
                $"{inspection.PendingScripts.Count} bundled {schema.Label} {Plural(inspection.PendingScripts.Count, "migration")} {(inspection.PendingScripts.Count == 1 ? "is" : "are")} not applied. The host applies {(inspection.PendingScripts.Count == 1 ? "it" : "them")} at its next start; take a backup first.",
                inspection.PendingScripts, BackupFirst(schema));
        }

        if (inspection.EquivalentLineEndings.Count > 0)
        {
            return Check(id, "database", label, SetupUpgradeCheckStatus.Passed,
                $"All bundled {schema.Label} migrations are applied. The listed checksums match only after line ending normalization.",
                inspection.EquivalentLineEndings, null);
        }

        return Check(id, "database", label, SetupUpgradeCheckStatus.Passed,
            $"All {inspection.BundledScriptCount} bundled {schema.Label} {Plural(inspection.BundledScriptCount, "migration")} are applied, with no recorded conflicts, in schema '{inspection.Schema}'.",
            [], null);
    }

    private static SetupUpgradeCheckDto DatabaseBackupCheck(SetupUpgradeEvidence evidence)
    {
        var configured = evidence.Schemas.Where(schema => schema.Configured).Select(schema => schema.Label).ToArray();
        if (configured.Length == 0 && !evidence.InventoryUnavailable)
        {
            return Check("database-backup", "recovery", "Database backup", SetupUpgradeCheckStatus.NotApplicable,
                "No database is configured, so there is no database to back up.", [], null);
        }

        return Check("database-backup", "recovery", "Database backup", SetupUpgradeCheckStatus.Unverified,
            evidence.InventoryUnavailable
                ? "Database coverage is unknown. Inventory the stores before relying on a backup."
                : "These stores need recovery coverage. This assessment does not verify backups or restore drills.",
            configured,
            Remediate("Match every store and the active data directory to a coordinated recovery point. Review the backup receipt and a successful isolated restore drill.",
                null, null, [], false, RecoveryDocumentation));
    }

    private static SetupUpgradeCheckDto DataDirectoryBackupCheck(SetupUpgradeEvidence evidence) =>
        Check("data-directory-backup", "recovery", "Data directory backup", SetupUpgradeCheckStatus.Unverified,
            "The installer keeps files in place. This does not establish that the configuration or retained records can be recovered.",
            new[] { evidence.EffectiveDataRoot, evidence.DataRoot }.OfType<string>().Distinct().ToArray(),
            Remediate("Verify coverage of the running directory and configuration. Keep recovery keys separate and test access on an isolated restore target.",
                null, null, ["DataRoot"], false, RecoveryDocumentation));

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
