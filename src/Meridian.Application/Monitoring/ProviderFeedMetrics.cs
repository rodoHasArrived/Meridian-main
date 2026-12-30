using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Prometheus;

namespace Meridian.Application.Monitoring;

/// <summary>The opaque counter lifetime identifies a client across scrapes and never becomes a metric label.</summary>
internal readonly record struct ProviderFeedReading(
    string ProviderId, WebSocketConnectionDiagnostics Diagnostics, object CounterLifetime);

/// <summary>
/// Per-provider connection state, silence, unreadable messages and rejected observations.
/// These series are read from the clients on the scrape, so they cost nothing per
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

    private readonly Counter _dataQualityRejections = Prometheus.Metrics.WithCustomRegistry(registry).CreateCounter(
        "mdc_provider_data_quality_rejections_total",
        "Decoded observations rejected by provider data quality checks",
        new CounterConfiguration { LabelNames = ProviderLabelNames });

    private readonly Counter _oversizedMessages = Prometheus.Metrics.WithCustomRegistry(registry).CreateCounter(
        "mdc_provider_oversized_messages_total",
        "Received provider messages discarded because they exceeded the size limit",
        new CounterConfiguration { LabelNames = ProviderLabelNames });

    private readonly ProviderLabels _labels = new(MaxProviderLabels);
    private readonly object _updateLock = new();
    private readonly HashSet<string> _exported = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<object, FeedState> _counters = new();

    private sealed class FeedState
    {
        public long ParseFailures;
        public long DataQualityRejections;
        public long OversizedMessages;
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
                Export(group.Key, group.ToArray(), now);
            }

            foreach (var label in _exported.Where(label => !current.Contains(label)).ToArray())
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

    private void Export(string label, ProviderFeedReading[] readings, DateTimeOffset now)
    {
        // Several collectors or providers in the overflow bucket may share a label.
        _exported.Add(label);
        var connections = readings.Select(static reading => reading.Diagnostics).ToArray();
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

        // Compute each client's delta before combining clients under the provider label. Otherwise
        // a departing client could hide fresh failures from its replacement or a second collector.
        foreach (var reading in readings)
        {
            var state = _counters.GetValue(reading.CounterLifetime, static _ => new FeedState());
            var diagnostics = reading.Diagnostics;
            _parseFailures.WithLabels(label).Inc(Advance(ref state.ParseFailures, diagnostics.ParseFailures));
            _dataQualityRejections.WithLabels(label).Inc(Advance(ref state.DataQualityRejections, diagnostics.DataQualityRejections));
            _oversizedMessages.WithLabels(label).Inc(Advance(ref state.OversizedMessages, diagnostics.OversizedMessages));
        }
    }

    // Snapshots can reach the export lock out of order. Within one lifetime the totals only grow.
    private static long Advance(ref long last, long total)
    {
        if (total <= last)
            return 0;
        var added = total - last;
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
