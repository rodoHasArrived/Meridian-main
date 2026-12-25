using System.Collections.Concurrent;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Prometheus;

namespace Meridian.Application.Monitoring;

/// <summary>One streaming client's configured provider ID and its current connection diagnostics.</summary>
internal readonly record struct ProviderFeedReading(string ProviderId, WebSocketConnectionDiagnostics Diagnostics);

/// <summary>
/// Per-provider feed series: connection state, silence, unreadable messages and exchange-to-receive
/// latency. The connection series are read from the clients on the scrape, so they cost nothing per
/// event. The only label is the provider, and its number of values is capped.
/// </summary>
internal sealed class ProviderFeedMetrics(CollectorRegistry registry)
{
    private const int MaxProviderLabels = 32;

    // Declared before Default: static fields are initialized in order, and Default reads it.
    private static readonly string[] ProviderLabelNames = ["provider"];

    /// <summary>The instance behind the host's <c>/metrics</c> endpoint.</summary>
    public static ProviderFeedMetrics Default { get; } = new(Prometheus.Metrics.DefaultRegistry);

    private readonly Gauge _connectionUp = Prometheus.Metrics.WithCustomRegistry(registry).CreateGauge(
        "mdc_provider_connection_up",
        "1 while the provider's streaming connection is established, 0 while it is not",
        new GaugeConfiguration { LabelNames = ProviderLabelNames });

    private readonly Gauge _connectionExpected = Prometheus.Metrics.WithCustomRegistry(registry).CreateGauge(
        "mdc_provider_connection_expected",
        "1 while the provider was started and not stopped, so its connection should be up; 0 for a standby, disabled or stopped provider",
        new GaugeConfiguration { LabelNames = ProviderLabelNames });

    private readonly Gauge _disconnectedSeconds = Prometheus.Metrics.WithCustomRegistry(registry).CreateGauge(
        "mdc_provider_disconnected_seconds",
        "Seconds since an expected provider connection was lost; 0 while it is up",
        new GaugeConfiguration { LabelNames = ProviderLabelNames });

    private readonly Gauge _secondsSinceLastMessage = Prometheus.Metrics.WithCustomRegistry(registry).CreateGauge(
        "mdc_provider_seconds_since_last_message",
        "Seconds since the provider last delivered any message, control messages included; absent until the first one",
        new GaugeConfiguration { LabelNames = ProviderLabelNames });

    private readonly Counter _parseFailures = Prometheus.Metrics.WithCustomRegistry(registry).CreateCounter(
        "mdc_provider_parse_failures_total",
        "Received provider messages, or records inside one, that could not be parsed",
        new CounterConfiguration { LabelNames = ProviderLabelNames });

    private readonly Counter _oversizedMessages = Prometheus.Metrics.WithCustomRegistry(registry).CreateCounter(
        "mdc_provider_oversized_messages_total",
        "Received provider messages discarded because they exceeded the size limit",
        new CounterConfiguration { LabelNames = ProviderLabelNames });

