using System.Text.Json;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Shared;

namespace Meridian.Infrastructure.Adapters.Polygon;

public sealed partial class PolygonMarketDataClient
{
    private readonly ChannelAcknowledgments _acknowledgments = new();

    internal async Task ConfirmInitialSubscriptionsAsync(Func<CancellationToken, Task<string?>> read, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeout);
        try
        {
            while (_acknowledgments.HasPendingChannels)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var message = await read(timeout.Token).ConfigureAwait(false);
                if (message == null)
                    throw new ConnectionException("Polygon closed the socket during subscription replay.", provider: "Polygon");
                RecordActivity();
                if (ProcessMessage(message) is { } refusal)
                    throw refusal;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            _acknowledgments.Reject();
            throw new TimeoutException("Polygon did not acknowledge all requested channels before the control timeout.");
        }
        catch
        {
            _acknowledgments.Reject();
            throw;
        }
    }

    // Publish the refusal before waking any acknowledgment waiters. Only retain known
    // protocol meanings, never a server-provided string or a guessed subscription plan.
    private bool RecordNegativeStatus(JsonElement frame)
    {
        var rejection = StreamControlRejection.None;
        foreach (var element in frame.EnumerateArray())
        {
            if (!IsNegativeStatus(element))
                continue;
            var status = element.TryGetProperty("status", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString() switch
                {
                    "auth_failed" => StreamControlRejection.AuthenticationFailed,
                    "not_authorized" => StreamControlRejection.NotAuthorized,
                    "max_connections" => StreamControlRejection.ConnectionLimit,
                    _ => StreamControlRejection.Other
                }
                : StreamControlRejection.Other;
            // A generic or rate-limit error must never mask a terminal refusal.
            if (status == StreamControlRejection.AuthenticationFailed ||
                rejection is StreamControlRejection.None or StreamControlRejection.Other ||
                status == StreamControlRejection.NotAuthorized && rejection != StreamControlRejection.AuthenticationFailed)
                rejection = status;
        }
        if (rejection == StreamControlRejection.None)
            return false;
        LastControlRejection = rejection;
        return true;
    }

    private bool ProcessStatus(JsonElement element)
    {
        if (!element.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
            !status.ValueEquals("success") || !element.TryGetProperty("message", out var text) ||
            text.ValueKind != JsonValueKind.String)
            return true;
        var message = text.GetString()!;
        if (message.StartsWith("subscribed to:", StringComparison.OrdinalIgnoreCase))
            _acknowledgments.Confirm(_channels.Acknowledgment(message["subscribed to:".Length..]));
        else if (message.StartsWith("unsubscribed from:", StringComparison.OrdinalIgnoreCase))
            return _acknowledgments.ConfirmRemoval(_channels.Acknowledgment(message["unsubscribed from:".Length..]));
        return true;
    }

    public override WebSocketConnectionDiagnostics GetConnectionDiagnosticsSnapshot()
    {
        var snapshot = base.GetConnectionDiagnosticsSnapshot();
        var requests = Subscriptions.GetAllSubscriptions();
        var confirmed = _acknowledgments.ConfirmedChannels();
        var active = snapshot.IsConnected
            ? requests.Count(s => Channels(s).All(confirmed.Contains)) : 0;
        var rejection = LastControlRejection;
        return WithSubscriptionEvidence(snapshot, !SupportedRoute ? [] :
        [
            new(_channels.Asset, FeedIdentity, active > 0 && rejection == StreamControlRejection.None
                    ? "Acknowledged channels" : "Unconfirmed",
                snapshot.LifecycleState, snapshot.IsConnected, UseDelayed,
                UseDelayed ? "15-minute delayed delivery." : null)
        ], _channels.Asset, requests.Count, active, rejection);
    }

    public async Task<SubscriptionReadiness> WaitForSubscriptionsAsync(IReadOnlyCollection<int> required, CancellationToken ct)
    {
        var requests = Subscriptions.GetAllSubscriptions();
        var requested = requests.Select(s => s.Id).ToHashSet();
        if (!required.All(requested.Contains))
            throw new InvalidOperationException("Missing Polygon subscription request.");
        var channels = requests.Where(s => required.Contains(s.Id)).SelectMany(Channels).ToArray();
        var generation = await _acknowledgments.WaitAsync(channels, ct).ConfigureAwait(false);
        var connected = IsConnected;
        var confirmed = Subscriptions.GetAllSubscriptions().Where(s => required.Contains(s.Id)).Select(s => s.Id).ToHashSet();
        var acknowledged = _acknowledgments.IsCurrent(generation, channels);
        if (!connected || !acknowledged)
            confirmed.Clear();
        return new(connected, connected && acknowledged, FeedIdentity, requested, confirmed,
            required.Count > 0 && required.All(confirmed.Contains));
    }

    private bool WantsAggregates(string symbol) => Subscriptions.HasSubscription(symbol, "aggregates") ||
        _options.SubscribeAggregates && Subscriptions.HasSubscription(symbol, "trades") ||
        BarsOnQuotes && Subscriptions.HasSubscription(symbol, "quotes");

    private string[] Channels(Subscription subscription) => subscription.Kind switch
    {
        "trades" => _channels.Trades(subscription.Symbol, _options.SubscribeAggregates),
        "quotes" => _channels.Quotes(subscription.Symbol, BarsOnQuotes),
        "aggregates" => _channels.Aggregates(subscription.Symbol),
        _ => throw new InvalidOperationException("Unsupported Polygon subscription kind.")
    };

    internal sealed class ChannelAcknowledgments
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _confirmed = new(StringComparer.OrdinalIgnoreCase);
        // No server request IDs are available. A replacement request must cross
        // the intervening unsubscribe acknowledgment on this ordered transport.
        private readonly Dictionary<string, Queue<(long Id, bool Subscribe)>> _pending = new(StringComparer.OrdinalIgnoreCase);
        private long _operation;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _generation;
        private bool _authenticated;
        private volatile bool _invalidated;

        public bool Invalidated => _invalidated;

        public bool HasPendingChannels
        {
            get
            {
                lock (_gate)
                {
                    if (!_authenticated)
                        throw new InvalidOperationException("Polygon subscription state was invalidated.");
                    return _pending.Count > 0;
                }
            }
        }

        public void Begin()
        {
            lock (_gate)
            {
                _generation++;
                _authenticated = true;
                _invalidated = false;
                _requested.Clear();
                _confirmed.Clear();
                _pending.Clear();
                Signal();
            }
        }

        public bool Reject(long? generation = null)
        {
            lock (_gate)
            {
                if (generation != null && (!_authenticated || generation != _generation))
                    return false;
                _authenticated = false;
                // Only Begin establishes a live connection generation. Recorded raw
                // sessions can span independent handshakes without a transport.
                _invalidated = _generation != 0;
                _requested.Clear();
                _confirmed.Clear();
                _pending.Clear();
                Signal();
                return true;
            }
        }

        public void Request(string channels)
        {
            if (!TryChange(channels, subscribe: true, out _))
                throw new InvalidOperationException("Polygon request requires an authenticated connection.");
        }

        public bool TryChange(string channels, bool subscribe, out long generation) =>
            TryChange(channels, subscribe, out generation, out _);

        public bool TryChange(string channels, bool subscribe, out long generation, out long operation)
        {
            lock (_gate)
            {
                generation = _generation;
                operation = ++_operation;
                if (!_authenticated)
                    return false;
                foreach (var channel in Split(channels))
                {
                    if (!(subscribe ? _requested.Add(channel) : _requested.Remove(channel)))
                        continue;
                    _confirmed.Remove(channel);
                    if (!_pending.TryGetValue(channel, out var queue))
                        _pending[channel] = queue = new();
                    queue.Enqueue((operation, subscribe));
                }
                Signal();
                return true;
            }
        }

        public bool CanPublish(string channel)
        {
            lock (_gate)
            {
                // Raw recordings have no transport. A live generation always requires
                // an explicit confirmation, even while replay is still in progress.
                if (_generation == 0)
                    return true;
                return _authenticated && _confirmed.Contains(channel);
            }
        }

        public bool IsCurrent(long generation, string[] channels)
        {
            lock (_gate)
                return _authenticated && generation == _generation && channels.All(_confirmed.Contains);
        }

        public IReadOnlySet<string> ConfirmedChannels()
        {
            lock (_gate)
                return new HashSet<string>(_confirmed, StringComparer.OrdinalIgnoreCase);
        }

        private static string[] Split(string channels) =>
            channels.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        public void Confirm(string channels) => Advance(channels, true);

        public bool ConfirmRemoval(string channels) => Advance(channels, false);

        private bool Advance(string channels, bool subscribe)
        {
            lock (_gate)
            {
                if (!_authenticated)
                    return true;
                foreach (var channel in Split(channels))
                {
                    if (!_pending.TryGetValue(channel, out var queue) || queue.Peek().Subscribe != subscribe)
                    {
                        if (!subscribe && _requested.Contains(channel))
                            return false;
                        continue;
                    }
                    queue.Dequeue();
                    if (queue.Count != 0)
                        continue;
                    _pending.Remove(channel);
                    if (subscribe && _requested.Contains(channel))
                        _confirmed.Add(channel);
                }
                Signal();
                return true;
            }
        }

        public async Task WaitForChangeAsync(string channels, long generation, long operation, CancellationToken ct)
        {
            var affected = Split(channels);
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (!_authenticated || generation != _generation ||
                        !affected.Any(name => _pending.TryGetValue(name, out var queue) && queue.Peek().Id <= operation))
                        return;
                    changed = _changed.Task;
                }
                await changed.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public void Remove(string channels) => TryChange(channels, subscribe: false, out _);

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
