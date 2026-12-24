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
        // A connection that names no account cannot be tied to the gateway, so it neither allows nor stops orders.
        var candidates = (section?.Connections ?? []).Concat(section?.RetiredConnections ?? [])
            .Where(connection => string.Equals(ProviderCredentialCatalog.NormalizeProviderId(connection.ProviderFamilyId), family, StringComparison.OrdinalIgnoreCase)
                && EnvironmentsAgree(environment, connection.CredentialEnvironment))
            .Select(connection => (Connection: connection, Matches: AccountsOf(connection).Select(matchAccount)
                .Where(static match => match is not ProviderRuntimeAccountMatch.Different).ToArray()))
            .Where(static candidate => candidate.Matches.Length > 0).ToArray();
        if (candidates.Length == 0)
            return OrderConnectionState.NotConfigured;

        // The type is only a label that defaults to DataVendor: the host can take a gateway's keys from
        // a connection of any type, so none is ignored. A current brokerage connection decides for its
        // account; without one, any current connection does.
        var current = candidates.Where(static candidate => !candidate.Connection.IsRetired).ToArray();
        var brokerage = current.Where(static candidate => candidate.Connection.ConnectionType is ProviderConnectionType.Brokerage).ToArray();
        if ((brokerage.Length > 0 ? brokerage : current).Any(static candidate => candidate.Connection.Enabled))
            return OrderConnectionState.Enabled;
        return candidates.Any(static candidate => candidate.Matches.Contains(ProviderRuntimeAccountMatch.Same))
            ? OrderConnectionState.Disabled : OrderConnectionState.DisabledAccountUnconfirmed;
    }

    /// <summary>
    /// Every account the connection's login reaches. An account turned off in the list still counts:
    /// that setting stops its sync, and only the whole connection stops or allows orders.
    /// </summary>
    internal static IEnumerable<string> AccountsOf(ProviderConnectionConfig connection)
        => ProviderConnectionAccounts.Of(connection).Select(static account => account.ExternalAccountId)
            .Append(connection.ExternalAccountId).OfType<string>()
            .Where(static account => !string.IsNullOrWhiteSpace(account)).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// False only when both sides clearly name different environments. Labels are free text for most
    /// brokers, so one that is not recognised cannot rule a connection out.
    /// </summary>
    internal static bool EnvironmentsAgree(string? running, string? configured)
        => IsLive(running) is not { } runningLive || IsLive(configured) is not { } configuredLive || runningLive == configuredLive;

    private static bool? IsLive(string? environment) => environment?.Trim().ToLowerInvariant() switch
    {
        "live" or "production" => true,
        "paper" or "sandbox" => false,
        _ => null
    };
}
