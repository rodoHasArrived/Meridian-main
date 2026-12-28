using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.Operations;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>Whether a running adapter is connected to the account a connection names.</summary>
public enum ProviderRuntimeAccountMatch : byte
{
    /// <summary>The adapter is not connected, or does not say which account it reached.</summary>
    Unknown = 0,
    Same = 1,
    Different = 2
}

/// <summary>Where this host sends orders.</summary>
public enum ProviderRuntimeOrderRoute : byte
{
    NotComposed = 0,
    PaperSimulator = 1,
    BrokerGateway = 2
}

/// <summary>What the running host says about one provider family's brokerage adapters.</summary>
/// <param name="SyncEnvironment">The environment the sync adapter reads. Null when it does not say.</param>
/// <param name="OrderGatewayId">The gateway configured for orders, whichever family it belongs to.</param>
/// <param name="OrderEnvironment">The environment the order gateway uses. Null when it does not say.</param>
public sealed record ProviderBrokerageRuntimeFacts(
    bool SyncAdapterRegistered,
    string? SyncEnvironment,
    ProviderRuntimeAccountMatch SyncAccount,
    ProviderRuntimeOrderRoute OrderRoute,
    string? OrderGatewayId,
    bool OrderGatewayRegistered,
    string? OrderEnvironment,
    ProviderRuntimeAccountMatch OrderAccount)
{
    /// <summary>Whether sync signs in to an unselected connection with that connection's own saved credentials.</summary>
    public bool SyncOpensPerConnection { get; init; }
}

/// <summary>
/// Reads the brokerage adapters the host is running. Implemented by the host that composes them;
/// a read connects to nothing and sends nothing.
/// </summary>
public interface IProviderRuntimeBindingSource
{
    /// <summary>Null when the running adapters could not be read.</summary>
    ProviderBrokerageRuntimeFacts? ReadBrokerage(string providerFamilyId, string? externalAccountId);
}

