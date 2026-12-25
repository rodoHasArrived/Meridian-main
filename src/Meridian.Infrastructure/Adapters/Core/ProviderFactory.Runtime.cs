using Meridian.Core.IO;
using Meridian.Core.Config;
using Meridian.Core.Monitoring;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.TwelveData;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.NYSE;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Adapters.Synthetic;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace Meridian.Infrastructure.Adapters.Core;

public sealed partial class ProviderFactory
{
    private readonly IServiceProvider? _services;
    private readonly IReadOnlyDictionary<string, ProviderModuleContext>? _moduleContexts;

    internal AppConfig Config => _config;
    internal Serilog.ILogger Log => _log;

    internal object CreateAdapter(Type implementation)
        => ActivatorUtilities.CreateInstance(Services, implementation);

    internal T CreateAdapter<T>() where T : class => (T)CreateAdapter(typeof(T));

    internal ICorporateActionProvider CreateCorporateActionProvider<TProvider, TCredentialSource>(
        params (string Name, string? Value)[] configuredValues) where TProvider : class, ICorporateActionProvider
    {
        var credentials = CreateCredentialContext<TCredentialSource>(configuredValues);
        var configuration = new ConfigurationBuilder()
            .AddConfiguration(Services.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(configuredValues.Select(value =>
                new KeyValuePair<string, string?>(value.Name, credentials.Get(value.Name))))
            .Build();
        // These adapters share the typed account declaration with factory-created history and
        // search, even when a caller supplied an AppConfig separately from host IConfiguration.
        if (typeof(TProvider) == typeof(TwelveDataCorporateActionProvider))
            return ActivatorUtilities.CreateInstance<TProvider>(Services, configuration, credentials,
                _config.ProviderQuotas?.TwelveData ?? new TwelveDataQuotaConfig(),
                BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "twelvedata"));
        if (typeof(TProvider) == typeof(AlphaVantageCorporateActionProvider))
            return ActivatorUtilities.CreateInstance<TProvider>(Services, configuration, credentials,
                _config.ProviderQuotas?.AlphaVantage ?? new AlphaVantageQuotaConfig(),
                BackfillProviderRuntimeOptions.FromConfig(_config.Backfill?.Providers, "alphavantage"));
        return ActivatorUtilities.CreateInstance<TProvider>(Services, configuration, credentials);
    }

    private IServiceProvider Services => _services ?? throw new InvalidOperationException(
        "This capability requires the application service provider. Use AddProviderServices during composition.");

    private ICredentialContext WithModuleCredentials(Type implementation, ICredentialContext fallback)
    {
        if (fallback.IsAuthoritative)
            return fallback;

        var id = implementation.GetDataSourceMetadata()?.Id;
        return id is not null && _moduleContexts?.TryGetValue(ProviderIdentity.NormalizeId(id), out var context) == true
            && (context.CredentialsAreAuthoritative || context.Credentials.Count > 0)
            ? new ModuleCredentialContext(context)
            : fallback;
    }

    private sealed class ModuleCredentialContext(ProviderModuleContext module) : ICredentialContext
    {
        public bool IsAuthoritative => true;
        public string? CredentialEnvironment => module.GetSetting("environment") ?? module.GetSetting("tradingEnvironment");

        public string? Get(string name)
        {
            var key = name switch
            {
                _ when name.EndsWith("_KEY_ID", StringComparison.Ordinal) => "keyId",
                _ when name.EndsWith("_SECRET_KEY", StringComparison.Ordinal) => "secretKey",
                _ when name.EndsWith("_API_KEY", StringComparison.Ordinal) => "apiKey",
                _ when name.EndsWith("_API_TOKEN", StringComparison.Ordinal) => "apiToken",
                _ when name.EndsWith("_ACCESS_TOKEN", StringComparison.Ordinal) => "accessToken",
                _ => name
            };
            if ((module.Credentials.TryGetValue(name, out var value) || module.Credentials.TryGetValue(key, out value)) &&
                !string.IsNullOrWhiteSpace(value))
                return value;
            return null;
        }

        public bool IsConfigured(string name) => !string.IsNullOrWhiteSpace(Get(name));
    }

    internal bool IsFamilyEnabled(string providerId)
    {
        var settings = _config.ProviderModules?.Modules?
            .Where(pair => ProviderIdentity.EqualsId(pair.Key, providerId))
            .Select(static pair => pair.Value)
            .SingleOrDefault();
        return settings?.Enabled != false;
    }

    internal bool IsCapabilityEnabled(ProviderCapabilityRegistration registration)
        => IsFamilyEnabled(registration.ProviderId) && registration.IsEnabled(this);

    internal bool HasRobinhoodOptionsCredentials =>
        _config.Backfill?.Providers?.Robinhood?.Enabled == true &&
        !string.IsNullOrWhiteSpace(GetRobinhoodAccessToken());

    private string GetRobinhoodAccessToken()
        => CreateCredentialContext<RobinhoodHistoricalDataProvider>().Get("ROBINHOOD_ACCESS_TOKEN") ?? string.Empty;

