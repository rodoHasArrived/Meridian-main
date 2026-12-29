using Meridian.Storage.Archival;
using Meridian.Application.Composition;
using Meridian.Core.IO;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.Robinhood;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Meridian.ProviderSdk;

namespace Meridian;

/// <summary>
/// Registers the live brokerage gateways that the hosted app can route to at runtime.
/// </summary>
internal static class HostedBrokerageGatewayServiceCollectionExtensions
{
    internal static IServiceCollection AddHostedBrokerageGateways(this IServiceCollection services)
    {
        services.TryAddSingleton<IAtomicFileWriter, AtomicFileWriterAdapter>();
        services.TryAddSingleton<AlpacaTradeUpdatesClient>(sp =>
        {
            var options = sp.GetService<Meridian.Core.Config.AlpacaOptions>()
                ?? new Meridian.Core.Config.AlpacaOptions();
            var logger = sp.GetRequiredService<ILogger<AlpacaTradeUpdatesClient>>();
            return new AlpacaTradeUpdatesClient(options, logger, sp.GetRequiredService<IAtomicFileWriter>());
        });
        services.TryAddSingleton<AlpacaBrokerageGateway>(sp =>
        {
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var options = sp.GetService<Meridian.Core.Config.AlpacaOptions>()
                ?? new Meridian.Core.Config.AlpacaOptions();
            var logger = sp.GetRequiredService<ILogger<AlpacaBrokerageGateway>>();
            var tradeUpdates = sp.GetRequiredService<AlpacaTradeUpdatesClient>();
            return new AlpacaBrokerageGateway(httpClientFactory, options, logger, tradeUpdates);
        });
        services.AddBrokerageGateway("alpaca", sp => sp.GetRequiredService<AlpacaBrokerageGateway>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageAccountCatalog, AlpacaBrokerageSyncAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokeragePortfolioSync, AlpacaBrokerageSyncAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageActivitySync, AlpacaBrokerageSyncAdapter>());

        services.TryAddSingleton<IBBrokerageGateway>(sp =>
        {
            var options = sp.GetService<Meridian.Core.Config.IBOptions>()
                ?? new Meridian.Core.Config.IBOptions();
            var logger = sp.GetRequiredService<ILogger<IBBrokerageGateway>>();
            return new IBBrokerageGateway(options, logger);
        });
#if IBAPI
        // Only an official-vendor build wires a transport; non-vendor builds remain fail-closed.
        services.TryAddSingleton<EnhancedIBConnectionManager>(sp =>
            sp.GetRequiredService<Meridian.Infrastructure.Adapters.Core.ProviderFactory>().CreateIbDataServicesConnection());
        services.TryAddSingleton<IBDataServices>(sp => new IBDataServices(
            sp.GetRequiredService<EnhancedIBConnectionManager>(),
            new IBDurableResultProjector(sp.GetRequiredService<IBDurableResultStore>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderDataReadService>(sp => sp.GetRequiredService<IBDataServices>()));
#endif
        services.AddBrokerageGateway("ib", sp => sp.GetRequiredService<IBBrokerageGateway>());
        services.AddBrokerageGateway("ibkr", sp => sp.GetRequiredService<IBBrokerageGateway>());
        services.TryAddSingleton<IBBrokerageSyncAdapter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageAccountCatalog, IBBrokerageSyncAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokeragePortfolioSync, IBBrokerageSyncAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageActivitySync, IBBrokerageSyncAdapter>());

        services.TryAddSingleton<Meridian.Application.ProviderRouting.IProviderRuntimeBindingSource, HostedProviderRuntimeBindingSource>();
        // Request URLs can contain account identifiers. Do not log them or forward credentials on a redirect.
        foreach (var client in new[] { HostedConnectionBrokerageSyncSource.RemoteClient, HostedConnectionBrokerageSyncSource.GatewayClient })
        {
            services.AddHttpClient(client, http =>
            {
                http.Timeout = TimeSpan.FromSeconds(20);
                http.MaxResponseContentBufferSize = 8 * 1024 * 1024;
            }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                // .NET HTTP activities include url.full, even without factory loggers.
                // These paths contain private account identifiers. Suppress spans and propagation.
                ActivityHeadersPropagator = null,
                UseProxy = client != HostedConnectionBrokerageSyncSource.GatewayClient,
                AutomaticDecompression = System.Net.DecompressionMethods.All
            });
        }

        services.TryAddSingleton<Meridian.Application.ProviderRouting.IConnectionBrokerageSyncSource, HostedConnectionBrokerageSyncSource>();

        RegisterOptionalStockSharpGateway(services);

        var configuration = CompositionConfiguration.Resolve(services);
        services.TryAddSingleton<RobinhoodBrokerageGateway>(sp =>
        {
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var logger = sp.GetRequiredService<ILogger<RobinhoodBrokerageGateway>>();
            var authority = sp.GetService<CompositionConfiguration>() ?? configuration;
            return new RobinhoodBrokerageGateway(
                httpClientFactory,
                logger,
                pollOptions: RobinhoodOrderPollOptions.FromConfiguration(name => authority[name]),
                timeProvider: sp.GetService<TimeProvider>());
        });
        services.AddBrokerageGateway("robinhood", sp => sp.GetRequiredService<RobinhoodBrokerageGateway>());
        services.TryAddSingleton(sp =>
        {
            var authority = sp.GetService<CompositionConfiguration>() ?? configuration;
            return RobinhoodReadOnlyBrokerageOptions.FromConfiguration(name => authority[name]);
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageAccountCatalog, RobinhoodReadOnlyBrokerageSyncAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokeragePortfolioSync, RobinhoodReadOnlyBrokerageSyncAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerageActivitySync, RobinhoodReadOnlyBrokerageSyncAdapter>());

        return services;
    }

    private static void RegisterOptionalStockSharpGateway(IServiceCollection services)
    {
        const string stockSharpGatewayTypeName = "Meridian.Infrastructure.Adapters.StockSharp.StockSharpBrokerageGateway, Meridian.Infrastructure";
        var gatewayType = Type.GetType(stockSharpGatewayTypeName, throwOnError: false);
        RegisterOptionalStockSharpGateway(services, gatewayType);
    }

    internal static void RegisterOptionalStockSharpGateway(IServiceCollection services, Type? gatewayType)
    {
        if (gatewayType is null || !typeof(IBrokerageGateway).IsAssignableFrom(gatewayType))
        {
            return;
        }

        services.TryAddSingleton(gatewayType);
        services.AddBrokerageGateway("stocksharp", sp => (IBrokerageGateway)sp.GetRequiredService(gatewayType));
        // No account catalog, portfolio or activity sync is registered: the StockSharp gateway has
        // none. A placeholder adapter used to advertise all three while returning no accounts and
        // throwing NotSupportedException, so the runtime surface reported sync it could not do.
    }

    internal sealed class AlpacaBrokerageSyncAdapter(AlpacaBrokerageGateway gateway) :
        IBrokerageAccountCatalog,
        IBrokeragePortfolioSync,
        IBrokerageActivitySync, IBrokerageSyncEnvironment, IBrokerageConnectionState, IBrokerageAccountIdentity
    {
        public string SyncEnvironment => ((IBrokerageSyncEnvironment)_portfolioSync).SyncEnvironment;

        // Lets a reader see which account the shared gateway reached without reaching the gateway itself.
        public long ConnectionGeneration => gateway.ConnectionGeneration;
        public bool IsExecutionStreamHealthy => gateway.IsExecutionStreamHealthy;
        public string? ScopeIdentity => gateway.ScopeIdentity;
        public bool IsVerifiedPaperSession => ((IBrokerageConnectionState)gateway).IsVerifiedPaperSession;
        public string? VerifiedDispatchAccountId => gateway.VerifiedDispatchAccountId;
        public bool IdentifiesConnectedAccount(string externalAccountId) => gateway.IdentifiesConnectedAccount(externalAccountId);

        private readonly IBrokerageAccountCatalog _accountCatalog = gateway;
        private readonly IBrokeragePortfolioSync _portfolioSync = gateway;
        private readonly IBrokerageActivitySync _activitySync = gateway;

        public string ProviderId => _accountCatalog.ProviderId;

        public string ProviderDisplayName => _accountCatalog.ProviderDisplayName;

        Task<IReadOnlyList<BrokerageExternalAccountDto>> IBrokerageAccountCatalog.GetAccountsAsync(
            CancellationToken ct)
            => _accountCatalog.GetAccountsAsync(ct);

        Task<BrokeragePortfolioSnapshotDto> IBrokeragePortfolioSync.GetPortfolioSnapshotAsync(
            string externalAccountId,
            CancellationToken ct)
            => _portfolioSync.GetPortfolioSnapshotAsync(externalAccountId, ct);

        Task<BrokerageActivitySnapshotDto> IBrokerageActivitySync.GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since,
            CancellationToken ct)
            => _activitySync.GetActivitySnapshotAsync(externalAccountId, since, ct);

        Task<BrokerageActivitySnapshotDto> IBrokerageActivitySync.GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since,
            DateTimeOffset? untilExclusive,
            CancellationToken ct)
            => _activitySync.GetActivitySnapshotAsync(externalAccountId, since, untilExclusive, ct);
    }

    private sealed class IBBrokerageSyncAdapter(IBBrokerageGateway gateway) :
        IBrokerageAccountCatalog,
        IBrokeragePortfolioSync,
        IBrokerageActivitySync, IBrokerageSyncEnvironment, IBrokerageConnectionState
    {
        public string SyncEnvironment => ((IBrokerageSyncEnvironment)_portfolioSync).SyncEnvironment;

        // Lets a reader see which account the shared gateway reached without reaching the gateway itself.
        public long ConnectionGeneration => gateway.ConnectionGeneration;
        public bool IsExecutionStreamHealthy => gateway.IsExecutionStreamHealthy;
        public string? ScopeIdentity => gateway.ScopeIdentity;
        public bool IsVerifiedPaperSession => ((IBrokerageConnectionState)gateway).IsVerifiedPaperSession;
        public string? VerifiedDispatchAccountId => gateway.VerifiedDispatchAccountId;

        private readonly IBrokerageAccountCatalog _accountCatalog = gateway;
        private readonly IBrokeragePortfolioSync _portfolioSync = gateway;
        private readonly IBrokerageActivitySync _activitySync = gateway;

        public string ProviderId => _accountCatalog.ProviderId;

        public string ProviderDisplayName => _accountCatalog.ProviderDisplayName;

        Task<IReadOnlyList<BrokerageExternalAccountDto>> IBrokerageAccountCatalog.GetAccountsAsync(
            CancellationToken ct)
            => _accountCatalog.GetAccountsAsync(ct);

        Task<BrokeragePortfolioSnapshotDto> IBrokeragePortfolioSync.GetPortfolioSnapshotAsync(
            string externalAccountId,
            CancellationToken ct)
            => _portfolioSync.GetPortfolioSnapshotAsync(externalAccountId, ct);

        Task<BrokerageActivitySnapshotDto> IBrokerageActivitySync.GetActivitySnapshotAsync(
            string externalAccountId,
            DateTimeOffset? since,
            CancellationToken ct)
            => _activitySync.GetActivitySnapshotAsync(externalAccountId, since, ct);
    }
}
