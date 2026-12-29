using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Xunit;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Queue = Meridian.Contracts.Workstation.StrategyRunReviewQueueTokens;
using Tokens = Meridian.Contracts.Workstation.StrategyRunReviewTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The review queue reads retained runs and retained reviews and says which paper and live runs
/// need a reviewer. The runs are the comparison fixtures worked by hand in
/// <see cref="StrategyRunResearchComparisonTests"/>: a paper session of 60 fills over the 15
/// weekdays of 2 to 20 November 2026 reads within range of its backtest, and one of 75 fills reads
/// above range. Every expectation below is a count or a state that follows from which runs and
/// reviews the test retained, never a figure taken from the queue itself.
/// </summary>
public sealed class StrategyRunReviewQueueTests : IDisposable
{
    private const string Version = "sa1-" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Revised = "sa1-" + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private static readonly Guid Account = Guid.Parse("7d1f3a52-0c4e-4b8a-9a61-2f0e5b8c4d11");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly StrategyRunStore _runs = new();
    private readonly StrategyRunReviewService _reviews;
    private readonly StrategyRunReviewQueueService _queue;

    public StrategyRunReviewQueueTests()
    {
        var store = new JsonlStrategyRunReviewStore(_root);
        _reviews = new StrategyRunReviewService(_runs, store, _clock);
        _queue = new StrategyRunReviewQueueService(_runs, store, _reviews, _clock);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task EndedRunNobodyReviewed_IsListed_AndARunningOneIsCountedButNotListed()
    {
        await SeedAsync(Backtest(), Paper("paper-1"), Running("paper-running"));

        var queue = await _queue.GetAsync(Scope);

        var item = queue.Items.Should().ContainSingle().Subject;
        item.RunId.Should().Be("paper-1");
        item.State.Should().Be(Queue.StateAwaitingReview);
        item.Urgency.Should().Be(Queue.UrgencyReview);
        item.ItemId.Should().Be("run-review/awaiting-review/paper-1/none");
        item.Reason.Should().StartWith("The run ended on 2026-11-20 and no review of it is retained.");
        item.ResultRetained.Should().BeTrue();
        item.HoldsLivePromotion.Should().BeFalse("an unreviewed run is not held; only a review against it holds it");
        item.LatestReviewId.Should().BeNull();
        queue.Counts.Should().Be(new StrategyRunReviewQueueCountsDto(
            DeployedRuns: 2, NotEnded: 1, AdverseReview: 0, ReviewSuperseded: 0, AwaitingReview: 1,
            ReviewStale: 0, Observing: 0, ReviewedCurrent: 0, EarlierUnreviewed: 0));
        queue.StoreUnreadableReason.Should().BeNull();
        queue.AsOf.Should().Be(_clock.GetUtcNow());
        ReviewFileExists().Should().BeFalse("reading the queue retains nothing");
    }

    [Fact]
    public async Task EarlierUnreviewedSessions_AreCountedOnTheLatestOne_AndAnotherAccountIsItsOwnItem()
    {
        // Three sessions of one strategy with no account, ending 6, 13 and 20 November, and one
        // session of the same strategy inside a fund account ending 13 November.
        await SeedAsync(
            Backtest(),
            Paper("paper-w1", to: new DateOnly(2026, 11, 6)),
            Paper("paper-w2", to: new DateOnly(2026, 11, 13)),
            Paper("paper-w3"),
            Paper("paper-acct", to: new DateOnly(2026, 11, 13)) with { FundAccountId = Account });

        var queue = await _queue.GetAsync(Scope);

        queue.Items.Select(item => item.RunId).Should().Equal("paper-w3", "paper-acct");
        queue.Items[0].EarlierUnreviewedRunCount.Should().Be(2);
        queue.Items[0].Reason.Should().Contain("2 earlier run(s) of this strategy in the same mode and account are also unreviewed.");
        queue.Items[1].EarlierUnreviewedRunCount.Should().Be(0);
        queue.Items[1].FundAccountId.Should().Be(Account);
        queue.Counts.AwaitingReview.Should().Be(2);
        queue.Counts.EarlierUnreviewed.Should().Be(2);
        CountsAddUp(queue.Counts);
    }

    [Fact]
    public async Task UnreviewedPaperRunALiveRunDescendsFrom_IsListedFirst_EvenWhenALaterSessionExists()
    {
        await SeedAsync(
            Backtest(),
            Paper("paper-old", to: new DateOnly(2026, 11, 13)),
            Paper("paper-new"),
            Running("live-1", RunType.Live, parent: "paper-old"));

        var queue = await _queue.GetAsync(Scope);

        queue.Items.Select(item => item.RunId).Should().Equal("paper-old", "paper-new");
        queue.Items[0].DescendantLiveRunIds.Should().Equal("live-1");
        queue.Items[0].Reason.Should().Contain("Live run live-1 descends from it.");
        queue.Items[1].EarlierUnreviewedRunCount.Should().Be(0, "the earlier session has its own item");
        queue.Counts.NotEnded.Should().Be(1, "the live run has no recorded end");
        CountsAddUp(queue.Counts);
    }

    [Fact]
    public async Task FromAnAdverseReviewToARevisedRun_TheQueueFollowsEachStep()
    {
        // 1. A paper session ends; nobody has reviewed it.
        await SeedAsync(Backtest(), Paper("paper-1"));
        (await _queue.GetAsync(Scope)).Items.Single().State.Should().Be(Queue.StateAwaitingReview);

        // 2. A reviewer concludes the research should be repeated. Nothing has been started since.
        var adverse = await RecordAsync("paper-1", Tokens.ConclusionReassessResearch, "Fills cluster at the open.");
        var held = (await _queue.GetAsync(Scope)).Items.Single();
        held.State.Should().Be(Queue.StateAdverseReview);
        held.Urgency.Should().Be(Queue.UrgencyAct);
        held.HoldsLivePromotion.Should().BeTrue();
        held.LatestReviewId.Should().Be(adverse.ReviewId);
        held.LatestConclusion.Should().Be(Tokens.ConclusionReassessResearch);
        held.Reason.Should().Be(
            $"Review {adverse.ReviewId} (2026-12-01, by reviewer-1) concludes reassess-research. " +
            "A live promotion of this run is held until a later review supports it.");
        held.FollowUp!.Status.Should().Be(Queue.FollowUpNone);
        held.NextStep.Should().StartWith("No run of this strategy has been started since the review.");
        (await _reviews.GetLivePromotionHoldAsync((await _runs.GetRunByIdAsync("paper-1"))!, Scope))
            .Should().Contain(adverse.ReviewId, "the queue reports the same hold the promotion gate applies");

        // 3. A backtest of a revised version is started the next day. The item stays, as information.
        _clock.Advance(TimeSpan.FromDays(1));
        await SeedAsync(Fixture.Research("bt-2").WithStrategyArtifact(Revised) with { StartedAt = _clock.GetUtcNow() });
        var researched = (await _queue.GetAsync(Scope)).Items.Single();
        researched.ItemId.Should().Be(held.ItemId, "the same review on the same run is the same item");
        researched.Urgency.Should().Be(Queue.UrgencyInformation);
        researched.HoldsLivePromotion.Should().BeTrue("starting research lifts nothing");
        researched.FollowUp.Should().Be(new StrategyRunReviewFollowUpDto(
            Queue.FollowUpResearchSince,
            "Backtest bt-2 was started after the review, on a different strategy version.",
            "bt-2", Revised, true, null));

        // 4. A paper session of the revision ends. It is a new run to review; the old one stays held.
        _clock.Advance(TimeSpan.FromDays(20));
        var revisedPaper = (Paper("paper-2", parent: "bt-2", version: Revised) with
        {
            StartedAt = _clock.GetUtcNow().AddDays(-19),
            EndedAt = _clock.GetUtcNow()
        });
        await SeedAsync(revisedPaper);
        var afterRedeploy = await _queue.GetAsync(Scope);
        afterRedeploy.Items.Select(item => (item.RunId, item.State)).Should().Equal(
            ("paper-2", Queue.StateAwaitingReview),
            ("paper-1", Queue.StateAdverseReview));
        afterRedeploy.Items[1].FollowUp!.Status.Should().Be(Queue.FollowUpDeployedSince);
        afterRedeploy.Items[1].FollowUp!.DeployedRunId.Should().Be("paper-2");
        afterRedeploy.Items[1].HoldsLivePromotion.Should().BeTrue();

        // 5. The revision's session is reviewed on its own figures and leaves the queue.
        //    bt-2 uses the research fixture's figures, so the 60-fill session reads within range.
        (await RecordAsync("paper-2", Tokens.ConclusionSupportsNextStage, "Revised entry timing; consistent.")).Should().NotBeNull();
        var settled = await _queue.GetAsync(Scope);
        settled.Items.Select(item => item.RunId).Should().Equal("paper-1");
        settled.Counts.ReviewedCurrent.Should().Be(1);
        settled.Counts.AdverseReview.Should().Be(1);
        (await _reviews.GetLivePromotionHoldAsync((await _runs.GetRunByIdAsync("paper-2"))!, Scope)).Should().BeNull();
        (await _reviews.GetLivePromotionHoldAsync((await _runs.GetRunByIdAsync("paper-1"))!, Scope)).Should().NotBeNull(
            "the review of the earlier version is not answered by a review of the revision");
    }

    [Fact]
    public async Task AdverseReviewOfAPaperRunALiveRunDescendsFrom_StaysPressing_WhateverWasStartedSince()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        var adverse = await RecordAsync("paper-1", Tokens.ConclusionDoNotProceed, "No.");
        _clock.Advance(TimeSpan.FromMinutes(5));
        var observing = await RecordAsync("paper-1", Tokens.ConclusionContinueObserving, "Let it run.");
        // A live run is started from the reviewed paper run a day later, by whatever path.
        _clock.Advance(TimeSpan.FromDays(1));
        await SeedAsync(Running("live-1", RunType.Live, parent: "paper-1") with { StartedAt = _clock.GetUtcNow() });

        var queue = await _queue.GetAsync(Scope);

        var item = queue.Items.Single();
        item.State.Should().Be(Queue.StateAdverseReview);
        item.Urgency.Should().Be(Queue.UrgencyAct, "a live descendant of a run reviewed against is not only information");
        item.FollowUp!.Status.Should().Be(Queue.FollowUpDeployedSince);
        item.DescendantLiveRunIds.Should().Equal("live-1");
        item.Reason.Should().Contain(adverse.ReviewId).And.EndWith("Live run(s) descend from it: live-1.");
        item.LatestReviewId.Should().Be(observing.ReviewId, "the latest review is the later request to keep observing");
        item.LatestConclusion.Should().Be(Tokens.ConclusionContinueObserving);
        StrategyRunReviewWorkItems.BuildForInbox(queue).Should().ContainSingle().Which.RunId.Should().Be("paper-1");
    }

