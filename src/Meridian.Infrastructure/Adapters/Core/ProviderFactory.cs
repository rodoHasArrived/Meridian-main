using Meridian.Core.Config;
using Meridian.Core.IO;
using Meridian.Core.Logging;
using Meridian.Core.Monitoring;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.NasdaqDataLink;
using Meridian.Infrastructure.Adapters.OpenFigi;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Adapters.Stooq;
using Meridian.Infrastructure.Adapters.Synthetic;
using Meridian.Infrastructure.Adapters.Tiingo;
using Meridian.Infrastructure.Adapters.TwelveData;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Meridian.Infrastructure.Contracts;
using Serilog;
using AlphaVantageBackfillConfig = Meridian.Core.Config.AlphaVantageConfig;
using FinnhubBackfillConfig = Meridian.Core.Config.FinnhubConfig;
using NasdaqBackfillConfig = Meridian.Core.Config.NasdaqDataLinkConfig;
using PolygonBackfillConfig = Meridian.Core.Config.PolygonConfig;
using StooqBackfillConfig = Meridian.Core.Config.StooqConfig;
using TiingoBackfillConfig = Meridian.Core.Config.TiingoConfig;

using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Configured construction context for the streaming, historical, search, corporate-action,
/// options, and brokerage factories declared by <see cref="ProviderCapabilityDescriptorCatalog"/>.
/// </summary>
/// <remarks>
/// Historical and search instances expose <see cref="IProviderMetadata"/>. Other contracts,
/// including those without metadata, resolve through typed factories in <see cref="ProviderRegistry"/>.
/// </remarks>
[ImplementsAdr("ADR-001", "Unified provider factory for capability-driven registration")]
public sealed partial class ProviderFactory
{
    /// <summary>Returns the validation profile captured by this host's provider factory.</summary>
    public ProviderValidationProfile GetStartupValidationProfile(string providerId)
        => ProviderValidationProfile.Resolve(_config.Backfill, providerId);

    private readonly AppConfig _config;
    private readonly IProviderCredentialResolver _credentialResolver;
    private readonly ISymbolResolver? _symbolResolver;
    private readonly ILogger _log;
    private readonly RateLimiterRegistry _quotaRegistry;

    public ProviderFactory(
        AppConfig config,
        IProviderCredentialResolver credentialResolver,
        ILogger? log = null,
        ISymbolResolver? symbolResolver = null,
        IServiceProvider? services = null,
        IReadOnlyDictionary<string, ProviderModuleContext>? moduleContexts = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _symbolResolver = symbolResolver;
        _services = services;
        _moduleContexts = moduleContexts;
        _quotaRegistry = (RateLimiterRegistry?)services?.GetService(typeof(RateLimiterRegistry)) ?? RateLimiterRegistry.Shared;
        _log = log ?? LoggingSetup.ForContext<ProviderFactory>();
    }

    /// <summary>
    /// Creates backfill and symbol search providers and registers them with the provided registry.
    /// Streaming providers are registered separately via ProviderRegistry factory functions.
    /// </summary>
    /// <param name="registry">The registry to register providers with.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Summary of created providers.</returns>
    public Task<ProviderCreationResult> CreateAndRegisterAllAsync(
        ProviderRegistry registry,
        CancellationToken ct = default)
        => CreateAndRegisterAllAsync(registry, ct, includeModuleOwned: true);

    internal async Task<ProviderCreationResult> CreateAndRegisterAllAsync(
        ProviderRegistry registry,
        CancellationToken ct,
        bool includeModuleOwned)
    {
        ArgumentNullException.ThrowIfNull(registry);

        // Read the credentials first, without blocking; construction below then uses them.
        var prepared = await PrepareCredentialsAsync(ct).ConfigureAwait(false);
        using (prepared.Activate())
        {
            return CreateAndRegisterAll(registry, includeModuleOwned);
        }
    }

    /// <summary>
    /// Synchronous construction and registration. It performs no credential storage I/O when the
    /// caller is inside a scope prepared by <see cref="PrepareCredentialsAsync"/>; a
    /// dependency-injection factory, which cannot await, calls this directly.
    /// </summary>
    internal ProviderCreationResult CreateAndRegisterAll(ProviderRegistry registry, bool includeModuleOwned)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var result = new ProviderCreationResult();

