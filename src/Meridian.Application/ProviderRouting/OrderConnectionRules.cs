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
    /// <summary>The connection that decides orders for the gateway's account is disabled or retired.</summary>
    Disabled = 2,
    /// <summary>The gateway does not say which account it reached, and a connection it could be using is disabled or retired.</summary>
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
        var claims = (section?.Connections ?? []).Concat(section?.RetiredConnections ?? [])
            .Where(connection => string.Equals(ProviderCredentialCatalog.NormalizeProviderId(connection.ProviderFamilyId), family, StringComparison.OrdinalIgnoreCase)
                && EnvironmentsAgree(environment, connection.CredentialEnvironment))
            .SelectMany(connection => AccountsOf(connection).Select(account => new AccountClaim(connection, account, matchAccount(account))))
            .Where(static claim => claim.Match is not ProviderRuntimeAccountMatch.Different).ToArray();
        if (claims.Length == 0)
            return OrderConnectionState.NotConfigured;

        // One group when the gateway names its account; otherwise one for each account it could have reached.
        // An order can go to any of them, so every account with an enabled connection must allow orders.
        // One whose connections are all off does not stop a gateway that may never reach it.
        var inUse = claims.GroupBy(static claim => claim.Match is ProviderRuntimeAccountMatch.Same ? string.Empty : claim.Account.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Where(static account => account.Any(static claim => claim.Connection is { IsRetired: false, Enabled: true })).ToArray();
        if (inUse.Length > 0 && inUse.All(AllowsOrders))
            return OrderConnectionState.Enabled;
        return claims.Any(static claim => claim.Match is ProviderRuntimeAccountMatch.Same)
            ? OrderConnectionState.Disabled : OrderConnectionState.DisabledAccountUnconfirmed;
    }

    /// <summary>
    /// Whether one account allows orders: the connections that name it must, and so must its own current
    /// ones, because a login that only lists the account does not undo what was decided for it. A
    /// retired own connection no longer decides, so a login that lists the account can replace it.
    /// </summary>
    private static bool AllowsOrders(IEnumerable<AccountClaim> account)
    {
        var claims = account.ToArray();
        var own = claims.Where(static claim => !claim.Connection.IsRetired
            && string.Equals(claim.Account, claim.Connection.ExternalAccountId, StringComparison.Ordinal)).ToArray();
        return Allow(claims) && (own.Length == 0 || Allow(own));
    }

    /// <summary>
    /// Whether these connections allow orders. Once one of them has, or had, a mode
    /// that allows orders, only those decide: an enabled read-only connection does not replace a live
    /// one that was turned off. ReadOnly is the default mode, so when none allows orders any may.
    /// </summary>
    private static bool Allow(AccountClaim[] claims)
    {
        var named = claims.Select(static claim => claim.Connection).ToArray();
        var ordering = named.Where(static connection => ProviderConnectionCapabilitySupport.ModeAllowsInstructions(connection.ConnectionMode)).ToArray();
        return AnyEnabled(named) && (ordering.Length == 0 || AnyEnabled(ordering));
    }

    // The type is only a label that defaults to DataVendor: the host can take a gateway's keys from
    // a connection of any type, so none is ignored. A current brokerage connection decides for its
    // account; without one, any current connection does.
    private static bool AnyEnabled(IEnumerable<ProviderConnectionConfig> connections)
    {
        var current = connections.Where(static connection => !connection.IsRetired).ToArray();
        var brokerage = current.Where(static connection => connection.ConnectionType is ProviderConnectionType.Brokerage).ToArray();
        return (brokerage.Length > 0 ? brokerage : current).Any(static connection => connection.Enabled);
    }

    /// <summary>One account a connection names, and whether the gateway is connected to it.</summary>
    private readonly record struct AccountClaim(ProviderConnectionConfig Connection, string Account, ProviderRuntimeAccountMatch Match);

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
