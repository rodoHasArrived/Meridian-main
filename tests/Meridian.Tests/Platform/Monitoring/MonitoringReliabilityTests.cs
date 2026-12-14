using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.Monitoring;
using Meridian.Contracts.Pipeline;
using Meridian.Core.Monitoring.Core;
using Meridian.Platform.Monitoring;
using Meridian.Platform.Monitoring.Core;
using Microsoft.Extensions.Logging;

namespace Meridian.Tests.Platform.Monitoring;

/// <summary>
/// Guards operator cancellation and shutdown during a feed interruption or slow
/// backpressure notification, without converting interruption into false health evidence.
/// </summary>
public sealed class MonitoringReliabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthCheck_OperatorCancels_PropagatesCancellation(bool checkAll)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<HealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aggregator = new HealthCheckAggregator(TimeSpan.FromMinutes(1));
        aggregator.Register(new HealthProvider(ct =>
        {
            entered.TrySetResult();
            return result.Task.WaitAsync(ct);
        }));

        Task check = checkAll ? aggregator.CheckAllAsync(caller.Token) : aggregator.CheckAsync("pipeline", caller.Token);
        await entered.Task.WaitAsync(deadline.Token);
        caller.Cancel();

        var act = () => check.WaitAsync(deadline.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        check.IsCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task HealthCheck_PreCancelledEmptyOrMissingProvider_PropagatesCancellation()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var aggregator = new HealthCheckAggregator();
        var all = () => aggregator.CheckAllAsync(caller.Token);
        var missing = () => aggregator.CheckAsync("missing", caller.Token);

        await all.Should().ThrowAsync<OperationCanceledException>();
        await missing.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task HealthCheck_ProbeDeadline_ReturnsUnhealthyTimeout()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = new TaskCompletionSource<HealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aggregator = new HealthCheckAggregator(TimeSpan.Zero);
        aggregator.Register(new HealthProvider(ct => result.Task.WaitAsync(ct)));

        var health = await aggregator.CheckAsync("pipeline", deadline.Token);

        health!.Severity.Should().Be(HealthSeverity.Unhealthy);
        health.Message.Should().Be("Health check timed out");
        health.Exception.Should().BeNull();
    }

    [Fact]
    public async Task HealthCheck_InvalidDeadline_PreservesUnhealthyConfigurationFailure()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var invoked = false;
        var aggregator = new HealthCheckAggregator(TimeSpan.FromMilliseconds(-2));
        aggregator.Register(new HealthProvider(_ =>
        {
            invoked = true;
            return Task.FromResult(HealthCheckResult.Healthy("pipeline", "unexpected", TimeSpan.Zero));
        }));

        var health = await aggregator.CheckAsync("pipeline", deadline.Token);

        invoked.Should().BeFalse();
        health!.Severity.Should().Be(HealthSeverity.Unhealthy);
        health.Message.Should().StartWith("Health check failed:");
        health.Exception.Should().BeOfType<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthCheck_ProviderFailure_PreservesFailureRatherThanInventingTimeout(bool providerCancelled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Exception failure = providerCancelled
            ? new OperationCanceledException("provider stopped")
            : new InvalidOperationException("feed unavailable");
        var aggregator = new HealthCheckAggregator();
        aggregator.Register(new HealthProvider(_ => Task.FromException<HealthCheckResult>(failure)));

        var health = await aggregator.CheckAsync("pipeline", deadline.Token);

        health!.Severity.Should().Be(HealthSeverity.Unhealthy);
        health.Message.Should().Contain(failure.Message).And.NotContain("timed out");
        health.Exception.Should().BeSameAs(failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlertDelivery_SlowFailingSubscribers_AllFailuresObservedAndOtherSubscribersContinue(bool publishAsync)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var logger = new MonitoringLogger<AlertDispatcher>(expectedErrors: 2);
        using var dispatcher = new AlertDispatcher(log: logger);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new InvalidOperationException("first subscriber failed");
        var second = new InvalidOperationException("second subscriber failed");
        using var firstSubscription = dispatcher.Subscribe(async _ => { await release.Task; throw first; });
        using var secondSubscription = dispatcher.Subscribe(async _ => { await release.Task; throw second; });
        var delivered = 0;
        using var goodSubscription = dispatcher.Subscribe(_ => { delivered++; });
        var alert = Alert();
        Task delivery = Task.CompletedTask;
        try
        {
            if (publishAsync)
                delivery = dispatcher.PublishAsync(alert, deadline.Token);
            else
                dispatcher.Publish(alert);
            delivered.Should().Be(1);
            dispatcher.GetStatistics().TotalAlerts.Should().Be(1);
            dispatcher.GetRecentAlerts().Should().ContainSingle().Which.Should().BeSameAs(alert);
        }
        finally
        {
            release.TrySetResult();
        }

        await logger.ErrorsObserved.Task.WaitAsync(deadline.Token);
        await delivery.WaitAsync(deadline.Token);
        logger.Exceptions.Should().BeEquivalentTo(new[] { first, second });
    }

    [Fact]
    public async Task AlertDelivery_CancelledBeforeAdmission_RecordsAndDeliversNothing()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        using var dispatcher = new AlertDispatcher();
        var delivered = 0;
        using var subscription = dispatcher.Subscribe(_ => { delivered++; });

        var act = () => dispatcher.PublishAsync(Alert(), caller.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        delivered.Should().Be(0);
        dispatcher.GetStatistics().TotalAlerts.Should().Be(0);
        dispatcher.GetRecentAlerts().Should().BeEmpty();
    }

    [Fact]
    public async Task AlertDelivery_CancelledWait_SubscriberContinuesAndLateFaultIsObserved()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        var logger = new MonitoringLogger<AlertDispatcher>(expectedErrors: 1);
        using var dispatcher = new AlertDispatcher(log: logger);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = dispatcher.Subscribe(async _ =>
        {
            await release.Task;
            finished.TrySetResult();
            throw new InvalidOperationException("late notification failure");
        });
        var delivery = dispatcher.PublishAsync(Alert(), caller.Token);
        try
        {
            caller.Cancel();
            var act = () => delivery.WaitAsync(deadline.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
            delivery.IsCanceled.Should().BeTrue();
            finished.Task.IsCompleted.Should().BeFalse("cancelling a wait does not cancel a tokenless subscriber");
            dispatcher.GetStatistics().TotalAlerts.Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
        }
        await finished.Task.WaitAsync(deadline.Token);
        await logger.ErrorsObserved.Task.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task AlertDelivery_FilteredAsyncSubscriber_MatchesSyncRecordingAndCounts()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var dispatcher = new AlertDispatcher();
        var delivered = new List<MonitoringAlert>();
        using var subscription = dispatcher.Subscribe(a =>
        {
            delivered.Add(a);
            return Task.CompletedTask;
        }, new AlertFilter(MinSeverity: AlertSeverity.Error, Categories: [AlertCategory.Performance], Sources: ["pipeline"]));
        var matching = Alert();
        var filtered = matching with { Id = "filtered", Severity = AlertSeverity.Info };

        dispatcher.Publish(filtered);
        await dispatcher.PublishAsync(matching, deadline.Token);

        delivered.Should().ContainSingle().Which.Should().BeSameAs(matching);
        var counts = dispatcher.GetStatistics();
        counts.TotalAlerts.Should().Be(2);
        counts.AlertsByCategory[AlertCategory.Performance].Should().Be(2);
        counts.AlertsBySource["pipeline"].Should().Be(2);
        counts.AlertsBySeverity[AlertSeverity.Error].Should().Be(1);
        counts.AlertsBySeverity[AlertSeverity.Info].Should().Be(1);
    }

    [Fact]
    public async Task Backpressure_SlowWebhook_SkipsOverlappingTicksAndDrainsOnShutdown()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var webhook = new BlockingWebhook();
        await using var service = Backpressure(webhook);
        var samples = 0;
        service.RegisterPipelineProvider(() => { Interlocked.Increment(ref samples); return Stats(95); });
        Task? stop = null;
        try
        {
            Tick(service);
            var notificationToken = await webhook.Started.Task.WaitAsync(deadline.Token);
            Tick(service);
            Tick(service);
            samples.Should().Be(1);
            webhook.Calls.Should().Be(1);

            service.Dispose();
            stop = service.DisposeAsync().AsTask();
            stop.IsCompleted.Should().BeFalse("shutdown must drain the admitted token-ignoring webhook");
            notificationToken.IsCancellationRequested.Should().BeTrue();
            Tick(service);
            samples.Should().Be(1);
        }
        finally
        {
            webhook.Release.TrySetResult();
            if (stop != null)
                await stop.WaitAsync(deadline.Token);
        }
        await service.DisposeAsync();
        Tick(service);
        samples.Should().Be(1);
    }

    [Fact]
    public async Task Backpressure_NotificationFailure_NextSampleCanResolveAndShutdownCompletes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var webhook = new BlockingWebhook(fail: true);
        await using var service = Backpressure(webhook);
        var stats = Stats(95);
        service.RegisterPipelineProvider(() => stats);
        var resolved = new TaskCompletionSource<BackpressureResolvedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnBackpressureResolved += resolution => resolved.TrySetResult(resolution);
        Tick(service);
        await webhook.Started.Task.WaitAsync(deadline.Token);
        webhook.Release.TrySetResult();
        await ActiveCheck(service).WaitAsync(deadline.Token);
        stats = Stats(10);

        Tick(service);
        await resolved.Task.WaitAsync(deadline.Token);
        await ActiveCheck(service).WaitAsync(deadline.Token);

        service.GetStatus().IsActive.Should().BeFalse();
        service.GetStatus().Level.Should().Be(BackpressureLevel.None);
        webhook.Calls.Should().Be(2, "the recovery notification is attempted after an earlier notification failure");
    }

    [Fact]
    public async Task Backpressure_CancellationCallbackFails_DisposalReportsFailureAndSyncOwnerObservesIt()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var logger = new MonitoringLogger<BackpressureAlertService>(expectedErrors: 1);
        var webhook = new BlockingWebhook(failCancellation: true);
        var service = Backpressure(webhook, logger);
        service.RegisterPipelineProvider(() => Stats(95));
        Tick(service);
        await webhook.Started.Task.WaitAsync(deadline.Token);
        service.Dispose();
        var stop = service.DisposeAsync().AsTask();
        try
        {
            await webhook.CancellationObserved.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            webhook.Release.TrySetResult();
        }

        var act = () => stop.WaitAsync(deadline.Token);
        await act.Should().ThrowAsync<AggregateException>();
        await logger.ErrorsObserved.Task.WaitAsync(deadline.Token);
        logger.Exceptions.Should().ContainSingle();
    }

    private static MonitoringAlert Alert() => new("feed-stall", AlertSeverity.Error, AlertCategory.Performance,
        "pipeline", "Feed stalled", "Synthetic operator monitoring scenario", DateTimeOffset.UnixEpoch);

    private static BackpressureAlertService Backpressure(IMonitoringWebhookSink webhook,
        ILogger<BackpressureAlertService>? logger = null) => new(new BackpressureAlertConfig
        {
            CheckIntervalSeconds = 3600,
            ConsecutiveChecksBeforeAlert = 1,
            WarningAlertIntervalSeconds = 0,
            CriticalAlertIntervalSeconds = 0
        }, webhook, logger);

    // Exercise the production timer callback without relying on wall-clock sleeps.
    private static void Tick(BackpressureAlertService service) => typeof(BackpressureAlertService)
        .GetMethod("CheckBackpressure", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [null]);

    private static Task ActiveCheck(BackpressureAlertService service) => (Task)typeof(BackpressureAlertService)
        .GetField("_activeCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;

    private static PipelineStatistics Stats(double utilization) => new(1000, 0, 500, 950, 950, 1000,
        utilization, 10, TimeSpan.FromSeconds(1), DateTimeOffset.UnixEpoch);

    private sealed class HealthProvider(Func<CancellationToken, Task<HealthCheckResult>> check) : IHealthCheckProvider
    {
        public string ComponentName => "pipeline";
        public Task<HealthCheckResult> CheckHealthAsync(CancellationToken ct = default) => check(ct);
    }

    private sealed class BlockingWebhook(bool fail = false, bool failCancellation = false) : IMonitoringWebhookSink
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SendMonitoringMessageAsync(string message, string? title = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            using var cancellationRegistration = failCancellation
                ? ct.Register(() =>
                {
                    CancellationObserved.TrySetResult();
                    throw new InvalidOperationException("synthetic cancellation callback failure");
                })
                : default;
            Started.TrySetResult(ct);
            // Deliberately ignore cancellation: disposal still owns this admitted work.
            await Release.Task;
            if (fail)
                throw new InvalidOperationException("synthetic webhook failure");
        }
    }

    private sealed class MonitoringLogger<T>(int expectedErrors) : ILogger<T>
    {
        public ConcurrentQueue<Exception> Exceptions { get; } = new();
        public TaskCompletionSource ErrorsObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error || exception == null)
                return;
            Exceptions.Enqueue(exception);
            if (Exceptions.Count >= expectedErrors)
                ErrorsObserved.TrySetResult();
        }
    }
}
