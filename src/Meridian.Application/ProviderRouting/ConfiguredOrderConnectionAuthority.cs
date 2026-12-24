using Meridian.Application.UI;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Stops new broker orders once the saved connection that decides them for the gateway's account is
/// disabled or retired. A gateway no connection names keeps running on provider-wide credentials.
/// </summary>
public sealed class ConfiguredOrderConnectionAuthority(
    ConfigStore store,
    ILogger<ConfiguredOrderConnectionAuthority> logger) : IOrderConnectionAuthority
{
    public const string DisabledCode = "ORDER_CONNECTION_DISABLED";
    public const string UnreadableCode = "ORDER_CONNECTION_UNREADABLE";

    public OrderConnectionRefusal? EvaluateNewOrder(IBrokerageGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        try
        {
            // Connections of every tenant count, so the reasons must not send the reader to one they cannot see.
            // A missing file must not read as "no connections", which would let every order through.
            return OrderConnectionRules.Evaluate(store.LoadRequired().ProviderConnections, gateway.GatewayId,
                    (gateway as IBrokerageSyncEnvironment)?.SyncEnvironment, account => MatchAccount(gateway, account)) switch
            {
                OrderConnectionState.Disabled => new(DisabledCode,
                    $"New orders are stopped: a {gateway.BrokerDisplayName} connection that decides orders for this account is disabled or retired. It may belong to another organization on this host and not appear in your list. Working orders can still be cancelled. To trade again, enable it, or add an enabled brokerage connection in Paper or Live mode for the account."),
                OrderConnectionState.DisabledAccountUnconfirmed => new(DisabledCode,
                    $"New orders are stopped: a {gateway.BrokerDisplayName} connection this gateway could be using is disabled or retired, and the gateway does not say which account it reached. That connection may belong to another organization on this host and not appear in your list. Working orders can still be cancelled."),
                _ => null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only a session the broker verified as paper may continue without knowing the settings.
            var verifiedPaper = gateway is IBrokerageConnectionState { IsVerifiedPaperSession: true };
            logger.LogWarning(ex, "Connection settings for order gateway {GatewayId} could not be read; new orders allowed: {Allowed}",
                gateway.GatewayId, verifiedPaper);
            return verifiedPaper ? null : new(UnreadableCode,
                "New orders are stopped: Meridian could not read the connection settings, so it cannot tell whether this connection is enabled. Working orders can still be cancelled.");
        }
    }

    /// <summary>Compares an external account id with the account a running brokerage adapter reached.</summary>
    public static ProviderRuntimeAccountMatch MatchAccount(object? adapter, string? externalAccountId)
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
}
