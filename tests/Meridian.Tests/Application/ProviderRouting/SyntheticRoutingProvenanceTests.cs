using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Application.ProviderRouting;

public sealed class SyntheticRoutingProvenanceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Composite_SyntheticNeverOutranksAvailableRealVendor(bool rotationEnabled)
    {
        var real = Provider("real", 5000, false);
        var synthetic = Provider("synthetic", 0, true);
        using var composite = new CompositeHistoricalDataProvider([synthetic, real], enableRateLimitRotation: rotationEnabled);
        var bars = await composite.GetDailyBarsAsync("AAPL", null, null);
        bars.Should().ContainSingle().Which.Source.Should().Be("real");
        _ = synthetic.DidNotReceive().GetDailyBarsAsync(Arg.Any<string>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rotation_SyntheticNeverOutranksRealWhenQuotaIsApproaching(bool rotationEnabled)
    {
        var real = Provider("real", 5000, false);
        var synthetic = Provider("synthetic", 0, true);
        using var tracker = new ProviderRateLimitTracker();
        tracker.RegisterProvider("real", 10, TimeSpan.FromMinutes(1), TimeSpan.Zero);
        tracker.RegisterProvider("synthetic", 10, TimeSpan.FromMinutes(1), TimeSpan.Zero);
        for (var i = 0; i < 9; i++)
            tracker.RecordRequest("real");
        var rotation = new ProviderRotationStrategy(tracker, rotationEnabled, 0.8);
        rotation.OrderByAvailability([synthetic, real]).First().Name.Should().Be("real");
    }

    [Fact]
    public async Task Composite_RealFailureCanFallBackToSyntheticWithoutChangingSource()
    {
        var real = Provider("real", 5000, false);
        real.GetDailyBarsAsync(Arg.Any<string>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("Fixture vendor unavailable"));
        var synthetic = Provider("synthetic", 0, true);
        using var composite = new CompositeHistoricalDataProvider([synthetic, real]);
        var bars = await composite.GetDailyBarsAsync("AAPL", null, null);
        bars.Should().ContainSingle().Which.Source.Should().Be("synthetic");
    }

    private static IHistoricalDataProvider Provider(string name, int priority, bool simulated)
    {
        var provider = Substitute.For<IHistoricalDataProvider>();
        provider.Name.Returns(name);
        provider.DisplayName.Returns(name);
        provider.Priority.Returns(priority);
        provider.IsSimulated.Returns(simulated);
        provider.MaxRequestsPerWindow.Returns(100);
        provider.RateLimitWindow.Returns(TimeSpan.FromMinutes(1));
        provider.Capabilities.Returns(HistoricalDataCapabilities.None);
        provider.GetDailyBarsAsync(Arg.Any<string>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns([new HistoricalBar("AAPL", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)), 100, 105, 95, 102, 1000, name)]);
        return provider;
    }
}