        // The application composition extension registers the remaining capability factories
        // from ProviderCapabilityDescriptorCatalog without opening provider connections.

        // Create and register backfill providers
        MigrationDiagnostics.IncBackfillFactoryHit();
        var backfillProviders = CreateProviders<IHistoricalDataProvider>(static p => p.Priority, "backfill", includeModuleOwned);
        foreach (var provider in backfillProviders)
        {
            registry.Register(provider);
            result.BackfillProviders.Add(ProviderIdentity.NormalizeId(provider.ProviderId));
        }

        // Create and register symbol search providers
        MigrationDiagnostics.IncSymbolSearchFactoryHit();
        var searchProviders = CreateProviders<ISymbolSearchProvider>(static p => p.Priority, "symbol search", includeModuleOwned);
        foreach (var provider in searchProviders)
        {
            registry.Register(provider);
            result.SymbolSearchProviders.Add(ProviderIdentity.NormalizeId(provider.ProviderId));
        }

        _log.Information(
            "Provider factory created {BackfillCount} backfill, {SearchCount} search providers",
            result.BackfillProviders.Count,
            result.SymbolSearchProviders.Count);

        return result;
    }

    /// <summary>
    /// Asynchronously reads the credentials provider construction will need. Await it at an
    /// asynchronous entry point and construct inside <see cref="IPreparedProviderCredentials.Activate"/>.
    /// </summary>
    public ValueTask<IPreparedProviderCredentials> PrepareCredentialsAsync(CancellationToken ct = default)
        => _credentialResolver.PrepareAsync(providerTypes: null, ct);

    /// <summary>
    /// Creates all configured backfill providers.
    /// </summary>
    public IReadOnlyList<IHistoricalDataProvider> CreateBackfillProviders()
        => CreateProviders<IHistoricalDataProvider>(static p => p.Priority, "backfill");

    /// <summary>
    /// Builds standby historical adapters inside the host's startup credential scope. Runtime
    /// enablement can then select existing adapters without incorporating pending secrets or pacing.
    /// </summary>
    public IReadOnlyList<IHistoricalDataProvider> CreateStandbyBackfillProviders()
    {
        var settings = _config.Backfill ?? new BackfillConfig();
        var configured = settings.Providers ?? new BackfillProvidersConfig();
        var disabled = BackfillProviderCatalog.Providers
            .Where(provider => provider.Id != "openfigi" && !BackfillProviderCatalog.Read(configured, provider.Id).Enabled)
            .Select(provider => ProviderIdentity.NormalizeId(provider.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (configured.Synthetic?.Enabled != true)
            disabled.Add(ProviderIdentity.NormalizeId(SyntheticMarketDataConfig.ProviderId));
        if (disabled.Count == 0)
            return [];

        var enabledForConstruction = configured with
        {
            Alpaca = (configured.Alpaca ?? new()) with { Enabled = true },
            Yahoo = (configured.Yahoo ?? new()) with { Enabled = true },
            Nasdaq = (configured.Nasdaq ?? new()) with { Enabled = true },
            Stooq = (configured.Stooq ?? new()) with { Enabled = true },
            Tiingo = (configured.Tiingo ?? new()) with { Enabled = true },
            Polygon = (configured.Polygon ?? new()) with { Enabled = true },
            AlphaVantage = (configured.AlphaVantage ?? new()) with { Enabled = true },
            Finnhub = (configured.Finnhub ?? new()) with { Enabled = true },
            TwelveData = (configured.TwelveData ?? new()) with { Enabled = true },
            Synthetic = (configured.Synthetic ?? new()) with { Enabled = true }
        };
        var standby = new ProviderFactory(_config with { Backfill = settings with { Providers = enabledForConstruction } },
            _credentialResolver, _log, _symbolResolver, _services, _moduleContexts);
        return standby.CreateProviders<IHistoricalDataProvider>(static p => p.Priority, "standby backfill",
            filter: id => disabled.Contains(ProviderIdentity.NormalizeId(id)));
    }

    /// <summary>
    /// Creates all configured backfill providers, reading their credentials without blocking.
    /// </summary>
    public async Task<IReadOnlyList<IHistoricalDataProvider>> CreateBackfillProvidersAsync(CancellationToken ct = default)
    {
        var prepared = await PrepareCredentialsAsync(ct).ConfigureAwait(false);
        using (prepared.Activate())
        {
            return CreateBackfillProviders();
        }
    }

    /// <summary>
    /// Creates all configured symbol search providers.
    /// Symbol search uses the same credentials as backfill providers.
    /// </summary>
    public IReadOnlyList<ISymbolSearchProvider> CreateSymbolSearchProviders()
        => CreateProviders<ISymbolSearchProvider>(static p => p.Priority, "symbol search");

    /// <summary>
    /// Creates all configured symbol search providers, reading their credentials without blocking.
    /// </summary>
    public async Task<IReadOnlyList<ISymbolSearchProvider>> CreateSymbolSearchProvidersAsync(CancellationToken ct = default)
    {
        var prepared = await PrepareCredentialsAsync(ct).ConfigureAwait(false);
        using (prepared.Activate())
        {
            return CreateSymbolSearchProviders();
        }
    }

    private IReadOnlyList<T> CreateProviders<T>(
        Func<T, int> priority,
        string providerKind,
        bool includeModuleOwned = true,
        Func<string, bool>? filter = null)
        where T : class
    {
        var providers = new List<T>();
        foreach (var registration in ProviderCapabilityDescriptorCatalog.Descriptors.SelectMany(d => d.Registrations(includeModuleOwned)))
        {
            if (registration.Contract != typeof(T) || filter?.Invoke(registration.ProviderId) == false || !IsCapabilityEnabled(registration))
                continue;

            try
            {
                var provider = (T?)registration.Factory(this);
                if (provider != null)
                {
                    providers.Add(provider);
                }
            }
            catch (Exception ex)
            {
                // Isolate one provider's construction failure so the rest still register, but name the
                // provider and surface the exception so configuration/credential errors are not silent.
                _log.Warning(
                    ex,
                    "Failed to create {ProviderKind} provider {Provider}; skipping it for this run",
                    providerKind,
                    registration.ProviderId);
            }
        }

        if (typeof(T) == typeof(IHistoricalDataProvider))
        {
            foreach (var declarative in CreateDeclarativeBackfillProviders())
            {
                if (filter?.Invoke(declarative.Name) == false)
                {
                    declarative.Dispose();
                    continue;
                }

                providers.Add((T)(object)declarative);
            }
        }

        return providers.OrderBy(priority).ToList();
    }

    /// <summary>
    /// Evidence from the most recent declarative-connector discovery: registered instances,
    /// disabled instances and every instance rejected with its diagnostics.
    /// </summary>
    public DeclarativeConnectorDiscoveryReport LastDeclarativeConnectorReport { get; private set; } = DeclarativeConnectorDiscoveryReport.Empty;

    /// <summary>
    /// Activates the configuration-only historical providers declared in
    /// <c>Backfill.DeclarativeConnectors</c>. Each instance's failure is isolated and reported.
    /// </summary>
    private IReadOnlyList<DeclarativeHistoricalDataProvider> CreateDeclarativeBackfillProviders()
    {
        var configured = _config.Backfill?.DeclarativeConnectors;
        if (configured is not { Length: > 0 })
            return Array.Empty<DeclarativeHistoricalDataProvider>();

        var runtime = _services?.GetService(typeof(DeclarativeConnectorRuntime)) as DeclarativeConnectorRuntime
            ?? DeclarativeConnectorRuntime.Shared;
        var (providers, report) = runtime.CreateProviders(configured, _log);
        LastDeclarativeConnectorReport = report;
        foreach (var failure in report.Failures)
        {
            foreach (var diagnostic in failure.Diagnostics)
            {
                _log.Warning(
                    "Declarative connector instance {InstanceId} was not registered: {Code} at {Path}: {Message}",
                    failure.InstanceId, diagnostic.Code, diagnostic.Path, diagnostic.Message);
            }
        }

        foreach (var provider in providers)
        {
            _log.Information(
                "Declarative connector instance {InstanceId} registered from {ConnectorId} v{ConnectorVersion} ({Revision})",
                provider.Provenance.InstanceId, provider.Provenance.ConnectorId, provider.Provenance.ConnectorVersion,
                provider.Provenance.DefinitionRevision);
        }

        return providers;
    }


    internal IHistoricalDataProvider? CreateSyntheticBackfillProvider(SyntheticMarketDataConfig? cfg)
    {
        if (!EnabledWhenOptedIn(cfg?.Enabled))
            return null;

        return new SyntheticHistoricalDataProvider(cfg);
    }

    internal IHistoricalDataProvider? CreateIbBackfillProvider(IBOptions? cfg)
    {
        if (_config.DataSource != DataSourceKind.IB && cfg is null)
            return null;

        var effectiveOptions = cfg ?? new IBOptions();
        var connectionManager = CreateIbConnectionManager(effectiveOptions, effectiveOptions.ResolveClientIds().Backfill);

        return new IBHistoricalDataProvider(connectionManager, priority: 10, log: _log);
    }

    /// <summary>Creates the connection behind on-demand IB reads (contract details, scanners, news).</summary>
    public EnhancedIBConnectionManager CreateIbDataServicesConnection()
    {
        var options = _config.IB ?? new IBOptions();
        return CreateIbConnectionManager(options, options.ResolveClientIds().DataServices);
    }

    private static EnhancedIBConnectionManager CreateIbConnectionManager(IBOptions options, int clientId)
    {
        var publisher = new NullMarketEventPublisher();
        var router = new IBCallbackRouter(
            new MarketDepthCollector(publisher, requireExplicitSubscription: false),
            new TradeDataCollector(publisher));
        return new EnhancedIBConnectionManager(router, host: options.Host, port: options.Port, clientId: clientId);
    }

    internal IHistoricalDataProvider? CreateAlpacaBackfillProvider(AlpacaBackfillConfig? cfg)
    {
        if (!EnabledByDefault(cfg?.Enabled))
            return null;

        var configuredOptions = ApplyAlpacaModuleSettings(new AlpacaOptions(
            KeyId: FirstNonBlank(cfg?.KeyId, _config.Alpaca?.KeyId) ?? string.Empty,
            SecretKey: FirstNonBlank(cfg?.SecretKey, _config.Alpaca?.SecretKey) ?? string.Empty,
            Feed: FirstNonBlank(cfg?.Feed, _config.Alpaca?.Feed) ?? "iex",
            UseSandbox: _config.Alpaca?.UseSandbox ?? false,
            SubscribeQuotes: _config.Alpaca?.SubscribeQuotes ?? false));
        var credentials = CreateCredentialContext<AlpacaHistoricalDataProvider>(
            ("ALPACA_KEY_ID", configuredOptions.KeyId),
            ("ALPACA_SECRET_KEY", configuredOptions.SecretKey));
        // Resolution owns the complete record. A missing field must stay missing, including
        // after a vault deletion; resolving environment/config here would mix account owners.
        var keyId = credentials.Get("ALPACA_KEY_ID");
        var secretKey = credentials.Get("ALPACA_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(secretKey))
            return null;

        return ProviderRuntimeProvenance.Attach(new AlpacaHistoricalDataProvider(
            keyId: keyId,
            secretKey: secretKey,
            feed: configuredOptions.Feed,
            adjustment: cfg?.Adjustment ?? "all",
            priority: cfg?.Priority ?? 5,
            rateLimitPerMinute: cfg?.RateLimitPerMinute ?? 200,
            log: _log), credentials);
    }

    internal IHistoricalDataProvider? CreatePolygonBackfillProvider(PolygonBackfillConfig? cfg)
        => CreateCredentialGatedBackfillProvider<PolygonHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "POLYGON_API_KEY",
            cfg?.ApiKey,
            apiKey => new PolygonHistoricalDataProvider(apiKey: apiKey, log: _log,
                runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "polygon"),
                windowSource: (_services?.GetService(typeof(DeclarativeConnectorRuntime)) as DeclarativeConnectorRuntime)?.InstrumentWindows,
                evidence: _services?.GetService(typeof(IDeclarativeConnectorEvidenceStore)) as IDeclarativeConnectorEvidenceStore));

    internal IHistoricalDataProvider? CreateTiingoBackfillProvider(TiingoBackfillConfig? cfg)
        => CreateCredentialGatedBackfillProvider<TiingoHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "TIINGO_API_TOKEN",
            cfg?.ApiToken,
            token => new TiingoHistoricalDataProvider(apiToken: token, log: _log, runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "tiingo")));

    internal IHistoricalDataProvider? CreateTwelveDataBackfillProvider()
        => CreateCredentialGatedBackfillProvider<TwelveDataHistoricalDataProvider>(
            enabled: _config.Backfill?.Providers?.TwelveData?.Enabled ?? true,
            "TWELVEDATA_API_KEY",
            configuredValue: null,
            apiKey => new TwelveDataHistoricalDataProvider(apiKey: apiKey, log: _log, rateLimiterRegistry: _quotaRegistry,
                quotaConfig: _config.ProviderQuotas?.TwelveData,
                runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "twelvedata")));

    internal IHistoricalDataProvider? CreateFinnhubBackfillProvider(FinnhubBackfillConfig? cfg)
        => CreateCredentialGatedBackfillProvider<FinnhubHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "FINNHUB_API_KEY",
            cfg?.ApiKey,
            apiKey => new FinnhubHistoricalDataProvider(apiKey: apiKey, log: _log, runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "finnhub")));

    internal IHistoricalDataProvider? CreateStooqBackfillProvider(StooqBackfillConfig? cfg)
    {
        if (!EnabledByDefault(cfg?.Enabled))
            return null;
        return new StooqHistoricalDataProvider(log: _log, runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "stooq"));
    }

    internal IHistoricalDataProvider? CreateAlphaVantageBackfillProvider(AlphaVantageBackfillConfig? cfg)
        // Opt-in only: the free tier is severely rate-limited, so absent config leaves it disabled.
        => CreateCredentialGatedBackfillProvider<AlphaVantageHistoricalDataProvider>(
            EnabledWhenOptedIn(cfg?.Enabled),
            "ALPHA_VANTAGE_API_KEY",
            cfg?.ApiKey,
            apiKey => new AlphaVantageHistoricalDataProvider(apiKey: apiKey, log: _log, rateLimiterRegistry: _quotaRegistry,
                quotaConfig: _config.ProviderQuotas?.AlphaVantage,
                runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "alphavantage")));

    internal IHistoricalDataProvider? CreateNasdaqBackfillProvider(NasdaqBackfillConfig? cfg)
    {
        if (!EnabledByDefault(cfg?.Enabled))
            return null;

        // Nasdaq Data Link serves a limited free universe without a key, so an absent
        // credential is not disqualifying — the key only raises rate limits.
        var credentials = CreateCredentialContext<NasdaqDataLinkHistoricalDataProvider>(
            ("NASDAQ_DATA_LINK_API_KEY", cfg?.ApiKey));
        var apiKey = credentials.Get("NASDAQ_DATA_LINK_API_KEY");
        return ProviderRuntimeProvenance.Attach(new NasdaqDataLinkHistoricalDataProvider(
            apiKey: apiKey,
            database: cfg?.Database ?? "WIKI",
            log: _log,
            runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "nasdaqdatalink")), credentials);
    }

    internal IHistoricalDataProvider? CreateRobinhoodBackfillProvider(RobinhoodConfig? cfg)
        // Opt-in only: unofficial API that requires an explicitly supplied access token.
        => CreateCredentialGatedBackfillProvider<RobinhoodHistoricalDataProvider>(
            EnabledWhenOptedIn(cfg?.Enabled),
            "ROBINHOOD_ACCESS_TOKEN",
            configuredValue: null,
            accessToken => new RobinhoodHistoricalDataProvider(
                accessToken: accessToken,
                priority: cfg!.Priority,
                log: _log));

    internal ISymbolSearchProvider? CreateSyntheticSearchProvider(SyntheticMarketDataConfig? cfg)
    {
        if (!EnabledWhenOptedIn(cfg?.Enabled))
            return null;

        return new SyntheticMarketDataClient(new NullMarketEventPublisher(), cfg);
    }

    internal ISymbolSearchProvider? CreateAlpacaSearchProvider(AlpacaBackfillConfig? cfg)
    {
        // Enabled by default unless config explicitly disables it (credential-based activation).
        if (!EnabledByDefault(cfg?.Enabled))
            return null;

        var credentials = CreateCredentialContext<AlpacaHistoricalDataProvider>(
            ("ALPACA_KEY_ID", FirstNonBlank(cfg?.KeyId, _config.Alpaca?.KeyId)),
            ("ALPACA_SECRET_KEY", FirstNonBlank(cfg?.SecretKey, _config.Alpaca?.SecretKey)));
        var keyId = credentials.Get("ALPACA_KEY_ID");
        var secretKey = credentials.Get("ALPACA_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(secretKey))
            return null;

        return new AlpacaSymbolSearchProvider(keyId, secretKey, httpClient: null, log: _log,
            useSandbox: SelectedAlpacaReferenceEnvironment(credentials));
    }

    internal ISymbolSearchProvider? CreateFinnhubSearchProvider(FinnhubBackfillConfig? cfg)
        => CreateCredentialGatedSearchProvider<FinnhubHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "FINNHUB_API_KEY",
            cfg?.ApiKey,
            apiKey => new FinnhubSymbolSearchProvider(apiKey, httpClient: null, log: _log));

    internal ISymbolSearchProvider? CreateTiingoSearchProvider(TiingoBackfillConfig? cfg)
        => CreateCredentialGatedSearchProvider<TiingoHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "TIINGO_API_TOKEN",
            cfg?.ApiToken,
            token => new TiingoSymbolSearchProvider(token, httpClient: null, log: _log));

    internal ISymbolSearchProvider? CreateAlphaVantageSearchProvider(AlphaVantageBackfillConfig? cfg)
        // Keep Alpha Vantage opt-in to avoid consuming the constrained free-tier quota implicitly.
        => CreateCredentialGatedSearchProvider<AlphaVantageHistoricalDataProvider>(
            EnabledWhenOptedIn(cfg?.Enabled),
            "ALPHA_VANTAGE_API_KEY",
            cfg?.ApiKey,
            apiKey => new AlphaVantageSymbolSearchProvider(apiKey, httpClient: null, log: _log, rateLimiterRegistry: _quotaRegistry,
                quotaConfig: _config.ProviderQuotas?.AlphaVantage,
                runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "alphavantage")));

    internal ISymbolSearchProvider? CreateTwelveDataSearchProvider()
        => CreateCredentialGatedSearchProvider<TwelveDataHistoricalDataProvider>(
            enabled: _config.Backfill?.Providers?.TwelveData?.Enabled ?? true,
            "TWELVEDATA_API_KEY",
            configuredValue: null,
            apiKey => new TwelveDataSymbolSearchProvider(apiKey, httpClient: null, log: _log, rateLimiterRegistry: _quotaRegistry,
                quotaConfig: _config.ProviderQuotas?.TwelveData,
                runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "twelvedata")));

    internal ISymbolSearchProvider? CreateNasdaqSearchProvider(NasdaqBackfillConfig? cfg)
        => CreateCredentialGatedSearchProvider<NasdaqDataLinkHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "NASDAQ_DATA_LINK_API_KEY",
            cfg?.ApiKey,
            apiKey => new NasdaqDataLinkSymbolSearchProvider(apiKey, httpClient: null, log: _log));

    internal ISymbolSearchProvider? CreatePolygonSearchProvider(PolygonBackfillConfig? cfg)
        // Enabled by default unless config explicitly disables it (credential-based activation).
        => CreateCredentialGatedSearchProvider<PolygonHistoricalDataProvider>(
            EnabledByDefault(cfg?.Enabled),
            "POLYGON_API_KEY",
            cfg?.ApiKey,
            apiKey => new PolygonSymbolSearchProvider(apiKey, httpClient: null, log: _log));

    /// <summary>
    /// Creates a composite backfill provider with automatic failover.
    /// </summary>
    public CompositeHistoricalDataProvider CreateCompositeBackfillProvider(
        IReadOnlyList<IHistoricalDataProvider> providers)
    {
        var enableSymbolResolution = _config.Backfill?.EnableSymbolResolution ?? true;

        return new CompositeHistoricalDataProvider(
            providers,
            enableSymbolResolution ? _symbolResolver : null,
            enableCrossValidation: _config.Backfill?.EnableCrossValidation ?? false,
            enableRateLimitRotation: _config.Backfill?.EnableRateLimitRotation ?? true,
            rateLimitRotationThreshold: _config.Backfill?.RateLimitRotationThreshold ?? 0.8,
            log: _log,
            validationProfiles: _config.Backfill?.ValidationProfiles,
            rateLimitHistory: _services?.GetService(typeof(IAtomicFileWriter)) is IAtomicFileWriter writer
                ? ProviderRateLimitHistory.ForDataRoot(_config.DataRoot, writer)
                : null,
            crossValidationPolicy: () => CrossProviderTolerancePolicy.FromConfig(_config));
    }

    /// <summary>
    /// A provider participates unless its configuration explicitly disables it.
    /// Absent configuration (<see langword="null"/>) is treated as enabled.
    /// </summary>
    private static bool EnabledByDefault(bool? configuredEnabled) => configuredEnabled != false;

    /// <summary>
    /// A provider participates only when its configuration explicitly enables it.
    /// Absent configuration (<see langword="null"/>) is treated as disabled (opt-in).
    /// </summary>
    private static bool EnabledWhenOptedIn(bool? configuredEnabled) => configuredEnabled == true;

    /// <summary>
    /// Shared template for the single-credential, credential-gated providers. Resolves one
    /// credential through the attribute-based <typeparamref name="TCredentialSource"/> context
    /// and invokes <paramref name="factory"/> only when the provider is <paramref name="enabled"/>
    /// and the credential resolves to a non-blank value. Returns <see langword="null"/> (provider
    /// omitted) when disabled or the credential is absent.
    /// </summary>
    /// <typeparam name="TCredentialSource">
    /// The provider type whose <c>[RequiresCredential]</c> attributes drive credential resolution.
    /// Symbol-search providers reuse their historical-provider counterpart's credential metadata.
    /// </typeparam>
    /// <typeparam name="TResult">The provider interface returned by <paramref name="factory"/>.</typeparam>
    private TResult? CreateCredentialGatedProvider<TCredentialSource, TResult>(
        bool enabled,
        string credentialName,
        string? configuredValue,
        Func<string, TResult> factory)
        where TResult : class
    {
        if (!enabled)
            return null;

        // Null-conditional guards against a custom/test-double resolver returning a null context.
        var credential = CreateCredentialContext<TCredentialSource>((credentialName, configuredValue))?.Get(credentialName);
        return string.IsNullOrWhiteSpace(credential) ? null : factory(credential);
    }

    internal IHistoricalDataProvider? CreateCredentialGatedBackfillProvider<TCredentialSource>(
        bool enabled,
        string credentialName,
        string? configuredValue,
        Func<string, IHistoricalDataProvider> factory)
    {
        if (!enabled)
            return null;

        var context = CreateCredentialContext<TCredentialSource>((credentialName, configuredValue));
        var credential = context?.Get(credentialName);
        return string.IsNullOrWhiteSpace(credential) ? null : ProviderRuntimeProvenance.Attach(factory(credential), context!);
    }

    internal ISymbolSearchProvider? CreateCredentialGatedSearchProvider<TCredentialSource>(
        bool enabled,
        string credentialName,
        string? configuredValue,
        Func<string, ISymbolSearchProvider> factory)
        => CreateCredentialGatedProvider<TCredentialSource, ISymbolSearchProvider>(
            enabled, credentialName, configuredValue, factory);

    internal ICredentialContext CreateCredentialContext<TProvider>(params (string Name, string? Value)[] configuredValues)
    {
        IReadOnlyDictionary<string, string?>? configuredLookup = null;
        if (configuredValues.Length > 0)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, value) in configuredValues)
            {
                values[name] = value;
            }

            configuredLookup = values;
        }

        return WithModuleCredentials(typeof(TProvider), _credentialResolver.CreateContext(typeof(TProvider), configuredLookup));
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}

