using FluentAssertions;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Monitoring;
using Meridian.Contracts.Pipeline;
using Xunit;

namespace Meridian.Tests.Application.Monitoring;

/// <summary>
/// The <c>/health</c> data_freshness check used to compare the periodic flush timestamp against
/// 60 s. The flusher refreshes that timestamp on every interval whether or not events arrive, so a
/// stalled feed never showed (performance-004). Freshness now follows the last accepted event and
/// is gated on market sessions; flush liveness is its own check.
/// </summary>
public sealed class HealthCheckFreshnessTests
{
    private static readonly TimeSpan Stalled = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Recent = TimeSpan.FromSeconds(2);

    [Fact]
    public void StalledFeedWithARunningFlusher_IsDegradedDuringASession()
    {
        var response = Check(sinceLastEvent: Stalled, sinceLastFlush: Recent, sessionActive: () => true);

        Find(response, "data_freshness").Status.Should().Be("degraded");
        Find(response, "data_freshness").Message.Should().Be("No events for 300s");
        Find(response, "flush").Status.Should().Be("healthy");
        response.Status.Should().Be("degraded");
    }

    [Fact]
    public void StalledFeedOutsideEverySession_IsHealthyAndSaysWhy()
    {
        var response = Check(sinceLastEvent: Stalled, sinceLastFlush: Recent, sessionActive: () => false);

        Find(response, "data_freshness").Status.Should().Be("healthy");
        Find(response, "data_freshness").Message.Should().Contain("no market session active");
        response.Status.Should().Be("healthy");
    }

    [Fact]
    public void WithoutASessionSignal_EveryGapCounts()
    {
        var response = Check(sinceLastEvent: Stalled, sinceLastFlush: Recent, sessionActive: null);

        Find(response, "data_freshness").Status.Should().Be("degraded");
    }

    [Fact]
    public void AFailingSessionSignal_DoesNotHideAStall()
    {
        var response = Check(sinceLastEvent: Stalled, sinceLastFlush: Recent,
            sessionActive: () => throw new InvalidOperationException("calendar unavailable"));

        Find(response, "data_freshness").Status.Should().Be("degraded");
    }

    [Fact]
    public void RecentEvent_IsHealthy()
    {
        var response = Check(sinceLastEvent: Recent, sinceLastFlush: Recent, sessionActive: () => true);

        Find(response, "data_freshness").Status.Should().Be("healthy");
        Find(response, "data_freshness").Message.Should().Be("Last event 2s ago");
        response.Status.Should().Be("healthy");
    }

    [Fact]
    public void NothingPublishedYet_IsNotReportedAsStale()
    {
        var response = Check(sinceLastEvent: null, sinceLastFlush: Stalled, sessionActive: () => true, published: 0);

        Find(response, "data_freshness").Message.Should().Be("No events published yet");
        Find(response, "flush").Status.Should().Be("healthy", "flush staleness only counts once events have flowed");
        response.Status.Should().Be("healthy");
    }

    [Fact]
    public void HungFlusher_IsDegradedEvenWhileEventsArrive()
    {
        var response = Check(sinceLastEvent: Recent, sinceLastFlush: Stalled, sessionActive: () => true);

        Find(response, "data_freshness").Status.Should().Be("healthy");
        Find(response, "flush").Status.Should().Be("degraded");
        Find(response, "flush").Message.Should().Be("Last flush 300s ago");
        response.Status.Should().Be("degraded");
    }

    private static HealthCheckResponse Check(
        TimeSpan? sinceLastEvent,
        TimeSpan sinceLastFlush,
        Func<bool>? sessionActive,
        long published = 100)
    {
        var handlers = new StatusEndpointHandlers(
            () => default(MetricsSnapshot) with { Published = published },
            () => new PipelineStatistics(
                PublishedCount: published, DroppedCount: 0, ConsumedCount: published,
                CurrentQueueSize: 0, PeakQueueSize: 1, QueueCapacity: 100,
                QueueUtilization: 0, AverageProcessingTimeUs: 1,
                TimeSinceLastFlush: sinceLastFlush, Timestamp: DateTimeOffset.UtcNow,
                TimeSinceLastPublish: sinceLastEvent),
            () => [],
            marketSessionActive: sessionActive);

        return handlers.GetHealthCheck();
    }

    private static HealthCheckItem Find(HealthCheckResponse response, string name)
        => response.Checks.Should().ContainSingle(c => c.Name == name).Subject;
}
