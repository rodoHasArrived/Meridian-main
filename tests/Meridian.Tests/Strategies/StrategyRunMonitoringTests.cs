using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Comparison = Meridian.Contracts.Workstation.StrategyRunResearchComparisonTokens;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Queue = Meridian.Contracts.Workstation.StrategyRunReviewQueueTokens;
using Reviews = Meridian.Contracts.Workstation.StrategyRunReviewTokens;
using Tokens = Meridian.Contracts.Workstation.StrategyRunMonitoringTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// What a running paper run reads as while it runs. Research is the hand-worked backtest of
/// <see cref="StrategyRunResearchComparisonTests"/>: 1,000,000 of capital, 2.0 fills and 0.10 of
/// capital traded per weekday, 50,000 per fill, 5.0 bps of commission, and a largest fall of 0.08.
/// Its ranges for a run are therefore 1.0 to 4.0 fills, 0.05 to 0.20 of capital, and a fall up to
/// 0.08. Every expected figure below is worked from those and from the observations a test
/// retains, never from the service.
/// </summary>
public sealed class StrategyRunMonitoringTests : IDisposable
{
    private const decimal Capital = 1_000_000m;
    private const string Version = "sa1-" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "run-monitoring", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunStore _runs = new();
    private readonly Clock _time = new(At(2026, 11, 21, 1));
    private readonly JsonlStrategyRunObservationStore _store;
    private readonly ActivitySource _engine = new();
    private readonly StrategyDeploymentDraftService _drafts;
    private readonly JsonlPromotionRecordStore _promotions;
    private readonly StrategyRunMonitoringService _monitoring;
    private readonly StrategyRunReviewService _reviews;
    private readonly StrategyRunReviewQueueService _queue;

    public StrategyRunMonitoringTests()
    {
        _store = new JsonlStrategyRunObservationStore(_root);
        _promotions = new JsonlPromotionRecordStore(Path.Combine(_root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance);
        _drafts = new StrategyDeploymentDraftService(_runs, new JsonlStrategyDeploymentDraftStore(_root), _promotions, gate: null, _time);
        _monitoring = new StrategyRunMonitoringService(_runs, _store, _drafts, _engine, _time);
        var reviewStore = new JsonlStrategyRunReviewStore(_root);
        _reviews = new StrategyRunReviewService(_runs, reviewStore, _time);
        _queue = new StrategyRunReviewQueueService(_runs, reviewStore, _reviews, _time, _monitoring);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task RunningRun_IsReadAgainstResearch_ByTheSameArithmeticAsAnEndedRun()
    {
        // 2 to 20 November 2026 is 15 weekdays. 75 fills of 50,000 with 10 commission each:
        //   75 / 15 = 5.0 fills (above 4.0); 3,750,000 / 1,000,000 / 15 = 0.25 (above 0.20);
        //   750 / 3,750,000 = 2.0 bps; fall 0.10 (above 0.08); return 0.03 / 15 = 0.002.
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), Tokens.ObservationOpened, sequence: 1);
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 2, fills: 75, fall: 0.10m, equity: 1_030_000m);
        _engine.Running("paper-1", lastEvent: At(2026, 11, 20, 20));

        var reading = (await _monitoring.GetAsync("paper-1", Scope))!;

