using System.Globalization;
using FluentAssertions;
using Meridian.Application.DataQuality;
using Meridian.Application.Monitoring;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Monitoring;
using Meridian.DataIntegration.Canonicalization;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Tests.Application.Monitoring;

/// <summary>
/// Series that dashboards plot but nothing wrote (performance-006): the trades dashboard's
/// <c>mdc_trades_by_symbol_total</c>, <c>mdc_last_trade_price</c> and <c>mdc_trade_size</c>, and
/// the overview's <c>mdc_canonicalization_*</c> counters. These tests drive the production feed
/// for each and read the exported value back from the default registry.
/// </summary>
public sealed class UnwrittenSeriesWiringTests
{
    [Fact]
    public async Task LiveTrade_ThroughQualityPublisher_IsExportedOnTheTradeSeries()
    {
        // A venue no other test uses keeps the counter assertion exact; the symbol label may be
        // folded into "__other__" once the process-wide symbol cap is reached.
        var venue = $"ZV{Guid.NewGuid():N}"[..12];
        await using var quality = new DataQualityMonitoringService();
        await using var sut = new QualityMonitoringPublisher(new AcceptingPublisher(), quality);

        sut.TryPublish(CreateTrade("ZZWIRE", 123.45m, 250, venue)).Should().BeTrue();
        await WaitUntilAsync(() => sut.TradesObserved == 1);

        var lines = await ExportAsync();
        lines.Where(l => l.StartsWith("mdc_trades_by_symbol_total{", StringComparison.Ordinal)
                         && l.Contains($"venue=\"{venue}\"", StringComparison.Ordinal))
            .Sum(ValueOf)
            .Should().Be(1, "each observed live trade counts once on the trades dashboard");
        lines.Should().Contain(l => (l.StartsWith("mdc_last_trade_price{symbol=\"ZZWIRE\"}", StringComparison.Ordinal)
                                     || l.StartsWith("mdc_last_trade_price{symbol=\"__other__\"}", StringComparison.Ordinal))
                                    && ValueOf(l) == 123.45);
    }

    [Fact]
    public async Task ProviderReconnections_AreExportedByProviderAndOutcome()
    {
        var provider = $"P{Guid.NewGuid():N}"[..12];
        Meridian.Core.Monitoring.MigrationDiagnostics.IncReconnectSuccess(provider);
        Meridian.Core.Monitoring.MigrationDiagnostics.IncReconnectFailure(provider);
        Meridian.Core.Monitoring.MigrationDiagnostics.IncReconnectFailure(provider);

        PrometheusMetrics.UpdateFromSnapshot();
        PrometheusMetrics.UpdateFromSnapshot();

        var lines = await ExportAsync();
        double Count(string outcome) => lines
            .Where(l => l.StartsWith("mdc_provider_reconnection_attempts_total{", StringComparison.Ordinal)
                        && l.Contains($"provider=\"{provider}\"", StringComparison.Ordinal)
                        && l.Contains($"outcome=\"{outcome}\"", StringComparison.Ordinal))
            .Sum(ValueOf);
        (Count("success"), Count("failure")).Should().Be((1d, 2d), "a second scrape adds nothing");
    }

    [Fact]
    public async Task ProviderReceiveLag_IsExportedFromLiveTrades_AndClockDisagreementIsCounted()
    {
        var provider = $"P{Guid.NewGuid():N}"[..12];
        await using var quality = new DataQualityMonitoringService();
        await using var sut = new QualityMonitoringPublisher(new AcceptingPublisher(), quality);

        // One in sixteen is sampled: the first sample is 2 s late, the second 1 s early.
        for (var i = 0; i < 32; i++)
        {
            var trade = CreateTrade("ZZLAG", 10m, 1, "XNAS") with { Source = provider };
            sut.TryPublish(trade.StampReceiveTime(DateTimeOffset.UtcNow.AddSeconds(i < 16 ? -2 : 1))).Should().BeTrue();
        }
        await WaitUntilAsync(() => sut.TradesObserved == 32);

        var lines = await ExportAsync();
        Read(lines, $"mdc_provider_receive_lag_seconds_count{{provider=\"{provider}\"}}").Should().Be(1);
        Read(lines, $"mdc_provider_receive_lag_seconds_sum{{provider=\"{provider}\"}}").Should().BeApproximately(2, 0.5);
        Read(lines, $"mdc_provider_receive_lag_negative_total{{provider=\"{provider}\"}}").Should().Be(1);
    }