internal sealed class NullMarketEventPublisher : Meridian.Domain.Events.IMarketEventPublisher
{
    public bool TryPublish(in Meridian.Domain.Events.MarketEvent evt) => true;
}


/// <summary>
/// Result of provider creation operation.
/// </summary>
public sealed class ProviderCreationResult
{
    public List<string> BackfillProviders { get; } = new();
    public List<string> SymbolSearchProviders { get; } = new();

    public int TotalProviders =>
        BackfillProviders.Count + SymbolSearchProviders.Count;

    public bool HasBackfillProviders => BackfillProviders.Count > 0;
    public bool HasSymbolSearchProviders => SymbolSearchProviders.Count > 0;
}

/// <summary>
/// Generic provider credential context factory used by runtime provider registration.
/// </summary>
public interface IProviderCredentialResolver
{
    /// <summary>
    /// Builds the credential context a provider is constructed with. Provider construction is
    /// synchronous (dependency-injection factories and adapter constructors cannot await), so
    /// this never awaits. A resolver backed by storage serves it from credentials an enclosing
    /// <see cref="PrepareAsync"/> read; with none prepared it has to wait for the read.
    /// </summary>
    ICredentialContext CreateContext(Type providerType, IReadOnlyDictionary<string, string?>? configuredValues = null);

