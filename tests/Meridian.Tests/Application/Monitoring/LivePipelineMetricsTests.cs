using FluentAssertions;
using Meridian.Application.Monitoring;
using Meridian.Contracts.Pipeline;
using Meridian.DataIntegration.Monitoring;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Application.Monitoring;

public sealed class LivePipelineMetricsTests
{
    [Fact]
    public void Registry_PrefersTheCollectorsPipelineWhileItRuns()
    {
        var registry = new LivePipelineRegistry();
        var read = registry.StatisticsOr(() => new PipelineStatistics() with { CurrentQueueSize = 1 });
        read().CurrentQueueSize.Should().Be(1);

        using (registry.Publish(Source(queued: 500)))
            read().CurrentQueueSize.Should().Be(500);

        read().CurrentQueueSize.Should().Be(1);
    }

    [Fact]
    public void Registry_DisposingAnOlderPublication_KeepsTheNewerOne()
    {
        var registry = new LivePipelineRegistry();
        var older = registry.Publish(Source(1));
        using var newer = registry.Publish(Source(2));

        older.Dispose();

        registry.Current!.Statistics().CurrentQueueSize.Should().Be(2);
    }

    [Fact]
    public void DropRate_RecoversAfterAnEarlyBurst()
    {
        var time = new FakeTimeProvider();
        var rate = new SlidingDropRate(TimeSpan.FromMinutes(5), time);

        rate.Observe(published: 500, dropped: 500).Should().Be(50, "drops before the first scrape count");
        for (var minute = 0; minute < 6; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            rate.Observe(published: 500 + minute, dropped: 500);
        }

        rate.Observe(published: 506, dropped: 500).Should().Be(0);
    }

    [Fact]
    public void DropRate_ShowsACurrentBurstAfterALongCleanHistory()
    {
        var time = new FakeTimeProvider();
        var rate = new SlidingDropRate(TimeSpan.FromMinutes(5), time);
        rate.Observe(1_000_000_000, 0);
        time.Advance(TimeSpan.FromMinutes(10));
        rate.Observe(1_000_000_000, 0);
        time.Advance(TimeSpan.FromMinutes(1));

        rate.Observe(1_000_000_900, 100).Should().Be(10);
    }

    private static LivePipelineSource Source(int queued) =>
        new(() => new PipelineStatistics() with { CurrentQueueSize = queued }, () => throw new InvalidOperationException());
}
