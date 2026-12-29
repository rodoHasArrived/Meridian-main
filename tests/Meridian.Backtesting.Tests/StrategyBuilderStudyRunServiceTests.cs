using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Background walk-forward studies over the synthetic dip weeks: start, leave, return, cancel, a
/// restart, a second host on the same data, and two tenants on one worker.
/// </summary>
public sealed class StrategyBuilderStudyRunServiceTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private static readonly DateOnly Start = new(2021, 3, 1);

    private readonly string _root = Directory.CreateTempSubdirectory("meridian-study-runs-").FullName;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));

    public StrategyBuilderStudyRunServiceTests() => StoreWeeks([101, 102, 99]);

    private CancellationToken Ct => _timeout.Token;

    public void Dispose()
    {
        _timeout.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task CompletedRun_StoresTheSameResultAsTheStudyRunOnThePage()
    {
        await using var host = await StartAsync();
        var request = Study();

        var started = await SubmitAsync(host, request);
        started.Status.Should().Be(StrategyBuilderStudyRunStatus.Queued);
        started.BacktestsPlanned.Should().Be(6, "two windows of two combinations and one test each");
        var done = await UntilAsync(host, started.RunId, StrategyBuilderStudyRunStatus.Completed);

        var (_, stored, _) = await host.Service.ReadResultAsync(Tenant, Company, started.RunId, Ct);
        var inline = await host.Research.WalkForwardAsync(request, Ct);
        Encoding.UTF8.GetString(stored!).Should().Be(
            JsonSerializer.Serialize(inline, StrategyBuilderJsonContext.Default.StrategyBuilderWalkForwardResponse));
        inline.Windows!.Should().HaveCount(2).And.OnlyContain(window => window.Test!.Summary != null);
        done.StartedAt.Should().NotBeNull();
        done.FinishedAt.Should().NotBeNull();
        done.DefinitionName.Should().Be("Buy the weekly dip");
        (await host.Service.GetAsync(Tenant, Company, started.RunId, Ct)).Detail!.Request.TrainingDays.Should().Be(7);
    }

    [Theory]
    [InlineData(95, 6)]
    [InlineData(-1, 6)]
    public async Task Progress_CountsEveryBacktestAndWindow_AndNeverPassesThePlan(double threshold, int planned)
    {
        // The second case stores only one week, so the second window has no usable training choice.
        if (threshold < 0)
            StoreWeeks([101]);
        await using var host = Host(run: false);
        var reports = new ConcurrentQueue<StrategyBuilderStudyProgress>();

        var response = await host.Research.WalkForwardAsync(Study(), new Recorder(reports), Ct);

        reports.First().Should().Be(new StrategyBuilderStudyProgress(0, 2, 0, planned));
        reports.Should().OnlyContain(report => report.BacktestsFinished <= report.BacktestsPlanned && report.Windows == 2);
        reports.Max(report => report.WindowsCompleted).Should().Be(2);
        var skipped = response.Windows!.Count(window => window.Test is null);
        skipped.Should().Be(threshold < 0 ? 1 : 0);
        reports.Max(report => report.BacktestsFinished).Should().Be(planned - skipped);
    }

    [Fact]
    public async Task LeavingAndReturning_ShowsProgressWhileItRuns()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var run = await SubmitAsync(host, Study());
        await hold.Entered(Ct);

        var listed = (await host.Service.ListAsync(Tenant, Company, Ct)).Runs.Should().ContainSingle().Which;

        listed.Status.Should().Be(StrategyBuilderStudyRunStatus.Running);
        listed.Progress.Should().Be(new StrategyBuilderStudyProgress(0, 2, 0, 6));
        listed.FinishedAt.Should().BeNull();
        (await host.Service.ReadResultAsync(Tenant, Company, run.RunId, Ct)).Result.Should().BeNull();
        hold.Release();
        (await UntilAsync(host, run.RunId, StrategyBuilderStudyRunStatus.Completed)).Progress.Should().BeNull();
    }

    [Fact]
    public async Task CancelRunning_StopsIt_KeepsNoResult_AndNamesWhoAsked()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var run = await SubmitAsync(host, Study());
        await hold.Entered(Ct);

        var (accepting, asked) = await host.Service.CancelAsync(Tenant, Company, "second-researcher", run.RunId, Ct);
        accepting.Should().BeTrue();
        asked!.Status.Should().Be(StrategyBuilderStudyRunStatus.Running, "it has been asked to stop and has not stopped yet");
        asked.CancelRequestedBy.Should().Be("second-researcher");
        hold.Release();

        var cancelled = await UntilAsync(host, run.RunId, StrategyBuilderStudyRunStatus.Cancelled);
        cancelled.CancelRequestedBy.Should().Be("second-researcher");
        cancelled.FinishedAt.Should().NotBeNull();
        ResultFiles().Should().BeEmpty();
        var again = await host.Service.CancelAsync(Tenant, Company, "someone-else", run.RunId, Ct);
        again.Run!.CancelRequestedBy.Should().Be("second-researcher", "a finished study does not change");
    }

    [Fact]
    public async Task CancelQueued_NeverStartsIt_AndCancelCompleted_ChangesNothing()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var first = await SubmitAsync(host, Study());
        await hold.Entered(Ct);
        var second = await SubmitAsync(host, Study());
        second.WaitsForOwnStudy.Should().BeTrue();

        var (_, cancelled) = await host.Service.CancelAsync(Tenant, Company, "researcher", second.RunId, Ct);
        cancelled!.Status.Should().Be(StrategyBuilderStudyRunStatus.Cancelled);
        hold.Release();
        var completed = await UntilAsync(host, first.RunId, StrategyBuilderStudyRunStatus.Completed);

        var third = await SubmitAsync(host, Study());
        await UntilAsync(host, third.RunId, StrategyBuilderStudyRunStatus.Completed);
        (await UntilAsync(host, second.RunId, StrategyBuilderStudyRunStatus.Cancelled)).StartedAt.Should().BeNull();
        var (_, unchanged) = await host.Service.CancelAsync(Tenant, Company, "researcher", first.RunId, Ct);
        unchanged.Should().Be(completed);
    }

    [Fact]
    public async Task HostStopsMidRun_NextStartSaysInterrupted_DoesNotRerun_AndRunsWhatWasWaiting()
    {
        StrategyBuilderStudyRunSummary running, cancelling, waiting;
        using (var hold = new Hold())
        {
            var host = await StartAsync(hold);
            running = await SubmitAsync(host, Study());
            await hold.Entered(Ct);
            waiting = await SubmitAsync(host, Study());
            var stop = host.Service.StopAsync(Ct);
            hold.Release();
            await stop;
            await host.DisposeAsync();
        }

        // A result written just before the host died, whose record never said so.
        var directory = Directory.GetDirectories(StudyRoot()).Single();
        await File.WriteAllTextAsync(Path.Combine(directory, $"{running.RunId}.result.json"), "{}", Ct);
        // A study that had been asked to stop when the host died.
        cancelling = running with { RunId = Guid.NewGuid().ToString("N") };
        var record = await File.ReadAllTextAsync(Path.Combine(directory, $"{running.RunId}.json"), Ct);
        record.Should().Contain("\"status\":\"Running\"");
        await File.WriteAllTextAsync(Path.Combine(directory, $"{cancelling.RunId}.json"),
            record.Replace(running.RunId, cancelling.RunId, StringComparison.Ordinal)
                .Replace("\"cancelRequestedAt\":null", "\"cancelRequestedAt\":\"2026-01-05T10:00:00+00:00\"", StringComparison.Ordinal), Ct);

        await using var next = await StartAsync();
        await UntilAsync(next, waiting.RunId, StrategyBuilderStudyRunStatus.Completed);

        var interrupted = await UntilAsync(next, running.RunId, StrategyBuilderStudyRunStatus.Interrupted);
        interrupted.InterruptionNoticedAt.Should().NotBeNull();
        interrupted.FinishedAt.Should().BeNull("when the host stopped is not known");
        (await next.Service.ReadResultAsync(Tenant, Company, running.RunId, Ct)).Result.Should().BeNull();
        ResultFiles().Should().ContainSingle().Which.Should().Contain(waiting.RunId);
        await UntilAsync(next, cancelling.RunId, StrategyBuilderStudyRunStatus.Cancelled);
    }

    [Fact]
    public async Task RecordLockedAtStartUp_IsReadAgain_AndStillNamedInterrupted()
    {
        StrategyBuilderStudyRunSummary running;
        using (var hold = new Hold())
        {
            var host = await StartAsync(hold);
            running = await SubmitAsync(host, Study());
            await hold.Entered(Ct);
            var stop = host.Service.StopAsync(Ct);
            hold.Release();
            await stop;
            await host.DisposeAsync();
        }

        await using var next = Host(run: false);
        await using (LockRecord(running.RunId))
        {
            await next.Service.StartAsync(Ct);
            await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
            next.Service.AcceptingRuns.Should().BeFalse("a study may still need its state corrected");
        }

        await UntilAsync(next, running.RunId, StrategyBuilderStudyRunStatus.Interrupted);
    }

    [Fact]
    public async Task QueuedRecordLockedWhenItsTurnComes_StaysInTheQueue_BehindTheOthers()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var first = await SubmitAsync(host, Study());
        await hold.Entered(Ct);
        var locked = await SubmitAsync(host, Study());
        var behind = await SubmitAsync(host, Study());

        await using (LockRecord(locked.RunId))
        {
            hold.Release();
            await UntilAsync(host, first.RunId, StrategyBuilderStudyRunStatus.Completed);
            await UntilAsync(host, behind.RunId, StrategyBuilderStudyRunStatus.Completed);
        }

        await UntilAsync(host, locked.RunId, StrategyBuilderStudyRunStatus.Completed);
    }

    [Fact]
    public async Task RecordLockedWhenAStudyStops_KeepsWhoCancelledIt()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var run = await SubmitAsync(host, Study());
        await hold.Entered(Ct);
        (await host.Service.CancelAsync(Tenant, Company, "second researcher", run.RunId, Ct)).Run!.CancelRequestedAt.Should().NotBeNull();

        await using (LockRecord(run.RunId))
        {
            hold.Release();
            await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        }

        (await UntilAsync(host, run.RunId, StrategyBuilderStudyRunStatus.Cancelled)).CancelRequestedBy.Should().Be("second researcher");
    }

    [Fact]
    public async Task RecordDamagedWhileItsStudyRuns_IsLeftAsItIs_AndTheNextStudyRuns()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var run = await SubmitAsync(host, Study());
        await hold.Entered(Ct);
        var next = await SubmitAsync(host, Study());
        await File.WriteAllTextAsync(RecordFile(run.RunId), "{ damaged", Ct);

        hold.Release();
        await UntilAsync(host, next.RunId, StrategyBuilderStudyRunStatus.Completed);

        (await File.ReadAllTextAsync(RecordFile(run.RunId), Ct)).Should().Be("{ damaged");
    }

    [Fact]
    public async Task SecondHostOnTheSameData_LeavesTheRunningStudyAlone_AndTakesOverAfterTheFirstStops()
    {
        using var hold = new Hold();
        var first = await StartAsync(hold);
        var run = await SubmitAsync(first, Study());
        await hold.Entered(Ct);

        await using var second = Host();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        var seen = await second.Service.ListAsync(Tenant, Company, Ct);
        seen.AcceptingRuns.Should().BeFalse();
        seen.Runs.Should().ContainSingle().Which.Status.Should().Be(StrategyBuilderStudyRunStatus.Running);
        seen.Runs[0].Progress.Should().BeNull("only the host running it knows how far it has got");
        (await second.Service.SubmitAsync(Tenant, Company, "researcher", Guid.NewGuid(), Study(), Ct)).Status
            .Should().Be(StrategyBuilderStudyRunSubmitStatus.NotAccepting);
        (await second.Service.CancelAsync(Tenant, Company, "researcher", run.RunId, Ct)).Accepting.Should().BeFalse();

        hold.Release();
        await UntilAsync(first, run.RunId, StrategyBuilderStudyRunStatus.Completed);
        await first.DisposeAsync();
        await AcceptingAsync(second);
        await UntilAsync(second, (await SubmitAsync(second, Study())).RunId, StrategyBuilderStudyRunStatus.Completed);
    }

    [Fact]
    public async Task Submission_IsIdempotent_ConflictsOnADifferentRequest_AndIsLimited()
    {
        using var hold = new Hold();
        await using var host = await StartAsync(hold);
        var id = Guid.NewGuid();
        var first = await host.Service.SubmitAsync(Tenant, Company, "researcher", id, Study(), Ct);
        await hold.Entered(Ct);

        var resent = await host.Service.SubmitAsync(Tenant, Company, "researcher", id, Study(), Ct);
        resent.Status.Should().Be(StrategyBuilderStudyRunSubmitStatus.Accepted);
        resent.Run!.RunId.Should().Be(first.Run!.RunId);
        (await host.Service.SubmitAsync(Tenant, Company, "researcher", id, Study() with { EmbargoDays = 1 }, Ct)).Status
            .Should().Be(StrategyBuilderStudyRunSubmitStatus.Conflict);
        for (var index = 1; index < StrategyBuilderStudyRunService.MaxOutstanding; index++)
            await SubmitAsync(host, Study());
        (await host.Service.SubmitAsync(Tenant, Company, "researcher", Guid.NewGuid(), Study(), Ct)).Status
            .Should().Be(StrategyBuilderStudyRunSubmitStatus.QueueFull);

        var other = await host.Service.SubmitAsync("tenant-b", "company-b", "researcher", Guid.NewGuid(), Study(), Ct);
        other.Status.Should().Be(StrategyBuilderStudyRunSubmitStatus.Accepted, "the limit is per company");
        other.Run!.WaitsForOwnStudy.Should().BeFalse("another company's queue is not this company's business");
        (await host.Service.ListAsync("tenant-b", "company-b", Ct)).Runs.Should().ContainSingle();
        hold.Release();
        await UntilAsync(host, other.Run.RunId, StrategyBuilderStudyRunStatus.Completed, "tenant-b", "company-b");
    }

    [Fact]
    public async Task RefusedPlan_HasTheInlineErrorText_AndStoresNothing()
    {
        await using var host = await StartAsync();
        var invalid = Study() with { TestDays = 400 };

        var submission = await host.Service.SubmitAsync(Tenant, Company, "researcher", Guid.NewGuid(), invalid with { TrainingDays = 400 }, Ct);

        submission.Status.Should().Be(StrategyBuilderStudyRunSubmitStatus.Refused);
        submission.Refusal!.Error.Should().Be((await host.Research.WalkForwardAsync(invalid with { TrainingDays = 400 }, Ct)).Error);
        (await host.Service.ListAsync(Tenant, Company, Ct)).Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task StudyWithNoTestResult_Fails_WithTheReason()
    {
        await using var host = await StartAsync();
        var request = Study();

        var run = await SubmitAsync(host, request with { Backtest = request.Backtest! with { InitialCash = 0m } });

        var failed = await UntilAsync(host, run.RunId, StrategyBuilderStudyRunStatus.Failed);
        failed.Message.Should().StartWith("No window produced a test result.").And.Contain("Initial cash must be positive");
        ResultFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task OneWorker_RunsTenantAThenTenantB_AndBNeverReadsTenantAsDataset()
    {
        var economics = new FileFredEconomicDatasetStore(_root);
        var owned = await economics.RetainAsync(Tenant, Company, "researcher", Rates(5.5m), Binding, Ct);
        var others = await economics.RetainAsync("tenant-b", "company-b", "researcher", Rates(4m), Binding, Ct);
        // The host has no request scope while the worker runs, exactly as in the web host.
        await using var host = await StartAsync(economics: economics, hostScope: () => null);
        var onA = Study(owned.ReceiptSha256);

        var a = await SubmitAsync(host, onA);
        var leak = await SubmitAsync(host, onA, "tenant-b", "company-b");
        var sameTenant = await SubmitAsync(host, onA, Tenant, "company-b");
        var b = await SubmitAsync(host, Study(others.ReceiptSha256), "tenant-b", "company-b");
        var last = await SubmitAsync(host, onA);

        await UntilAsync(host, last.RunId, StrategyBuilderStudyRunStatus.Completed);
        await UntilAsync(host, a.RunId, StrategyBuilderStudyRunStatus.Completed);
        await UntilAsync(host, b.RunId, StrategyBuilderStudyRunStatus.Completed, "tenant-b", "company-b");
        foreach (var (run, tenant) in new[] { (leak, "tenant-b"), (sameTenant, Tenant) })
        {
            var failed = await UntilAsync(host, run.RunId, StrategyBuilderStudyRunStatus.Failed, tenant, "company-b");
            failed.Message.Should().Contain("not available in this scope").And.NotContain("5.5").And.NotContain(Company);
        }

        (await host.Service.GetAsync("tenant-b", "company-b", a.RunId, Ct)).Detail.Should().BeNull();
        (await host.Service.CancelAsync("tenant-b", "company-b", "researcher", a.RunId, Ct)).Run.Should().BeNull();
        (await host.Service.ReadResultAsync("tenant-b", "company-b", a.RunId, Ct)).Status.Should().BeNull();
    }

    [Fact]
    public async Task HostSignedInToOneCompany_LeavesAnotherCompanysStudyWaiting()
    {
        (string, string)? signedIn = (Tenant, Company);
        await using var host = await StartAsync(hostScope: () => signedIn);
        var theirs = await SubmitAsync(host, Study(), "tenant-b", "company-b");
        var mine = await SubmitAsync(host, Study());

        await UntilAsync(host, mine.RunId, StrategyBuilderStudyRunStatus.Completed);
        (await host.Service.ListAsync("tenant-b", "company-b", Ct)).Runs.Should().ContainSingle()
            .Which.Status.Should().Be(StrategyBuilderStudyRunStatus.Queued);
        signedIn = null;
        await UntilAsync(host, theirs.RunId, StrategyBuilderStudyRunStatus.Completed, "tenant-b", "company-b");
    }

    [Fact]
    public async Task WorkerScope_RefusesNestingAndAnotherHostScope_AndIsGoneAfterDispose()
    {
        (string, string)? hostScope = null;
        await using var host = Host(hostScope: () => hostScope, run: false);

        using (host.Backtests.UseScope(Tenant, Company))
        {
            var nested = () => host.Backtests.UseScope(Tenant, Company);
            nested.Should().Throw<InvalidOperationException>();
        }

        hostScope = ("tenant-b", "company-b");
        var different = () => host.Backtests.UseScope(Tenant, Company);
        different.Should().Throw<InvalidOperationException>();
        using (host.Backtests.UseScope("tenant-b", "company-b"))
        {
        }
    }

    private static readonly FredEconomicConnectorBinding Binding =
        new("connection-" + new string('a', 24), "runtime-" + new string('b', 24), "Production");

    private static FredEconomicDataset Rates(decimal value)
    {
        var from = new DateOnly(2021, 1, 1);
        var through = new DateOnly(2021, 3, 31);
        var raw = FormattableString.Invariant($"{{\"value\":\"{value}\"}}");
        var evidence = new FredEconomicEvidence(raw, Sha256Digest.ComputeUtf8(raw));
        return new(new("DFF", from, through, FredEconomicAcquisitionMode.AllVintages, through),
            new DateTimeOffset(2021, 4, 1, 0, 0, 0, TimeSpan.Zero),
            [new(new(2021, 2, 1), through, 1, "Percent", "Monthly", "Not Seasonally Adjusted",
                [new(new(2021, 1, 31), new(2021, 2, 1), through, value.ToString(CultureInfo.InvariantCulture), value)], evidence, [evidence])]);
    }

    private static StrategyBuilderWalkForwardRequest Study(string? receipt = null) => new(
        new StrategyBuilderBacktestRequest(
            new StrategyDefinition
            {
                Name = "Buy the weekly dip",
                Instruments = [new() { Alias = "X", Symbol = "DIP" }],
                Parameters = new Dictionary<string, double> { ["threshold"] = 70 },
                Series = receipt is null ? [] : [new() { Name = "macro", EconomicInput = new(receipt, "Percent", 90) }],
                Rules =
                [
                    new()
                    {
                        Name = "dip",
                        Entry = "X.close < threshold",
                        Notional = "0.5 * portfolio_value",
                        Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                        Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
                    }
                ]
            },
            Start, new DateOnly(2021, 3, 21), InitialCash: 100_000m, MaxParticipationRate: 0m, CommissionPerShare: 0m,
            CommissionMinimum: 0m, SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly),
        [new("threshold", [70, 95])], TrainingDays: 7, TestDays: 7);

    private async Task<TestHost> StartAsync(
        Hold? hold = null, FileFredEconomicDatasetStore? economics = null, Func<(string, string)?>? hostScope = null)
    {
        var host = Host(hold, economics, hostScope);
        await AcceptingAsync(host);
        return host;
    }

    private TestHost Host(
        Hold? hold = null, FileFredEconomicDatasetStore? economics = null, Func<(string, string)?>? hostScope = null, bool run = true)
    {
        var backtests = new StrategyBuilderBacktestService(
            _ =>
            {
                hold?.Wait();
                return new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions { RootPath = _root }));
            },
            _root, economicStore: economics, economicScope: hostScope);
        var research = new StrategyBuilderResearchService(backtests);
        var service = new StrategyBuilderStudyRunService(
            new StrategyBuilderStudyRunStore(_root), research, backtests, NullLogger<StrategyBuilderStudyRunService>.Instance);
        if (run)
            service.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return new TestHost(service, research, backtests);
    }

    private async Task AcceptingAsync(TestHost host)
    {
        while (!host.Service.AcceptingRuns)
            await Task.Delay(20, Ct);
    }

    private async Task<StrategyBuilderStudyRunSummary> SubmitAsync(
        TestHost host, StrategyBuilderWalkForwardRequest request, string tenant = Tenant, string company = Company)
    {
        var submission = await host.Service.SubmitAsync(tenant, company, "researcher", Guid.NewGuid(), request, Ct);
        submission.Status.Should().Be(StrategyBuilderStudyRunSubmitStatus.Accepted, submission.Refusal?.Error);
        return submission.Run!;
    }

    private async Task<StrategyBuilderStudyRunSummary> UntilAsync(
        TestHost host, string runId, StrategyBuilderStudyRunStatus status, string tenant = Tenant, string company = Company)
    {
        while (true)
        {
            var run = (await host.Service.GetAsync(tenant, company, runId, Ct)).Detail!.Run;
            if (run.Status == status)
                return run;
            if (run.Status is not (StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running))
                run.Status.Should().Be(status, run.Message);
            await Task.Delay(20, Ct);
        }
    }

    private string StudyRoot() => Path.Combine(_root, "strategies", "builder-study-runs");

    private string RecordFile(string runId) => Directory.GetFiles(StudyRoot(), $"{runId}.json", SearchOption.AllDirectories).Single();

    /// <summary>Holds a record so that any other read of it fails, as a file scanner can.</summary>
    private FileStream LockRecord(string runId) => new(RecordFile(runId), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private string[] ResultFiles() => Directory.GetFiles(StudyRoot(), "*.result.json", SearchOption.AllDirectories);

    private void StoreWeeks(decimal[] exitPrices)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var week = 0; week < exitPrices.Length; week++)
        {
            for (var day = 0; day < 5; day++)
            {
                var price = day switch { 0 => 80m, 1 => 100m, _ => exitPrices[week] };
                csv.Append(CultureInfo.InvariantCulture, $"{Start.AddDays(7 * week + day):yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
            }
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, "DIP", "ALPHA", HistoricalPriceBasis.Raw);
        var directory = Directory.CreateDirectory(Path.Combine(_root, "DIP", "HistoricalBar"));
        File.WriteAllLines(Path.Combine(directory.FullName, "bars_alpha_2021-03-01.jsonl"), bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "ALPHA", bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions)));
    }

    private sealed record TestHost(
        StrategyBuilderStudyRunService Service, StrategyBuilderResearchService Research, StrategyBuilderBacktestService Backtests) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
        }
    }

    private sealed class Recorder(ConcurrentQueue<StrategyBuilderStudyProgress> reports) : IProgress<StrategyBuilderStudyProgress>
    {
        public void Report(StrategyBuilderStudyProgress value) => reports.Enqueue(value);
    }

    /// <summary>Holds every backtest at its start until released.</summary>
    private sealed class Hold : IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered(CancellationToken ct) => _entered.Task.WaitAsync(ct);

        public void Release() => _gate.Set();

        public void Wait()
        {
            _entered.TrySetResult();
            _gate.Wait();
        }

        public void Dispose() => _gate.Set();
    }
}
