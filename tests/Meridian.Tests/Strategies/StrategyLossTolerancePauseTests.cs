using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Tokens = Meridian.Contracts.Workstation.StrategyRunMonitoringTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// What happens when a running run passes its loss tolerance, by what its draft chose. The run
/// buys 1,000 at 100 with 100,000 of capital, so a price of 90 at a day close is a fall of 10,000.
/// The draft states a tolerance of 8,500. The engine, the lifecycle, the stores and the worker are
/// the real ones; prices and order responses are synthetic.
/// </summary>
public sealed class StrategyLossTolerancePauseTests : IAsyncLifetime
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-loss-tolerance-pause", Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _firstDay = new(DateTime.UtcNow.Date.AddHours(15), TimeSpan.Zero);
    private readonly StrategyRunStore _runs = new();
    private readonly LiveMarketEventHub _hub = new();
    private LiveMarketDataCache _cache = new();
    private readonly ExecutionSdk.IOrderManager _orders = Substitute.For<ExecutionSdk.IOrderManager>();
    private readonly JsonlPromotionRecordStore _promotions;
    private readonly StrategyDeploymentDraftService _drafts;
    private readonly JsonlStrategyRunObservationStore _store;
    private readonly StrategyArtifactRegistry _artifacts;
    private Host _host;
    private long _sequence;

    public StrategyLossTolerancePauseTests()
    {
        _promotions = new JsonlPromotionRecordStore(Path.Combine(_root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance);
        _drafts = new StrategyDeploymentDraftService(_runs, new JsonlStrategyDeploymentDraftStore(_root), _promotions);
        _store = new JsonlStrategyRunObservationStore(_root);
        _orders.PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Filled(call.ArgAt<ExecutionSdk.OrderRequest>(0)));
        _artifacts = new StrategyArtifactRegistry(_root);
        _host = CreateHost(hasBought: false);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>Passed, paused, resumed at the same loss, a host restart, and a larger loss.</summary>
    [Fact]
    public async Task DraftThatAsksForAPause_PausesTheRunOnce_AndAgainOnlyForALargerFall()
    {
        var runId = await DeployAsync("pause");
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await PublishAsync(day: 1, 90m);

        var paused = await WaitForRunAsync(runId, run => run.TerminalStatus == StrategyRunStatus.Paused);
        paused.ActorId.Should().Be("loss-tolerance-pause");
        paused.Reason.Should().Contain("10000.00").And.Contain("8500.00").And.Contain("asks for a pause");
        paused.LossTolerancePausedAtFall.Should().Be(10_000m);
        paused.EndedAt.Should().BeNull("a pause does not end the run");
        _host.Engine.PausedRunIds.Should().Equal(runId);
        var reading = await ReadAsync(runId);
        reading.Activity.Status.Should().Be(Tokens.ActivityPaused);
        reading.Activity.Detail.Should().Contain("Paused automatically");
        Exceeded(reading).Detail.Should().Contain("The run was paused, as the draft asks.");
        reading.Observations[0].OpenPositions.Should().Be(1);
        await _orders.Received(1).PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>());
        await _orders.DidNotReceive().CancelAllAsync(Arg.Any<CancellationToken>());
        await _orders.DidNotReceive().CancelOrderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        // An operator resumes it. The loss is unchanged at the next close, so it keeps running.
        (await _host.Engine.ResumeRunAsync(runId)).Should().BeTrue();
        await PublishAsync(day: 2, 90m);
        await WaitForObservationsAsync(runId, 3);
        (await _host.Worker.PauseIfAskedAsync(runId, CancellationToken.None)).Should().BeFalse();
        Exceeded(await ReadAsync(runId)).Detail.Should().Contain("paused at a fall of 10000.00 and resumed since");

        // The price falls further: 15,000.
        await PublishAsync(day: 3, 85m);
        (await WaitForRunAsync(runId, run => run.LossTolerancePausedAtFall == 15_000m)).TerminalStatus.Should().Be(StrategyRunStatus.Paused);

        // Resumed again, then the host restarts: the accepted loss is still known.
        (await _host.Engine.ResumeRunAsync(runId)).Should().BeTrue();
        await _host.StopAsync();
        _host = CreateHost(hasBought: true);
        await _host.StartAsync(runId);
        await WaitForObservationsAsync(runId, 6);
        (await _host.Worker.PauseIfAskedAsync(runId, CancellationToken.None)).Should().BeFalse();
        var restarted = (await _runs.GetRunByIdAsync(runId))!;
        restarted.LossTolerancePausedAtFall.Should().Be(15_000m);
        restarted.TerminalStatus.Should().NotBe(StrategyRunStatus.Paused);
        _host.Engine.PausedRunIds.Should().BeEmpty();

        // It holds its position, so the engine cannot measure what it loses from here. That is said.
        reading = await ReadAsync(runId);
        reading.Findings.Should().Contain(finding =>
            finding.Code == Tokens.FindingPauseCannotAct && finding.Severity == Tokens.SeverityReview);
    }

    /// <summary>
    /// The run holds 1,000 bought at 100 when its host stops at a price of 93, a fall of 7,000. After
    /// the restart the price is 90 at a day close: 10,000 in all, and only 3,000 since the restart.
    /// </summary>
    [Fact]
    public async Task HostRestartWithAnOpenPosition_KeepsMeasuringTheRun_AndPausesItWhenTheWholeFallPassesTheTolerance()
    {
        var journals = new FileLedgerJournalLogFactory(Path.Combine(_root, "journals"));
        // A restored paper book: it still shows the holding to the restarted strategy.
        var portfolio = new PaperTradingPortfolio(100_000m);
        var runId = await DeployAsync("pause");
        await _host.StopAsync();
        _host = CreateHost(hasBought: false, journals: journals, portfolio: portfolio);
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await PublishAsync(day: 1, 93m);
        portfolio.ApplyFill(new ExecutionSdk.ExecutionReport
        {
            OrderId = "synthetic",
            Symbol = "AAPL",
            Side = ExecutionSdk.OrderSide.Buy,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            OrderQuantity = 1_000m,
            FilledQuantity = 1_000m,
            FillPrice = 100m,
            Timestamp = DateTimeOffset.UtcNow
        });
        await _host.StopAsync();

        _cache = new LiveMarketDataCache();
        _host = CreateHost(hasBought: true, journals: journals, portfolio: portfolio);
        await _host.StartAsync(runId);
        await WaitForObservationsAsync(runId, 4);
        var opened = (await _store.LoadAsync(runId)).Observations[^1];
        (opened.Kind, opened.ContinuesRunBook, opened.RunBookGap).Should().Be((Tokens.ObservationOpened, true, (string?)null));
        (opened.StartingCapital, opened.Equity, opened.FillCount).Should().Be((93_000m, 93_000m, 0),
            "the holding keeps its last price until the feed gives another; its fill price would show 100,000");
        (await ReadAsync(runId)).Findings.Should().NotContain(finding => finding.Code == Tokens.FindingPauseCannotAct);

        await PublishAsync(day: 2, 93m);
        await PublishAsync(day: 3, 90m);

        var paused = await WaitForRunAsync(runId, run => run.TerminalStatus == StrategyRunStatus.Paused);
        paused.LossTolerancePausedAtFall.Should().Be(10_000m);
        await _orders.Received(1).PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>());

        // Paused and still holding, the host restarts again. The fall is still measured.
        await _host.StopAsync();
        _cache = new LiveMarketDataCache();
        _host = CreateHost(hasBought: true, journals: journals, portfolio: portfolio);
        await _host.StartAsync(runId);
        await WaitForObservationsAsync(runId, 7);
        var reading = await ReadAsync(runId);
        reading.Activity.Status.Should().Be(Tokens.ActivityPaused);
        reading.Tolerance.MaxDrawdown.Should().Be(10_000m);
        reading.Observations[0].ContinuesRunBook.Should().BeTrue();

        // Ended, the retained result is the whole run's.
        (await _host.Engine.StopRunAsync(runId)).Should().BeTrue();
        var result = (await WaitForRunAsync(runId, run => run.EndedAt is not null)).Metrics!;
        (result.Metrics.InitialCapital, result.Metrics.FinalEquity, result.Metrics.NetPnl).Should().Be((100_000m, 90_000m, -10_000m));
        (result.Metrics.MaxDrawdown, result.Metrics.MaxDrawdownPercent).Should().Be((10_000m, 0.10m));
        result.Fills.Should().ContainSingle();
        result.EngineMetadata!.CoverageWarnings.Should().Contain(warning => warning.Contains("covers the run from its first activation"));
    }

    [Fact]
    public async Task ApprovalThatCannotBeRead_IsReported_AndIsNotTakenForAWarning()
    {
        var runId = await DeployAsync("pause");
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await WaitForObservationsAsync(runId, 1);
        foreach (var file in Directory.GetFiles(_root, "*draft*", SearchOption.AllDirectories).Where(static file => file.EndsWith(".jsonl", StringComparison.Ordinal)))
            await File.WriteAllTextAsync(file, "{ truncated\n");

        (await ReadAsync(runId)).Findings.Should().ContainSingle(finding => finding.Code == Tokens.FindingApprovalUnreadable)
            .Which.Severity.Should().Be(Tokens.SeverityReview);
        var pause = () => _host.Worker.PauseIfAskedAsync(runId, CancellationToken.None);
        await pause.Should().ThrowAsync<InvalidOperationException>("a reading that says nothing is tried again and logged");
    }

    [Fact]
    public async Task DayCloseThatCouldNotBeWritten_IsWrittenAgain_AndThenPausesTheRun()
    {
        var runId = await DeployAsync("pause");
        var failing = new FailingStore(_store) { FailingWrites = true };
        await _host.StopAsync();
        _host = CreateHost(hasBought: false, writeTo: failing);
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await PublishAsync(day: 1, 90m);
        (await _store.LoadAsync(runId)).Observations.Should().BeEmpty();

        failing.FailingWrites = false;

        await WaitForRunAsync(runId, run => run.TerminalStatus == StrategyRunStatus.Paused);
        (await _store.LoadAsync(runId)).Observations.Should().HaveCount(2);
    }

    [Fact]
    public async Task PauseTheStrategyRefuses_IsTriedAgainWithoutAnotherDayClose_UntilTheRunIsPaused()
    {
        var (runId, time) = await StartRefusingAsync();
        var refused = await WaitForRunAsync(runId, run => run.LastLifecycleEvent == StrategyRunLifecycleEventType.PauseFailed);
        refused.LossTolerancePausedAtFall.Should().BeNull("a refused pause was accepted by nobody");
        refused.EndedAt.Should().BeNull();
        _host.Engine.PausedRunIds.Should().BeEmpty();
        Exceeded(await ReadAsync(runId)).Detail.Should().Contain("it is not paused");

        // No further price arrives. Only time passes, and the strategy still refuses.
        await WaitAsync(() =>
        {
            time.Advance(TimeSpan.FromMinutes(1));
            return Task.FromResult(_host.Strategy.PauseAttempts >= 3);
        });
        _host.Strategy.RefusesPause = false;
        await WaitAsync(async () =>
        {
            time.Advance(TimeSpan.FromMinutes(11));
            return (await _runs.GetRunByIdAsync(runId))!.TerminalStatus == StrategyRunStatus.Paused;
        });

        var paused = (await _runs.GetRunByIdAsync(runId))!;
        paused.ActorId.Should().Be("loss-tolerance-pause");
        paused.LossTolerancePausedAtFall.Should().Be(10_000m);
        (await _store.LoadAsync(runId)).Observations.Should().HaveCount(2, "no further day closed");
        await AssertNoFurtherAttemptAsync(time);
    }

    [Fact]
    public async Task RefusedPause_IsNotTriedAgain_OnceTheRunHasEnded_AndNeverPausesTheRunThatFollows()
    {
        var (runId, time) = await StartRefusingAsync();
        var refused = await WaitForRunAsync(runId, run => run.LastLifecycleEvent == StrategyRunLifecycleEventType.PauseFailed);

        await _host.Lifecycle.StopAsync(refused.StrategyId).WaitAsync(Budget);
        (await WaitForRunAsync(runId, run => run.EndedAt is not null)).TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
        await WaitAsync(() => Task.FromResult(_host.Engine.ReadActivity(runId) is null));

        // The same strategy starts another run under the same approval, and it would accept a pause.
        await _runs.RecordRunAsync(StrategyRunEntry.Start(refused.StrategyId, refused.StrategyName, RunType.Paper) with
        {
            RunId = "next-run",
            ParameterSet = refused.ParameterSet,
            StrategyArtifactId = refused.StrategyArtifactId
        });
        var launch = await _host.Engine.TryLaunchAsync((await _runs.GetRunByIdAsync("next-run"))!);
        launch.Launched.Should().BeTrue(launch.Reason);
        _host.Next!.StrategyId.Should().Be(refused.StrategyId);

        await AssertNoFurtherAttemptAsync(time);
        _host.Next.PauseAttempts.Should().Be(0);
        _host.Engine.PausedRunIds.Should().BeEmpty();
        (await _runs.GetRunByIdAsync("next-run"))!.TerminalStatus.Should().NotBe(StrategyRunStatus.Paused);
    }

    /// <summary>A run past its tolerance whose strategy refuses to pause, with the worker on a clock the test moves.</summary>
    private async Task<(string RunId, FakeTimeProvider Time)> StartRefusingAsync()
    {
        var runId = await DeployAsync("pause");
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await _host.StopAsync();
        _host = CreateHost(hasBought: false, time: time);
        _host.Strategy.RefusesPause = true;
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await PublishAsync(day: 1, 90m);
        return (runId, time);
    }

    private async Task AssertNoFurtherAttemptAsync(FakeTimeProvider time)
    {
        var attempts = _host.Strategy.PauseAttempts;
        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromMinutes(11));
            await Task.Delay(20);
        }

        _host.Strategy.PauseAttempts.Should().Be(attempts);
    }

    [Fact]
    public async Task ControlsHeldByAnotherCommand_AreNotWaitedForWithoutEnd_AndTheRunIsNotRecordedAsCancelled()
    {
        var runId = await DeployAsync("pause");
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        var strategyId = (await _runs.GetRunByIdAsync(runId))!.StrategyId;
        _host.Strategy.HoldStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = _host.Lifecycle.StopAsync(strategyId);
        await _host.Strategy.StopReached.Task.WaitAsync(Budget);

        using var patience = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var pause = () => _host.Lifecycle.PauseForLossToleranceAsync(strategyId, runId, 10_000m, "Synthetic.", patience.Token);
        await pause.Should().ThrowAsync<OperationCanceledException>();

        _host.Strategy.HoldStop.SetResult();
        await stop.WaitAsync(Budget);
        var stopped = (await _runs.GetRunByIdAsync(runId))!;
        stopped.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
        stopped.LossTolerancePausedAtFall.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseThatTookEffectButWasNotRecorded_IsRecordedOnTheNextAttempt_WithTheAcceptedFall(bool warned)
    {
        var runId = await DeployAsync("pause");
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await WaitForObservationsAsync(runId, 1);
        // The state such a failure leaves: the request is retained and the strategy is paused.
        var requested = (await _runs.GetRunByIdAsync(runId))!.PauseRequested("loss-tolerance-pause", "Paused automatically: synthetic.") with
        {
            LossTolerancePausedAtFall = 10_000m
        };
        await _runs.RecordLifecycleEventAsync(requested, StrategyRunLifecycleEventType.PauseRequested);
        await _host.Strategy.PauseAsync();
        if (warned)
        {
            await _runs.RecordLifecycleEventAsync(
                (requested with { TerminalStatus = StrategyRunStatus.Paused })
                    .EvidencePersistenceFailed(new IOException("Synthetic."), "Synthetic.", "loss-tolerance-pause"),
                StrategyRunLifecycleEventType.EvidencePersistenceFailed);
        }

        (await _host.Worker.PauseIfAskedAsync(runId, CancellationToken.None)).Should().BeTrue();

        var paused = (await _runs.GetRunByIdAsync(runId))!;
        paused.TerminalStatus.Should().Be(StrategyRunStatus.Paused);
        paused.LossTolerancePausedAtFall.Should().Be(10_000m);
        paused.ActorId.Should().Be("loss-tolerance-pause");
        (await _host.Engine.ResumeRunAsync(runId)).Should().BeTrue("a recorded pause can be resumed");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("warn")]
    public async Task DraftThatAsksForAWarning_OrChoseNothing_LeavesTheRunRunning(string? action)
    {
        var runId = await DeployAsync(action);
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await PublishAsync(day: 1, 90m);
        await WaitForObservationsAsync(runId, 2);

        (await _host.Worker.PauseIfAskedAsync(runId, CancellationToken.None)).Should().BeFalse();

        _host.Engine.PausedRunIds.Should().BeEmpty();
        var reading = await ReadAsync(runId);
        reading.Activity.Status.Should().Be(Tokens.ActivityActive);
        reading.Tolerance.OnExceeded.Should().Be("warn");
        Exceeded(reading).Detail.Should().Contain("Nothing was stopped");
    }

    [Fact]
    public async Task FallAtTheTolerance_IsNotPastIt()
    {
        // 91.5 at the close is a fall of exactly 8,500.
        var runId = await DeployAsync("pause");
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await PublishAsync(day: 1, 91.5m);
        await WaitForObservationsAsync(runId, 2);

        (await _host.Worker.PauseIfAskedAsync(runId, CancellationToken.None)).Should().BeFalse();
        (await ReadAsync(runId)).Tolerance.Should().Match<StrategyRunToleranceReadingDto>(tolerance =>
            tolerance.MaxDrawdown == 8_500m && tolerance.Exceeded == false);
    }

    [Fact]
    public async Task ReadingThatFails_IsTriedAgain_AndUntilThenTheRunIsReportedAsNotPaused()
    {
        var runId = await DeployAsync("pause");
        var failing = new FailingStore(_store) { Failing = true };
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await _host.StopAsync();
        _host = CreateHost(hasBought: false, failing, time);
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        await WaitAsync(() => Task.FromResult(failing.Failures == 1));
        // The day close is read at once, although the earlier failure still waits for its turn.
        await PublishAsync(day: 1, 90m);
        await WaitForObservationsAsync(runId, 2);
        await WaitAsync(() => Task.FromResult(failing.Failures == 2));

        _host.Engine.PausedRunIds.Should().BeEmpty();
        Exceeded(await ReadAsync(runId)).Detail.Should().Contain("it is not paused");

        failing.Failing = false;
        await WaitAsync(async () =>
        {
            time.Advance(TimeSpan.FromMinutes(11));
            return (await _runs.GetRunByIdAsync(runId))!.TerminalStatus == StrategyRunStatus.Paused;
        });
    }

    [Fact]
    public async Task PauseForAnotherRun_OrForAFallAlreadyAccepted_IsRefused_AndRecordsNothing()
    {
        var runId = await DeployAsync("pause");
        await _host.StartAsync(runId);
        await PublishAsync(day: 0, 100m);
        var run = (await _runs.GetRunByIdAsync(runId))!;

        var otherRun = () => _host.Lifecycle.PauseForLossToleranceAsync(run.StrategyId, "another-run", 10_000m, "Synthetic.");
        await otherRun.Should().ThrowAsync<InvalidOperationException>();
        (await _runs.GetRunByIdAsync(runId))!.LastLifecycleEvent.Should().Be(run.LastLifecycleEvent);

        await _host.Lifecycle.PauseForLossToleranceAsync(run.StrategyId, runId, 10_000m, "Synthetic.");
        (await _host.Engine.ResumeRunAsync(runId)).Should().BeTrue();
        var sameFall = () => _host.Lifecycle.PauseForLossToleranceAsync(run.StrategyId, runId, 10_000m, "Synthetic.");
        await sameFall.Should().ThrowAsync<InvalidOperationException>();
        _host.Engine.PausedRunIds.Should().BeEmpty();

        // An operator's own pause keeps the fall that was accepted.
        await _host.Lifecycle.PauseAsync(run.StrategyId);
        var byOperator = (await _runs.GetRunByIdAsync(runId))!;
        byOperator.LossTolerancePausedAtFall.Should().Be(10_000m);
        byOperator.ActorId.Should().NotBe("loss-tolerance-pause");
    }

    [Fact]
    public async Task RecoveryAttempt_ReadsTheDraftOfTheRunItRecovers()
    {
        var runId = await DeployAsync("pause");
        var approved = (await _runs.GetRunByIdAsync(runId))!;
        await _runs.RecordRunAsync(approved with { RunId = "attempt-2", CorrelationId = runId, RecoveryParentRunId = runId });

        var reading = await ReadAsync("attempt-2");

        reading.Tolerance.LossTolerance.Should().Be(8_500m);
        reading.Tolerance.OnExceeded.Should().Be("pause");
    }

    [Fact]
    public async Task HostRegistration_BuildsTheWorker_FromTheHostsOwnServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IStrategyRepository>(_runs);
        services.AddSingleton(_host.Lifecycle);
        services.AddSingleton(new StrategyRunMonitoringService(_runs, _store, _drafts, _host.Engine));
        services.AddLiveTradingEngine(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();

        services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationFactory is not null)
            .Select(descriptor => descriptor.ImplementationFactory!(provider))
            .Should().ContainSingle(hosted => hosted is StrategyLossTolerancePauseWorker);
    }

    private async Task<string> DeployAsync(string? action)
    {
        var research = Fixture.Research() with
        {
            ParameterSet = new Dictionary<string, string>(Fixture.Research().ParameterSet!) { ["symbols"] = "AAPL" }
        };
        var backtest = StrategyDeploymentDraftTests.Promotable(research.WithStrategyArtifact(await _artifacts.RetainAsync(new StrategyArtifact(
            research.StrategyId, StrategyAuthoringRoute.Code, StrategyArtifact.CodeRevision(typeof(BuyOnce)), research.ParameterSet!, ["AAPL"], null, null))));
        await _runs.RecordRunAsync(backtest);
        var created = await _drafts.CreateAsync(new CreateStrategyDeploymentDraftRequest(
            backtest.RunId, "Paper sleeve", 100_000m, "USD", LossTolerance: 8_500m, LossToleranceAction: action), Scope, "operator-1");
        var approval = await StrategyDeploymentDraftTests.ApproveAsync(
            new PromotionService(_runs, new BacktestToLivePromoter(), _promotions, NullLogger<PromotionService>.Instance, deploymentDrafts: _drafts),
            backtest, created.Draft!.EvidenceReference);
        approval.Success.Should().BeTrue(approval.Reason);
        return approval.NewRunId!;
    }

    private Host CreateHost(bool hasBought, IStrategyRunObservationStore? readFrom = null, TimeProvider? time = null, IStrategyRunObservationStore? writeTo = null,
        ILedgerJournalLogFactory? journals = null, PaperTradingPortfolio? portfolio = null)
    {
        var strategy = new BuyOnce(hasBought);
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Paper");
        gateway.Mode.Returns(Meridian.Execution.Sdk.ExecutionMode.Paper);
        var lifecycle = new StrategyLifecycleManager(_runs, NullLogger<StrategyLifecycleManager>.Instance);
        Host? host = null;
        // The engine asks for an instance per run; a stopped one cannot be started again.
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ =>
            strategy.Status == StrategyStatus.Stopped ? host!.Next = new BuyOnce(hasBought: false) : strategy);
        var signal = new StrategyRunObservationSignal();
        var engine = new LiveTradingEngine(
            catalog, _hub, _cache, gateway, _orders, portfolio ?? new PaperTradingPortfolio(100_000m), _runs, new LiveTradingEngineOptions(),
            NullLoggerFactory.Instance, lifecycle, artifacts: _artifacts, observations: writeTo ?? _store, observationSignal: signal,
            ledgerJournals: journals);
        var monitoring = new StrategyRunMonitoringService(_runs, readFrom ?? _store, _drafts, engine);
        var worker = new StrategyLossTolerancePauseWorker(
            signal, _runs, monitoring, lifecycle, NullLogger<StrategyLossTolerancePauseWorker>.Instance, time);
        return host = new Host(engine, lifecycle, worker, strategy, _runs);
    }

    private static ExecutionSdk.OrderResult Filled(ExecutionSdk.OrderRequest request) => new()
    {
        Success = true,
        OrderId = request.ClientOrderId!,
        OrderState = new ExecutionSdk.OrderState
        {
            OrderId = request.ClientOrderId!,
            Symbol = request.Symbol,
            Side = request.Side,
            Type = request.Type,
            Quantity = request.Quantity,
            FilledQuantity = request.Quantity,
            Status = ExecutionSdk.OrderStatus.Filled,
            AverageFillPrice = 100m,
            LastUpdatedAt = DateTimeOffset.UtcNow
        }
    };

    /// <summary>Publishes a trade until the session has read one: the hub drops what nobody is subscribed to yet.</summary>
    private Task PublishAsync(int day, decimal price)
    {
        var at = _firstDay.AddDays(day);
        return WaitAsync(async () =>
        {
            var trade = new Trade(at, "AAPL", price, 100, AggressorSide.Buy, ++_sequence);
            _cache.RecordTrade("AAPL", trade);
            _hub.Publish(new LiveMarketEvent(at, "AAPL", trade));
            await Task.Delay(20);
            return _host.Engine.ReadActivity(_host.RunId!) is { } activity && activity.LastMarketEventAt >= at;
        });
    }

    private async Task<StrategyRunMonitoringDto> ReadAsync(string runId) =>
        (await new StrategyRunMonitoringService(_runs, _store, _drafts, _host.Engine).GetAsync(runId, Scope))!;

    private static StrategyRunMonitoringFindingDto Exceeded(StrategyRunMonitoringDto reading) =>
        reading.Findings.Single(finding => finding.Code == Tokens.FindingLossToleranceExceeded);

    private Task WaitForObservationsAsync(string runId, int count) =>
        WaitAsync(async () => (await _store.LoadAsync(runId)).Observations.Count >= count);

    private async Task<StrategyRunEntry> WaitForRunAsync(string runId, Func<StrategyRunEntry, bool> condition)
    {
        await WaitAsync(async () => condition((await _runs.GetRunByIdAsync(runId))!));
        return (await _runs.GetRunByIdAsync(runId))!;
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(Budget);
        while (!await condition())
            await Task.Delay(10, timeout.Token);
    }

    private sealed record Host(
        LiveTradingEngine Engine, StrategyLifecycleManager Lifecycle, StrategyLossTolerancePauseWorker Worker, BuyOnce Strategy, StrategyRunStore Runs)
    {
        private bool _stopped;

        /// <summary>The instance of a run launched after the first one ended.</summary>
        public BuyOnce? Next { get; set; }

        public string? RunId { get; private set; }

        public async Task StartAsync(string runId)
        {
            RunId = runId;
            await Worker.StartAsync(CancellationToken.None);
            var launch = await Engine.TryLaunchAsync((await Runs.GetRunByIdAsync(runId))!);
            launch.Launched.Should().BeTrue(launch.Reason);
        }

        public async Task StopAsync()
        {
            if (_stopped)
                return;
            _stopped = true;
            await Worker.StopAsync(CancellationToken.None);
            await Engine.DisposeAsync();
        }
    }

    private sealed class BuyOnce(bool hasBought) : LiveStrategyBase, IStrategyLifecycle
    {
        private bool _bought = hasBought;
        private int _pauseAttempts;

        public volatile bool RefusesPause;

        public int PauseAttempts => Volatile.Read(ref _pauseAttempts);

        Task IStrategyLifecycle.PauseAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _pauseAttempts);
            return RefusesPause ? Task.FromException(new InvalidOperationException("Synthetic refusal.")) : PauseAsync(ct);
        }

        public TaskCompletionSource? HoldStop { get; set; }

        public TaskCompletionSource StopReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task OnStoppedAsync(CancellationToken ct)
        {
            StopReached.TrySetResult();
            return HoldStop?.Task ?? Task.CompletedTask;
        }

        public override string StrategyId => Fixture.Research().StrategyId;

        public override string Name => "Buy once";

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (!_bought)
                ctx.PlaceMarketOrder("AAPL", 1_000);
            _bought = true;
        }
    }

    private sealed class FailingStore(IStrategyRunObservationStore inner) : IStrategyRunObservationStore
    {
        private int _failures;

        public volatile bool Failing;

        public volatile bool FailingWrites;

        public int Failures => Volatile.Read(ref _failures);

        public Task AppendAsync(StrategyRunObservationDto observation, CancellationToken ct = default) =>
            FailingWrites ? Task.FromException(new IOException("Synthetic observation write failure.")) : inner.AppendAsync(observation, ct);

        public Task<StrategyRunObservationLoad> LoadAsync(string runId, CancellationToken ct = default)
        {
            if (!Failing)
                return inner.LoadAsync(runId, ct);
            Interlocked.Increment(ref _failures);
            throw new IOException("Synthetic observation read failure.");
        }
    }
}
