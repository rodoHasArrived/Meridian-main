using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Tokens = Meridian.Contracts.Workstation.StrategyRunReviewTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A review is a retained reading of a paper run beside its research. These tests use the
/// comparison fixtures, whose figures are worked by hand in
/// <see cref="StrategyRunResearchComparisonTests"/>:
/// research trades 2.0 fills and 0.10 of capital per weekday at 50,000 a fill with an 8% maximum
/// drawdown. A paper run of 60 fills over 15 weekdays is 4.0 fills per weekday (exactly the 2x
/// bound), 0.20 turnover, 50,000 a fill: every judged measure is within range. A paper run of 75
/// fills is 5.0 per weekday and 0.25 turnover, both above range.
/// </summary>
public sealed class StrategyRunReviewTests : IDisposable
{
    private const string Version = "sa1-" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, StrategyRunEntry> _runs = new(StringComparer.Ordinal);
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task SupportingReview_OfARunWithinRange_IsRetainedWithTheFiguresItRead()
    {
        var service = Service(WithinRangePaper(), Backtest());

        var before = await service.GetAsync("paper-1", Scope);
        before!.Standing.Should().Be(Tokens.StandingNone);
        before.CanSupportNextStage.Should().BeTrue();
        before.MeasuresToAcknowledge.Should().BeEmpty("commission and return are reported, not judged");

        var result = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Traded as researched.",
                ExpectedFingerprint: before.CurrentFingerprint),
            "reviewer-1", Scope);

        result!.Status.Should().Be(Tokens.ResultRecorded);
        var review = result.Review!;
        review.Sequence.Should().Be(1);
        review.ReviewedBy.Should().Be("reviewer-1");
        review.ReviewedAt.Should().Be(_clock.GetUtcNow());
        review.StrategyArtifactId.Should().Be(Version);
        review.ResearchRunId.Should().Be("bt-1");
        review.SameStrategyVersion.Should().BeTrue();
        review.Fingerprint.Should().Be(before.CurrentFingerprint);
        review.Measures.Single(measure => measure.Code == "fills-per-day")
            .Should().Be(new StrategyRunReviewMeasureDto("fills-per-day", "Fills per weekday", "per-day", 2m, 4m, "within-range"));

        var after = await service.GetAsync("paper-1", Scope);
        after!.Standing.Should().Be(Tokens.StandingCurrent);
        after.ChangedSinceReview.Should().BeEmpty();
        after.HoldsLivePromotion.Should().BeFalse();
        after.PromotionEvidenceReference.Should().Be($"PAPER_VALIDATION_REVIEWED:paper-review/{review.ReviewId}");
        after.Reviews.Should().ContainSingle().Which.Should().BeEquivalentTo(review);
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, review.ReviewId)).Should().BeNull();
    }

    [Fact]
    public async Task ReviewOfAnAccountBoundPaperRun_RecordsNoWholeAccountReturnOrDrawdown()
    {
        // Same session as WithinRangePaper, but trading inside a fund account: its retained 3%
        // return and 8% drawdown are the whole account's, which every other surface withholds.
        var bound = WithinRangePaper() with { FundAccountId = Guid.Parse("7d1f3a52-0c4e-4b8a-9a61-2f0e5b8c4d11") };
        var service = Service(WithinRangePaper(), Backtest());
        var unboundFingerprint = (await service.GetAsync("paper-1", Scope))!.CurrentFingerprint;
        _runs["paper-1"] = bound;

        var before = await service.GetAsync("paper-1", Scope);
        before!.CurrentFingerprint.Should().NotBe(unboundFingerprint, "the withheld figures are not part of what was read");
        before.MeasuresToAcknowledge.Should().Equal(["max-drawdown"]);

        var result = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionContinueObserving, "Account-bound session.",
                ExpectedFingerprint: before.CurrentFingerprint),
            "reviewer-1", Scope);

        var review = result!.Review!;
        review.Measures.Single(measure => measure.Code == "return-per-day")
            .Should().Be(new StrategyRunReviewMeasureDto("return-per-day", "Net return per weekday", "fraction", 0.0005m, null, "not-judged"));
        review.Measures.Single(measure => measure.Code == "max-drawdown").Observed.Should().BeNull();
        (await service.GetAsync("paper-1", Scope))!.Standing.Should().Be(Tokens.StandingCurrent);
    }

    [Fact]
    public async Task ReviewAgainstALeanImportWithoutAReportedReturn_RecordsNoResearchReturn()
    {
        var lean = Fixture.Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0m, maxDrawdown: 0m,
            tca: new TcaCostSummary(13_100m, 13_100_000m, 13_100_000m, 26_200_000m, 5.0, 524, 262, 262),
            retainedFillCount: 524,
            leanImport: new ImportedMetricCoverage(StartingCapital: false, TotalReturn: false, SharpeRatio: false))
            .WithStrategyArtifact(Version);
        var service = Service(WithinRangePaper(), lean);

        var before = await service.GetAsync("paper-1", Scope);
        var result = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionContinueObserving, "Imported research.",
                ExpectedFingerprint: before!.CurrentFingerprint),
            "reviewer-1", Scope);

        var perDay = result!.Review!.Measures.Single(measure => measure.Code == "return-per-day");
        perDay.Research.Should().BeNull("a Lean placeholder zero is not a reported return");
        perDay.Observed.Should().Be(0.002m);
    }

    [Fact]
    public async Task SupportingReview_MustAcknowledgeEveryMeasureOutsideItsRange()
    {
        // 75 fills: fills and turnover per weekday are 2.5x research and the 10% drawdown exceeds 8%.
        var service = Service(Fixture.Paper().WithStrategyArtifact(Version), Backtest());
        var history = await service.GetAsync("paper-1", Scope);
        history!.MeasuresToAcknowledge.Should().BeEquivalentTo("fills-per-day", "turnover-per-day", "max-drawdown");

        var refused = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Looks fine.",
                AcknowledgedMeasures: ["fills-per-day"]),
            "reviewer-1", Scope);

        refused!.Status.Should().Be(Tokens.ResultRefused);
        refused.Message.Should().Contain("Traded notional per weekday, as a fraction of starting capital (above range)")
            .And.Contain("Largest fall from a peak, as a fraction of the peak (above range)")
            .And.NotContain("Fills per weekday");
        (await service.GetAsync("paper-1", Scope))!.Reviews.Should().BeEmpty("a refused review retains nothing");

        var recorded = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "More active on a smaller book; accepted.",
                AcknowledgedMeasures: ["max-drawdown", "turnover-per-day", "fills-per-day", "not-a-measure"]),
            "reviewer-1", Scope);

        recorded!.Status.Should().Be(Tokens.ResultRecorded);
        recorded.Review!.AcknowledgedMeasures.Should().Equal("fills-per-day", "max-drawdown", "turnover-per-day");
    }

    [Fact]
    public async Task SupportingReview_IsRefusedWhenTheRunAndItsResearchAreDifferentVersions()
    {
        var service = Service(WithinRangePaper(), Fixture.Research().WithStrategyArtifact("sa1-" + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));

        var history = await service.GetAsync("paper-1", Scope);
        history!.CanSupportNextStage.Should().BeFalse();
        history.SupportBlockers.Should().ContainSingle().Which.Should().Contain("same strategy version");

        var refused = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope);
        refused!.Status.Should().Be(Tokens.ResultRefused);

        // The reviewer can still put the finding on record.
        var reassess = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionReassessResearch, "Backtest the version that traded."), "reviewer-1", Scope);
        reassess!.Status.Should().Be(Tokens.ResultRecorded);
        reassess.Review!.SameStrategyVersion.Should().BeFalse();
    }

    [Fact]
    public async Task RunWithoutARetainedResult_CanBeObservedButNotSupported()
    {
        var running = WithinRangePaper() with { EndedAt = null, Metrics = null };
        var service = Service(running, Backtest());

        var refused = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope);
        refused!.Status.Should().Be(Tokens.ResultRefused);
        refused.Message.Should().Contain("could not be compared");

        var observed = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionContinueObserving, "Still running."), "reviewer-1", Scope);
        observed!.Status.Should().Be(Tokens.ResultRecorded);
        observed.Review!.ComparisonStatus.Should().Be(StrategyRunResearchComparisonTokens.StatusObservedUnavailable);
        observed.Review.Measures.Should().BeEmpty("nothing was measured, and nothing is invented");
        (await service.GetAsync("paper-1", Scope))!.PromotionEvidenceReference.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "Reason.")]
    [InlineData("approve", "Reason.")]
    [InlineData(Tokens.ConclusionDoNotProceed, "  ")]
    public async Task InvalidRequest_IsRefused(string? conclusion, string rationale)
    {
        var service = Service(WithinRangePaper(), Backtest());
        var result = await service.RecordAsync("paper-1", new RecordStrategyRunReviewRequest(conclusion, rationale), "reviewer-1", Scope);
        result!.Status.Should().Be(Tokens.ResultRefused);
    }

    [Fact]
    public async Task Backtest_IsNotReviewed_AndAnotherTenantSeesNothing()
    {
        var service = Service(WithinRangePaper(), Backtest());

        (await service.RecordAsync("bt-1", new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-1", Scope))!
            .Status.Should().Be(Tokens.ResultRefused);
        (await service.GetAsync("paper-1", new StrategyRunReadScope("tenant-b", "company-a"))).Should().BeNull();
        (await service.RecordAsync("paper-1", new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."),
            "intruder", new StrategyRunReadScope("tenant-b", "company-a"))).Should().BeNull();
    }

    [Fact]
    public async Task ReviewOfAnUnscopedRun_IsReadOnlyInTheTenantThatRecordedIt()
    {
        // A legacy run names no tenant and is readable by every tenant; a review of it is not.
        var paper = WithinRangePaper() with { ParameterSet = null };
        var service = Service(paper, Backtest() with { ParameterSet = null });
        var other = new StrategyRunReadScope("tenant-b", "company-b");

        var recorded = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "Not this one."), "reviewer-1", Scope);

        (await service.GetAsync("paper-1", other))!.Reviews.Should().BeEmpty();
        (await service.GetLivePromotionHoldAsync(paper, other)).Should().BeNull();
        (await service.GetLivePromotionHoldAsync(paper, Scope)).Should().Contain(recorded!.Review!.ReviewId);
        (await service.VerifyCitationAsync(paper, other, recorded.Review.ReviewId)).Should().Contain("not retained");
    }

    [Fact]
    public async Task ExpectedFingerprint_ThatNoLongerMatches_RecordsNothing()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var read = await service.GetAsync("paper-1", Scope);

        // The run's result is replaced after the reviewer read it: 75 fills instead of 60.
        _runs["paper-1"] = Fixture.Paper().WithStrategyArtifact(Version);
        var result = await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine.", ExpectedFingerprint: read!.CurrentFingerprint),
            "reviewer-1", Scope);

        result!.Status.Should().Be(Tokens.ResultConflict);
        result.CurrentFingerprint.Should().NotBe(read.CurrentFingerprint);
        (await service.GetAsync("paper-1", Scope))!.Reviews.Should().BeEmpty();
    }

    [Fact]
    public async Task ReviewIsSuperseded_WhenTheRunsFiguresChangeAfterIt()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var review = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope))!.Review!;

        _runs["paper-1"] = Fixture.Paper().WithStrategyArtifact(Version);

        var history = await service.GetAsync("paper-1", Scope);
        history!.Standing.Should().Be(Tokens.StandingSuperseded);
        history.PromotionEvidenceReference.Should().BeNull();
        history.ChangedSinceReview.Should().Contain(
            "Fills per weekday read within range at the review and reads above range now.");
        history.Reviews.Should().ContainSingle("the superseded review stays on record");
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, review.ReviewId))
            .Should().Contain("read figures that have since changed");
    }

    [Fact]
    public async Task ReviewIsSuperseded_WhenTheBacktestItReadIsNoLongerRetained()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var review = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope))!.Review!;

        _runs.Remove("bt-1");

        var history = await service.GetAsync("paper-1", Scope);
        history!.Standing.Should().Be(Tokens.StandingSuperseded);
        history.ChangedSinceReview.Should().Contain("The backtest the review read (bt-1) can no longer be read.");
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, review.ReviewId)).Should().NotBeNull();
    }

    [Fact]
    public async Task LaterReview_ReplacesTheEarlierOne_AndAnAdverseLatestReviewHoldsLivePromotion()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var first = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope))!.Review!;
        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().BeNull();

        _clock.Advance(TimeSpan.FromDays(1));
        var second = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "Fills came from one session only."), "reviewer-2", Scope))!.Review!;

        second.Sequence.Should().Be(2);
        var history = await service.GetAsync("paper-1", Scope);
        history!.HoldsLivePromotion.Should().BeTrue();
        history.PromotionEvidenceReference.Should().BeNull();
        history.Reviews.Select(review => review.ReviewId).Should().Equal(second.ReviewId, first.ReviewId);
        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope))
            .Should().Contain(second.ReviewId).And.Contain("do-not-proceed").And.Contain("reviewer-2");
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, first.ReviewId))
            .Should().Contain($"a later review ({second.ReviewId}) has replaced");
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, second.ReviewId)).Should().Contain("concludes do-not-proceed");

        _clock.Advance(TimeSpan.FromDays(1));
        var third = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Second session checked."), "reviewer-1", Scope))!.Review!;
        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().BeNull();
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, third.ReviewId)).Should().BeNull();
    }

    [Fact]
    public async Task ReviewOlderThanTheRequestedLimit_ReadsStale_AndReviewsSurviveANewStoreInstance()
    {
        var service = Service(WithinRangePaper(), Backtest());
        await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope);

        _clock.Advance(TimeSpan.FromDays(31));
        var reopened = new StrategyRunReviewService(Repository(), new JsonlStrategyRunReviewStore(_root), _clock);

        (await reopened.GetAsync("paper-1", Scope, maxAgeDays: 30))!.Standing.Should().Be(Tokens.StandingStale);
        (await reopened.GetAsync("paper-1", Scope, maxAgeDays: 60))!.Standing.Should().Be(Tokens.StandingCurrent);
        (await reopened.GetAsync("paper-1", Scope))!.Standing.Should().Be(Tokens.StandingCurrent, "no age limit applies unless asked for");
    }

    [Fact]
    public async Task EditedRecord_IsNotReadAsAReview_AndCannotBeCited()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var review = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-1", Scope))!.Review!;

        var path = Path.Combine(_root, "strategies", "run-reviews", "run-reviews.jsonl");
        File.WriteAllText(path, File.ReadAllText(path).Replace(Tokens.ConclusionDoNotProceed, Tokens.ConclusionSupportsNextStage));

        var history = await service.GetAsync("paper-1", Scope);
        history!.Reviews.Should().BeEmpty();
        history.UnreadableRecordCount.Should().Be(1);
        // The edited record might be the one that holds the run, so it is not treated as absent.
        history.HoldsLivePromotion.Should().BeTrue();
        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().Contain("no longer match their identifier");
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, review.ReviewId)).Should().Contain("cannot be verified");
    }

    [Fact]
    public async Task UnreadableLine_HoldsEveryLivePromotion_BecauseItCannotBeAttributedToARun()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var review = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-1", Scope))!.Review!;
        File.AppendAllText(Path.Combine(_root, "strategies", "run-reviews", "run-reviews.jsonl"), "{\"review\":{\"reviewId\":\n");

        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().Contain("1 record(s) that cannot be read");
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, review.ReviewId)).Should().Contain("cannot be verified");
        var history = await service.GetAsync("paper-1", Scope);
        history!.PromotionEvidenceReference.Should().BeNull();
        history.Reviews.Should().ContainSingle("the readable review is still shown");
    }

    [Fact]
    public async Task ReviewStoreThatCannotBeOpened_IsAnError_NotAnEmptyHistory()
    {
        // A privileged process ignores directory permissions, so the condition cannot be produced.
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return;

        var service = Service(WithinRangePaper(), Backtest());
        await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-1", Scope);
        var directory = Path.Combine(_root, "strategies", "run-reviews");
        File.SetUnixFileMode(directory, UnixFileMode.None);
        try
        {
            // File.Exists would say false here. The hold must not disappear with the permission.
            var read = () => service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope);
            await read.Should().ThrowAsync<UnauthorizedAccessException>();
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task ReviewStoreThatDoesNotExist_IsAnEmptyHistory_AndAReadCreatesNothing()
    {
        var service = Service(WithinRangePaper(), Backtest());

        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().BeNull();
        (await service.GetAsync("paper-1", Scope))!.Reviews.Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "strategies", "run-reviews")).Should().BeFalse();
    }

    [Theory]
    [InlineData("\"comparisonSummary\":\"")]
    [InlineData("\"label\":\"")]
    [InlineData("\"unit\":\"")]
    public async Task RecordWhoseDisplayedEvidenceWasAltered_IsNotIntact(string field)
    {
        // The summary, a measure's label and its unit are shown as what the reviewer read. A record
        // changed only there must not read as intact or remain citable.
        var service = Service(WithinRangePaper(), Backtest());
        var review = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-1", Scope))!.Review!;
        var path = Path.Combine(_root, "strategies", "run-reviews", "run-reviews.jsonl");
        var stored = File.ReadAllText(path);
        var at = stored.IndexOf(field, StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0);
        File.WriteAllText(path, stored.Insert(at + field.Length, "Edited "));

        var history = await service.GetAsync("paper-1", Scope);
        history!.Reviews.Should().BeEmpty();
        history.UnreadableRecordCount.Should().Be(1);
        history.HoldsLivePromotion.Should().BeTrue();
        (await service.VerifyCitationAsync(_runs["paper-1"], Scope, review.ReviewId)).Should().Contain("cannot be verified");
    }

    [Theory]
    [InlineData("\"runId\":\"paper-1\"", "\"runId\":\"paper-9\"")]
    [InlineData("\"tenantId\":\"tenant-a\"", "\"tenantId\":\"tenant-z\"")]
    [InlineData("\"companyId\":\"company-a\"", "\"companyId\":\"company-z\"")]
    public async Task RecordWhoseRunOrScopeWasAltered_StillHolds_BecauseItCannotBeAssignedElsewhere(string from, string to)
    {
        // The record stays readable JSON and now names another run or tenant. Filtering on those
        // fields first would drop it and lift the hold on the run it was recorded for.
        var service = Service(WithinRangePaper(), Backtest());
        await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-1", Scope);
        var path = Path.Combine(_root, "strategies", "run-reviews", "run-reviews.jsonl");
        var stored = File.ReadAllText(path);
        stored.Should().Contain(from);
        File.WriteAllText(path, stored.Replace(from, to));

        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().Contain("no longer match their identifier");
        var history = await service.GetAsync("paper-1", Scope);
        history!.HoldsLivePromotion.Should().BeTrue();
        history.UnreadableRecordCount.Should().Be(1);
        history.Reviews.Should().BeEmpty();
    }

    [Fact]
    public async Task KeepObserving_AfterAnAdverseReview_DoesNotLiftTheHold()
    {
        var service = Service(WithinRangePaper(), Backtest());
        var adverse = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-1", Scope))!.Review!;
        _clock.Advance(TimeSpan.FromMinutes(5));
        await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionContinueObserving, "Let it run.", AcknowledgedMeasures: ["fills-per-day"]),
            "approver-1", Scope);

        (await service.GetLivePromotionHoldAsync(_runs["paper-1"], Scope)).Should().Contain(adverse.ReviewId);
        var history = await service.GetAsync("paper-1", Scope);
        history!.HoldsLivePromotion.Should().BeTrue();
        history.Reviews[0].AcknowledgedMeasures.Should().BeEmpty("an acknowledgement is retained only with a supporting conclusion");
    }

    [Fact]
    public async Task UnscopedCaller_ReadsTheLatestReviewByRecordingOrder_NotByEachTenantsOwnNumbering()
    {
        // A legacy run every tenant can read. Tenant B records three reviews, then tenant A an adverse first one.
        var paper = WithinRangePaper() with { ParameterSet = null };
        var service = Service(paper, Backtest() with { ParameterSet = null });
        var tenantB = new StrategyRunReadScope("tenant-b", "company-b");
        for (var index = 0; index < 3; index++)
        {
            await service.RecordAsync("paper-1",
                new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Fine."), "reviewer-b", tenantB);
        }

        var adverse = (await service.RecordAsync("paper-1",
            new RecordStrategyRunReviewRequest(Tokens.ConclusionDoNotProceed, "No."), "reviewer-a", Scope))!.Review!;

        adverse.Sequence.Should().Be(1, "each tenant numbers its own reviews");
        (await service.GetLivePromotionHoldAsync(paper, scope: null)).Should().Contain(adverse.ReviewId);
    }

    [Fact]
    public async Task LivePromotion_VerifiesACitedReview_AndIsHeldByAnAdverseOne()
    {
        // Synthetic paper run, in-memory controls, no brokerage connection and no order.
        var harness = await PromotionHarness.CreateAsync(_root, _clock);
        var reviews = harness.Reviews;

        // 1. A citation of a review that does not exist is refused; nothing is promoted.
        var missing = await harness.ApproveAsync("paper-review/rr-000000000000000000000000");
        missing.Success.Should().BeFalse();
        missing.Reason.Should().Contain("PAPER_VALIDATION_REVIEWED names review rr-000000000000000000000000, which is not retained");

        // 2. An adverse latest review holds the promotion at evaluation and at approval,
        //    whatever the approval cites.
        var adverse = (await reviews.RecordAsync(harness.Paper.RunId,
            new RecordStrategyRunReviewRequest(Tokens.ConclusionReassessResearch, "Research again."), "reviewer-1", Scope))!.Review!;
        var evaluation = await harness.Promotions.EvaluateAsync(harness.Paper.RunId, Scope);
        evaluation.IsEligible.Should().BeFalse();
        evaluation.BlockingReasons.Should().Contain(reason => reason.Contains(adverse.ReviewId));
        (await harness.ApproveAsync("paper-validation/free-text")).Success.Should().BeFalse();

        // 3. A later supporting review lifts the hold and can be cited.
        _clock.Advance(TimeSpan.FromHours(1));
        var supporting = (await reviews.RecordAsync(harness.Paper.RunId,
            new RecordStrategyRunReviewRequest(Tokens.ConclusionSupportsNextStage, "Research repeated; consistent."), "reviewer-1", Scope))!.Review!;
        (await harness.Promotions.EvaluateAsync(harness.Paper.RunId, Scope)).BlockingReasons
            .Should().NotContain(reason => reason.Contains("review"));

        // The replaced review cannot be cited in its place.
        (await harness.ApproveAsync($"paper-review/{adverse.ReviewId}")).Reason.Should().Contain("has replaced");
        (await harness.RunCountAsync(RunType.Live)).Should().Be(0, "no refused approval created a live run");

        var approved = await harness.ApproveAsync($"paper-review/{supporting.ReviewId}");
        approved.Success.Should().BeTrue(approved.Reason);
        (await harness.RunCountAsync(RunType.Live)).Should().Be(1);
        (await harness.Promotions.GetPromotionHistoryAsync(Scope)).Single().EvidenceReferences
            .Should().Contain($"PAPER_VALIDATION_REVIEWED:paper-review/{supporting.ReviewId}");
    }

    [Fact]
    public async Task LivePromotion_NamingAReview_IsRefusedWhereReviewsCannotBeRead()
    {
        var harness = await PromotionHarness.CreateAsync(_root, _clock, withReviews: false);

        var result = await harness.ApproveAsync("paper-review/rr-anything");

        result.Success.Should().BeFalse();
        result.Reason.Should().Contain("retained reviews cannot be read in this host");
        (await harness.RunCountAsync(RunType.Live)).Should().Be(0);

        // Text that only mentions a review is not accepted as if it had been checked.
        (await harness.ApproveAsync("see paper-review/rr-anything")).Reason.Should().Contain("must start with paper-review/");
        (await harness.RunCountAsync(RunType.Live)).Should().Be(0);

        // A reference that names no retained review is judged by the reviewer, as before.
        (await harness.ApproveAsync("paper-validation/free-text")).Success.Should().BeTrue();
    }

    private static StrategyRunEntry Backtest() => Fixture.Research().WithStrategyArtifact(Version);

    // 60 fills over 15 weekdays with a drawdown equal to research: every judged measure within range.
    private static StrategyRunEntry WithinRangePaper() =>
        Fixture.Paper(fills: 60, commissionPerFill: 12.5m, maxDrawdown: 0.08m).WithStrategyArtifact(Version);

    private StrategyRunReviewService Service(params StrategyRunEntry[] runs)
    {
        foreach (var run in runs)
            _runs[run.RunId] = run;
        return new StrategyRunReviewService(Repository(), new JsonlStrategyRunReviewStore(_root), _clock);
    }

    private IStrategyRepository Repository()
    {
        var repository = Substitute.For<IStrategyRepository>();
        repository.GetRunByIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _runs.GetValueOrDefault(call.Arg<string>()));
        return repository;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A promotion service over a real run store with every other live gate satisfied.</summary>
    private sealed class PromotionHarness
    {
        public required PromotionService Promotions { get; init; }
        public required StrategyRunReviewService Reviews { get; init; }
        public required StrategyRunStore Runs { get; init; }
        public required StrategyRunEntry Paper { get; init; }
        public required string OverrideId { get; init; }

        public static async Task<PromotionHarness> CreateAsync(string root, TimeProvider clock, bool withReviews = true)
        {
            var auditTrail = new ExecutionAuditTrailService(
                new ExecutionAuditTrailOptions(Path.Combine(root, "audit")), NullLogger<ExecutionAuditTrailService>.Instance);
            var controls = new ExecutionOperatorControlService(
                new ExecutionOperatorControlOptions(Path.Combine(root, "controls")),
                NullLogger<ExecutionOperatorControlService>.Instance, auditTrail);
            var runs = new StrategyRunStore();
            var reviews = new StrategyRunReviewService(runs, new JsonlStrategyRunReviewStore(root), clock);
            var promotions = new PromotionService(
                runs,
                new BacktestToLivePromoter(),
                new JsonlPromotionRecordStore(Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance),
                NullLogger<PromotionService>.Instance,
                controls,
                auditTrail,
                new BrokerageConfiguration { Gateway = "alpaca", LiveExecutionEnabled = true },
                trustEvidenceProvider: new PromotionTrustEvidenceStub(),
                paperReviews: withReviews ? reviews : null,
                walkForwardReports: TestWalkForwardReportStore.Shared);

            await runs.RecordRunAsync(Backtest());
            var paper = Passing(WithinRangePaper());
            await runs.RecordRunAsync(paper);
            var manualOverride = await controls.CreateManualOverrideAsync(new ManualOverrideRequest(
                Kind: ExecutionManualOverrideKinds.AllowLivePromotion,
                Reason: "Synthetic review test",
                CreatedBy: "ops",
                StrategyId: paper.StrategyId,
                RunId: paper.RunId));
            return new PromotionHarness
            {
                Promotions = promotions,
                Reviews = reviews,
                Runs = runs,
                Paper = paper,
                OverrideId = manualOverride.OverrideId
            };
        }

        public Task<PromotionDecisionResult> ApproveAsync(string paperValidationEvidence) =>
            Promotions.ApproveAsync(new PromotionApprovalRequest(
                RunId: Paper.RunId,
                ApprovedBy: "approver-1",
                ApprovalReason: "Synthetic live review",
                ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Live),
                EvidenceReferences: PromotionApprovalChecklist.CreateRequiredFor(RunType.Live).Select(item => item switch
                {
                    PromotionApprovalChecklist.PaperValidationReviewed => $"{item}:{paperValidationEvidence}",
                    PromotionApprovalChecklist.LiveOverrideReviewed => $"{item}:manual-override/{OverrideId}",
                    PromotionApprovalChecklist.PaperExecutionModelReviewed => $"{item}:paper-match/1+paper-cost/1",
                    _ => $"{item}:synthetic/evidence"
                }).ToArray(),
                ManualOverrideId: OverrideId), Scope);

        public async Task<int> RunCountAsync(RunType type)
        {
            var count = 0;
            await foreach (var run in Runs.GetAllRunsAsync())
            {
                if (run.RunType == type)
                    count++;
            }

            return count;
        }

        // The comparison fixture carries no risk-adjusted figures; the promotion policy needs them.
        private static StrategyRunEntry Passing(StrategyRunEntry run) => (run with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            Metrics = run.Metrics! with { Metrics = run.Metrics.Metrics with { SharpeRatio = 1.5d } },
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(1.1, 0.08m, 0.85, 6, DateTimeOffset.UtcNow)
        }).AsTestedRevision();
    }
}
