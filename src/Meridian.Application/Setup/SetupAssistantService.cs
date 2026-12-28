using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meridian.Application.Backfill;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Startup;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Application.UI;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Application.Setup;

/// <summary>
/// Gathers setup evidence from the host's authoritative services and keeps each operator's
/// personal setup progress. It reads configuration and readiness; it never writes host
/// configuration, connection strings, credentials, or financial state.
/// </summary>
public sealed class SetupAssistantService
{
    internal static readonly TimeSpan DefaultReadinessTimeout = TimeSpan.FromSeconds(5);

    private readonly ConfigStore _configStore;
    private readonly IServiceProvider _services;
    private readonly Func<SetupBrokerageEvidence?> _brokerage;
    private readonly Func<string, CancellationToken, Task<string?>> _completedStarterKit;
    private readonly Func<CancellationToken, Task<IReadOnlyList<SetupProviderEvidence>>> _providers;
    private readonly Func<PersistenceStatusSnapshot> _persistence;
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyDictionary<string, SetupLifecycleCheckEvidence>>? _localChecks;
    private readonly string _evaluatedBy;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <param name="configStore">The host configuration store the composition root loads.</param>
    /// <param name="services">Resolves the optional readiness service and migration receipt.</param>
    /// <param name="brokerage">The host's bound brokerage posture, or <see langword="null"/> when it does not report one.</param>
    /// <param name="completedStarterKit">The starter kit an operator chose in completed first-run onboarding, if any.</param>
    /// <param name="providers">
    /// The host's provider readiness rows (credentials and connection tests, never secrets), or
    /// <see langword="null"/> when the host has no provider readiness read model.
    /// </param>
    public SetupAssistantService(
        ConfigStore configStore,
        IServiceProvider services,
        Func<SetupBrokerageEvidence?>? brokerage = null,
        Func<string, CancellationToken, Task<string?>>? completedStarterKit = null,
        Func<CancellationToken, Task<IReadOnlyList<SetupProviderEvidence>>>? providers = null)
        : this(configStore, services, brokerage, completedStarterKit, PersistenceConfigurationStatus.Evaluate, DefaultReadinessTimeout, TimeProvider.System, providers)
    {
    }

