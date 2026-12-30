using System.Globalization;
using System.Net.WebSockets;
using FluentAssertions;
using Meridian.Application.Monitoring;
using Meridian.Infrastructure.Resilience;
using Prometheus;
using Xunit;

namespace Meridian.Tests.Application.Monitoring;

/// <summary>
/// The per-provider feed series, on a registry of their own: a scrape in another test refreshes the
/// default one.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProviderFeedMetricsTests
{
    private readonly CollectorRegistry _registry = Prometheus.Metrics.NewCustomRegistry();
    private readonly ProviderFeedMetrics _sut;

    public ProviderFeedMetricsTests() => _sut = new ProviderFeedMetrics(_registry);

    private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConnectionSeries_FollowTheTransport()
    {
        const string provider = "feedtest-transitions";

        Update(Feed(provider, ProviderConnectionLifecycleState.Configured));
        (await ReadAsync("mdc_provider_connection_up", provider)).Should().Be(0);
        (await ReadAsync("mdc_provider_connection_expected", provider)).Should().Be(0, "a provider that was never started must not alert");
        (await ReadAsync("mdc_provider_seconds_since_last_message", provider)).Should().BeNull();

        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, lastMessage: Now.AddSeconds(-4)));
        (await ReadAsync("mdc_provider_connection_up", provider)).Should().Be(1);
        (await ReadAsync("mdc_provider_connection_expected", provider)).Should().Be(1);
        (await ReadAsync("mdc_provider_seconds_since_last_message", provider)).Should().Be(4);
        (await ReadAsync("mdc_provider_disconnected_seconds", provider)).Should().Be(0);

        foreach (var state in new[]
                 {
                     ProviderConnectionLifecycleState.Degraded,
                     ProviderConnectionLifecycleState.Reconnecting,
                     ProviderConnectionLifecycleState.Failed
                 })
        {
            Update(Feed(provider, state, lastMessage: Now.AddSeconds(-90), lost: Now.AddSeconds(-80)));
            (await ReadAsync("mdc_provider_connection_up", provider)).Should().Be(0, "the transport is lost in {0}", state);
            (await ReadAsync("mdc_provider_connection_expected", provider)).Should().Be(1);
            (await ReadAsync("mdc_provider_disconnected_seconds", provider)).Should().Be(80);
        }

        Update(Feed(provider, ProviderConnectionLifecycleState.Disconnected, lost: Now.AddSeconds(-1)));
        (await ReadAsync("mdc_provider_connection_expected", provider)).Should().Be(0, "a requested stop is not an outage");
        (await ReadAsync("mdc_provider_disconnected_seconds", provider)).Should().Be(0);

        _sut.Update([], Now);
        (await ReadAsync("mdc_provider_connection_up", provider)).Should().BeNull("the client is gone");
    }

    [Fact]
    public async Task MessageCounters_AddUpAcrossAReplacedClient()
    {
        const string provider = "feedtest-counters";

        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, parseFailures: 3, oversized: 1));
        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, parseFailures: 5, oversized: 1));
        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, parseFailures: 2, oversized: 0, lifetime: new object()));

        (await ReadAsync("mdc_provider_parse_failures_total", provider)).Should().Be(7);
        (await ReadAsync("mdc_provider_oversized_messages_total", provider)).Should().Be(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task DataQualityRejections_AreSeparateFromParseFailuresAndSurviveClientReplacement(int newTotal)
    {
        const string provider = "feedtest-validation";
        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, rejected: 3));
        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, rejected: 3));
        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, rejected: newTotal, lifetime: new object()));

        (await ReadAsync("mdc_provider_data_quality_rejections_total", provider)).Should().Be(3 + newTotal);
        (await ReadAsync("mdc_provider_parse_failures_total", provider)).Should().Be(0);
    }

    [Fact]
    public async Task MultipleCollectors_ExportOnlyNewFailuresEvenAfterMissedOrReorderedScrapes()
    {
        const string provider = "feedtest-shared";
        var second = new object();
        var firstReading = Feed(provider, ProviderConnectionLifecycleState.Connected, rejected: 10);
        var secondReading = Feed(provider, ProviderConnectionLifecycleState.Connected, rejected: 2, lifetime: second);
        _sut.Update([firstReading, secondReading], Now);
        Update(Feed(provider, ProviderConnectionLifecycleState.Connected, rejected: 5, lifetime: second));
        _sut.Update([], Now);
        _sut.Update([firstReading, secondReading], Now);
        Update(Feed(provider, ProviderConnectionLifecycleState.Reconnecting, rejected: 5, lifetime: second));

        (await ReadAsync("mdc_provider_data_quality_rejections_total", provider)).Should().Be(15);
    }

    [Fact]
    public void ProviderLabels_AreCapped_AndUseTheCanonicalId()
    {
        var labels = new ProviderFeedMetrics.ProviderLabels(capacity: 2);

        labels.For("IB").Should().Be("ibkr");
        labels.For("ALPACA").Should().Be("alpaca");
        labels.For("one-too-many").Should().Be("__other__");
        labels.For("alpaca").Should().Be("alpaca", "a known provider keeps its label");
    }

    private void Update(ProviderFeedReading feed) => _sut.Update([feed], Now);

    private static ProviderFeedReading Feed(
        string provider,
        ProviderConnectionLifecycleState state,
        DateTimeOffset? lastMessage = null,
        DateTimeOffset? lost = null,
        long parseFailures = 0,
        long oversized = 0,
        long rejected = 0,
        object? lifetime = null)
        => new(provider, new WebSocketConnectionDiagnostics(
            provider, state, WebSocketState.None,
            IsConnected: state == ProviderConnectionLifecycleState.Connected,
            IsReconnecting: state is ProviderConnectionLifecycleState.Reconnecting or ProviderConnectionLifecycleState.Failed,
            ReconnectAttempts: 0, LastConnectedAt: null, LastDisconnectedAt: lost, LastHeartbeatReceivedAt: null,
            LastMessageReceivedAt: lastMessage, LastReconnectAttemptAt: null, LastError: null, LastFailureKind: null,
            ConnectionAge: null, IdleDuration: null, ParseFailures: parseFailures, OversizedMessages: oversized)
        { DataQualityRejections = rejected }, lifetime ?? provider);

    private Task<double?> ReadAsync(string series, string provider) => ReadAsync(_registry, series, provider);

    private static async Task<double?> ReadAsync(CollectorRegistry registry, string series, string provider)
    {
        using var buffer = new MemoryStream();
        await registry.CollectAndExportAsTextAsync(buffer);
        var line = System.Text.Encoding.UTF8.GetString(buffer.ToArray()).Split('\n')
            .SingleOrDefault(l => l.StartsWith($"{series}{{provider=\"{provider}\"}} ", StringComparison.Ordinal));
        return line is null ? null : double.Parse(line[(line.LastIndexOf(' ') + 1)..], CultureInfo.InvariantCulture);
    }
}