    [Fact]
    public async Task AdverseReviewOfALiveRun_SaysItStopsNothing()
    {
        var live = Paper("live-1") with { RunType = RunType.Live };
        await SeedAsync(Backtest(), live);
        await RecordAsync("live-1", Tokens.ConclusionDoNotProceed, "Costs are twice the research assumption.");

        var item = (await _queue.GetAsync(Scope)).Items.Single();

        item.State.Should().Be(Queue.StateAdverseReview);
        item.HoldsLivePromotion.Should().BeFalse("there is no live promotion of a live run to hold");
        item.Reason.Should().EndWith("A review stops nothing: the live run, its authorization and its orders are as they were.");
        item.NextStep.Should().Contain("read the pause or stop preview before either command");
        (await _runs.GetRunByIdAsync("live-1"))!.Should().Be(live, "reading the queue changes no run");
    }

    [Fact]
    public async Task ReviewTheRunNoLongerMatches_IsListedWithWhatChanged()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        var supporting = await RecordAsync("paper-1", Tokens.ConclusionSupportsNextStage, "Traded as researched.");
        (await _queue.GetAsync(Scope)).Items.Should().BeEmpty("a current supporting review needs no reviewer");

        // The run is retained again with 75 fills: 5.0 fills and 0.25 turnover per weekday, above range.
        await SeedAsync(Fixture.Paper(fills: 75, commissionPerFill: 12.5m, maxDrawdown: 0.08m).WithStrategyArtifact(Version));