        reading.ResearchRunId.Should().Be("bt-1");
        reading.SameStrategyVersion.Should().BeTrue();
        reading.Observed.Should().Be(new StrategyRunBehaviourWindowDto(Day(2), Day(20), 15, Capital, 75, 3_750_000m));
        Expect(reading, "fills-per-day", 5m, Comparison.ReadingAbove);
        Expect(reading, "turnover-per-day", 0.25m, Comparison.ReadingAbove);
        Expect(reading, "average-fill-notional", 50_000m, Comparison.ReadingWithin);
        Expect(reading, "commission-bps", 2m, Comparison.ReadingNotJudged);
        Expect(reading, "max-drawdown", 0.10m, Comparison.ReadingAbove);
        Expect(reading, "return-per-day", 0.002m, Comparison.ReadingNotJudged);
        Asking(reading).Should().BeEquivalentTo(
            "outside-research/fills-per-day", "outside-research/turnover-per-day", "outside-research/max-drawdown");
        reading.Activity.Status.Should().Be(Tokens.ActivityActive);
        reading.Tolerance.LossTolerance.Should().BeNull();
        reading.Tolerance.Exceeded.Should().BeNull("no tolerance was stated, and that is not a tolerance of zero");
        reading.ObservationCount.Should().Be(2);
        reading.Observations[0].Sequence.Should().Be(2, "the newest observation is listed first");
    }

    [Fact]
    public async Task DaysBetweenActivations_DoNotLowerARate_AndAFlatRestartKeepsTheFallMeasured()
    {
        // Active 2 to 6 and 16 to 20 November: 10 weekdays, 20 fills, 2.0 per weekday. Counting the
        // idle week would give 1.33.
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.01m);
        await ObserveAsync("paper-1", "a2", Day(16), day: Day(20), sequence: 1, fills: 10, fall: 0.02m, resumes: true);
        _engine.Running("paper-1", lastEvent: At(2026, 11, 20, 20));

        var reading = (await _monitoring.GetAsync("paper-1", Scope))!;

        reading.Observed!.Weekdays.Should().Be(10);
        Expect(reading, "fills-per-day", 2m, Comparison.ReadingWithin);
        Expect(reading, "max-drawdown", 0.02m, Comparison.ReadingWithin);
        Measure(reading, "return-per-day").Observed.Should().BeNull("the second activation starts from another equity");
        Asking(reading).Should().BeEmpty();
        reading.Findings.Should().Contain(finding => finding.Code == Tokens.FindingRestarted);
    }

    [Fact]
    public async Task LossesSpreadOverFlatRestarts_AddUp_AgainstTheTolerance()
    {
        // Each activation loses 50,000 and ends flat: 100,000 in all, or 0.10 of the 1,000,000 the
        // run began with. Neither activation alone passes the 80,000 stated.
        var run = await DeployAsync(lossTolerance: 80_000m);
        await ObserveAsync(run, "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.05m, equity: 950_000m);
        await ObserveAsync(run, "a2", Day(9), day: Day(20), sequence: 1, fills: 20, fall: 0.05m, equity: 950_000m, resumes: true);

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.MaxDrawdown.Should().Be(100_000m);
        reading.Tolerance.Exceeded.Should().BeTrue();
        Expect(reading, "max-drawdown", 0.10m, Comparison.ReadingAbove);
    }

    [Fact]
    public async Task ActivationWithNoObservation_LeavesTheToleranceUnread_NotNotPassed()
    {
        // a2 is named by the run record and nothing of it was retained; it could have lost anything.
        var run = await DeployAsync(lossTolerance: 80_000m);
        await ObserveAsync(run, "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.01m);
        await ObserveAsync(run, "a3", Day(16), day: Day(20), sequence: 1, fills: 10, fall: 0.01m, resumes: true, previous: "a2");

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.Exceeded.Should().BeNull();
        Measure(reading, "max-drawdown").Observed.Should().BeNull();
        Codes(reading).Should().Contain(Tokens.FindingToleranceUnmeasured);
    }

    [Theory]
    [InlineData(StrategyRunLifecycleEventType.Suspended, true)]
    [InlineData(StrategyRunLifecycleEventType.Activated, true)]
    [InlineData(StrategyRunLifecycleEventType.Started, false)] // a new run that is about to be launched
    public async Task RunActiveBeforeObservationsWereKept_IsReportedWhenItIsNotRunning(StrategyRunLifecycleEventType last, bool reported)
    {
        await SeedAsync(Running("paper-1") with { LastLifecycleEvent = last });

        Codes((await _monitoring.GetAsync("paper-1", Scope))!).Contains(Tokens.FindingNotLoaded).Should().Be(reported);
    }

    [Fact]
    public async Task AsOf_IsNotChangedByAPauseThatCameLater()
    {
        // Silent since Friday 6 November; paused on the 18th. On the 12th that was not yet so.
        await SeedAsync(Running("paper-1") with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Paused,
            TerminalStatus = StrategyRunStatus.Paused,
            LifecycleEventAtUtc = At(2026, 11, 18, 12)
        });
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(6), sequence: 1, fills: 10);

        var before = (await _monitoring.GetAsync("paper-1", Scope, At(2026, 11, 12, 12)))!;
        before.Findings.Single(finding => finding.Code == Tokens.FindingNoRecentActivity).Detail.Should().Contain("paused at that moment is not retained");
        Codes((await _monitoring.GetAsync("paper-1", Scope, At(2026, 11, 19, 12)))!).Should().NotContain(Tokens.FindingNoRecentActivity);
    }

    [Theory]
    [InlineData(Tokens.ObservationEnded, 1, 0)] // ended in order while it held a position
    [InlineData(Tokens.ObservationEnded, 0, 1)] // left an order working, which could fill unseen
    [InlineData(Tokens.ObservationDayClose, 0, 0)] // the host died after this close, so what it held is unknown
    [InlineData(Tokens.ObservationFailed, 0, 0)]
    public async Task RestartThatMayHaveHeldPositions_LeavesTheFallUnmeasured_NotZero(string lastKind, int openPositions, int working)
    {
        var run = await DeployAsync(lossTolerance: 80_000m);
        await ObserveAsync(run, "a1", Day(2), lastKind, Day(6), 1, fills: 10, fall: 0.01m, open: openPositions, working: working);
        // The resumed book does not hold what the run held, so this fall is not the run's.
        await ObserveAsync(run, "a2", Day(9), day: Day(20), sequence: 1, fills: 20, fall: 0.50m, resumes: true);

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        var fall = Measure(reading, "max-drawdown");
        fall.Observed.Should().BeNull();
        fall.Reading.Should().Be(Comparison.ReadingUnavailable);
        fall.Detail.Should().Contain("restarted");
        reading.Tolerance.MaxDrawdown.Should().BeNull();
        reading.Tolerance.Exceeded.Should().BeNull();
        Codes(reading).Should().Contain(Tokens.FindingToleranceUnmeasured).And.NotContain(Tokens.FindingLossToleranceExceeded);
    }

    [Fact]
    public async Task RestartThatContinuedTheRunsBook_KeepsTheFallAndReturnMeasured_WhileItHoldsPositions()
    {
        // 1,000,000 falls to 960,000 before the restart and to 910,000 after it: 90,000 in all.
        var run = await DeployAsync(lossTolerance: 85_000m, action: "pause");
        await ObserveAsync(run, "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.04m, equity: 960_000m, open: 1);
        await ObserveAsync(run, "a2", Day(9), day: Day(20), sequence: 1, fills: 20, fall: 0.09m, equity: 910_000m, open: 1, resumes: true,
            started: 960_000m, continued: true);

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.MaxDrawdown.Should().Be(90_000m);
        reading.Tolerance.Exceeded.Should().BeTrue();
        Expect(reading, "max-drawdown", 0.09m, Comparison.ReadingAbove);
        // 90,000 of 1,000,000 lost over 15 weekdays.
        Measure(reading, "return-per-day").Observed.Should().BeApproximately(-0.09m / 15, 0.000001m);
        Codes(reading).Should().NotContain(Tokens.FindingPauseCannotAct);
        reading.Findings.Single(finding => finding.Code == Tokens.FindingRestarted).Detail.Should().Contain("cover the whole run");
    }

    [Fact]
    public async Task StopWithinADay_CountsTowardsTheFall_OnlyUntilThatDayCloses()
    {
        // The host stops at 900,000 during the 6th; that day closes at 950,000 after the restart.
        var run = await DeployAsync(lossTolerance: 80_000m, action: "pause");
        await ObserveAsync(run, "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.10m, equity: 900_000m, open: 1);
        await ObserveAsync(run, "a2", Day(6), Tokens.ObservationOpened, Day(6), 1, fall: 0.10m, equity: 900_000m, open: 1, resumes: true,
            started: 900_000m, continued: true);
        (await _monitoring.GetAsync(run, Scope))!.Tolerance.Should().Match<StrategyRunToleranceReadingDto>(tolerance =>
            tolerance.MaxDrawdown == 100_000m && tolerance.Exceeded == true);

        await ObserveAsync(run, "a2", Day(6), day: Day(6), sequence: 2, fills: 20, fall: 0.05m, equity: 950_000m, open: 1, resumes: true,
            started: 900_000m, continued: true);

        (await _monitoring.GetAsync(run, Scope))!.Tolerance.Should().Match<StrategyRunToleranceReadingDto>(tolerance =>
            tolerance.MaxDrawdown == 50_000m && tolerance.Exceeded == false);
    }

    [Fact]
    public async Task RestartThatCouldNotContinueTheRunsBook_SaysWhyThePauseCannotAct()
    {
        var run = await DeployAsync(lossTolerance: 85_000m, action: "pause");
        await ObserveAsync(run, "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.04m, open: 1, working: 1);
        await ObserveAsync(run, "a2", Day(9), day: Day(20), sequence: 1, fills: 20, resumes: true, gap: "an order was still open.");

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.Exceeded.Should().BeNull();
        reading.Findings.Single(finding => finding.Code == Tokens.FindingPauseCannotAct).Detail
            .Should().Contain("restart on 2026-11-09").And.Contain("an order was still open.");
    }

    [Fact]
    public async Task FallMeasuredBeforeARestart_StillShowsThatTheToleranceWasPassed()
    {
        // 90,000 fell before the restart, above the 85,000 stated and above research (0.08).
        var run = await DeployAsync(lossTolerance: 85_000m);
        await ObserveAsync(run, "a1", Day(2), Tokens.ObservationEnded, Day(6), 1, fills: 10, fall: 0.09m, open: 1);
        await ObserveAsync(run, "a2", Day(9), day: Day(20), sequence: 1, fills: 20, resumes: true);

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.Exceeded.Should().BeTrue();
        reading.Tolerance.MaxDrawdown.Should().Be(90_000m);
        Expect(reading, "max-drawdown", 0.09m, Comparison.ReadingAbove);
        reading.Findings[0].Code.Should().Be(Tokens.FindingLossToleranceExceeded, "a passed limit is read first");
        reading.Findings[0].Severity.Should().Be(Tokens.SeverityAct);
    }

    [Theory]
    [InlineData(0.08, false)] // 80,000 is the tolerance; equal is not above
    [InlineData(0.080001, true)]
    public async Task Tolerance_IsPassedOnlyAboveTheStatedAmount(double fall, bool exceeded)
    {
        var run = await DeployAsync(lossTolerance: 80_000m);
        await ObserveAsync(run, "a1", Day(2), day: Day(20), sequence: 1, fills: 30, fall: (decimal)fall);

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.Exceeded.Should().Be(exceeded);
        reading.Tolerance.DraftRevision.Should().Be(1);
        reading.Tolerance.PlannedCapital.Should().Be(Capital);
        reading.Tolerance.RunCapital.Should().Be(Capital);
        Codes(reading).Contains(Tokens.FindingLossToleranceExceeded).Should().Be(exceeded);
    }

    [Fact]
    public async Task WholeAccountEquity_IsNotReadAsTheRunsOwnFall()
    {
        var run = await DeployAsync(lossTolerance: 80_000m);
        await ObserveAsync(run, "a1", Day(2), day: Day(20), sequence: 1, fills: 30, fall: 0.40m, wholeAccount: true);

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        Measure(reading, "max-drawdown").Observed.Should().BeNull();
        reading.Tolerance.Exceeded.Should().BeNull();
        reading.Findings.Single(finding => finding.Code == Tokens.FindingToleranceUnmeasured).Detail.Should().Contain("whole financial account");
        Expect(reading, "fills-per-day", 2m, Comparison.ReadingWithin);
    }

    [Fact]
    public async Task PauseThatHasNothingToActOn_IsReportedForReview_AndAReviewAnswersIt()
    {
        var run = await DeployAsync(lossTolerance: 80_000m, action: "pause");
        await ObserveAsync(run, "a1", Day(2), day: Day(20), sequence: 1, fills: 30, fall: 0.40m, wholeAccount: true);
        _engine.Running(run, lastEvent: At(2026, 11, 20, 20));

        var reading = (await _monitoring.GetAsync(run, Scope))!;

        reading.Tolerance.OnExceeded.Should().Be("pause");
        Asking(reading).Should().Equal(Tokens.FindingPauseCannotAct);
        Codes(reading).Should().NotContain(Tokens.FindingToleranceUnmeasured, "the same fact is not stated twice");
        reading.Findings[0].Detail.Should().Contain("whole financial account");
        await RecordAsync(run, "Watched by hand.");
        (await _queue.GetAsync(Scope)).Items.Single(item => item.RunId == run).State.Should().Be(Queue.StateObserving);
    }

    [Fact]
    public async Task RunWithNoObservation_ReadsAsUnobserved_NotAsHealthyOrAtZero()
    {
        await SeedAsync(Running("paper-1"));

        var reading = (await _monitoring.GetAsync("paper-1", Scope, asOf: At(2026, 11, 3, 9)))!;

        reading.Observed.Should().BeNull();
        reading.Measures.Should().BeEmpty();
        reading.Summary.Should().Be("Nothing the run did has been observed yet.");
        Codes(reading).Should().Contain(Tokens.FindingNoObservations);
        reading.Activity.Status.Should().Be(Tokens.ActivityUnknown, "the engine's past activity is not retained");
        (await _monitoring.GetAsync("paper-1", new StrategyRunReadScope("tenant-b", "company-b"))).Should().BeNull();
        (await _monitoring.GetAsync("bt-1", Scope)).Should().BeNull("a backtest does not run");
        Directory.Exists(Path.Combine(_root, "strategies", "run-observations")).Should().BeFalse("reading retains nothing");
    }

    [Theory]
    [InlineData(9, false)]  // Monday: only the weekend passed
    [InlineData(10, false)] // Tuesday: Monday passed, which could be a holiday
    [InlineData(11, true)]  // Wednesday: Monday and Tuesday passed
    public async Task RunSilentForTwoWholeWeekdays_IsReported(int today, bool reported)
    {
        // Last seen on Friday 6 November.
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(6), sequence: 1, fills: 10);
        _engine.Running("paper-1", lastEvent: At(2026, 11, 6, 20));
        _time.SetUtcNow(At(2026, 11, today, 12));

        Codes((await _monitoring.GetAsync("paper-1", Scope))!).Contains(Tokens.FindingNoRecentActivity).Should().Be(reported);

        _engine.Running("paper-1", lastEvent: At(2026, 11, 6, 20), paused: true);
        var paused = (await _monitoring.GetAsync("paper-1", Scope))!;
        paused.Activity.Status.Should().Be(Tokens.ActivityPaused);
        Codes(paused).Should().NotContain(Tokens.FindingNoRecentActivity, "a paused run is meant to be quiet");
    }

    [Fact]
    public async Task OpenRunTheEngineIsNotRunning_IsReported_WithTheReasonItWasDeclined()
    {
        await SeedAsync(Running("paper-1").ActivationDeferred("No live strategy implementation available."));

        var reading = (await _monitoring.GetAsync("paper-1", Scope))!;

        reading.Activity.Status.Should().Be(Tokens.ActivityNotLoaded);
        var finding = reading.Findings.Single(candidate => candidate.Code == Tokens.FindingNotLoaded);
        finding.Severity.Should().Be(Tokens.SeverityReview);
        finding.Detail.Should().Contain("No live strategy implementation available.");
        finding.Since.Should().BeNull("a review does not start a run");
    }

    [Fact]
    public async Task EveryOrderRefused_IsReported_WhenTheRunLooksAliveAndCannotTrade()
    {
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 1, placed: 12, refused: 12);
        _engine.Running("paper-1", lastEvent: At(2026, 11, 20, 20));

        Asking((await _monitoring.GetAsync("paper-1", Scope))!).Should().Contain(Tokens.FindingOrdersAllRefused);

        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 2, placed: 13, refused: 12);
        Asking((await _monitoring.GetAsync("paper-1", Scope))!).Should().NotContain(Tokens.FindingOrdersAllRefused);
    }

    [Fact]
    public async Task Queue_ListsARunningRunUntilAReviewAnswersIt_AndAgainWhenItChanges()
    {
        // 2.0 fills per weekday until Thursday 12 November; from Friday 13 November (the tenth
        // weekday) 5.0. The finding therefore arose with the close of the 13th.
        await SeedAsync(Running("paper-1"));
        for (var date = Day(2); date <= Day(12); date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                await ObserveAsync("paper-1", "a1", Day(2), day: date, sequence: date.Day, fills: 2 * Weekdays(date));
        }

        _engine.Running("paper-1", lastEvent: At(2026, 11, 13, 20));
        _time.SetUtcNow(At(2026, 11, 13, 9));
        var quiet = await _queue.GetAsync(Scope);
        quiet.Items.Should().BeEmpty();
        quiet.Counts.NotEnded.Should().Be(1);

        // A reviewer reads it on the 13th, before anything is wrong, and keeps observing.
        await RecordAsync("paper-1", "Behaves as researched so far.");

        await ObserveAsync("paper-1", "a1", Day(2), day: Day(13), sequence: 13, fills: 50);
        _time.SetUtcNow(At(2026, 11, 14, 9));
        var arose = (await _queue.GetAsync(Scope)).Items.Single();
        arose.State.Should().Be(Queue.StateRunningAttention, "the review could not have read what happened after it");
        arose.Urgency.Should().Be(Queue.UrgencyReview);
        arose.ConditionSince.Should().Be(Closed(Day(13)));
        arose.EndedAt.Should().BeNull();
        arose.RunningFindings!.Select(finding => finding.Code).Should().BeEquivalentTo(
            "outside-research/fills-per-day", "outside-research/turnover-per-day");
        StrategyRunReviewWorkItems.Build(arose)!.CreatedAt.Should().Be(Closed(Day(13)), "the work item ages from when it arose");

        // Reviewing it answers it; the same finding a session later is not raised again.
        await RecordAsync("paper-1", "More fills at the open after the universe change.");
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(16), sequence: 16, fills: 55);
        _engine.Running("paper-1", lastEvent: At(2026, 11, 17, 14));
        _time.SetUtcNow(At(2026, 11, 17, 15));
        (await _queue.GetAsync(Scope)).Items.Single().State.Should().Be(Queue.StateObserving);

        // A different finding is new.
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(17), sequence: 17, fills: 60, fall: 0.09m);
        _time.SetUtcNow(At(2026, 11, 18, 9));
        var changed = await _queue.GetAsync(Scope);
        changed.Items.Single().State.Should().Be(Queue.StateRunningAttention);
        changed.Items.Single().Reason.Should().Contain("Largest fall from a peak").And.NotContain("Fills per weekday");
        changed.Counts.RunningAttention.Should().Be(1);
        changed.Counts.DeployedRuns.Should().Be(1);
    }

    [Fact]
    public async Task Queue_DoesNotCountAReviewAsAnAnswerToARunThatIsNotRunning()
    {
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 1, fills: 30);
        await RecordAsync("paper-1", "The host was down.");
        _time.SetUtcNow(At(2026, 11, 21, 2));

        var item = (await _queue.GetAsync(Scope)).Items.Single();

        item.State.Should().Be(Queue.StateRunningAttention);
        item.NextStep.Should().Contain("A review does not clear that.");
    }

    [Fact]
    public async Task Queue_KeepsAnAdverselyReviewedRunPressing_WhenItPassesItsToleranceAfterwards()
    {
        var run = await DeployAsync(lossTolerance: 80_000m);
        await ObserveAsync(run, "a1", Day(2), day: Day(6), sequence: 1, fills: 10, fall: 0.01m);
        _engine.Running(run, lastEvent: At(2026, 11, 9, 20));
        _time.SetUtcNow(At(2026, 11, 9, 9));
        await RecordAsync(run, "Research it again.", Reviews.ConclusionReassessResearch);
        // Research is started again, which on its own makes the item information only.
        await SeedAsync(Fixture.Research("bt-2").WithStrategyArtifact(Version) with { StartedAt = At(2026, 11, 9, 12) });
        (await _queue.GetAsync(Scope)).Items.Single(item => item.RunId == run).Urgency.Should().Be(Queue.UrgencyInformation);

        await ObserveAsync(run, "a1", Day(2), day: Day(9), sequence: 2, fills: 12, fall: 0.09m);
        _time.SetUtcNow(At(2026, 11, 10, 9));
        var item = (await _queue.GetAsync(Scope)).Items.Single(candidate => candidate.RunId == run);

        item.State.Should().Be(Queue.StateAdverseReview);
        item.Urgency.Should().Be(Queue.UrgencyAct);
        item.ConditionSince.Should().Be(Closed(Day(9)), "the work item ages from the breach and not from the earlier review");
        item.Reason.Should().Contain("Since then: The run has fallen further than the loss tolerance it was approved under.");
    }

    [Fact]
    public async Task Queue_AsksForAReviewOfALongRunningRun_OnlyUnderAnAgeLimit()
    {
        // Started 2 November; 18 days old on the 21st at 01:00.
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 1, fills: 30);
        _engine.Running("paper-1", lastEvent: At(2026, 11, 20, 20));

        (await _queue.GetAsync(Scope)).Items.Should().BeEmpty();
        (await _queue.GetAsync(Scope, maxAgeDays: 30)).Items.Should().BeEmpty();
        var due = await _queue.GetAsync(Scope, maxAgeDays: 14);
        due.Items.Single().State.Should().Be(Queue.StateRunningReviewDue);
        due.Counts.RunningReviewDue.Should().Be(1);
        due.Counts.NotEnded.Should().Be(0);
    }

    [Fact]
    public async Task Queue_KeepsOtherRunsListed_WhenOneRunsObservationsCannotBeOpened()
    {
        await SeedAsync(Running("paper-1"), Fixture.Paper(runId: "paper-ended").WithStrategyArtifact(Version));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 1, fills: 30);
        var failing = new StrategyRunMonitoringService(_runs, new UnopenableStore(), _drafts, _engine, _time);
        var queue = await new StrategyRunReviewQueueService(
            _runs, new JsonlStrategyRunReviewStore(_root), _reviews, _time, failing).GetAsync(Scope);

        queue.Items.Select(item => item.RunId).Should().BeEquivalentTo("paper-1", "paper-ended");
        queue.Items.Single(item => item.RunId == "paper-1").RunningFindings!.Single().Code.Should().Be(Tokens.FindingMonitoringUnreadable);
    }

    [Fact]
    public async Task RunResumedAfterALongPause_IsNotReportedAsSilentAtOnce()
    {
        await SeedAsync(Running("paper-1") with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Resumed,
            LifecycleEventAtUtc = At(2026, 11, 20, 13)
        });
        _engine.Running("paper-1", lastEvent: At(2026, 11, 6, 20));

        Codes((await _monitoring.GetAsync("paper-1", Scope))!).Should().NotContain(Tokens.FindingNoRecentActivity);
    }

    [Fact]
    public async Task AsOf_ReadsWhatWasRetainedByThen()
    {
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(6), sequence: 1, fills: 10);
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 2, fills: 75, fall: 0.10m);

        var earlier = (await _monitoring.GetAsync("paper-1", Scope, Closed(Day(6))))!;

        earlier.ObservationCount.Should().Be(1);
        Expect(earlier, "fills-per-day", 2m, Comparison.ReadingWithin);
        Asking(earlier).Should().BeEmpty();
    }

    [Fact]
    public async Task Store_KeepsEachRunApart_AddsAnObservationOnce_AndCountsWhatItCannotRead()
    {
        await SeedAsync(Running("paper-1"));
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 1, fills: 30);
        await ObserveAsync("paper-1", "a1", Day(2), day: Day(20), sequence: 1, fills: 999);
        await ObserveAsync("paper-2", "a1", Day(2), day: Day(20), sequence: 1, fills: 7);

        (await _store.LoadAsync("paper-1")).Observations.Should().ContainSingle().Which.FillCount.Should().Be(30);
        (await _store.LoadAsync("paper-2")).Observations.Should().ContainSingle().Which.FillCount.Should().Be(7);

        var directory = Path.Combine(_root, "strategies", "run-observations");
        foreach (var file in Directory.GetFiles(directory, "*.jsonl"))
            await File.AppendAllTextAsync(file, "{ truncated\n");
        _engine.Running("paper-1", lastEvent: At(2026, 11, 20, 20));

        var reading = (await _monitoring.GetAsync("paper-1", Scope))!;
        reading.UnreadableRecords.Should().Be(1);
        Asking(reading).Should().Equal(Tokens.FindingObservationsUnreadable);
    }

    private static DateOnly Day(int november) => new(2026, 11, november);

    private static DateTimeOffset At(int year, int month, int day, int hour) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    // A day is closed when the next one begins; here, at 23:00 of the day itself.
    private static DateTimeOffset Closed(DateOnly day) => new(day.ToDateTime(new TimeOnly(23, 0)), TimeSpan.Zero);

    private static int Weekdays(DateOnly to) => Enumerable.Range(2, to.Day - 1)
        .Count(day => Day(day).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));

    private Task ObserveAsync(
        string runId, string activation, DateOnly activated, string kind = Tokens.ObservationDayClose, DateOnly? day = null,
        int sequence = 1, int fills = 0, decimal fall = 0m, decimal equity = Capital, int open = 0,
        bool resumes = false, bool wholeAccount = false, int? placed = null, int refused = 0, int working = 0, string? previous = null,
        decimal started = Capital, bool continued = false, string? gap = null)
    {
        var session = day ?? activated;
        var opened = kind == Tokens.ObservationOpened;
        var lastEvent = new DateTimeOffset(session.ToDateTime(new TimeOnly(20, 0)), TimeSpan.Zero);
        return _store.AppendAsync(new StrategyRunObservationDto(
            $"{activation}-{sequence}", runId, activation, new DateTimeOffset(activated.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero),
            resumes, kind, sequence, session, opened ? lastEvent.AddHours(-5) : Closed(session),
            StartingCapital: started, Cash: equity, Equity: equity, DescribesWholeAccount: wholeAccount,
            MaxDrawdown: Capital * fall, MaxDrawdownFraction: fall, OpenPositions: open,
            FillCount: fills, TradedNotional: fills * 50_000m, FillPrincipal: fills * 50_000m, Commissions: fills * 10m,
            FillsWithReportedCommission: fills, EventsProcessed: opened ? 0 : 1_000, LastMarketEventAt: opened ? null : lastEvent,
            OrdersPlaced: placed ?? fills, OrdersRefused: refused, OrdersAwaitingApproval: 0, OrdersWorking: working,
            PreviousActivationId: previous ?? (resumes ? "a1" : null), ContinuesRunBook: continued, RunBookGap: gap));
    }

    private async Task SeedAsync(params StrategyRunEntry[] runs)
    {
        if (await _runs.GetRunByIdAsync("bt-1") is null)
            await _runs.RecordRunAsync(Fixture.Research().WithStrategyArtifact(Version));
        foreach (var run in runs)
            await _runs.RecordRunAsync(run);
    }

    private static StrategyRunEntry Running(string runId) =>
        Fixture.Paper(runId: runId).WithStrategyArtifact(Version) with { EndedAt = null, Metrics = null };

    /// <summary>Drafts, approves and so creates a paper run through the promotion service; returns its identifier.</summary>
    private async Task<string> DeployAsync(decimal lossTolerance, string? action = null)
    {
        var source = StrategyDeploymentDraftTests.Promotable(Fixture.Research());
        await _runs.RecordRunAsync(source);
        // 0.08 of the planned 1,000,000 is 80,000, so any tolerance from there on can be cited.
        var draft = await _drafts.CreateAsync(new CreateStrategyDeploymentDraftRequest(
            source.RunId, "Mean reversion paper sleeve", Capital, "USD", lossTolerance, LossToleranceAction: action), Scope, "operator-1");
        draft.Draft!.EvidenceReference.Should().NotBeNull(string.Join(" ", draft.Errors));
        var promotions = new PromotionService(
            _runs, new BacktestToLivePromoter(), _promotions, NullLogger<PromotionService>.Instance, deploymentDrafts: _drafts);
        var decision = await StrategyDeploymentDraftTests.ApproveAsync(promotions, source, draft.Draft.EvidenceReference);
        decision.Success.Should().BeTrue(decision.Reason);
        return decision.NewRunId!;
    }

    private async Task RecordAsync(string runId, string rationale, string conclusion = Reviews.ConclusionContinueObserving)
    {
        var result = await _reviews.RecordAsync(runId, new RecordStrategyRunReviewRequest(conclusion, rationale), "reviewer-1", Scope);
        result!.Status.Should().Be(Reviews.ResultRecorded, result.Message);
    }

    private static StrategyRunBehaviourMeasureDto Measure(StrategyRunMonitoringDto reading, string code) =>
        reading.Measures.Single(measure => measure.Code == code);

    private static void Expect(StrategyRunMonitoringDto reading, string code, decimal observed, string expected)
    {
        Measure(reading, code).Observed.Should().Be(observed, code);
        Measure(reading, code).Reading.Should().Be(expected, code);
    }

    private static string[] Codes(StrategyRunMonitoringDto reading) => [.. reading.Findings.Select(finding => finding.Code)];

    private static string[] Asking(StrategyRunMonitoringDto reading) =>
        [.. reading.Findings.Where(finding => finding.Severity != Tokens.SeverityInformation).Select(finding => finding.Code)];

    private sealed class UnopenableStore : IStrategyRunObservationStore
    {
        public Task AppendAsync(StrategyRunObservationDto observation, CancellationToken ct = default) => Task.CompletedTask;
        public Task<StrategyRunObservationLoad> LoadAsync(string runId, CancellationToken ct = default) =>
            Task.FromException<StrategyRunObservationLoad>(new IOException("Synthetic lock timeout."));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetUtcNow(DateTimeOffset value) => _now = value;
    }

    private sealed class ActivitySource : IStrategyRunActivitySource
    {
        private readonly Dictionary<string, StrategyRunActivity> _running = [];

        public void Running(string runId, DateTimeOffset? lastEvent, bool paused = false) =>
            _running[runId] = new StrategyRunActivity(paused, At(2026, 11, 2, 14), lastEvent, 1_000);

        public StrategyRunActivity? ReadActivity(string runId) => _running.GetValueOrDefault(runId);
    }
}
