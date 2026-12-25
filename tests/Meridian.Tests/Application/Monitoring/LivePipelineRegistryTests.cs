using FluentAssertions;
using Meridian.Application.Monitoring;
using Meridian.Contracts.Pipeline;
using Meridian.DataIntegration.Monitoring;
using Xunit;

namespace Meridian.Tests.Application.Monitoring;

public sealed class LivePipelineRegistryTests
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

    private static LivePipelineSource Source(int queued) =>
        new(() => new PipelineStatistics() with { CurrentQueueSize = queued }, () => throw new InvalidOperationException());
}