    // 1 ms to 20 minutes: a direct feed takes milliseconds, a delayed entitlement 15 minutes.
    private readonly Histogram _receiveLatency = Prometheus.Metrics.WithCustomRegistry(registry).CreateHistogram(
        "mdc_provider_receive_latency_seconds",
        "Time from the exchange timestamp to receipt, for a sample of live trades and quotes; includes any clock offset between the two machines",
        new HistogramConfiguration
        {
            LabelNames = ProviderLabelNames,
            Buckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 300, 1200]
        });

    private readonly Counter _clockSkewSamples = Prometheus.Metrics.WithCustomRegistry(registry).CreateCounter(
        "mdc_provider_clock_skew_samples_total",
        "Latency samples left out of the histogram because the exchange timestamp was later than receipt",
        new CounterConfiguration { LabelNames = ProviderLabelNames });

    private readonly ProviderLabels _labels = new(MaxProviderLabels);
    private readonly object _updateLock = new();
    private readonly Dictionary<string, FeedState> _exported = new(StringComparer.Ordinal);

    private sealed class FeedState
    {
        public long ParseFailures;
        public long OversizedMessages;
    }

    /// <summary>
    /// Records one sampled exchange-to-receive latency. A negative value means that the clocks
    /// disagree; counting it as zero would make the feed look faster than it is, so it is only counted
    /// as clock skew.
    /// </summary>
    public void ObserveReceiveLatency(string provider, double latencyMs)
    {
        if (string.IsNullOrWhiteSpace(provider) || !double.IsFinite(latencyMs))
            return;

        var label = _labels.For(provider);
        if (latencyMs < 0)
            _clockSkewSamples.WithLabels(label).Inc();
        else
            _receiveLatency.WithLabels(label).Observe(latencyMs / 1000d);
    }

    /// <summary>
    /// Refreshes the connection series from the running clients. Series of a client that is gone are
    /// removed, except the counters, which must not go backwards.
    /// </summary>
    public void Update(IReadOnlyCollection<ProviderFeedReading> feeds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(feeds);

        lock (_updateLock)
        {
            var current = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in feeds.GroupBy(feed => _labels.For(feed.ProviderId), StringComparer.Ordinal))
            {
                current.Add(group.Key);
                Export(group.Key, group.Select(static feed => feed.Diagnostics).ToArray(), now);
            }

            foreach (var label in _exported.Keys.Where(label => !current.Contains(label)).ToArray())
            {
                _exported.Remove(label);
                _connectionUp.RemoveLabelled(label);
                _connectionExpected.RemoveLabelled(label);
                _disconnectedSeconds.RemoveLabelled(label);
                _secondsSinceLastMessage.RemoveLabelled(label);
            }
        }
    }

    /// <summary>
    /// True from the first connection attempt until a requested disconnect. A failed connection stays
    /// expected whether or not it is still being retried.
    /// </summary>
    internal static bool IsExpected(ProviderConnectionLifecycleState state)
        => state is ProviderConnectionLifecycleState.Connecting
            or ProviderConnectionLifecycleState.Connected
            or ProviderConnectionLifecycleState.Degraded
            or ProviderConnectionLifecycleState.Reconnecting
            or ProviderConnectionLifecycleState.Failed;

    private void Export(string label, WebSocketConnectionDiagnostics[] connections, DateTimeOffset now)
    {
        // Two clients share a label only when more providers run than the cap; the worst one shows.
        var expected = connections.Where(static c => IsExpected(c.LifecycleState)).ToArray();
        var down = expected.Where(static c => !c.IsConnected).ToArray();
        _connectionExpected.WithLabels(label).Set(expected.Length > 0 ? 1 : 0);
        _connectionUp.WithLabels(label).Set(expected.Length > 0 && down.Length == 0 ? 1 : 0);

        var lostAt = down.Min(static c => c.LastDisconnectedAt);
        _disconnectedSeconds.WithLabels(label).Set(lostAt is { } lost ? Math.Max(0, (now - lost).TotalSeconds) : 0);

        if (connections.Max(static c => c.LastMessageReceivedAt) is { } lastMessage)
            _secondsSinceLastMessage.WithLabels(label).Set(Math.Max(0, (now - lastMessage).TotalSeconds));
        else
            _secondsSinceLastMessage.RemoveLabelled(label);

        if (!_exported.TryGetValue(label, out var state))
            _exported[label] = state = new FeedState();
        _parseFailures.WithLabels(label).Inc(Advance(ref state.ParseFailures, connections.Sum(static c => c.ParseFailures)));
        _oversizedMessages.WithLabels(label).Inc(Advance(ref state.OversizedMessages, connections.Sum(static c => c.OversizedMessages)));
    }

    // A client counts from zero, so a total below the last one seen belongs to a new client.
    private static long Advance(ref long last, long total)
    {
        var added = total >= last ? total - last : total;
        last = total;
        return added;
    }

    /// <summary>Maps provider IDs to at most <paramref name="capacity"/> label values plus one overflow value.</summary>
    internal sealed class ProviderLabels(int capacity)
    {
        internal const string Overflow = "__other__";
        private readonly ConcurrentDictionary<string, string> _labels = new(StringComparer.OrdinalIgnoreCase);

        public string For(string provider)
        {
            if (_labels.TryGetValue(provider, out var known))
                return known;
            return _labels.Count < capacity
                ? _labels.GetOrAdd(provider, static id => ProviderIdentity.NormalizeId(id))
                : Overflow;
        }
    }
}
