using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Tests.Domain;

public sealed class ReceiveTimeScopeTests
{
    [Fact]
    public async Task MessageCompletion_FollowsTheHandlerThroughAnAwaitAndDoesNotLeakIntoAnotherMessage()
    {
        ReceiveTimeScope.CurrentMessageCompletion.IsCompletedSuccessfully.Should().BeTrue();
        Task first;
        using (ReceiveTimeScope.Begin())
        {
            first = ReceiveTimeScope.CurrentMessageCompletion;
            await Task.Yield();
            ReceiveTimeScope.CurrentMessageCompletion.Should().BeSameAs(first);
            first.IsCompleted.Should().BeFalse();
        }

        await first.WaitAsync(TimeSpan.FromSeconds(5));
        using (ReceiveTimeScope.Begin())
            ReceiveTimeScope.CurrentMessageCompletion.IsCompleted.Should().BeFalse();
        ReceiveTimeScope.CurrentMessageCompletion.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task EventsOfOneMessage_CarryItsArrival_InOrder_AndLaterWorkUsesTheClock()
    {
        var before = DateTimeOffset.UtcNow;
        var release = new TaskCompletionSource();
        Task<MarketEvent> leftRunning;
        MarketEvent first, second;
        using (ReceiveTimeScope.Begin())
        {
            var arrived = DateTimeOffset.UtcNow;
            await Task.Delay(60);
            first = Stamp();
            await Task.Yield();
            second = Stamp();
            (first.ReceivedAtUtc - arrived).Should().BeLessThan(TimeSpan.FromMilliseconds(5), "parsing time is not provider time");
            leftRunning = Task.Run(async () =>
            {
                await release.Task;
                return Stamp();
            });
        }

        first.ReceivedAtUtc.Should().BeOnOrAfter(before);
        second.ReceivedAtUtc.Should().BeAfter(first.ReceivedAtUtc);
        second.ReceivedAtMonotonic.Should().BeGreaterThan(first.ReceivedAtMonotonic);

        await Task.Delay(20);
        var ended = DateTimeOffset.UtcNow;
        release.SetResult();
        (await leftRunning).ReceivedAtUtc.Should().BeOnOrAfter(ended);
        Stamp().ReceivedAtUtc.Should().BeOnOrAfter(ended);
    }

    private static MarketEvent Stamp() =>
        MarketEvent.Heartbeat(DateTimeOffset.UnixEpoch, "TEST").StampReceiveTime();
}
