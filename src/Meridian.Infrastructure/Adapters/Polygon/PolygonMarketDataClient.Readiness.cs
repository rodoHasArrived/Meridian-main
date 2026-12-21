using Meridian.Infrastructure.Shared;

namespace Meridian.Infrastructure.Adapters.Polygon;

public sealed partial class PolygonMarketDataClient
{
    private readonly ChannelAcknowledgments _acknowledgments = new();

    public async Task<SubscriptionReadiness> WaitForSubscriptionsAsync(IReadOnlyCollection<int> required, CancellationToken ct)
    {
        var requests = Subscriptions.GetAllSubscriptions();
        var requested = requests.Select(s => s.Id).ToHashSet();
        if (!required.All(requested.Contains))
            throw new InvalidOperationException("Missing Polygon subscription request.");
        var channels = requests.Where(s => required.Contains(s.Id)).SelectMany(Channels).ToArray();
        var generation = await _acknowledgments.WaitAsync(channels, ct).ConfigureAwait(false);
        var connected = GetConnectionDiagnosticsSnapshot().IsConnected;
        var confirmed = Subscriptions.GetAllSubscriptions().Where(s => required.Contains(s.Id)).Select(s => s.Id).ToHashSet();
        var acknowledged = _acknowledgments.IsCurrent(generation, channels);
        return new(connected, connected && acknowledged, FeedIdentity, requested, confirmed,
            connected && acknowledged && required.All(confirmed.Contains));
    }

    private bool WantsAggregates(string symbol) => Subscriptions.HasSubscription(symbol, "aggregates") ||
        _options.SubscribeAggregates && Subscriptions.HasSubscription(symbol, "trades");

    private string[] Channels(Subscription subscription) => subscription.Kind switch
    {
        "trades" when _options.SubscribeAggregates => [$"T.{subscription.Symbol}", $"A.{subscription.Symbol}", $"AM.{subscription.Symbol}"],
        "trades" => [$"T.{subscription.Symbol}"],
        "quotes" => [$"Q.{subscription.Symbol}"],
        "aggregates" => [$"A.{subscription.Symbol}", $"AM.{subscription.Symbol}"],
        _ => throw new InvalidOperationException("Unsupported Polygon subscription kind.")
    };

    internal sealed class ChannelAcknowledgments
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _confirmed = new(StringComparer.OrdinalIgnoreCase);
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _generation;
        private bool _authenticated;

        public void Begin()
        {
            lock (_gate)
            {
                _generation++;
                _authenticated = true;
                _requested.Clear();
                _confirmed.Clear();
                Signal();
            }
        }

        public void Reject()
        {
            lock (_gate)
            {
                _authenticated = false;
                _requested.Clear();
                _confirmed.Clear();
                Signal();
            }
        }

        public void Request(string channels)
        {
            lock (_gate)
            {
                if (!_authenticated)
                    throw new InvalidOperationException("Polygon request requires an authenticated connection.");
                _requested.UnionWith(channels.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            }
        }

        public bool IsCurrent(long generation, string[] channels)
        {
            lock (_gate)
                return _authenticated && generation == _generation && channels.All(_confirmed.Contains);
        }

        public void Confirm(string channels)
        {
            lock (_gate)
            {
                if (!_authenticated)
                    return;
                foreach (var channel in channels.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (_requested.Contains(channel))
                        _confirmed.Add(channel);
                Signal();
            }
        }

        public void Remove(string channels)
        {
            lock (_gate)
            {
                _requested.ExceptWith(channels.Split(','));
                _confirmed.ExceptWith(channels.Split(','));
                Signal();
            }
        }

        public async Task<long> WaitAsync(string[] channels, CancellationToken ct)
        {
            long generation;
            lock (_gate)
                generation = _generation;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Task change;
                lock (_gate)
                {
                    if (!_authenticated || generation != _generation)
                        throw new InvalidOperationException("Polygon subscription rejected or connection replaced.");
                    if (channels.All(_confirmed.Contains))
                        return generation;
                    change = _changed.Task;
                }
                await change.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        private void Signal()
        {
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
