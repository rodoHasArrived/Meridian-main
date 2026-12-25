using FluentAssertions;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Decision traces are kept forever by default. With a retention configured, only the trace of a
/// run the run store records as ended before the cutoff is removed; everything else is kept.
/// </summary>
public sealed class StrategyDecisionTraceRetentionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-trace-retention", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(Now);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Options_KeepEveryTraceByDefault_AndRefuseAnUnenforceableRetention()
    {
        var defaults = new StrategyDecisionTraceRetentionOptions().Validate();
        defaults.KeepsAll.Should().BeTrue();
        defaults.SweepIntervalHours.Should().Be(24);

        new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 30 }.Validate().KeepsAll.Should().BeFalse();
        FluentActions.Invoking(() => new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 0 }.Validate())
            .Should().Throw<InvalidOperationException>().WithMessage("*RetainDaysAfterRunEnd*between 1 and 36500*");
        FluentActions.Invoking(() => new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 36_501 }.Validate())
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => new StrategyDecisionTraceRetentionOptions { SweepIntervalHours = 0 }.Validate())
            .Should().Throw<InvalidOperationException>().WithMessage("*SweepIntervalHours*");
        FluentActions.Invoking(() => new StrategyDecisionTraceRetentionOptions { SweepIntervalHours = 24 * 7 + 1 }.Validate())
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task WithoutARetention_TheSweepRemovesNothing()
    {
        var (store, runs) = Stores();
        var old = await RecordAsync(runs, StrategyRunStatus.Completed, endedDaysAgo: 3_000);
        await TraceAsync(store, old.RunId);

        var result = await new StrategyDecisionTraceRetention(store, runs, new StrategyDecisionTraceRetentionOptions(), _time).SweepAsync();

        result.Applied.Should().BeFalse();
        result.Note.Should().Contain("every trace is kept");
        (await store.LoadAsync(old.RunId)).RetainedLines.Should().Be(1);
    }

    [Fact]
    public async Task Sweep_RemovesOnlyTracesOfRunsThatEndedBeforeTheCutoff()
    {
        var (store, runs) = Stores();
        var completedLongAgo = await RecordAsync(runs, StrategyRunStatus.Completed, endedDaysAgo: 40);
        var failedLongAgo = await RecordAsync(runs, StrategyRunStatus.Failed, endedDaysAgo: 31);
        var endedRecently = await RecordAsync(runs, StrategyRunStatus.Cancelled, endedDaysAgo: 29);
        var running = await RecordAsync(runs, status: null, endedDaysAgo: null);
        var paused = StrategyRunEntry.Start("retained-strategy", "Retained", RunType.Paper) with
        {
            StartedAt = Now.AddDays(-90),
            EndedAt = Now.AddDays(-60),
            LastLifecycleEvent = StrategyRunLifecycleEventType.Paused
        };
        await runs.RecordRunAsync(paused);
        const string unknownRun = "run-the-store-does-not-know";
        foreach (var runId in new[] { completedLongAgo.RunId, failedLongAgo.RunId, endedRecently.RunId, running.RunId, paused.RunId, unknownRun })
            await TraceAsync(store, runId);

        var result = await new StrategyDecisionTraceRetention(
                store, runs, new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 30 }, _time,
                NullLogger<StrategyDecisionTraceRetention>.Instance)
            .SweepAsync();

        result.Should().Be(new StrategyDecisionTraceRetentionResult(
            Applied: true, Examined: 6, Deleted: 2, KeptNotExpired: 3, KeptUnknownRun: 1, Failed: 0));
        (await store.LoadAsync(completedLongAgo.RunId)).RetainedLines.Should().Be(0);
        (await store.LoadAsync(failedLongAgo.RunId)).RetainedLines.Should().Be(0);
        (await store.LoadAsync(endedRecently.RunId)).RetainedLines.Should().Be(1, "the run ended inside the retention");
        (await store.LoadAsync(running.RunId)).RetainedLines.Should().Be(1, "an active run keeps its trace");
        (await store.LoadAsync(paused.RunId)).RetainedLines.Should().Be(1, "a paused run can resume and continue its trace");
        (await store.LoadAsync(unknownRun)).RetainedLines.Should().Be(1, "a run the run store does not know is never assumed to have ended");

        var again = await new StrategyDecisionTraceRetention(
                store, runs, new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 30 }, _time)
            .SweepAsync();
        again.Deleted.Should().Be(0, "a second sweep finds nothing more to remove");
        again.Examined.Should().Be(4);
    }

    [Fact]
    public async Task Sweep_KeepsLiveRunTraces_UnlessLiveRunsAreIncluded()
    {
        var (store, runs) = Stores();
        var backtest = await RecordAsync(runs, StrategyRunStatus.Completed, endedDaysAgo: 400);
        var paper = await RecordAsync(runs, StrategyRunStatus.Cancelled, endedDaysAgo: 400, RunType.Paper);
        var live = await RecordAsync(runs, StrategyRunStatus.Cancelled, endedDaysAgo: 400, RunType.Live);
        foreach (var runId in new[] { backtest.RunId, paper.RunId, live.RunId })
            await TraceAsync(store, runId);

        var defaults = await new StrategyDecisionTraceRetention(
                store, runs, new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 30 }, _time)
            .SweepAsync();

        defaults.Should().Be(new StrategyDecisionTraceRetentionResult(
            Applied: true, Examined: 3, Deleted: 2, KeptNotExpired: 0, KeptUnknownRun: 0, Failed: 0, KeptLiveRun: 1));
        (await store.LoadAsync(backtest.RunId)).RetainedLines.Should().Be(0);
        (await store.LoadAsync(paper.RunId)).RetainedLines.Should().Be(0);
        (await store.LoadAsync(live.RunId)).RetainedLines.Should().Be(1, "a live run's trace explains real orders and is kept by default");

        var included = await new StrategyDecisionTraceRetention(
                store, runs, new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 30, IncludeLiveRuns = true }, _time)
            .SweepAsync();

        included.Deleted.Should().Be(1);
        included.KeptLiveRun.Should().Be(0);
        (await store.LoadAsync(live.RunId)).RetainedLines.Should().Be(0);
    }

    [Fact]
    public async Task Sweep_KeepsAFileItCannotAttributeToARun()
    {
        var (store, runs) = Stores();
        var old = await RecordAsync(runs, StrategyRunStatus.Completed, endedDaysAgo: 400);
        await TraceAsync(store, old.RunId);
        var directory = Path.Combine(_root, "strategies", "decision-traces");
        var foreign = Path.Combine(directory, "not-a-run-history.jsonl");
        await File.WriteAllTextAsync(foreign, "this is not a decision trace line\n");
        // A history whose name is not the hash of the run it names is not this store's file for that run.
        var misnamed = Path.Combine(directory, "misnamed.jsonl");
        File.Copy(store.PathFor(old.RunId), misnamed);

        (await store.ListRunIdsAsync()).Should().Equal(old.RunId);
        var result = await new StrategyDecisionTraceRetention(
                store, runs, new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 1 }, _time)
            .SweepAsync();

        result.Deleted.Should().Be(1);
        File.Exists(foreign).Should().BeTrue();
        File.Exists(misnamed).Should().BeTrue();
    }

    [Fact]
    public async Task HostedService_ExitsAtOnceWhenEveryTraceIsKept_AndSweepsWhenARetentionIsSet()
    {
        var (store, runs) = Stores();
        var old = await RecordAsync(runs, StrategyRunStatus.Completed, endedDaysAgo: 10);
        await TraceAsync(store, old.RunId);

        var keepAll = new StrategyDecisionTraceRetentionHostedService(
            new StrategyDecisionTraceRetention(store, runs, new StrategyDecisionTraceRetentionOptions(), _time),
            NullLogger<StrategyDecisionTraceRetentionHostedService>.Instance, _time);
        (await keepAll.SweepOnceAsync(CancellationToken.None)).Should().BeFalse();
        (await store.LoadAsync(old.RunId)).RetainedLines.Should().Be(1);

        var retaining = new StrategyDecisionTraceRetentionHostedService(
            new StrategyDecisionTraceRetention(store, runs, new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 7 }, _time),
            NullLogger<StrategyDecisionTraceRetentionHostedService>.Instance, _time);
        (await retaining.SweepOnceAsync(CancellationToken.None)).Should().BeTrue();
        (await store.LoadAsync(old.RunId)).RetainedLines.Should().Be(0);
    }

    [Fact]
    public async Task HostedService_LogsAFailedSweep_InsteadOfStoppingTheHost()
    {
        var (store, _) = Stores();
        await TraceAsync(store, "any-run");
        var service = new StrategyDecisionTraceRetentionHostedService(
            new StrategyDecisionTraceRetention(store, new ThrowingRepository(),
                new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 7 }, _time),
            NullLogger<StrategyDecisionTraceRetentionHostedService>.Instance, _time);

        (await service.SweepOnceAsync(CancellationToken.None)).Should().BeTrue();
        (await store.LoadAsync("any-run")).RetainedLines.Should().Be(1);
    }

    [Fact]
    public async Task Retention_OfAStoreItCannotSweep_IsNotApplied()
    {
        var result = await new StrategyDecisionTraceRetention(
                store: null, new StrategyRunStore(), new StrategyDecisionTraceRetentionOptions { RetainDaysAfterRunEnd = 7 }, _time)
            .SweepAsync();

        result.Applied.Should().BeFalse();
        result.Note.Should().Contain("cannot be swept");
    }

    private (JsonlStrategyDecisionTraceStore Store, StrategyRunStore Runs) Stores() =>
        (new JsonlStrategyDecisionTraceStore(_root), new StrategyRunStore());

    private static async Task<StrategyRunEntry> RecordAsync(
        StrategyRunStore runs, StrategyRunStatus? status, int? endedDaysAgo, RunType runType = RunType.Backtest)
    {
        var entry = StrategyRunEntry.Start("retained-strategy", "Retained", runType) with { StartedAt = Now.AddDays(-5_000) };
        if (status is { } terminal)
            entry = entry with { EndedAt = Now.AddDays(-endedDaysAgo!.Value), TerminalStatus = terminal };
        await runs.RecordRunAsync(entry);
        return entry;
    }

    private static async Task TraceAsync(JsonlStrategyDecisionTraceStore store, string runId)
    {
        var record = StrategyDecisionTraceStoreTests.Decision("SPY", StrategyDecisionOutcome.Enter);
        await store.AppendAsync(runId,
            [new StoredStrategyDecisionTrace(StoredStrategyDecisionTraceKinds.Decision, runId, 1, Now, record)]);
    }

    private sealed class ThrowingRepository : IStrategyRepository
    {
        public Task RecordRunAsync(StrategyRunEntry entry, CancellationToken ct = default) => Task.CompletedTask;
        public IAsyncEnumerable<StrategyRunEntry> GetRunsAsync(string strategyId, CancellationToken ct = default) => throw new IOException("run store offline");
        public Task<StrategyRunEntry?> GetLatestRunAsync(string strategyId, CancellationToken ct = default) => throw new IOException("run store offline");
        public Task<IReadOnlyList<StrategyRunEntry>> GetRunsByIdsAsync(IReadOnlyCollection<string> runIds, CancellationToken ct = default) =>
            throw new IOException("run store offline");
    }
}