    // One setting for every streaming provider; without it a lost connection is retried without a limit.
    private int StreamingMaxReconnectAttempts
        => _config.DataSources?.MaxReconnectAttempts ?? ProviderConnectionSupervisor.UnlimitedReconnectAttempts;

    internal IMarketDataClient CreateIbStreamingClient() => new IBMarketDataClient(
        Services.GetRequiredService<IMarketEventPublisher>(),
        Services.GetRequiredService<TradeDataCollector>(),
        Services.GetRequiredService<MarketDepthCollector>(),
        Services.GetService<QuoteCollector>(),
        Services.GetService<OptionDataCollector>(),
        _config.IB ?? new IBOptions(),
        StreamingMaxReconnectAttempts);

    internal IMarketDataClient CreateAlpacaStreamingClient() => new AlpacaMarketDataClient(
        Services.GetRequiredService<TradeDataCollector>(),
        Services.GetRequiredService<QuoteCollector>(),
        ResolveAlpacaOptions(), ProviderValidationProfile.Resolve(_config.Backfill, "alpaca"),
        StreamingMaxReconnectAttempts);

    private AlpacaOptions ResolveAlpacaOptions() => ResolveAlpacaOptions(out _);

    private AlpacaOptions ResolveAlpacaOptions(out ICredentialContext credentials)
    {
        credentials = CreateCredentialContext<AlpacaMarketDataClient>(
            ("ALPACA_KEY_ID", FirstNonBlank(_config.Alpaca?.KeyId, _config.Backfill?.Providers?.Alpaca?.KeyId)),
            ("ALPACA_SECRET_KEY", FirstNonBlank(_config.Alpaca?.SecretKey, _config.Backfill?.Providers?.Alpaca?.SecretKey)));
        return ApplyAlpacaModuleSettings(_config.Alpaca ?? new AlpacaOptions()) with
        {
            KeyId = credentials.Get("ALPACA_KEY_ID") ?? string.Empty,
            SecretKey = credentials.Get("ALPACA_SECRET_KEY") ?? string.Empty
        };
    }

    private AlpacaOptions ApplyAlpacaModuleSettings(AlpacaOptions options)
    {
        if (_moduleContexts is null || !_moduleContexts.TryGetValue("alpaca", out var context))
            return options;
        return options with
        {
            Feed = context.GetSetting("feed") ?? options.Feed,
            OptionsFeed = context.GetSetting("optionsFeed") ?? options.OptionsFeed,
            OptionsUnderlyingFeed = context.GetSetting("optionsUnderlyingFeed") ?? options.OptionsUnderlyingFeed,
            UseSandbox = bool.TryParse(context.GetSetting("useSandbox"), out var sandbox) ? sandbox : options.UseSandbox,
            SubscribeQuotes = bool.TryParse(context.GetSetting("subscribeQuotes"), out var quotes) ? quotes : options.SubscribeQuotes
        };
    }

    internal IMarketDataClient CreatePolygonStreamingClient()
    {
        var credentials = CreateCredentialContext<PolygonMarketDataClient>(
            ("POLYGON_API_KEY", FirstNonBlank(_config.Polygon?.ApiKey, _config.Backfill?.Providers?.Polygon?.ApiKey)));
        return new PolygonMarketDataClient(
            Services.GetRequiredService<IMarketEventPublisher>(),
            Services.GetRequiredService<TradeDataCollector>(),
            Services.GetRequiredService<QuoteCollector>(),
            options: (_config.Polygon ?? new PolygonOptions()) with { ApiKey = credentials.Get("POLYGON_API_KEY") ?? string.Empty },
            reconnectionMetrics: Services.GetService<IReconnectionMetrics>(),
            validationProfile: ProviderValidationProfile.Resolve(_config.Backfill, "polygon"),
            maxReconnectAttempts: StreamingMaxReconnectAttempts);
    }

    internal IMarketDataClient CreateNyseStreamingClient()
    {
        NyseCredentialAccessPolicy.EnsureAccessAllowed(Services);
        var options = Services.GetService<NYSEOptions>() ?? new NYSEOptions();
        // A limit in the NYSE section is the more specific one.
        if (options.MaxReconnectAttempts == ProviderConnectionSupervisor.UnlimitedReconnectAttempts)
            options = options with { MaxReconnectAttempts = StreamingMaxReconnectAttempts };
        return new NyseMarketDataClient(
            Services.GetRequiredService<TradeDataCollector>(),
            Services.GetRequiredService<MarketDepthCollector>(),
            Services.GetRequiredService<QuoteCollector>(),
            Services.GetRequiredService<IHttpClientFactory>(),
            options);
    }

    internal IMarketDataClient CreateRobinhoodStreamingClient() => new RobinhoodMarketDataClient(
        Services.GetRequiredService<IHttpClientFactory>(),
        Services.GetRequiredService<QuoteCollector>(),
        Services.GetRequiredService<ILogger<RobinhoodMarketDataClient>>(), GetRobinhoodAccessToken(),
        ProviderValidationProfile.Resolve(_config.Backfill, "robinhood"),
        StreamingMaxReconnectAttempts);

