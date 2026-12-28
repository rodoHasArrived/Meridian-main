using FluentAssertions;
using Meridian.Application.Monitoring;

namespace Meridian.Tests.Application.Monitoring;

public sealed class LatencyBlockSamplerTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void EachBlockContributesOneSampleAndRecurringSpikesAreRepresented(int stride)
    {
        var sampler = new LatencyBlockSampler(stride, seed: 2025);
        var counts = new int[stride];
        const int blocks = 8192;
        for (var i = 0; i < blocks; i++)
        {
            var offset = Enumerable.Range(0, stride).Single(_ => sampler.ShouldSample());
            counts[offset]++;
        }
        // A fixed phase would entirely miss all but one periodic slowdown.
        counts.Should().OnlyContain(x => x > 0.8 * blocks / stride && x < 1.2 * blocks / stride);
    }

    [Fact]
    public void ConcurrentConsumersShareOneSamplingBudget()
    {
        var sampler = new LatencyBlockSampler(8, seed: 42);
        var sampled = 0;
        Parallel.For(0, 8192, _ =>
        {
            if (sampler.ShouldSample())
                Interlocked.Increment(ref sampled);
        });
        sampled.Should().Be(1024);
    }
}