/// <summary>
/// Reports, for each path that could use a connection, whether this host's running adapter does.
/// The host shares one adapter per provider family, so a second connection to a family can be saved
/// and tested while nothing uses it. Account sync is the exception where the host can open one login
/// per connection. Each path chooses its adapter differently, so each is reported
/// on its own: market data by the credential the instance was built from, account sync by the
/// selected connection, and orders by the configured gateway and the account it is connected to.
/// </summary>
public sealed class ProviderConnectionRuntimeService(
    ProviderRegistry? registry = null,
    IProviderRuntimeBindingSource? source = null,
    ProviderRuntimeCredentialApplicationTracker? applicationTracker = null,
    PlaidSyncScopeResolver? plaid = null)
{
    internal const string MarketData = "MarketData";
    internal const string AccountSync = "AccountSync";
    internal const string OrderRouting = "OrderRouting";
    internal const string AccountingImport = "AccountingImport";
    internal const string StatementDownload = "StatementDownload";
    internal const string BankSync = "BankSync";
    internal const string BankTransfer = "BankTransfer";

    internal const string Serving = "Serving";
    internal const string NotServed = "ConfiguredNotServed";
    internal const string NotConfirmed = "NotConfirmed";
    internal const string NotApplicable = "NotApplicable";

    private const string ProviderWideCredentials = "This provider still uses provider-wide credentials, which are not tied to a connection.";

    public IReadOnlyList<ProviderConnectionRuntimePathDto> Describe(AppConfig config, ProviderConnectionConfig connection)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(connection);

        var family = ProviderCredentialCatalog.NormalizeProviderId(connection.ProviderFamilyId);
        // These providers run no market-data, sync or order adapter, so their one path is the answer.
        if (DescribeProviderWideImport(config, family) is { } import)
            return [import];
        if (family.Equals("plaid", StringComparison.OrdinalIgnoreCase))
            return DescribePlaid(config, connection);

        if (ProviderCredentialCatalog.Find(family) is { SnapshotOnly: true })
            return DescribeComparison(config, connection, family);

        var paths = new List<ProviderConnectionRuntimePathDto>();
        if (DescribeMarketData(connection, family) is { } marketData)
            paths.Add(marketData);

        if (connection.ConnectionType is ProviderConnectionType.Brokerage)
        {
            if (source is null)
            {
                paths.Add(new(AccountSync, NotApplicable, "This host runs no brokerage adapters."));
                paths.Add(new(OrderRouting, NotApplicable, "This host runs no brokerage adapters."));
            }
            else if (source.ReadBrokerage(family, connection.ExternalAccountId) is { } facts)
            {
                paths.Add(DescribeAccountSync(config, connection, family, MatchSyncAccount(connection, family, facts)));
                paths.Add(DescribeOrderRouting(config, connection, family, MatchOrderAccount(connection, family, facts)));
            }
            else
            {
                paths.Add(new(AccountSync, NotConfirmed, "The running brokerage adapters could not be read."));
                paths.Add(new(OrderRouting, NotConfirmed, "The running brokerage adapters could not be read."));
            }
        }
        // The type is only a label: orders may still use this connection's account, and turning it off matters.
        else if (source?.ReadBrokerage(family, connection.ExternalAccountId) is { OrderRoute: ProviderRuntimeOrderRoute.BrokerGateway } facts
            && string.Equals(ProviderCredentialCatalog.NormalizeProviderId(facts.OrderGatewayId ?? string.Empty), family, StringComparison.OrdinalIgnoreCase)
            && MatchOrderAccount(connection, family, facts) is { OrderAccount: not ProviderRuntimeAccountMatch.Different } matched)
        {
            paths.Add(DescribeOrderRouting(config, connection, family, matched));
        }

        return paths;
    }

    // A comparison reader is never the shared market-data or order gateway. Even a
    // matching order account on this host cannot change the connection's authority.
    private IReadOnlyList<ProviderConnectionRuntimePathDto> DescribeComparison(
        AppConfig config, ProviderConnectionConfig connection, string family)
    {
        ProviderConnectionRuntimePathDto sync = source?.ReadBrokerage(family, connection.ExternalAccountId) switch
        {
            null when source is null => new(AccountSync, NotApplicable, "This host runs no brokerage adapters."),
            null => new(AccountSync, NotConfirmed, "The host could not verify its account reader."),
            { SyncAdapterRegistered: false } or { SyncOpensPerConnection: false } =>
                new(AccountSync, NotServed, "This host has no reader for this connection."),
            _ when !connection.Enabled => new(AccountSync, NotServed, "This connection is disabled."),
            _ => DescribeOwnLogin(config, connection, family)
        };
        return
        [
            sync with { Reason = $"Read-only portfolio comparison. {sync.Reason}" },
            new(OrderRouting, NotApplicable, "A comparison reader cannot route orders.")
        ];
    }

    // These imports read credentials through LegacyProviderRuntimeCredentialStore, which refuses a
    // provider once any of its connections is owned. The host selection does not lift that.
    private static ProviderConnectionRuntimePathDto? DescribeProviderWideImport(AppConfig config, string family)
    {
        var (path, reason) = family.ToLowerInvariant() switch
        {
            "quickbooks" => (AccountingImport,
                "Accounting import cannot use a connection that has an owner, even when it is selected or passes its test. Journal posting is separate: it uses the connection named in the book policy."),
            "xero" or "netsuite" => (AccountingImport,
                "Accounting import cannot use a connection that has an owner, even when it is selected or passes its test."),
            "ib-flex" => (StatementDownload,
                "Statement download cannot use a connection that has an owner, even when it is selected. Importing a statement file still works."),
            _ => (null, null)
        };
        if (path is null || reason is null)
            return null;
        return ProviderOwnershipRules.Evaluate(config.ProviderConnections, family).RequiresScopedOwnership
            ? new(path, NotServed, reason)
            : new(path, NotConfirmed, ProviderWideCredentials);
    }

    // Linking and sync follow the host's Plaid:FinancialSync:Bindings, not the host selection.
    // Transfers still read through LegacyProviderRuntimeCredentialStore, which refuses owned connections.
    private ProviderConnectionRuntimePathDto[] DescribePlaid(AppConfig config, ProviderConnectionConfig connection)
    {
        if (plaid is null)
        {
            return [new(BankSync, NotApplicable, "This host does not run bank linking or sync."),
                new(BankTransfer, NotApplicable, "This host does not run bank transfers.")];
        }

        var sync = !plaid.Governed
            ? new ProviderConnectionRuntimePathDto(BankSync, NotConfirmed, ProviderWideCredentials)
            : plaid.DescribeAuthority(config, connection) switch
            {
                PlaidConnectionAuthority.LinkOnly => new(BankSync, NotServed,
                    "The host allows a new bank link. Sync requires an approved account mapping.", connection.CredentialEnvironment),
                PlaidConnectionAuthority.Authorized => new(BankSync, NotConfirmed,
                    "The host's bank sync settings authorize this connection. Each link or sync uses its own saved credentials and checks them, and the mapped accounts, at that time.",
                    connection.CredentialEnvironment),
                PlaidConnectionAuthority.Mismatched => new(BankSync, NotServed,
                    "The host's bank sync settings name this connection, but linking and sync refuse it. Check that it is enabled, that its external account and environment match those settings and the host's Plaid environment, and that no item or bank account is mapped twice."),
                _ => new(BankSync, NotServed,
                    "Bank linking and sync refuse this connection because the host's bank sync settings do not name it. Selecting it does not change that.")
            };
        var transfer = ProviderOwnershipRules.Evaluate(config.ProviderConnections, "plaid").RequiresScopedOwnership
            ? new ProviderConnectionRuntimePathDto(BankTransfer, NotServed,
                "Bank transfers cannot use a connection that has an owner, even when it is selected or authorized for sync.")
            : new(BankTransfer, NotConfirmed, ProviderWideCredentials);
        return [sync, transfer];
    }

    private ProviderConnectionRuntimePathDto? DescribeMarketData(ProviderConnectionConfig connection, string family)
    {
        var instances = (registry?.GetAllProviderMetadata() ?? [])
            .Where(provider => string.Equals(
                ProviderCredentialCatalog.NormalizeProviderId(provider.ProviderId), family, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (instances.Length == 0)
        {
            return connection.ConnectionType is ProviderConnectionType.DataVendor or ProviderConnectionType.Exchange
                ? new(MarketData, NotServed, "No market-data adapter for this provider is running in this host.")
                : null;
        }

        // The label was attached when the instance was built, so it stays true after the selection
        // changes and until the instance is rebuilt.
        var builtFrom = instances
            .Select(instance => ProviderRuntimeProvenance.Find(instance)?.Id)
            .Where(id => id is not null)
            .ToArray();
        var label = connection.TenantId is null
            ? null
            : ProviderProvenanceLabels.ConnectionId(family, connection.TenantId, connection.ConnectionId);
        if (label is not null && builtFrom.Contains(label, StringComparer.Ordinal))
        {
            return new(MarketData, Serving, builtFrom.Length == instances.Length
                    ? "The running market-data adapters were built with this connection's credentials."
                    : "At least one running market-data adapter was built with this connection's credentials. Others do not record a connection.",
                connection.CredentialEnvironment);
        }

        return builtFrom.Length == instances.Length
            ? new(MarketData, NotServed, "The running market-data adapters were built with another connection's credentials.")
            : new(MarketData, NotConfirmed,
                "A market-data adapter for this provider is running, but it does not record which connection it was built from.");
    }

    // One login may be connected to a listed account other than the connection's own.
    private ProviderBrokerageRuntimeFacts MatchSyncAccount(
        ProviderConnectionConfig connection, string family, ProviderBrokerageRuntimeFacts facts)
        => facts.SyncAccount is ProviderRuntimeAccountMatch.Different && connection.Accounts is { } listed
            && listed.Any(account => account.Enabled
                && source!.ReadBrokerage(family, account.ExternalAccountId)?.SyncAccount is ProviderRuntimeAccountMatch.Same)
                ? facts with { SyncAccount = ProviderRuntimeAccountMatch.Same }
                : facts;

    // Turning one listed account off stops only its sync, so a turned-off one still counts for orders.
    private ProviderBrokerageRuntimeFacts MatchOrderAccount(
        ProviderConnectionConfig connection, string family, ProviderBrokerageRuntimeFacts facts)
        => facts.OrderAccount is ProviderRuntimeAccountMatch.Different
            && OrderConnectionRules.AccountsOf(connection)
                .Any(account => source!.ReadBrokerage(family, account)?.OrderAccount is ProviderRuntimeAccountMatch.Same)
                ? facts with { OrderAccount = ProviderRuntimeAccountMatch.Same }
                : facts;

    // The same checks brokerage sync makes before it reads an account.
    private ProviderConnectionRuntimePathDto DescribeAccountSync(
        AppConfig config, ProviderConnectionConfig connection, string family, ProviderBrokerageRuntimeFacts facts)
    {
        if (!facts.SyncAdapterRegistered)
            return new(AccountSync, NotServed, "No account sync adapter for this provider is registered in this host.");
        if (!connection.Enabled)
            return new(AccountSync, NotServed, "The connection is disabled, so account sync refuses it.");

        if (ProviderCredentialCatalog.Find(family) is null)
        {
            return new(AccountSync, NotConfirmed,
                "This provider has no connection selection, so its one sync adapter is not tied to this connection.", facts.SyncEnvironment);
        }

        if (facts.SyncOpensPerConnection
            && !ConnectionBrokerageSyncRules.IsHostSelected(config, family, connection.ConnectionId))
            return DescribeOwnLogin(config, connection, family);

        ProviderCredentialScope? selected;
        try
        {
            selected = ProviderRuntimeCredentialService.ResolveScope(config, family);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return new(AccountSync, NotServed,
                "No valid connection is selected for this provider in this host. Account sync refuses every connection until one is.");
        }

        if (selected is null)
        {
            return new(AccountSync, NotConfirmed,
                "This provider still uses provider-wide credentials, which are not tied to a connection.", facts.SyncEnvironment);
        }

        if (!string.Equals(selected.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase))
        {
            // Another tenant's connection is never named.
            var other = string.Equals(selected.TenantId, connection.TenantId, StringComparison.Ordinal)
                ? (config.ProviderConnections?.Connections ?? []).FirstOrDefault(candidate =>
                    string.Equals(candidate.ConnectionId, selected.ConnectionId, StringComparison.OrdinalIgnoreCase))
                : null;
            return new(AccountSync, NotServed, other is null
                ? "This host's one sync adapter for this provider is selected for another connection."
                : $"This host's one sync adapter for this provider is selected for '{other.DisplayName}'.");
        }

        if (applicationTracker?.Get(family).PendingRestart == true)
        {
            return new(AccountSync, NotServed,
                "This connection is selected, but the running adapter predates the selection. Account sync refuses it until the host restarts.");
        }

        if (!string.Equals(facts.SyncEnvironment, selected.Environment, StringComparison.Ordinal))
        {
            return new(AccountSync, NotServed, string.IsNullOrWhiteSpace(facts.SyncEnvironment)
                ? "This connection is selected, but the running adapter does not say which environment it reads, so account sync refuses it."
                : $"This connection is selected for '{selected.Environment}', but the running adapter reads '{facts.SyncEnvironment}'. Account sync refuses it.",
                facts.SyncEnvironment);
        }

        return facts.SyncAccount switch
        {
            ProviderRuntimeAccountMatch.Same => new(AccountSync, Serving,
                "This connection is selected and the running adapter is connected to its account.", facts.SyncEnvironment),
            ProviderRuntimeAccountMatch.Different => new(AccountSync, NotServed,
                "This connection is selected, but the running adapter is connected to a different account.", facts.SyncEnvironment),
            _ => new(AccountSync, NotConfirmed,
                UsesSelectedCredentials(family)
                    ? "This connection is selected and account sync accepts it. The adapter was started with the selected connection's keys, but which account they reach is not known until it connects."
                    : "This connection is selected and account sync accepts it. The adapter does not take its access from the selected connection, so which account it reaches is not known until it connects.",
                facts.SyncEnvironment)
        };
    }

    // Nothing stays signed in between syncs, so there is no running adapter to prove which account
    // the saved keys reach. Each sync checks that itself.
    private static ProviderConnectionRuntimePathDto DescribeOwnLogin(AppConfig config, ProviderConnectionConfig connection, string family)
    {
        try
        {
            var scope = ConnectionBrokerageSyncRules.RequireScope(config, family, connection.ConnectionId, connection.TenantId);
            if (family == "ibkr-web")
                return new(AccountSync, NotConfirmed,
                    "The host assigned this account to Client Portal. Each refresh verifies the local session and account.", scope.Environment);
            return new(AccountSync, NotConfirmed,
                "Account sync signs in with this connection's own saved credentials each time it runs, and refuses the result if they reach a different account.",
                scope.Environment);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return new(AccountSync, NotServed,
                "Account sync refuses this connection: it must be a brokerage connection set up for account data, with an owner, an external account and an environment.");
        }
    }

    // ProviderFactory builds these families' gateways from the selected connection's credentials.
    // The others take their access from host settings.
    private static bool UsesSelectedCredentials(string family)
        => string.Equals(family, "alpaca", StringComparison.OrdinalIgnoreCase)
            || string.Equals(family, "robinhood", StringComparison.OrdinalIgnoreCase);

    // Order routing does not check the selected connection. A gateway may have been started with the
    // selected keys, but the selection can change afterwards, so the account it is connected to is
    // the only evidence of which connection it acts for. New orders do check whether an enabled
    // connection names that account; OrderConnectionRules decides it for them and for this report.
    private ProviderConnectionRuntimePathDto DescribeOrderRouting(
        AppConfig config, ProviderConnectionConfig connection, string family, ProviderBrokerageRuntimeFacts facts)
    {
        if (facts.OrderRoute is ProviderRuntimeOrderRoute.NotComposed)
            return new(OrderRouting, NotApplicable, "This host does not route orders.");
        if (facts.OrderRoute is ProviderRuntimeOrderRoute.PaperSimulator)
            return new(OrderRouting, NotServed, "Orders go to Meridian's paper simulator, not to any broker connection.");
        if (!facts.OrderGatewayRegistered)
        {
            return new(OrderRouting, NotServed,
                $"Orders are configured for gateway '{facts.OrderGatewayId}', which is not registered in this host.");
        }

        if (!string.Equals(ProviderCredentialCatalog.NormalizeProviderId(facts.OrderGatewayId ?? string.Empty), family, StringComparison.OrdinalIgnoreCase))
            return new(OrderRouting, NotServed, $"Orders go to gateway '{facts.OrderGatewayId}', a different provider.");

        if (!OrderConnectionRules.EnvironmentsAgree(facts.OrderEnvironment, connection.CredentialEnvironment))
        {
            return new(OrderRouting, NotServed,
                $"The running order gateway uses '{facts.OrderEnvironment}', and this connection is for '{connection.CredentialEnvironment}'.",
                facts.OrderEnvironment);
        }

        var disabledNote = string.Empty;
        if (facts.OrderAccount is not ProviderRuntimeAccountMatch.Different)
        {
            var stopped = OrderConnectionRules.Evaluate(config.ProviderConnections, family, facts.OrderEnvironment,
                account => source?.ReadBrokerage(family, account)?.OrderAccount ?? ProviderRuntimeAccountMatch.Unknown) switch
            {
                OrderConnectionState.Disabled when facts.OrderAccount is ProviderRuntimeAccountMatch.Same =>
                    "The running order gateway is connected to this connection's account, but ",
                OrderConnectionState.DisabledAccountUnconfirmed when !string.IsNullOrWhiteSpace(connection.ExternalAccountId) =>
                    "The running order gateway has not confirmed which account it reaches, and ",
                _ => null
            };
            if (stopped is not null)
            {
                return new(OrderRouting, NotServed,
                    stopped + (connection.Enabled ? "another connection that decides its orders is disabled or retired" : "the connection is disabled")
                        + ", so new orders are refused. Working orders can still be cancelled.",
                    facts.OrderEnvironment);
            }

            if (!connection.Enabled)
                disabledNote = string.IsNullOrWhiteSpace(connection.ExternalAccountId)
                    ? " This connection names no external account, so disabling it does not stop orders."
                    : " This connection is disabled, but another enabled connection still allows new orders.";
        }

        return facts.OrderAccount switch
        {
            ProviderRuntimeAccountMatch.Same => new(OrderRouting, Serving, connection.Enabled
                    ? "The running order gateway is connected to this connection's account. Order approvals and limits still apply."
                    : "The running order gateway is connected to this connection's account." + disabledNote,
                facts.OrderEnvironment),
            ProviderRuntimeAccountMatch.Different => new(OrderRouting, NotServed,
                "The running order gateway is connected to a different account.", facts.OrderEnvironment),
            _ => new(OrderRouting, NotConfirmed,
                (UsesSelectedCredentials(family)
                    ? "Orders go to this provider's one gateway. It takes its keys from the connection selected for this provider when the host starts, but which account they reach is not known until it connects."
                    : "Orders go to this provider's one gateway. It does not take its access from the selected connection, so which account it reaches is not known until it connects.")
                    + disabledNote,
                facts.OrderEnvironment)
        };
    }
}