    internal SetupAssistantService(
        ConfigStore configStore,
        IServiceProvider services,
        Func<SetupBrokerageEvidence?>? brokerage,
        Func<string, CancellationToken, Task<string?>>? completedStarterKit,
        Func<PersistenceStatusSnapshot> persistence,
        TimeSpan readinessTimeout,
        TimeProvider time,
        Func<CancellationToken, Task<IReadOnlyList<SetupProviderEvidence>>>? providers = null,
        Func<IReadOnlyDictionary<string, SetupLifecycleCheckEvidence>>? localChecks = null,
        string evaluatedBy = SetupAssistantPlanner.HostEvaluator)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _brokerage = brokerage ?? (static () => null);
        _completedStarterKit = completedStarterKit ?? (static (_, _) => Task.FromResult<string?>(null));
        _providers = providers ?? (static _ => Task.FromResult<IReadOnlyList<SetupProviderEvidence>>([]));
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _readinessTimeout = readinessTimeout;
        _time = time ?? TimeProvider.System;
        _localChecks = localChecks;
        _evaluatedBy = evaluatedBy;
    }

    /// <summary>
    /// Creates an assessment that runs on this machine without a running host, for
    /// <c>--setup-readiness</c> and installer scripts. It reads the configuration file, the
    /// configured data directory (through the host's own <see cref="DataRootReadiness"/> rule),
    /// database configuration and the brokerage posture. It never connects to a database or a
    /// provider, so runtime checks stay unverified, and it never reads or writes personal progress.
    /// </summary>
    public static SetupAssistantService CreateOfflineAssessment(
        ConfigStore configStore,
        Func<SetupBrokerageEvidence?>? brokerage = null)
    {
        ArgumentNullException.ThrowIfNull(configStore);
        return CreateOfflineAssessment(configStore, brokerage, PersistenceConfigurationStatus.Evaluate, TimeProvider.System);
    }

    internal static SetupAssistantService CreateOfflineAssessment(
        ConfigStore configStore,
        Func<SetupBrokerageEvidence?>? brokerage,
        Func<PersistenceStatusSnapshot> persistence,
        TimeProvider time) =>
        new(
            configStore,
            EmptyServices.Instance,
            brokerage,
            completedStarterKit: null,
            persistence,
            DefaultReadinessTimeout,
            time,
            providers: null,
            localChecks: () => LocalChecks(configStore),
            evaluatedBy: SetupAssistantPlanner.OfflineEvaluator);

    /// <summary>
    /// Evaluates readiness for a goal and capability selection without reading or writing any
    /// operator's stored progress. Use it to preview what a profile or an added capability would
    /// need before choosing it. Unknown ids are rejected with <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<SetupAssistantPlanDto> EvaluateSelectionAsync(
        string? profileId,
        IReadOnlyList<string>? additionalCapabilityIds,
        CancellationToken ct = default)
    {
        string? profile = null;
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            if (!SetupAssistantPlanner.IsKnownProfile(profileId.Trim()))
                throw new ArgumentException($"Unknown setup profile '{profileId}'.", nameof(profileId));
            profile = SetupAssistantPlanner.CanonicalProfileId(profileId.Trim());
        }

        var capabilities = Canonicalize(additionalCapabilityIds, SetupAssistantPlanner.IsKnownCapability,
            SetupAssistantPlanner.CanonicalCapabilityId, "capability") ?? [];
        var evidence = await CollectEvidenceAsync(ct).ConfigureAwait(false);
        var progress = SetupAssistantProgress.Empty with { ProfileId = profile, AdditionalCapabilityIds = capabilities };
        return SetupAssistantPlanner.Build(evidence, progress, _time.GetUtcNow());
    }

    /// <summary>
    /// Evaluates the capabilities a workstation page needs, without reading or writing any
    /// operator's stored progress. A page with no declared capability returns an empty list, which
    /// means it was not assessed. A value that is not a page path is rejected with
    /// <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<SetupPageReadinessDto> EvaluatePageAsync(string? page, CancellationToken ct = default)
    {
        var path = SetupPageCapabilities.NormalizePage(page)
            ?? throw new ArgumentException("A workstation page path such as /accounting is required.", nameof(page));
        var capabilityIds = SetupPageCapabilities.Resolve(path);
        if (capabilityIds.Count == 0)
            return new SetupPageReadinessDto(_time.GetUtcNow(), _evaluatedBy, path, []);

        var evidence = await CollectEvidenceAsync(ct).ConfigureAwait(false);
        return SetupAssistantPlanner.BuildPage(path, capabilityIds, evidence, _time.GetUtcNow());
    }

    /// <summary>
    /// The lifecycle checks this machine can evaluate without a host: the configuration file and
    /// the data directory. Nothing is written; no probe file is created.
    /// </summary>
    private static IReadOnlyDictionary<string, SetupLifecycleCheckEvidence> LocalChecks(ConfigStore configStore)
    {
        var checks = new Dictionary<string, SetupLifecycleCheckEvidence>(StringComparer.OrdinalIgnoreCase)
        {
            ["configuration"] = File.Exists(configStore.ConfigPath)
                ? new(LifecycleCheckStatus.Passing, "Configuration file is present.")
                : new(LifecycleCheckStatus.Failing, "Configuration file is unavailable.")
        };

        try
        {
            var result = DataRootReadiness.Evaluate(Path.GetFullPath(configStore.GetDataRoot()));
            checks["data-root"] = new(result.Status, result.Message);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            checks["configuration"] = new(LifecycleCheckStatus.Failing, "The saved configuration could not be read.");
            checks["data-root"] = new(LifecycleCheckStatus.Skipped, $"The configured data directory could not be read ({ex.GetType().Name}).");
        }

        return checks;
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static EmptyServices Instance { get; } = new();

        public object? GetService(Type serviceType) => null;
    }

    /// <summary>Evaluates readiness for the operator without changing any stored state.</summary>
    public async Task<SetupAssistantPlanDto> GetAsync(string username, CancellationToken ct = default)
    {
        var progress = await ResolveProgressAsync(username, ct).ConfigureAwait(false);
        var evidence = await CollectEvidenceAsync(ct).ConfigureAwait(false);
        return SetupAssistantPlanner.Build(evidence, progress, _time.GetUtcNow());
    }

    /// <summary>
    /// Re-evaluates readiness and records which capabilities the host verified as ready, so a
    /// later regression is visible as drift. Capabilities that are not ready keep their earlier
    /// verification timestamp rather than losing it.
    /// </summary>
    public async Task<SetupAssistantPlanDto> RecheckAsync(string username, CancellationToken ct = default)
    {
        var evidence = await CollectEvidenceAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var progress = await ResolveProgressAsync(username, ct).ConfigureAwait(false);
            var plan = SetupAssistantPlanner.Build(evidence, progress, now);
            var verified = new Dictionary<string, DateTimeOffset>(progress.LastVerifiedAtUtc, StringComparer.OrdinalIgnoreCase);
            foreach (var capability in plan.Capabilities.Where(item => item.Status == SetupCapabilityStatus.Ready))
            {
                verified[capability.Id] = now;
            }

            progress = progress with { LastVerifiedAtUtc = verified };
            await WriteProgressAsync(username, progress, ct).ConfigureAwait(false);
            return SetupAssistantPlanner.Build(evidence, progress, now);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Updates the operator's personal profile, added capabilities, and deferrals. Unknown ids are
    /// rejected. This never changes host configuration or any capability's readiness.
    /// </summary>
    public async Task<SetupAssistantPlanDto> UpdateProgressAsync(
        string username,
        UpdateSetupAssistantProgressRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? profileId = null;
        if (!string.IsNullOrWhiteSpace(request.ProfileId))
        {
            if (!SetupAssistantPlanner.IsKnownProfile(request.ProfileId.Trim()))
                throw new ArgumentException($"Unknown setup profile '{request.ProfileId}'.", nameof(request));
            profileId = SetupAssistantPlanner.CanonicalProfileId(request.ProfileId.Trim());
        }

        var capabilities = Canonicalize(request.AdditionalCapabilityIds, SetupAssistantPlanner.IsKnownCapability,
            SetupAssistantPlanner.CanonicalCapabilityId, "capability");
        var deferred = Canonicalize(request.DeferredPrerequisiteIds, SetupAssistantPlanner.IsKnownPrerequisite,
            SetupAssistantPlanner.CanonicalPrerequisiteId, "prerequisite");

        var evidence = await CollectEvidenceAsync(ct).ConfigureAwait(false);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ResolveProgressAsync(username, ct).ConfigureAwait(false);
            var updated = current with
            {
                ProfileId = profileId ?? current.ProfileId,
                AdditionalCapabilityIds = capabilities ?? current.AdditionalCapabilityIds,
                DeferredPrerequisiteIds = deferred ?? current.DeferredPrerequisiteIds
            };
            await WriteProgressAsync(username, updated, ct).ConfigureAwait(false);
            return SetupAssistantPlanner.Build(evidence, updated, _time.GetUtcNow());
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static IReadOnlyList<string>? Canonicalize(
        IReadOnlyList<string>? ids,
        Func<string, bool> isKnown,
        Func<string, string> canonical,
        string kind)
    {
        if (ids is null)
            return null;

        var result = new List<string>();
        foreach (var raw in ids)
        {
            var id = raw?.Trim() ?? string.Empty;
            if (!isKnown(id))
                throw new ArgumentException($"Unknown setup {kind} '{raw}'.", nameof(ids));
            var value = canonical(id);
            if (!result.Contains(value, StringComparer.OrdinalIgnoreCase))
                result.Add(value);
        }

        return result;
    }

    internal async Task<SetupAssistantEvidence> CollectEvidenceAsync(CancellationToken ct)
    {
        var (lifecycle, lifecycleReason) = await ReadLifecycleChecksAsync(ct).ConfigureAwait(false);

        string? marketDataSource;
        try
        {
            marketDataSource = _configStore.Load().DataSource.ToString().ToLowerInvariant();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
        {
            marketDataSource = null;
        }

        PersistenceStatusSnapshot persistence;
        try
        {
            persistence = _persistence();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            persistence = new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, Array.Empty<string>(), Array.Empty<string>());
        }

        var receipt = _services.GetService<DatabaseMigrationReadinessReceipt>();
        var schemas = receipt is null
            ? null
            : new SetupSchemaEvidence(receipt.LedgerReady, receipt.FundAccountsReady, receipt.FundStructureReady,
                receipt.DirectLendingReady, receipt.BankingReady, receipt.MoneyMarketReady, receipt.AssetOperationsReady)
            {
                SecurityMasterSchemaReady = receipt.SecurityMasterSchemaReady,
                SecurityMasterTermsVerified = receipt.SecurityMasterTermsVerified
            };

        SetupBrokerageEvidence? brokerage;
        try
        {
            brokerage = _brokerage();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            brokerage = null;
        }

        var priceHistory = await ReadPriceHistoryAsync(ct).ConfigureAwait(false);
        var instrumentIdentity = await ReadInstrumentIdentityAsync(priceHistory, persistence, ct).ConfigureAwait(false);
        var providers = await ReadProviderEvidenceAsync(ct).ConfigureAwait(false);
        var marketDataProvider = marketDataSource is null || marketDataSource.Equals("synthetic", StringComparison.OrdinalIgnoreCase)
            ? null
            : FindProvider(providers, marketDataSource);
        var brokerageProvider = brokerage is null || brokerage.Gateway.Equals("paper", StringComparison.OrdinalIgnoreCase)
            ? null
            : FindProvider(providers, brokerage.Gateway);

        ct.ThrowIfCancellationRequested();
        var environment = DescribeEnvironment(persistence, marketDataSource);

        return new SetupAssistantEvidence(
            environment,
            lifecycle,
            lifecycleReason,
            persistence.ConfiguredDomains,
            schemas,
            marketDataSource,
            brokerage,
            marketDataProvider,
            brokerageProvider,
            _evaluatedBy,
            priceHistory,
            IsMarketDataSourceChangePending(),
            instrumentIdentity);
    }

    /// <summary>
    /// Asks the gate a backtest asks, for the example instruments only. Nothing is recorded. A
    /// missing gate, failure or timeout yields no evidence, never acceptance.
    /// </summary>
    private async Task<SetupInstrumentIdentityEvidence?> ReadInstrumentIdentityAsync(
        SetupPriceHistoryEvidence history, PersistenceStatusSnapshot persistence, CancellationToken ct)
    {
        if (history.ExampleSymbols.Count == 0
            || !persistence.ConfiguredDomains.Contains("security-master", StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_readinessTimeout);
        try
        {
            if (_services.GetService<ISecurityValidationGateService>() is not { } gate)
                return null;

            var accepted = new List<string>();
            var refused = new List<string>();
            foreach (var symbol in history.ExampleSymbols)
            {
                var result = await gate
                    .ValidateSymbolAsync(symbol, SecurityValidationWorkflowDto.StrategyRunPreflight, persistSnapshot: false, ct: timeout.Token)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
                (result.IsBlocked ? refused : accepted).Add(symbol);
            }

            return new SetupInstrumentIdentityEvidence(accepted, refused);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Looks for stored bars where a backtest started now would read them. A timeout yields
    /// unknown, never "none stored".
    /// </summary>
    private async Task<SetupPriceHistoryEvidence> ReadPriceHistoryAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_readinessTimeout);
        SetupPriceHistoryEvidence history;
        try
        {
            var root = EffectiveDataRoot(_services) ?? Path.GetFullPath(_configStore.GetDataRoot());
            history = await Task.Run(() => SetupPriceHistoryInspector.Inspect(root, timeout.Token), timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            history = SetupPriceHistoryEvidence.Unknown;
        }

        return history with { HistoricalSources = ReadHistoricalSources() };
    }

    /// <summary>
    /// The sources a newly started backfill can use, from the routing the running host applied.
    /// Null when no host is running, or its routing has not started.
    /// </summary>
    private IReadOnlyList<SetupHistoricalSourceEvidence>? ReadHistoricalSources()
    {
        try
        {
            return _services.GetService<BackfillRoutingRuntime>()?.Current?.Providers
                .Select(entry => new SetupHistoricalSourceEvidence(
                    entry.ProviderId, entry.Provider.DisplayName, entry.Provider.IsSimulated))
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when this host saved a different market data source than the one it started with.
    /// The change record holds setting names only, never values.
    /// </summary>
    private bool IsMarketDataSourceChangePending() =>
        _configStore.GetChangeStatus().PendingChanges
            .Any(change => change.Path.Equals("dataSource", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads the host's provider readiness rows. Any failure or timeout yields no evidence,
    /// which the planner reports as "configured but not verified", never as verified.
    /// </summary>
    private async Task<IReadOnlyList<SetupProviderEvidence>> ReadProviderEvidenceAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_readinessTimeout);
        try
        {
            var providers = await _providers(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            return providers
                .Select(provider => provider with { ProviderId = ProviderCredentialCatalog.NormalizeProviderId(provider.ProviderId) })
                .ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    internal static SetupProviderEvidence? FindProvider(IReadOnlyList<SetupProviderEvidence> providers, string configuredId)
    {
        var id = ProviderCredentialCatalog.NormalizeProviderId(configuredId);
        return providers.FirstOrDefault(provider => provider.ProviderId.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(IReadOnlyDictionary<string, SetupLifecycleCheckEvidence>? Checks, string? Reason)> ReadLifecycleChecksAsync(CancellationToken ct)
    {
        if (_localChecks is not null)
        {
            ct.ThrowIfCancellationRequested();
            return (_localChecks(), null);
        }

        var readiness = _services.GetService<IRuntimeReadinessService>();
        if (readiness is null)
        {
            return (null, "this host does not register runtime readiness checks");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_readinessTimeout);
        try
        {
            var snapshot = await readiness.EvaluateAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            var checks = snapshot.Checks
                .GroupBy(check => check.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => new SetupLifecycleCheckEvidence(group.Last().Status, group.Last().Message),
                    StringComparer.OrdinalIgnoreCase);
            return (checks, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"readiness checks did not finish within {_readinessTimeout.TotalSeconds:0} seconds");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"readiness checks failed: {ex.GetType().Name}");
        }
    }

    private SetupEnvironmentDto DescribeEnvironment(
        PersistenceStatusSnapshot persistence,
        string? marketDataSource)
    {
        var configPath = _configStore.ConfigPath;
        var configExists = File.Exists(configPath);

        string dataRoot;
        try
        {
            dataRoot = Path.GetFullPath(_configStore.GetDataRoot());
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            dataRoot = "(unreadable)";
        }

        var dataRootExists = Directory.Exists(dataRoot);
        var effectiveDataRoot = EffectiveDataRoot(_services);
        var pendingRestart = effectiveDataRoot is not null
            && dataRoot != "(unreadable)"
            && !SetupDataRootService.SamePath(effectiveDataRoot, dataRoot);
        var freeBytes = dataRootExists ? DataRootReadiness.AvailableFreeBytes(dataRoot) : null;

        // Existing-installation signals are read from Meridian-owned locations only: the
        // configuration file, the top level of the data root, database configuration, and the
        // operator's own first-run record. No other directories are scanned.
        var signals = new List<string>();
        if (configExists)
            signals.Add("A host configuration file exists.");
        bool? entries = dataRootExists ? HasAnyEntry(dataRoot) : false;
        var accessDenied = dataRootExists && entries is null;
        if (entries == true)
            signals.Add("The data directory already contains Meridian data.");
        else if (accessDenied)
            signals.Add("The data directory exists but cannot be listed, so existing data cannot be ruled out.");
        if (pendingRestart)
            signals.Add($"A DataRoot change is saved but the running host still uses {effectiveDataRoot}.");
        if (persistence.ConfiguredDomains.Count > 0)
            signals.Add($"Database connections are configured for: {string.Join(", ", persistence.ConfiguredDomains)}.");

        return new SetupEnvironmentDto(
            ApplicationVersion(),
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription,
            configPath,
            configExists,
            dataRoot,
            dataRootExists,
            freeBytes,
            persistence.Mode,
            marketDataSource ?? "unknown",
            signals.Count > 0,
            signals,
            effectiveDataRoot,
            pendingRestart,
            accessDenied);
    }

    /// <summary>
    /// The directory the running host's storage was composed with, or <see langword="null"/>
    /// when the host does not register storage options (then only the saved setting is known).
    /// </summary>
    internal static string? EffectiveDataRoot(IServiceProvider services)
    {
        try
        {
            var root = services.GetService<StorageOptions>()?.RootPath;
            return string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see langword="true"/> when the directory has entries, <see langword="false"/> when it is
    /// empty, and <see langword="null"/> when it cannot be listed. An unreadable directory is never
    /// reported as empty: that would present an existing installation as a fresh one.
    /// </summary>
    private static bool? HasAnyEntry(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ApplicationVersion()
    {
        var assembly = typeof(SetupAssistantService).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }

    /// <summary>
    /// Reads stored progress. When an operator has never chosen a setup profile, the starter
    /// workspace chosen during first-run onboarding is used so existing installations continue
    /// where they left off instead of starting over.
    /// </summary>
    private async Task<SetupAssistantProgress> ResolveProgressAsync(string username, CancellationToken ct)
    {
        var stored = await ReadProgressAsync(username, ct).ConfigureAwait(false);
        if (stored.ProfileId is not null)
            return stored;

        var starterKit = await _completedStarterKit(username, ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(starterKit) && SetupAssistantPlanner.IsKnownProfile(starterKit)
            ? stored with { ProfileId = SetupAssistantPlanner.CanonicalProfileId(starterKit) }
            : stored;
    }

    private async Task<SetupAssistantProgress> ReadProgressAsync(string username, CancellationToken ct)
    {
        var path = ProgressPath(username);
        if (!File.Exists(path))
            return SetupAssistantProgress.Empty;

        try
        {
            await using var stream = File.OpenRead(path);
            var record = await JsonSerializer.DeserializeAsync<StoredProgress>(stream, _json, ct).ConfigureAwait(false);
            if (record is null)
                return SetupAssistantProgress.Empty;

            // Ids written by an older version that this version no longer knows are dropped
            // rather than failing the whole read.
            return new SetupAssistantProgress(
                record.ProfileId is not null && SetupAssistantPlanner.IsKnownProfile(record.ProfileId)
                    ? SetupAssistantPlanner.CanonicalProfileId(record.ProfileId)
                    : null,
                (record.AdditionalCapabilityIds ?? []).Where(SetupAssistantPlanner.IsKnownCapability).ToArray(),
                (record.DeferredPrerequisiteIds ?? []).Where(SetupAssistantPlanner.IsKnownPrerequisite).ToArray(),
                new Dictionary<string, DateTimeOffset>(
                    record.LastVerifiedAtUtc ?? new Dictionary<string, DateTimeOffset>(),
                    StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return SetupAssistantProgress.Empty;
        }
    }

    private Task WriteProgressAsync(string username, SetupAssistantProgress progress, CancellationToken ct)
    {
        var record = new StoredProgress(
            SchemaVersion: 1,
            progress.ProfileId,
            progress.AdditionalCapabilityIds.ToArray(),
            progress.DeferredPrerequisiteIds.ToArray(),
            new Dictionary<string, DateTimeOffset>(progress.LastVerifiedAtUtc, StringComparer.OrdinalIgnoreCase));
        return AtomicFileWriter.WriteAsync(ProgressPath(username), JsonSerializer.Serialize(record, _json), ct);
    }

    /// <summary>
    /// Progress lives under the directory the running host uses. After a saved DataRoot change it
    /// stays where it is until the host restarts, so saving a new directory does not make the
    /// operator's plan look reset before the change is in effect.
    /// </summary>
    internal string ProgressPath(string username) =>
        Path.Combine(EffectiveDataRoot(_services) ?? _configStore.GetDataRoot(), "workspaces", SafeSegment(username), "setup-assistant.json");

    private static string SafeSegment(string value) =>
        string.Concat(value.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-'));

    /// <summary>On-disk shape. Holds ids and timestamps only: no credentials, values, or authority.</summary>
    private sealed record StoredProgress(
        int SchemaVersion,
        string? ProfileId,
        string[]? AdditionalCapabilityIds,
        string[]? DeferredPrerequisiteIds,
        Dictionary<string, DateTimeOffset>? LastVerifiedAtUtc);
}
