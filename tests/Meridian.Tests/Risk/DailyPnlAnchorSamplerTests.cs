using FluentAssertions;
using Meridian.Risk.Rules;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Covers the sampler that anchors the trading day as it begins: it measures only while a daily
/// loss limit is set, and a failing measurement never stops later samples.
/// </summary>
public sealed class DailyPnlAnchorSamplerTests
{
    [Fact]
    public void SampleOnce_WithTheLimitUnset_MeasuresNothing()
    {
        var source = new CountingSource();
        var sampler = new DailyPnlAnchorSampler(source, new DailyLossLimitOptions(), NullLogger<DailyPnlAnchorSampler>.Instance);

        sampler.SampleOnce().Should().BeFalse();
        source.Measurements.Should().Be(0, "an unset limit must not anchor or read the book");
    }

    [Fact]
    public void SampleOnce_WithTheLimitSet_Measures()
    {
        var source = new CountingSource();
        var sampler = new DailyPnlAnchorSampler(
            source,
            new DailyLossLimitOptions { MaxDailyLoss = 1_000m },
            NullLogger<DailyPnlAnchorSampler>.Instance);

        sampler.SampleOnce().Should().BeTrue();
        sampler.SampleOnce().Should().BeTrue();

        source.Measurements.Should().Be(2);
    }

    [Fact]
    public void SampleOnce_WhenTheSourceThrows_KeepsSampling()
    {
        var source = new CountingSource { Throws = true };
        var sampler = new DailyPnlAnchorSampler(
            source,
            new DailyLossLimitOptions { MaxDailyLoss = 1_000m },
            NullLogger<DailyPnlAnchorSampler>.Instance);

        sampler.Invoking(s => s.SampleOnce()).Should().NotThrow();
        source.Throws = false;
        sampler.SampleOnce().Should().BeTrue();

        source.Measurements.Should().Be(2);
    }

    [Fact]
    public async Task Start_WithTheLimitUnset_ExitsWithoutMeasuring()
    {
        var source = new CountingSource();
        using var sampler = new DailyPnlAnchorSampler(source, new DailyLossLimitOptions(), NullLogger<DailyPnlAnchorSampler>.Instance);

        await sampler.StartAsync(CancellationToken.None);
        await (sampler.ExecuteTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        await sampler.StopAsync(CancellationToken.None);

        source.Measurements.Should().Be(0);
    }

    private sealed class CountingSource : IDailyPnlSource
    {
        public int Measurements { get; private set; }

        public bool Throws { get; set; }

        public DailyPnlMeasurement Measure()
        {
            Measurements++;
            if (Throws)
                throw new InvalidOperationException("source failure");
            return DailyPnlMeasurement.Measured(new DateOnly(2026, 12, 24), 0m, DateTimeOffset.UnixEpoch);
        }
    }
}
