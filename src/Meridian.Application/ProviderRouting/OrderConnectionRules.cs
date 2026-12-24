using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>What the configured connections say about new orders through one order gateway.</summary>
public enum OrderConnectionState : byte
{
    /// <summary>No connection names the gateway's account; it runs on provider-wide credentials.</summary>
    NotConfigured = 0,
    Enabled = 1,
    /// <summary>Every connection that names the gateway's account is disabled or retired.</summary>
    Disabled = 2,
    /// <summary>The gateway does not say which account it reached, and every connection it could be is disabled or retired.</summary>
    DisabledAccountUnconfirmed = 3
}

/// <summary>
/// The single rule for whether a disabled connection stops new orders, shared by order admission and
/// the runtime report so the report cannot describe something else than what orders do.
/// </summary>
public static class OrderConnectionRules
{
    /// <param name="environment">The environment the gateway uses. Blank matches every connection.</param>
    /// <param name="matchAccount">Compares an external account id with the account the gateway is connected to.</param>
    public static OrderConnectionState Evaluate(ProviderConnectionsConfig? section, string providerFamilyId,
        string? environment, Func<string, ProviderRuntimeAccountMatch> matchAccount)
    {
        ArgumentNullException.ThrowIfNull(matchAccount);
        var family = ProviderCredentialCatalog.NormalizeProviderId(providerFamilyId);
        var stopped = OrderConnectionState.NotConfigured;
        foreach (var connection in (section?.Connections ?? []).Concat(section?.RetiredConnections ?? []))
        {
            if (connection.ConnectionType is not ProviderConnectionType.Brokerage
                || !string.Equals(ProviderCredentialCatalog.NormalizeProviderId(connection.ProviderFamilyId), family, StringComparison.OrdinalIgnoreCase)
                || !EnvironmentsAgree(environment, connection.CredentialEnvironment))
                continue;
            // A connection that names no account cannot be tied to the gateway, so it neither allows nor stops orders.
            var matches = AccountsOf(connection).Select(matchAccount)
                .Where(static match => match is not ProviderRuntimeAccountMatch.Different).ToArray();
            if (matches.Length == 0)
                continue;
            if (connection is { Enabled: true, IsRetired: false })
                return OrderConnectionState.Enabled;
            stopped = matches.Contains(ProviderRuntimeAccountMatch.Same)
                ? OrderConnectionState.Disabled : OrderConnectionState.DisabledAccountUnconfirmed;
        }

        return stopped;
    }

    /// <summary>
    /// Every account the connection's login reaches. An account turned off in the list still counts:
    /// that setting stops its sync, and only the whole connection stops or allows orders.
    /// </summary>
    internal static IEnumerable<string> AccountsOf(ProviderConnectionConfig connection)
        => ProviderConnectionAccounts.Of(connection).Select(static account => account.ExternalAccountId)
            .Append(connection.ExternalAccountId).OfType<string>()
            .Where(static account => !string.IsNullOrWhiteSpace(account)).Distinct(StringComparer.Ordinal);

    internal static bool EnvironmentsAgree(string? running, string? configured)
        => string.IsNullOrWhiteSpace(running) || string.IsNullOrWhiteSpace(configured)
            || string.Equals(running.Trim(), configured.Trim(), StringComparison.OrdinalIgnoreCase);
}