    /// <summary>
    /// Asynchronously reads everything <see cref="CreateContext"/> will need, so the synchronous
    /// construction that follows does no storage I/O. Await this at an asynchronous entry point,
    /// then construct providers inside <see cref="IPreparedProviderCredentials.Activate"/>:
    /// <code>
    /// var prepared = await resolver.PrepareAsync(ct: ct);
    /// using (prepared.Activate())
    /// {
    ///     // synchronous provider construction
    /// }
    /// </code>
    /// The prepared credentials are a point-in-time read and are only valid for the
    /// construction that immediately follows; do not keep them.
    /// </summary>
    /// <param name="providerTypes">
    /// Provider types about to be constructed, or <see langword="null"/> for every provider the
    /// resolver manages.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<IPreparedProviderCredentials> PrepareAsync(
        IReadOnlyCollection<Type>? providerTypes = null,
        CancellationToken ct = default)
        => ValueTask.FromResult(PreparedProviderCredentials.None);
}

/// <summary>Credentials read ahead of a synchronous provider construction.</summary>
public interface IPreparedProviderCredentials
{
    /// <summary>
    /// Makes the prepared credentials visible to <see cref="IProviderCredentialResolver.CreateContext"/>
    /// on the current execution flow until the returned scope is disposed.
    /// </summary>
    IDisposable Activate();
}

/// <summary>Shared no-op for resolvers that need no storage read.</summary>
public static class PreparedProviderCredentials
{
    /// <summary>Nothing to prepare: <see cref="IPreparedProviderCredentials.Activate"/> does nothing.</summary>
    public static IPreparedProviderCredentials None { get; } = new NoPreparedCredentials();

    private sealed class NoPreparedCredentials : IPreparedProviderCredentials, IDisposable
    {
        public IDisposable Activate() => this;

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Credential resolver that reads from environment variables.
/// Follows the same pattern as ConfigurationService.
/// </summary>
public sealed class EnvironmentCredentialResolver : IProviderCredentialResolver
{
    public ICredentialContext CreateContext(Type providerType, IReadOnlyDictionary<string, string?>? configuredValues = null)
    {
        return AttributeCredentialResolver.ForType(providerType, credentialName =>
        {
            if (configuredValues is not null &&
                configuredValues.TryGetValue(credentialName, out var configuredValue))
            {
                return configuredValue;
            }

            return null;
        });
    }
}
