using Meridian.Application.ProviderRouting;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian;

/// <summary>
/// Reads which brokerage adapters this host is running for a provider family. It reads properties of
/// the instances the host already uses for sync and orders; it never connects one, and it does not
/// construct a gateway the host has not selected.
/// </summary>
internal sealed class HostedProviderRuntimeBindingSource(
    IServiceProvider services,
    ILogger<HostedProviderRuntimeBindingSource> logger) : IProviderRuntimeBindingSource
{
    public ProviderBrokerageRuntimeFacts? ReadBrokerage(string providerFamilyId, string? externalAccountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerFamilyId);
        try
        {
            var family = ProviderIdentity.NormalizeId(providerFamilyId);
            // Sync keeps the first adapter registered for a provider and reads the portfolio adapter first.
            object? sync = services.GetServices<IBrokeragePortfolioSync>().FirstOrDefault(adapter => IsFamily(adapter.ProviderId, family));
            sync ??= services.GetServices<IBrokerageActivitySync>().FirstOrDefault(adapter => IsFamily(adapter.ProviderId, family));

            var perConnection = services.GetService<IConnectionBrokerageSyncSource>()?.Supports(family) == true;
            var (route, gatewayId, registered, gateway) = ReadOrderGateway(family);
            return new ProviderBrokerageRuntimeFacts(
                SyncAdapterRegistered: sync is not null || perConnection,
                SyncEnvironment: (sync as IBrokerageSyncEnvironment)?.SyncEnvironment,
                SyncAccount: ConfiguredOrderConnectionAuthority.MatchAccount(sync, externalAccountId),
                OrderRoute: route,
                OrderGatewayId: gatewayId,
                OrderGatewayRegistered: registered,
                OrderEnvironment: (gateway as IBrokerageSyncEnvironment)?.SyncEnvironment,
                OrderAccount: ConfiguredOrderConnectionAuthority.MatchAccount(gateway, externalAccountId))
            {
                SyncOpensPerConnection = perConnection
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An adapter that cannot be constructed must not take the configuration report down.
            logger.LogWarning(ex, "Running brokerage adapters could not be read for provider {ProviderId}", providerFamilyId);
            return null;
        }
    }

    private (ProviderRuntimeOrderRoute Route, string? GatewayId, bool Registered, object? Gateway) ReadOrderGateway(string family)
    {
        var configuration = services.GetService<BrokerageConfiguration>();
        if (configuration is null)
            return (ProviderRuntimeOrderRoute.NotComposed, null, false, null);
        // The choice AddBrokerageExecution makes between the paper simulator and a broker gateway.
        if (!configuration.LiveExecutionEnabled
            || BrokerageOrderPlacementGate.ResolveExecutionMode(configuration) == ExecutionMode.Paper)
            return (ProviderRuntimeOrderRoute.PaperSimulator, null, false, null);

        var gatewayId = configuration.Gateway;
        var registered = services.GetService<IServiceProviderIsKeyedService>()
            ?.IsKeyedService(typeof(IBrokerageGateway), gatewayId) == true;
        var gateway = registered && IsFamily(gatewayId, family)
            ? services.GetKeyedService<IBrokerageGateway>(gatewayId)
            : null;
        return (ProviderRuntimeOrderRoute.BrokerGateway, gatewayId, registered, gateway);
    }

    private static bool IsFamily(string providerId, string family)
        => string.Equals(ProviderIdentity.NormalizeId(providerId), family, StringComparison.OrdinalIgnoreCase);
}
