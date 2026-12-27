using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Failover;

/// <summary>
/// Keeps a failed-over primary reconnecting in the background so that it can become active again.
/// </summary>
public sealed partial class FailoverAwareMarketDataClient
{
    // A returned primary that repeatedly refuses the subscription hand-off is disconnected after this
    // many tries; only a manual failover brings it back then.
    private const int MaxRejectedReturns = 3;

    // The primary that was left reconnecting when a backup took over, or null. It has no
    // subscriptions and its publication gate is closed, so it never adds data to the active feed.
    private volatile string? _standbyPrimaryId;
    private int _rejectedReturns;

    /// <summary>
    /// True for the rule's enabled primary. A client that cannot confirm its subscriptions could
    /// never be switched back to, so it is not kept.
    /// </summary>
    private bool CanKeepAsStandby(string providerId, IMarketDataClient client)
        => client is ISubscriptionReadiness &&
            _failoverService.IsPrimaryProvider(_ruleId, providerId) &&
            _failoverService.IsProviderEnabled(providerId);

    /// <summary>
    /// A primary whose first connection failed is not reconnecting yet. Starts that, so that it can
    /// become active again like one that was lost later. Returns false when a retry cannot help.
    /// </summary>
    private bool RetryFailedConnectAsStandby(string providerId, IMarketDataClient client)
    {
        if (client is not IFailedConnectRetry retry || !CanKeepAsStandby(providerId, client))
            return false;

        // Set first, so that a disconnect or an exclusion from here on also stops the retries.
        _standbyPrimaryId = providerId;
        if (retry.TryReconnectAfterFailedConnect())
            return true;

        _standbyPrimaryId = null;
        return false;
    }

    private void KeepStandbyPrimary(
        string providerId,
        IMarketDataClient client,
        (IReadOnlyDictionary<string, int> Depth, IReadOnlyDictionary<string, int> Trades) subscriptions)
    {
        _rejectedReturns = 0;
        ReleasePreparedSubscriptions(client, subscriptions);
        _log.Information(
            "Primary provider {ProviderId} stays disconnected from subscriptions and keeps reconnecting on rule {RuleId}",
            providerId,
            _ruleId);

        // The provider can have been excluded, or this client disposed, while the hand-off committed.
        if (!_failoverService.IsProviderEnabled(providerId))
            OnProviderExcluded(providerId);
    }

    /// <summary>
    /// Decides whether a kept primary stays connected after a switch back to it was rejected.
    /// </summary>
    private bool KeepStandbyAfterRejectedReturn(string providerId, IMarketDataClient client)
    {
        if (!IsStandbyPrimary(providerId) || Volatile.Read(ref _disposeState) != 0)
            return false;
        if (IsDownAndRetrying(client) || ++_rejectedReturns < MaxRejectedReturns)
            return true;

        _standbyPrimaryId = null;
        _log.Warning(
            "Primary provider {ProviderId} rejected {Count} hand-offs on rule {RuleId}; disconnecting it until a manual failover",
            providerId,
            MaxRejectedReturns,
            _ruleId);
        return false;
    }

    private bool IsStandbyPrimary(string providerId)
        => _standbyPrimaryId is { } standbyId && ProviderIdentity.EqualsId(standbyId, providerId);

    private bool IsStandbyPrimaryConnected(string providerId)
        => IsStandbyPrimary(providerId) &&
            _providers.TryGetValue(ProviderIdentity.NormalizeId(providerId), out var client) &&
            client.GetConnectionDiagnosticsSnapshot().IsConnected;

    private static bool IsDownAndRetrying(IMarketDataClient client)
        => client.GetConnectionDiagnosticsSnapshot() is { IsConnected: false, IsReconnecting: true };

    /// <summary>Stops a kept primary when an operator takes the provider out of rotation.</summary>
    private void OnProviderExcluded(string providerId)
    {
        if (!IsStandbyPrimary(providerId))
            return;

        Task task;
        lock (_switchTasksGate)
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;
            var ct = _cts.Token;
            task = Task.Run(() => StopStandbyPrimaryAsync(ct), CancellationToken.None);
            _switchTasks.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_switchTasksGate)
                    _switchTasks.Remove(completed);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task StopStandbyPrimaryAsync(CancellationToken ct)
    {
        var standbyId = Interlocked.Exchange(ref _standbyPrimaryId, null);
        if (standbyId is null || !_providers.TryGetValue(standbyId, out var client))
            return;

        try
        {
            await client.DisconnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.Warning(ex, "Error disconnecting standby primary {ProviderId}", standbyId);
        }
    }
}
