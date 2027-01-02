using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class IBHistoricalAdmissionTests
{
    private static readonly IBHistoricalRequest Small = new("ABC", "SMART", "TRADES", "5 secs", "", "1 D", false);
    private static readonly IBHistoricalRequest Large = Small with { Size = "1 min" };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly FakeTimeProvider _clock = new();
    private readonly IBHistoricalAdmission _gate;

    public IBHistoricalAdmissionTests() => _gate = new(_clock);

    private Task<int> Send(IBHistoricalRequest request, CancellationToken ct = default, int headroom = 0)
        => _gate.RunAsync(request, headroom, null, () => Task.FromResult(1), ct);

    [Fact]
    public async Task ConcurrentSmallBarsReserveFiveBeforeAnyResponseAndAllowIndependentStreams()
    {
        var response = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new Task<int>[6];
        Parallel.For(0, tasks.Length, i =>
        {
            var request = Small with { End = i.ToString(), Size = i % 2 == 0 ? "1 secs" : "30 secs" };
            tasks[i] = _gate.RunAsync(request, 0, null, () => response.Task, default);
        });
        Assert.Equal(5, _gate.Snapshot().RequestsMade);
        await Send(Small with { Contract = "DEF" }).WaitAsync(Timeout);
        await Send(Small with { Exchange = "NYSE" }).WaitAsync(Timeout);
        await Send(Small with { Measurement = "ASK" }).WaitAsync(Timeout);
        response.SetResult(1);
        _clock.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(8, _gate.Snapshot().RequestsMade);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.WhenAll(tasks).WaitAsync(Timeout);
        Assert.Equal(9, _gate.Snapshot().RequestsMade);
    }

    [Fact]
    public async Task IdenticalWaitersRecheckOnSimultaneousWakeAndCancellationCostsNothing()
    {
        using var cancel = new CancellationTokenSource();
        var tasks = new Task<int>[54];
        Parallel.For(0, tasks.Length, i => { tasks[i] = Send(Small, cancel.Token); });
        await Assert.Single(tasks, t => t.IsCompletedSuccessfully);
        await Send(Small with { Duration = "2 D" }).WaitAsync(Timeout);
        await Send(Small with { RegularHours = true }).WaitAsync(Timeout);
        await Send(Small with { End = "20240301-18:00:00" }).WaitAsync(Timeout);
        _clock.Advance(TimeSpan.FromMilliseconds(14999));
        Assert.Equal(4, _gate.Snapshot().RequestsMade);
        var waiting = tasks.Where(t => !t.IsCompleted).ToArray();
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.WhenAny(waiting).WaitAsync(Timeout);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(tasks));
        Assert.Equal(2, tasks.Count(t => t.IsCompletedSuccessfully));
        Assert.Equal(5, _gate.Snapshot().RequestsMade);
    }

    [Fact]
    public async Task StalledSubmissionCannotExpireBeforeItReachesTheSocket()
    {
        await _gate.RunAsync(Small, 0, null, () =>
        {
            _clock.Advance(TimeSpan.FromMinutes(11));
            Assert.Equal(1, _gate.Snapshot().RequestsMade);
            return Task.FromResult(1);
        }, default);
        var next = Send(Small);
        Assert.False(next.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(15));
        await next.WaitAsync(Timeout);
    }

    [Fact]
    public async Task BidAskDebitsBothBudgetsTwice()
    {
        var pair = Small with { Measurement = "BID_ASK" };
        await Send(pair);
        await Send(pair with { End = "a" });
        var third = Send(pair with { End = "b" });
        Assert.False(third.IsCompleted);
        Assert.Equal(4, _gate.Snapshot().RequestsMade);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await third.WaitAsync(Timeout);
        Assert.Equal(6, _gate.Snapshot().RequestsMade);
    }

    [Fact]
    public async Task RollingBudgetWaitsForEnoughUnitsAndPreservesInteractiveHeadroom()
    {
        await Send(Large);
        _clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 1; i < 30; i++)
            await Send(Large).WaitAsync(Timeout);
        using var cancel = new CancellationTokenSource();
        var scheduled = Send(Large, cancel.Token, headroom: 50);
        Assert.False(scheduled.IsCompleted);
        for (var i = 0; i < 15; i++)
            await Send(Large with { Measurement = "BID_ASK" }).WaitAsync(Timeout);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduled);
        Assert.Equal(TimeSpan.FromSeconds(599), _gate.Snapshot().RetryAfter);
        var pair = Send(Large with { Measurement = "BID_ASK" });
        _clock.Advance(TimeSpan.FromSeconds(599));
        Assert.False(pair.IsCompleted);
        Assert.Equal(59, _gate.Snapshot().RequestsMade);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await pair.WaitAsync(Timeout);
        Assert.Equal(2, _gate.Snapshot().RequestsMade);
    }

    [Fact]
    public async Task FastCompletionsCannotBypassTheMessageLimit()
    {
        for (var i = 0; i < 50; i++)
            await Send(Large).WaitAsync(Timeout);
        var next = Send(Large);
        _clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(next.IsCompleted);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await next.WaitAsync(Timeout);
        Assert.Equal(51, _gate.Snapshot().RequestsMade);
    }

    [Fact]
    public async Task ActiveLimitReleasesOnFailureAndQueuedCancellationDoesNotLeakPermits()
    {
        var response = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = Enumerable.Range(0, 50).Select(_ =>
            _gate.RunAsync(Large, 0, null, () => response.Task, default)).ToArray();
        _clock.Advance(TimeSpan.FromSeconds(1));
        using var cancel = new CancellationTokenSource();
        var queued = Send(Large, cancel.Token);
        Assert.False(queued.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var next = Send(Large);
        Assert.False(next.IsCompleted);
        response.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => Task.WhenAll(active));
        await next.WaitAsync(Timeout);
        Assert.Equal(51, _gate.Snapshot().RequestsMade);
    }
}
