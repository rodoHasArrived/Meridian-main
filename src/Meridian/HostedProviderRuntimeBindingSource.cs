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

            var (route, gatewayId, registered, gateway) = ReadOrderGateway(family);
            return new ProviderBrokerageRuntimeFacts(
                SyncAdapterRegistered: sync is not null,
                SyncEnvironment: (sync as IBrokerageSyncEnvironment)?.SyncEnvironment,
                SyncAccount: Match(sync, externalAccountId),
                OrderRoute: route,
                OrderGatewayId: gatewayId,
                OrderGatewayRegistered: registered,
                OrderEnvironment: (gateway as IBrokerageSyncEnvironment)?.SyncEnvironment,
                OrderAccount: Match(gateway, externalAccountId))
            {
                SyncOpensPerConnection = services.GetService<IConnectionBrokerageSyncSource>()?.Supports(family) == true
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

    private static ProviderRuntimeAccountMatch Match(object? adapter, string? externalAccountId)
    {
        if (string.IsNullOrWhiteSpace(externalAccountId)
            || adapter is not IBrokerageConnectionState { ScopeIdentity: not null, VerifiedDispatchAccountId: { Length: > 0 } connected })
            return ProviderRuntimeAccountMatch.Unknown;
        var requested = externalAccountId.Trim();
        // A broker may give one account two names; only the adapter knows them both.
        return string.Equals(connected, requested, StringComparison.OrdinalIgnoreCase)
            || (adapter as IBrokerageAccountIdentity)?.IdentifiesConnectedAccount(requested) == true
                ? ProviderRuntimeAccountMatch.Same
                : ProviderRuntimeAccountMatch.Different;
    }

    private static bool IsFamily(string providerId, string family)
        => string.Equals(ProviderIdentity.NormalizeId(providerId), family, StringComparison.OrdinalIgnoreCase);
}
