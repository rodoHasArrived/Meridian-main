using Meridian.Application.ProviderRouting;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian;

/// <summary>
/// Builds a sync-only Alpaca adapter from one connection's vault record. Each sync gets its own
/// adapter, so a rotated key applies to the next sync and no secret outlives the read. Interactive
/// Brokers is session-backed (the account is whichever TWS session is logged in) and the Robinhood
/// adapter is configured for the whole host, so neither can be opened per connection.
/// </summary>
internal sealed class HostedConnectionBrokerageSyncSource(IServiceProvider services) : IConnectionBrokerageSyncSource
{
    public bool Supports(string providerFamilyId)
        => string.Equals(ProviderCredentialCatalog.NormalizeProviderId(providerFamilyId), "alpaca", StringComparison.OrdinalIgnoreCase);

    public async Task<IConnectionBrokerageSync?> OpenAsync(
        string providerFamilyId, ProviderCredentialScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Supports(providerFamilyId) || services.GetService<IScopedProviderCredentialStore>() is not { } vault)
            return null;
        // Only the two known environments choose a broker address; anything else must not default to one.
        var live = scope.Environment == AlpacaCredentialEnvironment.LiveEnvironment;
        if (!live && scope.Environment != AlpacaCredentialEnvironment.PaperEnvironment)
            return null;

        var stored = await vault.ReadScopedAsync("alpaca", scope, ct).ConfigureAwait(false);
        if (stored is null
            || !string.Equals(stored.Environment, scope.Environment, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(stored.ExternalAccountId, scope.ExternalAccountId, StringComparison.Ordinal))
            return null;
        var credentials = new AlpacaCredentialSnapshot(
            stored.Get("KeyId")?.Trim() ?? string.Empty, stored.Get("SecretKey")?.Trim() ?? string.Empty,
            scope.Environment, UseSandbox: !live);
        if (!credentials.HasCredentials)
            return null;

        // No trade-updates stream: that is the order path's, and an account read does not need one.
        var gateway = new AlpacaBrokerageGateway(services.GetRequiredService<IHttpClientFactory>(), new AlpacaOptions(),
            services.GetRequiredService<ILogger<AlpacaBrokerageGateway>>(), tradeUpdates: null, credentials);
        return new AlpacaConnectionSync(gateway, stored.CredentialGeneration);
    }

    private sealed class AlpacaConnectionSync(AlpacaBrokerageGateway gateway, string credentialGeneration) : IConnectionBrokerageSync
    {
        private readonly HostedBrokerageGatewayServiceCollectionExtensions.AlpacaBrokerageSyncAdapter _adapter = new(gateway);

        public IBrokerageAccountCatalog Catalog => _adapter;
        public IBrokeragePortfolioSync Portfolio => _adapter;
        public IBrokerageActivitySync Activity => _adapter;
        public string CredentialGeneration => credentialGeneration;
        public ValueTask DisposeAsync() => gateway.DisposeAsync();
    }
}