        var item = (await _queue.GetAsync(Scope)).Items.Single();
        item.State.Should().Be(Queue.StateReviewSuperseded);
        item.LatestReviewId.Should().Be(supporting.ReviewId);
        item.ChangedSinceReview.Should().Contain("Fills per weekday read within range at the review and reads above range now.");
        item.Reason.Should().StartWith($"The latest review ({supporting.ReviewId}) read figures that have since changed.");
        item.NextStep.Should().EndWith("The earlier review can no longer be cited in a live promotion.");
        (await _reviews.VerifyCitationAsync((await _runs.GetRunByIdAsync("paper-1"))!, Scope, supporting.ReviewId))
            .Should().NotBeNull("the promotion gate refuses the same review the queue lists");
    }

    [Fact]
    public async Task OldReview_IsListedOnlyWhenTheCallerSetsAnAgeLimit()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        await RecordAsync("paper-1", Tokens.ConclusionSupportsNextStage, "Traded as researched.");
        _clock.Advance(TimeSpan.FromDays(40));

        var unlimited = await _queue.GetAsync(Scope);
        var limited = await _queue.GetAsync(Scope, maxAgeDays: 30);
        var generous = await _queue.GetAsync(Scope, maxAgeDays: 60);

        unlimited.Items.Should().BeEmpty();
        unlimited.Counts.ReviewedCurrent.Should().Be(1);
        limited.Items.Single().State.Should().Be(Queue.StateReviewStale);
        limited.Items.Single().Reason.Should().Be("The latest review was recorded on 2026-12-01, more than 30 day(s) ago.");
        limited.MaxAgeDays.Should().Be(30);
        generous.Items.Should().BeEmpty("40 days is inside a 60-day limit");
    }

    [Fact]
    public async Task RequestForMoreObservation_IsInformation_AndIsNotAnInboxItem()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        await RecordAsync("paper-1", Tokens.ConclusionContinueObserving, "Three weeks is too short.");

        var queue = await _queue.GetAsync(Scope);

        var item = queue.Items.Single();
        item.State.Should().Be(Queue.StateObserving);
        item.Urgency.Should().Be(Queue.UrgencyInformation);
        item.NextStep.Should().StartWith("The run has ended and will retain nothing further.");
        StrategyRunReviewWorkItems.BuildForInbox(queue).Should().BeEmpty();
        StrategyRunReviewWorkItems.Build(item, includeInformation: true)!.Tone.Should().Be(OperatorWorkItemToneDto.Info);
    }

    [Fact]
    public async Task AnotherTenant_SeesNeitherTheRunsNorTheirReviews()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        await RecordAsync("paper-1", Tokens.ConclusionDoNotProceed, "No.");

        var elsewhere = await _queue.GetAsync(new StrategyRunReadScope("tenant-b", "company-b"));

        elsewhere.Items.Should().BeEmpty();
        elsewhere.Counts.DeployedRuns.Should().Be(0);
        (await _queue.GetItemForRunAsync("paper-1", new StrategyRunReadScope("tenant-b", "company-b"))).Should().BeNull();
    }

    [Fact]
    public async Task UnreadableReviewRecord_IsReportedFirst_AndTheQueueStillListsWhatItCanRead()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        await RecordAsync("paper-1", Tokens.ConclusionDoNotProceed, "No.");
        await File.AppendAllTextAsync(ReviewFile(), "{ this line is not a review\n");

        var queue = await _queue.GetAsync(Scope);

        queue.StoreUnreadableReason.Should().StartWith("The review store cannot be relied on: 1 record(s) cannot be read.");
        queue.StoreUnreadableReason.Should().Contain("every live promotion is held");
        queue.Items.Single().State.Should().Be(Queue.StateAdverseReview);

        // An unreviewed paper run is held too, as the promotion gate holds it, and one run's
        // reading carries the store's state even when the run has no item of its own.
        await SeedAsync(Paper("paper-other", parent: null) with { StrategyId = "other", StrategyName = "Other" });
        var other = (await _queue.GetAsync(Scope)).Items.Single(item => item.RunId == "paper-other");
        other.State.Should().Be(Queue.StateAwaitingReview);
        other.HoldsLivePromotion.Should().BeTrue();
        (await _reviews.GetLivePromotionHoldAsync((await _runs.GetRunByIdAsync("paper-other"))!, Scope)).Should().NotBeNull();
        (await _queue.ReadRunAsync("paper-other", Scope)).StoreUnreadableReason.Should().Be(queue.StoreUnreadableReason);
        (await _queue.ReadRunAsync("bt-1", Scope)).Should().Be((null, null));

        var inbox = StrategyRunReviewWorkItems.BuildForInbox(queue);
        inbox[0].WorkItemId.Should().Be(StrategyRunReviewWorkItems.StoreUnreadableWorkItemId);
        inbox[0].Tone.Should().Be(OperatorWorkItemToneDto.Critical);
        inbox.Should().HaveCount(2);
    }

    [Fact]
    public async Task Limit_CutsTheItems_NotTheCounts()
    {
        // Seven strategies, each with one ended and unreviewed paper session.
        for (var index = 1; index <= 7; index++)
        {
            await SeedAsync(Paper($"paper-{index}", parent: null) with
            {
                StrategyId = $"strategy-{index}",
                StrategyName = $"Strategy {index}"
            });
        }

        var cut = await _queue.GetAsync(Scope, limit: 3);
        var whole = await _queue.GetAsync(Scope);

        cut.Items.Should().HaveCount(3);
        cut.TotalItemCount.Should().Be(7);
        cut.Counts.AwaitingReview.Should().Be(7);
        // The same end time on every run, so the run identifier decides the order.
        cut.Items.Select(item => item.RunId).Should().Equal("paper-1", "paper-2", "paper-3");

        // The inbox shows the five most pressing and one item that counts the other two.
        var inbox = StrategyRunReviewWorkItems.BuildForInbox(whole);
        inbox.Should().HaveCount(6);
        inbox.Take(5).Should().OnlyContain(item => item.Kind == OperatorWorkItemKindDto.StrategyRunReview && item.RunId != null);
        inbox[5].WorkItemId.Should().Be(StrategyRunReviewWorkItems.OverflowWorkItemId);
        inbox[5].Label.Should().Be("2 more runs need a reviewer");

        await FluentActions.Awaiting(() => _queue.GetAsync(Scope, limit: 0)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => _queue.GetAsync(Scope, limit: 201)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => _queue.GetAsync(Scope, maxAgeDays: 0)).Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ItemForOneRun_IsTheItemTheWholeQueueLists_AndABacktestHasNone()
    {
        await SeedAsync(Backtest(), Paper("paper-old", to: new DateOnly(2026, 11, 13)), Paper("paper-new"));
        var whole = await _queue.GetAsync(Scope);

        (await _queue.GetItemForRunAsync("paper-new", Scope)).Should().BeEquivalentTo(whole.Items.Single());
        (await _queue.GetItemForRunAsync("paper-old", Scope)).Should().BeNull("the later session stands for it");
        (await _queue.GetItemForRunAsync("bt-1", Scope)).Should().BeNull();
        (await _queue.GetItemForRunAsync("no-such-run", Scope)).Should().BeNull();
    }

    [Fact]
    public async Task WorkItem_PointsAtTheRunsReviews_AndAgesFromWhenTheConditionArose()
    {
        await SeedAsync(Backtest(), Paper("paper-1"));
        var awaiting = StrategyRunReviewWorkItems.Build((await _queue.GetAsync(Scope)).Items.Single())!;

        awaiting.Kind.Should().Be(OperatorWorkItemKindDto.StrategyRunReview);
        awaiting.WorkItemId.Should().Be("run-review-awaiting-review-paper-1-none");
        awaiting.Label.Should().Be("Run ended without a review: Mean reversion");
        awaiting.Tone.Should().Be(OperatorWorkItemToneDto.Warning);
        awaiting.RunId.Should().Be("paper-1");
        awaiting.TargetRoute.Should().Be("/api/workstation/runs/paper-1/reviews");
        awaiting.Workspace.Should().Be("Strategy");
        awaiting.CreatedAt.Should().Be(new DateTimeOffset(2026, 11, 20, 21, 0, 0, TimeSpan.Zero), "the run ended then");
        awaiting.Detail.Should().EndWith("Recording a review promotes, starts and stops nothing.");

        var review = await RecordAsync("paper-1", Tokens.ConclusionDoNotProceed, "No.");
        var adverse = StrategyRunReviewWorkItems.Build((await _queue.GetAsync(Scope)).Items.Single())!;
        adverse.WorkItemId.Should().NotBe(awaiting.WorkItemId, "a different condition is a different item");
        adverse.AuditReference.Should().Be(review.ReviewId);
        adverse.CreatedAt.Should().Be(_clock.GetUtcNow(), "the review was recorded then");
    }

    private async Task<StrategyRunReviewDto> RecordAsync(string runId, string conclusion, string rationale)
    {
        var result = await _reviews.RecordAsync(runId, new RecordStrategyRunReviewRequest(conclusion, rationale), "reviewer-1", Scope);
        result!.Status.Should().Be(Tokens.ResultRecorded, result.Message);
        return result.Review!;
    }

    private async Task SeedAsync(params StrategyRunEntry[] runs)
    {
        foreach (var run in runs)
            await _runs.RecordRunAsync(run);
    }

    private static void CountsAddUp(StrategyRunReviewQueueCountsDto counts) =>
        (counts.NotEnded + counts.AdverseReview + counts.ReviewSuperseded + counts.AwaitingReview + counts.ReviewStale +
         counts.Observing + counts.ReviewedCurrent + counts.EarlierUnreviewed).Should().Be(counts.DeployedRuns);

    private string ReviewFile() => Path.Combine(_root, "strategies", "run-reviews", "run-reviews.jsonl");

    private bool ReviewFileExists() => File.Exists(ReviewFile());

    private static StrategyRunEntry Backtest() => Fixture.Research().WithStrategyArtifact(Version);

    // 60 fills over 15 weekdays with a drawdown equal to research: every judged measure within range.
    private static StrategyRunEntry Paper(string runId, DateOnly? to = null, string? parent = "bt-1", string version = Version) =>
        Fixture.Paper(fills: 60, commissionPerFill: 12.5m, maxDrawdown: 0.08m, to: to, runId: runId, parent: parent)
            .WithStrategyArtifact(version);

    // Started and not ended: no recorded end and no retained result.
    private static StrategyRunEntry Running(string runId, RunType mode = RunType.Paper, string? parent = "bt-1") =>
        Paper(runId, parent: parent) with { RunType = mode, EndedAt = null, Metrics = null };

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