    [Fact]
    public async Task TradeWithoutVenue_IsLabelledUnknown()
    {
        PrometheusMetrics.RecordTrade("ZZNOVENUE", null, 10m, 1);

        var lines = await ExportAsync();
        lines.Should().Contain(l => l.StartsWith("mdc_trades_by_symbol_total{", StringComparison.Ordinal)
                                    && l.Contains("venue=\"unknown\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RegisteredCanonicalizationSource_FeedsTheCountersOnTheScrape()
    {
        var before = await ExportAsync();
        long Current(string name) => (long)before.Where(l => l.StartsWith(name + " ", StringComparison.Ordinal))
            .Select(ValueOf).DefaultIfEmpty(0).Single();
        var snapshot = new CanonicalizationMetricsSnapshot(
            Canonicalized: Current("mdc_canonicalization_events_total") + 7,
            Skipped: Current("mdc_canonicalization_skipped_total") + 3,
            Unresolved: Current("mdc_canonicalization_unresolved_total") + 2,
            DualWrites: Current("mdc_canonicalization_dual_writes_total") + 5,
            Quarantined: Current("mdc_canonicalization_quarantined_total") + 1,
            AverageDurationUs: 4.2);

        PrometheusMetrics.RegisterCanonicalizationSource(() => snapshot);
        PrometheusMetrics.UpdateFromSnapshot();

        var after = await ExportAsync();
        after.Should().Contain($"mdc_canonicalization_events_total {snapshot.Canonicalized}");
        after.Should().Contain($"mdc_canonicalization_skipped_total {snapshot.Skipped}");
        after.Should().Contain($"mdc_canonicalization_unresolved_total {snapshot.Unresolved}");
        after.Should().Contain($"mdc_canonicalization_dual_writes_total {snapshot.DualWrites}");
        after.Should().Contain($"mdc_canonicalization_quarantined_total {snapshot.Quarantined}");
    }

    [Fact]
    public async Task ProcessingLatencyDecorator_FeedsTheHistogramAndTheInnerMetrics()
    {
        var inner = new LatencyRecordingMetrics();
        var sut = new ProcessingLatencyHistogramEventMetrics(inner);
        var before = await ExportAsync();
        var countBefore = Read(before, "mdc_processing_latency_microseconds_count");
        var sumBefore = Read(before, "mdc_processing_latency_microseconds_sum");

        // A start two milliseconds in the past.
        var start = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency / 500;
        sut.RecordLatency(start);

        inner.Starts.Should().ContainSingle().Which.Should().Be(start, "the mean/min/max gauges still come from the inner metrics");
        var after = await ExportAsync();
        Read(after, "mdc_processing_latency_microseconds_count").Should().Be(countBefore + 1);
        (Read(after, "mdc_processing_latency_microseconds_sum") - sumBefore).Should().BeGreaterThanOrEqualTo(2000);
    }

    private static double Read(string[] lines, string name)
        => lines.Where(l => l.StartsWith(name + " ", StringComparison.Ordinal)).Select(ValueOf).DefaultIfEmpty(0).Single();

    private sealed class LatencyRecordingMetrics : IEventMetrics
    {
        public List<long> Starts { get; } = [];
        public long Published => 0;
        public long Dropped => 0;
        public long Integrity => 0;
        public long Trades => 0;
        public long DepthUpdates => 0;
        public long Quotes => 0;
        public long HistoricalBars => 0;
        public double EventsPerSecond => 0;
        public double DropRate => 0;
        public void IncPublished() { }
        public void IncDropped() { }
        public void IncIntegrity() { }
        public void IncTrades() { }
        public void IncDepthUpdates() { }
        public void IncQuotes() { }
        public void IncHistoricalBars() { }
        public void RecordLatency(long startTimestamp) => Starts.Add(startTimestamp);
        public void Reset() { }
        public MetricsSnapshot GetSnapshot() => new();
    }

    private static MarketEvent CreateTrade(string symbol, decimal price, long size, string venue)
    {
        var now = DateTimeOffset.UtcNow;
        var trade = new Trade(now, symbol, price, size, AggressorSide.Buy, SequenceNumber: 1, Venue: venue);
        return MarketEvent.Trade(now, symbol, trade, "TEST", 1);
    }

    private static async Task<string[]> ExportAsync()
    {
        using var buffer = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(buffer);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray()).Split('\n');
    }

    private static double ValueOf(string line)
        => double.Parse(line[(line.LastIndexOf(' ') + 1)..], CultureInfo.InvariantCulture);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);
        condition().Should().BeTrue("the condition should become true before the timeout");
    }

    private sealed class AcceptingPublisher : Meridian.Domain.Events.IMarketEventPublisher
    {
        public bool TryPublish(in MarketEvent evt) => true;
    }
}