    internal IMarketDataClient CreateSyntheticStreamingClient() => new SyntheticMarketDataClient(
        Services.GetRequiredService<IMarketEventPublisher>(), _config.Synthetic);

    internal ISymbolSearchProvider? CreateRobinhoodSearchProvider()
        => _config.Backfill?.Providers?.Robinhood?.Enabled == true
            ? new RobinhoodSymbolSearchProvider(log: _log)
            : null;

    internal IOptionsChainProvider CreateAlpacaOptionsProvider()
    {
        var options = ResolveAlpacaOptions(out var context);
        return ProviderRuntimeProvenance.Attach(new AlpacaOptionsChainProvider(Services.GetRequiredService<IHttpClientFactory>(),
            options.KeyId, options.SecretKey, log: _log,
            useSandbox: SelectedAlpacaReferenceEnvironment(context), options: options,
            securityMaster: Services.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
            timeProvider: Services.GetService<TimeProvider>()), context);
    }

    /// <summary>
    /// The trading environment of the selected Alpaca credentials for order routing: the stored
    /// or module record's own environment when it has one, otherwise the canonical environment
    /// contract.
    /// </summary>
    internal static string ResolveAlpacaTradingEnvironment(ICredentialContext context, AlpacaOptions? options = null)
        => context.CredentialEnvironment is { } selectedEnvironment
            ? AlpacaCredentialEnvironment.NormalizeTradingEnvironment(selectedEnvironment)
            : AlpacaCredentialEnvironment.Resolve(options).Environment;

    /// <summary>
    /// The paper/live choice a selected credential record makes for Trading API reference
    /// lookups (assets, option contracts), or <see langword="null"/> when the record names no
    /// environment. A key pair authenticates only against its own environment's host, so a
    /// record's choice is followed exactly; without one the adapter keeps the live host these
    /// lookups always used unless the environment variable or a paper key says otherwise.
    /// <c>Alpaca:UseSandbox</c> is deliberately not consulted: it selects the market-data
    /// sandbox, not the trading environment.
    /// </summary>
    internal static bool? SelectedAlpacaReferenceEnvironment(ICredentialContext context)
        => context.CredentialEnvironment is { } selectedEnvironment
            ? AlpacaCredentialEnvironment.NormalizeTradingEnvironment(selectedEnvironment) != AlpacaCredentialEnvironment.LiveEnvironment
            : null;

    internal IOptionsChainProvider CreatePolygonOptionsProvider()
    {
        var credentials = CreateCredentialContext<PolygonMarketDataClient>(
            ("POLYGON_API_KEY", FirstNonBlank(_config.Polygon?.ApiKey, _config.Backfill?.Providers?.Polygon?.ApiKey)));
        return ProviderRuntimeProvenance.Attach(new PolygonOptionsChainProvider(Services.GetRequiredService<IHttpClientFactory>(),
            credentials.Get("POLYGON_API_KEY") ?? string.Empty, log: _log,
            securityMaster: Services.GetService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>()), credentials);
    }

    internal IOptionsChainProvider CreateRobinhoodOptionsProvider()
    {
        var credentials = CreateCredentialContext<RobinhoodHistoricalDataProvider>();
        return ProviderRuntimeProvenance.Attach(new RobinhoodOptionsChainProvider(
            Services.GetRequiredService<IHttpClientFactory>(),
            Services.GetRequiredService<ILogger<RobinhoodOptionsChainProvider>>(), credentials.Get("ROBINHOOD_ACCESS_TOKEN") ?? string.Empty), credentials);
    }

    internal IBrokerageGateway CreateIbBrokerageGateway() => new IBBrokerageGateway(
        _config.IB ?? new IBOptions(), Services.GetRequiredService<ILogger<IBBrokerageGateway>>());

    internal IBrokerageGateway CreateAlpacaBrokerageGateway()
    {
        var options = ResolveAlpacaOptions(out var context);
        // Keep the selected credentials fixed across REST requests and WebSocket reconnects.
        // The legacy direct-construction path may still resolve environment credentials itself.
        var environment = ResolveAlpacaTradingEnvironment(context, options);
        var credentials = new AlpacaCredentialSnapshot(options.KeyId, options.SecretKey, environment,
            UseSandbox: environment != AlpacaCredentialEnvironment.LiveEnvironment);
        var stream = new AlpacaTradeUpdatesClient(options, Services.GetRequiredService<ILogger<AlpacaTradeUpdatesClient>>(),
            Services.GetRequiredService<IAtomicFileWriter>(), credentials: credentials);
        return new AlpacaBrokerageGateway(Services.GetRequiredService<IHttpClientFactory>(), options,
            Services.GetRequiredService<ILogger<AlpacaBrokerageGateway>>(), stream, credentials);
    }

    internal IBrokerageGateway CreateRobinhoodBrokerageGateway() => new RobinhoodBrokerageGateway(
        Services.GetRequiredService<IHttpClientFactory>(),
        Services.GetRequiredService<ILogger<RobinhoodBrokerageGateway>>(), GetRobinhoodAccessToken());
}
