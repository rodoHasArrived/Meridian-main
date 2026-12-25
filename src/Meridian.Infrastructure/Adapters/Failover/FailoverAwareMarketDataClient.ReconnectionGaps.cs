using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Failover;

/// <summary>
/// Reports the windows in which the composite feed had no provider. The providers' own gap events
/// cannot be used directly: a primary that reconnects while a backup is active missed nothing.
/// </summary>
public sealed partial class FailoverAwareMarketDataClient
{
    private readonly List<(IReconnectionGapSource Source, Action<ReconnectionGap> Handler)> _gapRelays = [];

    /// <summary>
    /// Raised when the active provider reconnects, and when another provider takes over from one that
    /// was already down.
    /// </summary>
    public event Action<ReconnectionGap>? ReconnectionGapDetected;

    private void RelayReconnectionGaps(string providerId, IMarketDataClient client)
    {
        if (client is not IReconnectionGapSource source)
            return;

        Action<ReconnectionGap> handler = gap =>
        {
            if (ReferenceEquals(_activeClient, client) && ProviderIdentity.EqualsId(_activeProviderId, providerId))
                RaiseReconnectionGap(gap);
            else
                _log.Debug("Ignored a reconnection gap of {ProviderId}, which is not the active provider", providerId);
        };
        source.ReconnectionGapDetected += handler;
        _gapRelays.Add((source, handler));
    }

    private void StopRelayingReconnectionGaps()
    {
        foreach (var (source, handler) in _gapRelays)
            source.ReconnectionGapDetected -= handler;
    }

    private void RaiseReconnectionGap(ReconnectionGap gap)
    {
        try
        {
            ReconnectionGapDetected?.Invoke(gap);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Reconnection gap subscriber failed for {ProviderId}", gap.ProviderName);
        }
    }
}
