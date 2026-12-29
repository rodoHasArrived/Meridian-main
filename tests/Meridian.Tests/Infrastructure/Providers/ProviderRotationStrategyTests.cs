using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class ProviderRotationStrategyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 11, 5, 0, TimeSpan.Zero);

    // The composite asks "is this provider rate limited?" when it skips a candidate, and later
    // asks the strategy how long to wait. A reset that lands between those two reads must lead
    // to a retry: the provider has capacity again, so failing the request would be wrong.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComputeRateLimitWait_ResetBetweenSkipAndWait_RetriesInsteadOfFailingFast(bool explicitHit)
    {
        var clock = new TestTimeProvider(Start);
        using var tracker = new ProviderRateLimitTracker(timeProvider: clock);
        tracker.RegisterProvider("p1", 1, TimeSpan.FromSeconds(1), TimeSpan.Zero);
        var strategy = new ProviderRotationStrategy(tracker, enabled: true, approachingThreshold: 0.8);
        var provider = Substitute.For<IHistoricalDataProvider>();
        provider.Name.Returns("p1");
        if (explicitHit)
            tracker.RecordRateLimitHit("p1", TimeSpan.FromSeconds(1));
        else
            tracker.RecordRequest("p1");

        strategy.IsRateLimited("p1").Should().BeTrue("the composite skips the provider at this instant");
        clock.Advance(TimeSpan.FromSeconds(1));

        var wait = strategy.ComputeRateLimitWait([provider], DateTimeOffset.UtcNow.AddMinutes(1));

        wait.Should().NotBeNull("the provider's limit has already reset, so the request should retry");
        wait!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(1), "only the retry jitter remains");
    }

    [Fact]
    public void ComputeRateLimitWait_ProviderStillLimited_WaitsForTheResetPlusJitter()
    {
        var clock = new TestTimeProvider(Start);
        using var tracker = new ProviderRateLimitTracker(timeProvider: clock);
        tracker.RegisterProvider("p1", 1, TimeSpan.FromSeconds(10), TimeSpan.Zero);
        var strategy = new ProviderRotationStrategy(tracker, enabled: true, approachingThreshold: 0.8);
        var provider = Substitute.For<IHistoricalDataProvider>();
        provider.Name.Returns("p1");
        tracker.RecordRequest("p1");
        clock.Advance(TimeSpan.FromSeconds(4));

        var wait = strategy.ComputeRateLimitWait([provider], DateTimeOffset.UtcNow.AddMinutes(1));

        wait.Should().NotBeNull();
        wait!.Value.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(6))
            .And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void ComputeRateLimitWait_UnknownProvider_FailsFast()
    {
        using var tracker = new ProviderRateLimitTracker(timeProvider: new TestTimeProvider(Start));
        var strategy = new ProviderRotationStrategy(tracker, enabled: true, approachingThreshold: 0.8);
        var provider = Substitute.For<IHistoricalDataProvider>();
        provider.Name.Returns("unregistered");

        strategy.ComputeRateLimitWait([provider], DateTimeOffset.UtcNow.AddMinutes(1)).Should().BeNull();
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }
}
