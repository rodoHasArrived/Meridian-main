using Meridian.Application.ProviderRouting;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.Schwab;
using Meridian.Infrastructure.Adapters.SnapTrade;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian;

/// <summary>
/// Opens a short-lived account reader. No connection-scoped reader is registered as a trading gateway.
/// The Client Portal assignment is separate from the TWS session used by the IB gateway.
/// </summary>
internal sealed class HostedConnectionBrokerageSyncSource(IServiceProvider services) : IConnectionBrokerageSyncSource
{
    internal const string RemoteClient = "brokerage-snapshot-oauth";
    internal const string GatewayClient = "brokerage-snapshot-client-portal";

    public bool Supports(string providerFamilyId)
        => ProviderCredentialCatalog.Find(providerFamilyId) is { ProviderId: "alpaca" } or { SnapshotOnly: true };

    public async Task<IConnectionBrokerageSync?> OpenAsync(
        string providerFamilyId, ProviderCredentialScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ct.ThrowIfCancellationRequested();
        if (ProviderCredentialCatalog.Find(providerFamilyId) is { SnapshotOnly: true } reader)
            return await OpenSnapshotAsync(reader.ProviderId, scope, ct).ConfigureAwait(false);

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

    private async Task<IConnectionBrokerageSync?> OpenSnapshotAsync(string provider, ProviderCredentialScope scope, CancellationToken ct)
    {
        var configStore = services.GetService<Meridian.Application.UI.ConfigStore>();
        var config = configStore?.LoadRequired();
        if (config is null || ConnectionBrokerageSyncRules.RequireScope(config, provider, scope.ConnectionId, scope.TenantId) != scope)
            return null;

        var factory = services.GetRequiredService<IHttpClientFactory>();
        var clock = services.GetService<TimeProvider>();
        var account = scope.ExternalAccountId;
        var vault = services.GetService<IScopedProviderCredentialStore>();

        async Task ConfirmAccessAsync(string generation, string? requestedAccount, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var current = configStore!.LoadRequired();
            var currentScope = ConnectionBrokerageSyncRules.RequireScope(current, provider, scope.ConnectionId, scope.TenantId);
            if (currentScope != scope)
                throw new InvalidOperationException("Brokerage ownership changed during the read.");
            if (requestedAccount is not null && !ConnectionBrokerageSyncRules.RequireAccounts(current, scope.ConnectionId)
                .Any(candidate => candidate.Enabled && candidate.ExternalAccountId == requestedAccount))
                throw new InvalidOperationException("The requested brokerage account is no longer enabled on this connection.");
            var activeGeneration = provider == "ibkr-web"
                ? current.IBClientPortal!.AccountSyncBinding!.SelectionId
                : (await vault!.GetScopedStatusAsync(provider, scope, token).ConfigureAwait(false))
                    .AuditMetadata.GetValueOrDefault("credentialGeneration");
            if (generation != activeGeneration)
                throw new InvalidOperationException("The brokerage login changed during the read.");
        }

        if (provider == "ibkr-web")
        {
            var binding = config.IBClientPortal!.AccountSyncBinding!;
            return new SnapshotLogin(new ClientPortalSnapshotReader(factory.CreateClient(GatewayClient), account, clock)
            { ConfirmAccessAsync = (id, ct) => ConfirmAccessAsync(binding.SelectionId!, id, ct) }, binding.SelectionId!);
        }

        if (vault is null)
            return null;
        var stored = await vault.ReadScopedAsync(provider, scope, ct).ConfigureAwait(false);
        if (stored is null || stored.ProviderId != provider || stored.Environment != scope.Environment
            || stored.ExternalAccountId != account || string.IsNullOrWhiteSpace(stored.CredentialGeneration)
            || stored.Get("AccessToken") is not { } token || !BrokerageSnapshotReader.ValidToken(token))
            return null;

        return provider switch
        {
            "snaptrade" => new SnapshotLogin(new SnapTradeSnapshotReader(
                factory.CreateClient(RemoteClient), account, token, clock)
            { ConfirmAccessAsync = (id, ct) => ConfirmAccessAsync(stored.CredentialGeneration, id, ct) }, stored.CredentialGeneration),
            "schwab" when stored.Get("AccountCurrency") is "USD" => new SnapshotLogin(new SchwabSnapshotReader(
                factory.CreateClient(RemoteClient), account, token, "USD", clock)
            { ConfirmAccessAsync = (id, ct) => ConfirmAccessAsync(stored.CredentialGeneration, id, ct) }, stored.CredentialGeneration),
            _ => null
        };
    }

    private sealed class SnapshotLogin(BrokerageSnapshotReader reader, string generation) : IConnectionBrokerageSync
    {
        public IBrokerageAccountCatalog Catalog => reader;
        public IBrokeragePortfolioSync Portfolio => reader;
        public IBrokerageActivitySync? Activity => null;
        public string CredentialGeneration => generation;

        public ValueTask DisposeAsync()
        {
            reader.Dispose();
            return ValueTask.CompletedTask;
        }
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
