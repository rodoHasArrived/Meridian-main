using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Opens read-only account sync adapters that sign in with one connection's own saved credentials,
/// so a host can read several logins at one broker. It never returns an order gateway.
/// </summary>
public interface IConnectionBrokerageSyncSource
{
    /// <summary>Whether this provider's sync can be opened per connection. False for a session-backed broker.</summary>
    bool Supports(string providerFamilyId);

    /// <summary>
    /// Null when the connection has no complete saved credentials for exactly this scope. Host-wide
    /// credentials are never used in their place. The caller must have authorized the scope.
    /// </summary>
    Task<IConnectionBrokerageSync?> OpenAsync(string providerFamilyId, ProviderCredentialScope scope, CancellationToken ct = default);
}

/// <summary>One connection's read-only adapters. Dispose them when the read ends; the credentials go with them.</summary>
public interface IConnectionBrokerageSync : IAsyncDisposable
{
    IBrokerageAccountCatalog Catalog { get; }
    IBrokeragePortfolioSync Portfolio { get; }
    /// <summary>Absent for providers that offer a portfolio snapshot without activity.</summary>
    IBrokerageActivitySync? Activity { get; }

    /// <summary>The vault's id for the saved credentials these adapters sign in with. It is not a secret.</summary>
    string CredentialGeneration { get; }
}

/// <summary>Which connections account sync reads with their own credentials.</summary>
public static class ConnectionBrokerageSyncRules
{
    /// <summary>
    /// Whether the host's runtime selection names this connection. The selected connection keeps
    /// using the host's shared adapter, with every check that applies to it.
    /// </summary>
    public static bool IsHostSelected(AppConfig config, string providerFamilyId, string connectionId)
        => (config.ProviderConnections?.RuntimeCredentials ?? []).Any(binding =>
            string.Equals(ProviderCredentialCatalog.NormalizeProviderId(binding.ProviderId),
                ProviderCredentialCatalog.NormalizeProviderId(providerFamilyId), StringComparison.OrdinalIgnoreCase)
            && string.Equals(binding.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The credential scope for reading this connection's account. Throws unless the connection is
    /// enabled, belongs to the tenant, names its account and environment, and is a brokerage
    /// connection whose template, if it has one, asked for account data.
    /// </summary>
    public static ProviderCredentialScope RequireScope(AppConfig config, string providerFamilyId, string connectionId, string? tenantId)
    {
        var scope = ProviderRuntimeCredentialService.RequireScope(config, providerFamilyId, connectionId, tenantId!);
        var connection = config.ProviderConnections!.Connections!.Single(candidate => candidate.ConnectionId == scope.ConnectionId);
        if (ProviderCredentialCatalog.Find(providerFamilyId) is { SnapshotOnly: true } reader)
        {
            ValidateSnapshotConnection(connection);
            if (IsHostSelected(config, providerFamilyId, connectionId))
                throw new InvalidOperationException("An enabled read-only connection in the provider's own environment is required.");
            if (reader.ProviderId == "ibkr-web")
                RequireGateway(config, scope);
        }
        if (connection.ConnectionType is not ProviderConnectionType.Brokerage
            || connection.SetupTemplate is { } template && !template.RequestedCapabilities.Any(request =>
                request.Capability is nameof(ProviderCapabilityKind.AccountBalances) or nameof(ProviderCapabilityKind.AccountPositions)))
        {
            throw new InvalidOperationException("The connection was not set up for reading a brokerage account.");
        }

        return scope;
    }

    // Validate at both the write boundary and the read boundary. Host files can change outside the UI.
    internal static void ValidateSnapshotConnection(ProviderConnectionConfig connection)
    {
        if (ProviderCredentialCatalog.Find(connection.ProviderFamilyId) is not { SnapshotOnly: true } reader)
            return;
        if (string.IsNullOrWhiteSpace(connection.TenantId) || string.IsNullOrWhiteSpace(connection.ExternalAccountId)
            || connection.ConnectionType != ProviderConnectionType.Brokerage
            || connection.ConnectionMode != ProviderConnectionMode.ReadOnly || connection.CredentialEnvironment != reader.DefaultEnvironment)
            throw new InvalidOperationException("Portfolio comparison requires an owned read-only brokerage account in its supported environment.");
        if (reader.ProviderId is "schwab" or "ibkr-web" && connection.Accounts is { } accounts
            && (accounts.Length != 1 || accounts[0]?.ExternalAccountId != connection.ExternalAccountId))
            throw new InvalidOperationException("Each account requires a separate connection for this provider.");
    }

    private static void RequireGateway(AppConfig config, ProviderCredentialScope scope)
    {
        if (config.IBClientPortal is not
            {
                Enabled: true, AllowSelfSignedCertificates: false, BaseUrl: ApiEndpointDefaults.IbClientPortalBaseUrl,
                AccountSyncBinding: { ProviderId: "ibkr-web" } binding
            })
            throw new InvalidOperationException("The host must assign a trusted local Client Portal Gateway to this connection.");
        ProviderRuntimeCredentialService.RequireBoundScope(binding, scope);
    }

    /// <summary>
    /// The accounts sync may read through this connection. Throws when a retained list no longer describes
    /// one login, so a damaged list refuses every account rather than widening what may be read. The caller
    /// must have authorized the connection.
    /// </summary>
    public static IReadOnlyList<ProviderConnectionAccountDto> RequireAccounts(AppConfig config, string connectionId)
    {
        var connection = config.ProviderConnections!.Connections!.Single(candidate => candidate.ConnectionId == connectionId);
        if (connection.Accounts is null)
            return ProviderConnectionAccounts.Of(connection);
        var accounts = ProviderConnectionAccounts.Validate(connection.Accounts, connection.ExternalAccountId);
        return accounts.SequenceEqual(connection.Accounts)
            ? accounts
            : throw new InvalidDataException("The connection's retained account list is not canonical.");
    }
}
