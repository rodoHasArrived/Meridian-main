using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Authentication;
using FluentAssertions;
using Meridian.Infrastructure.Resilience;
using Xunit;

namespace Meridian.Tests.Infrastructure.Resilience;

/// <summary>
/// Outages longer than the old attempt limit: the feed is reported failed at that limit, keeps
/// retrying, and comes back. The retry delay is replaced, so the outages take no real time.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProviderConnectionSupervisorLongOutageTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TenMinuteOutage_IsReportedFailedAtTheOldLimit_AndThenRecovers()
    {
        var clock = TimeSpan.Zero;
        var delays = new List<TimeSpan>();
        await using var supervisor = Create((delay, _) =>
        {
            clock += delay;
            delays.Add(delay);
            return Task.CompletedTask;
        });
        var published = new List<ProviderConnectionSupervisorSnapshot>();
        await LoseConnectionAsync(supervisor);
        supervisor.StateChanged += published.Add;

        var reconnected = await supervisor.ReconnectAsync(_ => clock < TimeSpan.FromMinutes(10)
            ? throw new WebSocketException("provider unreachable")
            : Task.CompletedTask).WaitAsync(TestTimeout);

        reconnected.Should().BeTrue();
        clock.Should().BeGreaterThan(TimeSpan.FromMinutes(10));
        delays.Should().OnlyContain(delay => delay <= TimeSpan.FromSeconds(36), "the delay stays at its cap plus 20% jitter");
        var recovered = supervisor.GetSnapshot();
        recovered.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Connected);
        recovered.ReconnectAttempts.Should().BeGreaterThan(10);
        recovered.LastError.Should().BeNull();
        recovered.IsReconnecting.Should().BeFalse();

        var firstFailed = published.First(s => s.LifecycleState == ProviderConnectionLifecycleState.Failed);
        firstFailed.ReconnectAttempts.Should().Be(10, "failover reacts to this state and must not move");
        firstFailed.IsReconnecting.Should().BeTrue("the feed is down but still being retried");
        firstFailed.IsConnected.Should().BeFalse();
        published.Where(s => s.ReconnectAttempts > 10 && !s.IsConnected)
            .Should().OnlyContain(s => s.LifecycleState == ProviderConnectionLifecycleState.Failed);
    }

    [Fact]
    public async Task NonRetryableFailureDuringALongOutage_StopsForGood()
    {
        await using var supervisor = Create(NoDelay);
        await LoseConnectionAsync(supervisor);
        var attempts = 0;

        var reconnected = await supervisor.ReconnectAsync(_ => ++attempts < 25
            ? throw new WebSocketException("provider unreachable")
            : throw new AuthenticationException("key revoked")).WaitAsync(TestTimeout);

        reconnected.Should().BeFalse();
        attempts.Should().Be(25);
        var stopped = supervisor.GetSnapshot();
        stopped.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Failed);
        stopped.IsReconnecting.Should().BeFalse();
        stopped.LastFailureKind.Should().Be(ProviderFailureKind.AuthenticationOrAuthorizationFailure);
        (await supervisor.ReconnectAsync(_ => Task.CompletedTask)).Should().BeFalse();
    }

    [Fact]
    public async Task TimeoutInsideAnAttempt_IsRetried()
    {
        await using var supervisor = Create(NoDelay);
        await LoseConnectionAsync(supervisor);
        var attempts = 0;

        var reconnected = await supervisor.ReconnectAsync(_ => ++attempts == 1
            ? throw new TaskCanceledException("token request timed out")
            : Task.CompletedTask).WaitAsync(TestTimeout);

        reconnected.Should().BeTrue("nobody asked for the reconnect to stop");
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task LossReportedWhileASuccessIsStillPublished_StartsAnotherReconnect()
    {
        // A server that accepts the connection and closes it at once, with a slow handler in between.
        await using var supervisor = Create(NoDelay);
        await LoseConnectionAsync(supervisor);
        var attempts = 0;
        Task Transact(CancellationToken ct)
        {
            Interlocked.Increment(ref attempts);
            return Task.CompletedTask;
        }

        var next = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisor.StateChanged += snapshot =>
        {
            if (!snapshot.IsConnected || next.Task.IsCompleted)
                return;
            supervisor.MarkConnectionLost(new WebSocketException("closed at once"));
            next.TrySetResult(supervisor.ReconnectAsync(Transact));
        };

        (await supervisor.ReconnectAsync(Transact).WaitAsync(TestTimeout)).Should().BeTrue();
        (await (await next.Task.WaitAsync(TestTimeout)).WaitAsync(TestTimeout)).Should().BeTrue();

        attempts.Should().Be(2, "the second loss needs an attempt of its own");
        supervisor.IsConnected.Should().BeTrue();
        supervisor.IsReconnecting.Should().BeFalse();
    }

    [Fact]
    public async Task FailedFirstConnect_IsRetriedOnlyWhenAllowed_AndOnlyWhenARetryCanHelp()
    {
        await using var supervisor = Create(NoDelay);
        supervisor.AllowReconnectAfterFailedConnect().Should().BeFalse("nothing failed yet");

        await FluentActions.Awaiting(() => supervisor.ConnectAsync(_ => throw new AuthenticationException("key revoked")))
            .Should().ThrowAsync<AuthenticationException>();
        supervisor.AllowReconnectAfterFailedConnect().Should().BeFalse("a retry sends the same key");

        await FluentActions.Awaiting(() => supervisor.ConnectAsync(_ => throw new WebSocketException("provider unreachable")))
            .Should().ThrowAsync<WebSocketException>();
        (await supervisor.ReconnectAsync(static _ => Task.CompletedTask)).Should().BeFalse("the caller decides about the first connection");
        supervisor.AllowReconnectAfterFailedConnect().Should().BeTrue();
        (await supervisor.ReconnectAsync(static _ => Task.CompletedTask).WaitAsync(TestTimeout)).Should().BeTrue();
        supervisor.IsConnected.Should().BeTrue();
        supervisor.AllowReconnectAfterFailedConnect().Should().BeFalse();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(ProviderConnectionSupervisor.UnlimitedReconnectAttempts, true)]
    public async Task FailedFirstConnect_IsNotRetriedAfterADisconnect_OrWithReconnectingTurnedOff(int limit, bool disconnect)
    {
        await using var supervisor = Create(NoDelay, limit);
        await FluentActions.Awaiting(() => supervisor.ConnectAsync(_ => throw new WebSocketException("provider unreachable")))
            .Should().ThrowAsync<WebSocketException>();

        if (disconnect)
            await supervisor.DisconnectAsync(static _ => Task.CompletedTask);

        supervisor.AllowReconnectAfterFailedConnect().Should().BeFalse();
    }

    [Fact]
    public async Task ZeroAttempts_NeverReconnects()
    {
        await using var supervisor = Create(NoDelay, maxReconnectAttempts: 0);
        await LoseConnectionAsync(supervisor);
        var attempts = 0;

        var reconnected = await supervisor.ReconnectAsync(_ =>
        {
            attempts++;
            return Task.CompletedTask;
        });

        reconnected.Should().BeFalse("simulation clients rely on 0 meaning no retries");
        attempts.Should().Be(0);
        supervisor.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Failed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingDuringALongOutage_InterruptsTheDelay(bool dispose)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        var supervisor = Create((_, ct) =>
        {
            if (++waits <= 12)
                return Task.CompletedTask;
            waiting.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        await LoseConnectionAsync(supervisor);
        var reconnect = supervisor.ReconnectAsync(_ => throw new WebSocketException("provider unreachable"));
        await waiting.Task.WaitAsync(TestTimeout);
        supervisor.GetSnapshot().LifecycleState.Should().Be(ProviderConnectionLifecycleState.Failed);
        supervisor.IsReconnecting.Should().BeTrue();

        // The shutdown path of the supervisor gives up after 10 seconds; it must not get that far.
        var stop = dispose
            ? supervisor.DisposeAsync().AsTask()
            : supervisor.DisconnectAsync(static _ => Task.CompletedTask);
        await stop.WaitAsync(TimeSpan.FromSeconds(3));

        (await reconnect.WaitAsync(TestTimeout)).Should().BeFalse();
        supervisor.LifecycleState.Should().Be(ProviderConnectionLifecycleState.Disconnected);
        supervisor.IsReconnecting.Should().BeFalse();
        await supervisor.DisposeAsync();
    }

    [Fact]
    public async Task ExplicitConnectDuringTheDelay_RetriesNow_AndDoesNotEndTheReconnect()
    {
        var delays = new BlockingCollection<bool>();
        await using var supervisor = Create((_, ct) =>
        {
            delays.Add(true);
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        await LoseConnectionAsync(supervisor);
        var reachable = false;
        var reconnect = supervisor.ReconnectAsync(_ => reachable
            ? Task.CompletedTask
            : throw new WebSocketException("provider unreachable"));
        delays.TryTake(out _, TestTimeout).Should().BeTrue();

        var whileDown = () => supervisor.ConnectAsync(_ => throw new InvalidOperationException("must join the reconnect"))
            .WaitAsync(TestTimeout);
        await whileDown.Should().ThrowAsync<WebSocketException>("the attempt it asked for failed");
        supervisor.IsReconnecting.Should().BeTrue("a failed manual connect must not stop the retries");
        delays.TryTake(out _, TestTimeout).Should().BeTrue();

        reachable = true;
        await supervisor.ConnectAsync(_ => throw new InvalidOperationException("must join the reconnect"))
            .WaitAsync(TestTimeout);

        supervisor.IsConnected.Should().BeTrue();
        (await reconnect.WaitAsync(TestTimeout)).Should().BeTrue();
    }

    [Fact]
    public async Task ExplicitConnectDuringAnAttempt_ReplacesIt_WithoutUsingUpAnAttempt()
    {
        // A WebSocket attempt retries inside itself for a minute or more; this one waits without an end.
        var running = new SemaphoreSlim(0);
        await using var supervisor = Create(NoDelay);
        await LoseConnectionAsync(supervisor);
        var reachable = false;
        var started = 0;
        var reconnect = supervisor.ReconnectAsync(async ct =>
        {
            started++;
            if (reachable)
                return;
            running.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        (await running.WaitAsync(TestTimeout)).Should().BeTrue();

        reachable = true;
        await supervisor.ConnectAsync(_ => throw new InvalidOperationException("must join the reconnect"))
            .WaitAsync(TestTimeout);

        supervisor.IsConnected.Should().BeTrue();
        (await reconnect.WaitAsync(TestTimeout)).Should().BeTrue();
        started.Should().Be(2);
        supervisor.GetSnapshot().ReconnectAttempts.Should().Be(1, "manual connects must not bring the failover forward");
    }

    [Fact]
    public async Task ExplicitConnectsDuringOneAttempt_ShareTheAttemptTheFirstOneStarted()
    {
        var running = new SemaphoreSlim(0);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = Create(NoDelay);
        await LoseConnectionAsync(supervisor);
        var started = 0;
        _ = supervisor.ReconnectAsync(async ct =>
        {
            var attempt = ++started;
            running.Release();
            if (attempt == 2)
            {
                await fail.Task.WaitAsync(ct);
                throw new WebSocketException("still down");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        (await running.WaitAsync(TestTimeout)).Should().BeTrue();

        var first = supervisor.ConnectAsync(static _ => Task.CompletedTask);
        (await running.WaitAsync(TestTimeout)).Should().BeTrue();
        var second = supervisor.ConnectAsync(static _ => Task.CompletedTask);
        fail.SetResult();

        await FluentActions.Awaiting(() => first.WaitAsync(TestTimeout)).Should().ThrowAsync<WebSocketException>();
        await FluentActions.Awaiting(() => second.WaitAsync(TestTimeout)).Should().ThrowAsync<WebSocketException>(
            "repeated connects must not keep restarting the attempt");
        supervisor.IsReconnecting.Should().BeTrue();
    }

    [Fact]
    public async Task UnreadableResponseDuringAnOutage_IsRetried()
    {
        // A maintenance page answers with HTML where the provider's client expects JSON.
        await using var supervisor = Create(NoDelay);
        await LoseConnectionAsync(supervisor);
        var attempts = 0;

        var reconnected = await supervisor.ReconnectAsync(_ => ++attempts <= 3
            ? throw new System.Text.Json.JsonException("'<' is an invalid start of a value")
            : Task.CompletedTask).WaitAsync(TestTimeout);

        reconnected.Should().BeTrue();
        attempts.Should().Be(4);
    }

    [Fact]
    public void ADayOfFailedAttempts_IsLoggedAFewDozenTimes()
    {
        // 2,880 attempts is one day at the default 30-second cap.
        var logged = Enumerable.Range(1, 2_880).Where(ProviderConnectionSupervisor.ShouldLogAttempt).ToArray();

        logged.Should().StartWith(Enumerable.Range(1, 10));
        logged.Should().HaveCountLessThan(60);
        logged.Zip(logged.Skip(1), static (a, b) => b - a).Max().Should().Be(64, "the log still shows a long outage");
    }

    [Fact]
    public void StreamingPresets_KeepRetrying_AndFailOverWhereTheyUsedToGiveUp()
    {
        WebSocketConnectionConfig.Default.MaxReconnectAttempts.Should().Be(-1);
        WebSocketConnectionConfig.Default.ReconnectAttemptsBeforeFailed.Should().Be(10);
        WebSocketConnectionConfig.Resilient.MaxReconnectAttempts.Should().Be(-1);
        WebSocketConnectionConfig.Resilient.ReconnectAttemptsBeforeFailed.Should().Be(20);
        var nyse = new Meridian.Infrastructure.Adapters.NYSE.NYSEOptions();
        nyse.MaxReconnectAttempts.Should().Be(-1);
        nyse.ReconnectAttemptsBeforeFailed.Should().Be(5);
    }

    private static Task NoDelay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;

    private static ProviderConnectionSupervisor Create(
        Func<TimeSpan, CancellationToken, Task> delay,
        int maxReconnectAttempts = ProviderConnectionSupervisor.UnlimitedReconnectAttempts)
        => new(
            "test-provider",
            maxReconnectAttempts,
            retryBaseDelay: TimeSpan.FromSeconds(2),
            maxRetryDelay: TimeSpan.FromSeconds(30),
            delayAsync: delay,
            attemptsBeforeFailed: 10);

    private static async Task LoseConnectionAsync(ProviderConnectionSupervisor supervisor)
    {
        await supervisor.ConnectAsync(static _ => Task.CompletedTask);
        supervisor.MarkConnectionLost().Should().BeTrue();
    }
}
