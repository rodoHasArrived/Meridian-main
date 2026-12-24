using System.Text;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Monitoring;
using Meridian.Application.Scheduling;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Outcome = Meridian.Application.Monitoring.PrometheusMetrics.BackfillOutcome;
using Source = Meridian.Application.Monitoring.PrometheusMetrics.BackfillSource;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Scheduled backfills run through the job manager and worker, not through the coordinator that
/// counts on-demand runs, so a schedule that failed every night left <c>mdc_backfill_runs_total</c>
/// untouched (performance-011). These drive the real scheduler, job manager and worker.
/// </summary>
[Collection("PrometheusResettableTotals")]
public sealed class ScheduledBackfillMetricsTests : TempDirectoryTestBase
{
    [Theory]
    [InlineData(ExecutionTrigger.CatchUp, Source.Scheduled)]
    [InlineData(ExecutionTrigger.Manual, Source.OnDemand)]
    public async Task ProviderThatAlwaysFails_CountsAFailedRunUnderItsSource(ExecutionTrigger trigger, string source)
    {
        var before = Read();

        await RunOnceAsync(new StubProvider(fails: true), trigger);

        Read().Except(before).Should().ContainSingle()
            .Which.Should().Be((source, Outcome.Failed, before.Single(row => (row.Source, row.Outcome) == (source, Outcome.Failed)).Runs + 1));
    }

    [Fact]
    public async Task ProviderThatReturnsBars_CountsASucceededScheduledRun()
    {
        var before = PrometheusMetrics.BackfillRunsValue(Source.Scheduled, Outcome.Succeeded);

        await RunOnceAsync(new StubProvider(fails: false), ExecutionTrigger.CatchUp);

        PrometheusMetrics.BackfillRunsValue(Source.Scheduled, Outcome.Succeeded).Should().Be(before + 1);
    }

    [Fact]
    public async Task FailureSeries_AreExportedBeforeAnyFailure()
    {
        _ = PrometheusMetrics.BackfillRunsValue(Source.OnDemand, Outcome.Succeeded);
        using var stream = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
        var text = Encoding.UTF8.GetString(stream.ToArray());

        foreach (var source in new[] { Source.OnDemand, Source.Scheduled })
            foreach (var outcome in new[] { Outcome.Failed, Outcome.Error })
                text.Should().Contain($"mdc_backfill_runs_total{{source=\"{source}\",outcome=\"{outcome}\"}}");
    }

    private async Task RunOnceAsync(IHistoricalDataProvider provider, ExecutionTrigger trigger)
    {
        var config = new BackfillConfig(EnableSymbolResolution: false, EnableRateLimitRotation: false,
            Jobs: new BackfillJobsConfig(MaxConcurrentRequests: 1, MaxConcurrentPerProvider: 1, WorkerErrorRetryDelayMs: 10));
        await using var services = new BackfillServiceFactory(
                new AtomicFileWriterAdapter(), root => new JsonlBackfillBarWriter(root))
            .CreateServices(new AppConfig(DataRoot: TestDataRoot), config, TestDataRoot, [provider]);
        var schedules = new BackfillScheduleManager(NullLogger<BackfillScheduleManager>.Instance, TestDataRoot);
        var schedule = await schedules.CreateScheduleAsync(new BackfillSchedule
        {
            Name = "nightly",
            CronExpression = "0 2 * * *",
            // A missed night makes the scheduler start the run by itself as soon as it starts.
            LastExecutedAt = trigger == ExecutionTrigger.CatchUp ? DateTimeOffset.UtcNow.AddDays(-4) : null,
            BackfillType = ScheduledBackfillType.FullBackfill,
            Symbols = ["SPY"],
            LookbackDays = 7,
            MaxRetries = 0,
            PreferredProviders = [provider.Name]
        });
        await using var scheduler = new ScheduledBackfillService(
            NullLogger<ScheduledBackfillService>.Instance, schedules, services.JobManager, services.Worker, services.GapAnalyzer,
            options: new ScheduledBackfillOptions
            {
                ScheduleCheckInterval = TimeSpan.FromHours(1),
                PollInterval = TimeSpan.FromMilliseconds(20)
            });
        var completed = new TaskCompletionSource<BackfillExecutionLog>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.ExecutionCompleted += (_, execution) => completed.TrySetResult(execution);

        await scheduler.StartAsync();
        if (trigger == ExecutionTrigger.Manual)
            await scheduler.TriggerManualExecutionAsync(schedule.ScheduleId);

        var log = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        log.Trigger.Should().Be(trigger);
        // The run is counted after ExecutionCompleted; stopping waits for the execution to unwind.
        await scheduler.StopAsync();
    }

    private static (string Source, string Outcome, double Runs)[] Read()
        => (from source in new[] { Source.OnDemand, Source.Scheduled }
            from outcome in new[] { Outcome.Succeeded, Outcome.Failed, Outcome.Error, Outcome.Cancelled, Outcome.Rejected }
            select (source, outcome, PrometheusMetrics.BackfillRunsValue(source, outcome))).ToArray();

    private sealed class StubProvider(bool fails) : IHistoricalDataProvider
    {
        public string Name => "stub";
        public string DisplayName => Name;
        public string Description => string.Empty;
        public int Priority => 1;

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => fails
                ? Task.FromException<IReadOnlyList<HistoricalBar>>(new InvalidOperationException("The provider rejected the request."))
                : Task.FromResult<IReadOnlyList<HistoricalBar>>(Enumerable
                    .Range(0, to!.Value.DayNumber - from!.Value.DayNumber + 1)
                    .Select(offset => new HistoricalBar(symbol, from.Value.AddDays(offset), 10, 10, 10, 10, 10, Name))
                    .ToArray());
    }
}
