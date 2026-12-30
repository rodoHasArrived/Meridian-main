using System.Threading;
using Meridian.Contracts.Configuration;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;

namespace Meridian.Infrastructure;

/// <summary>Check that this client supports the asset and at least one requested channel before changing a running collection.
/// This cannot establish authentication, entitlement or subscription readiness.</summary>
public interface ISubscriptionRoute
{
    bool CanServeSubscription(SymbolConfig symbol);
}

/// <summary>Evidence for a single connection generation. An acknowledgment establishes
/// entitlement to the requested feed only. It cannot repair a historical gap.</summary>
public sealed record SubscriptionReadiness(bool Connected, bool Authenticated, string Feed,
    IReadOnlySet<int> Requested, IReadOnlySet<int> Acknowledged, bool Entitled, bool HistoricalCoverageRecovered = false)
{
    public bool Covers(IReadOnlyCollection<int> required) => Connected && Authenticated && Entitled &&
        !string.IsNullOrWhiteSpace(Feed) && required.Distinct().Count() == required.Count &&
        required.All(id => id > 0 && Requested.Contains(id) && Acknowledged.Contains(id));
}

/// <summary>Optional provider proof for a handoff. No volume or tick freshness heuristic.</summary>
public interface ISubscriptionReadiness
{
    /// <summary>
    /// Before connecting a failover candidate, bind admission to the committed client.
    /// Control traffic must still run when the gate is closed. Candidate observations
    /// may produce integrity evidence but must never update active financial state.
    /// </summary>
    void BindPublicationGate(Func<bool> canPublish);

    Task<SubscriptionReadiness> WaitForSubscriptionsAsync(IReadOnlyCollection<int> required, CancellationToken ct);
}

/// <summary>
/// Market data client abstraction for provider-agnostic market data ingestion.
/// Implementations must be non-blocking on publish paths.
/// </summary>
/// <remarks>
/// This interface is the core contract for ADR-001 (Provider Abstraction Pattern).
/// All streaming data providers must implement this interface.
///
/// Implements <see cref="IProviderMetadata"/> for unified provider discovery
/// and capability reporting across all provider types, plus
/// <see cref="IProviderConnectionDiagnosticsSource"/> so runtime health surfaces can always
/// obtain a conservative connection snapshot. Providers with supervised lifecycle state should
/// override the diagnostics defaults with their richer runtime evidence.
/// </remarks>
[ImplementsAdr("ADR-001", "Core streaming data provider contract")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
public interface IMarketDataClient :
    IProviderMetadata,
    IProviderConnectionDiagnosticsSource,
    IAsyncDisposable
{
    bool IsEnabled { get; }

    /// <summary>
    /// True when this client fabricates synthetic data instead of delivering real market data.
    /// Hosts surface this loudly (status endpoints, workstation banner) so simulated prices are
    /// never mistaken for live ones.
    /// </summary>
    bool IsSimulated => false;

    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);

    /// <summary>Subscribe to market depth for the symbol described by cfg.</summary>
    int SubscribeMarketDepth(SymbolConfig cfg);

    /// <summary>Unsubscribe a previously returned depth subscription id.</summary>
    void UnsubscribeMarketDepth(int subscriptionId);

    /// <summary>Subscribe to tick-by-tick trade prints for the symbol described by cfg.</summary>
    int SubscribeTrades(SymbolConfig cfg);

    /// <summary>Unsubscribe a previously returned trade subscription id.</summary>
    void UnsubscribeTrades(int subscriptionId);


    /// <inheritdoc/>
    string IProviderMetadata.ProviderId => GetType().Name.Replace("MarketDataClient", "").ToLowerInvariant();

    /// <inheritdoc/>
    string IProviderMetadata.ProviderDisplayName => GetType().Name.Replace("MarketDataClient", " Streaming");

    /// <inheritdoc/>
    string IProviderMetadata.ProviderDescription => "Real-time streaming market data provider";

    /// <inheritdoc/>
    int IProviderMetadata.ProviderPriority => 100;

    /// <inheritdoc/>
    ProviderCapabilities IProviderMetadata.ProviderCapabilities => ProviderCapabilities.Streaming();

}
