using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.StrategyRevisionAssessmentTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A reviewer who revises a strategy must be able to see which retained evidence and approvals
/// name the earlier version and so do not cover the new one. A record is assigned by the version
/// identifier it carries and by nothing else, and reading the list changes nothing.
/// </summary>
public sealed class StrategyRevisionAssessmentTests
{
    private static readonly StrategyRunReadScope ReadScope = new("synthetic-tenant", "synthetic-company");
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ARevisedParameter_ListsEveryRecordTheEarlierVersionHoldsAndTheNewOneDoesNot()
    {
        using var fixture = new Fixture();
        // Version one (lookback 20) went the whole way: a backtest with out-of-sample evidence, a paper
        // approval, a paper run, and a live approval carrying an authorization that has since expired.
        var backtest = await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true, walkForward: true);
        var paper = await fixture.RunAsync("paper-v1", fixture.VersionOne, RunType.Paper, parent: "bt-v1", validationReferences: 2);
        fixture.Approve("promo-paper", backtest, RunType.Paper, "paper-v1", fixture.VersionOne);
        fixture.Approve("promo-live", paper, RunType.Live, "live-v1", fixture.VersionOne,
            grant: Grant(expires: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)));
        // Version two (lookback 30) has been backtested and nothing else.
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        assessment.Status.Should().Be(StrategyVersionDiffTokens.StatusCompared);
        assessment.IsIdentical.Should().BeFalse();
        assessment.ApprovalReusable.Should().BeFalse();
        assessment.BaseArtifactId.Should().Be(fixture.VersionOne);
        assessment.TargetArtifactId.Should().Be(fixture.VersionTwo);
        assessment.ChangedInputs.Should().Equal("Parameters");
        assessment.Evidence.Select(line => (line.Kind, line.Standing, line.BaseCount, line.TargetCount)).Should().Equal(
            (Tokens.KindBacktest, Tokens.HeldByBoth, 1, 1),
            (Tokens.KindWalkForward, Tokens.ToProduceAgain, 1, 0),
            (Tokens.KindPaperApproval, Tokens.ToProduceAgain, 1, 0),
            (Tokens.KindPaperRun, Tokens.ToProduceAgain, 1, 0),
            (Tokens.KindLiveApproval, Tokens.ToProduceAgain, 1, 0),
            (Tokens.KindLiveAuthorization, Tokens.ToProduceAgain, 1, 0));
        assessment.Summary.Should().Be(
            "Retained for Backtest run bt-v1 and not for Backtest run bt-v2: out-of-sample evidence, paper approval, paper run, live approval, live authorization.");
        Line(assessment, Tokens.KindPaperApproval).Base.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new StrategyRevisionEvidenceItemDto(
                "bt-v1", "promo-paper", Start.AddDays(1), "Approved for paper by synthetic-reviewer"));
        Line(assessment, Tokens.KindPaperRun).Base.Single().Detail.Should().Be("Paper run, running, 2 validation reference(s)");
        Line(assessment, Tokens.KindWalkForward).Base.Single().Detail.Should()
            .Be("Walk-forward evidence over 4 window(s), recorded on the backtest run");
        assessment.AuthorityStatement.Should().Be(StrategyRevisionAssessmentService.AuthorityStatement);
        assessment.UnassignedApprovalCount.Should().Be(0);
        fixture.Promotions.Writes.Should().Be(0, "reading the assessment must not record a decision");
    }

    [Fact]
    public async Task TwoRunsOfOneVersion_ShareItsRecords_AndNothingIsToBeProducedAgain()
    {
        using var fixture = new Fixture();
        var first = await fixture.RunAsync("bt-a", fixture.VersionOne, RunType.Backtest, result: true, walkForward: true);
        await fixture.RunAsync("bt-b", fixture.VersionOne, RunType.Backtest, result: true);
        fixture.Approve("promo-paper", first, RunType.Paper, "paper-a", fixture.VersionOne);

        var assessment = (await fixture.Service().GetAsync("bt-a", "bt-b", ReadScope))!;

        assessment.IsIdentical.Should().BeTrue();
        assessment.ApprovalReusable.Should().BeTrue();
        assessment.Summary.Should().Be("Both sides are the same version. Its retained evidence and approvals belong to both.");
        assessment.Evidence.Select(line => (line.Kind, line.Standing, line.BaseCount, line.TargetCount)).Should().Equal(
            (Tokens.KindBacktest, Tokens.SameVersion, 2, 2),
            (Tokens.KindWalkForward, Tokens.SameVersion, 1, 1),
            (Tokens.KindPaperApproval, Tokens.SameVersion, 1, 1),
            (Tokens.KindPaperRun, Tokens.NotHeld, 0, 0),
            (Tokens.KindLiveApproval, Tokens.NotHeld, 0, 0),
            (Tokens.KindLiveAuthorization, Tokens.NotHeld, 0, 0));
        assessment.Evidence.Should().NotContain(line => line.Standing == Tokens.ToProduceAgain);
    }

    [Fact]
    public async Task ARecordHeldOnlyByTheNewVersion_IsNotReportedAsMissing()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true, walkForward: true);

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        Line(assessment, Tokens.KindWalkForward).Standing.Should().Be(Tokens.HeldByTargetOnly);
        assessment.Summary.Should().Be("Nothing retained for Backtest run bt-v1 is missing for Backtest run bt-v2.");
    }

    [Fact]
    public async Task ABacktestStartedWithoutAResult_IsNotCountedAsBacktestEvidence()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: false);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        Line(assessment, Tokens.KindBacktest).Should().BeEquivalentTo(
            new { Standing = Tokens.HeldByTargetOnly, BaseCount = 0, TargetCount = 1 });
    }

    [Fact]
    public async Task AnApproval_IsAssignedByItsOwnVersion_OrItsSourceRuns_AndRejectionsAreNotApprovals()
    {
        using var fixture = new Fixture();
        var one = await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true);
        var two = await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);
        // An older record that predates version identity on approvals: it follows its source run.
        fixture.Approve("promo-legacy", one, RunType.Paper, "paper-v1", artifactId: null);
        fixture.Approve("promo-rejected", two, RunType.Paper, null, fixture.VersionTwo, decision: PromotionDecisionKinds.Rejected);

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        var approval = Line(assessment, Tokens.KindPaperApproval);
        approval.Standing.Should().Be(Tokens.ToProduceAgain);
        approval.Base.Single().PromotionId.Should().Be("promo-legacy");
        approval.TargetCount.Should().Be(0, "a rejection is a decision, not an approval the version holds");
    }

    [Fact]
    public async Task RunsWithoutAVersion_OfAThirdVersion_OrOfAnotherStrategyWithTheSameName_AreCountedForNeitherSide()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);
        await fixture.RunAsync("bt-unversioned", artifactId: null, RunType.Backtest, result: true, walkForward: true);
        await fixture.RunAsync("bt-v3", await fixture.RetainAsync(lookback: "40"), RunType.Backtest, result: true, walkForward: true);
        // Same display name, same version identifier copied on, different strategy: not this strategy's record.
        await fixture.RunAsync("bt-lookalike", fixture.VersionTwo, RunType.Backtest, result: true, walkForward: true,
            strategyId: "another-strategy");

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        assessment.UnattributedRunCount.Should().Be(1);
        assessment.OtherVersionRunCount.Should().Be(1);
        Line(assessment, Tokens.KindBacktest).Should().BeEquivalentTo(new { BaseCount = 1, TargetCount = 1 });
        Line(assessment, Tokens.KindWalkForward).Standing.Should().Be(Tokens.NotHeld);
        assessment.Notes.Should().Contain("1 run(s) of this strategy retained no version and are counted for neither side.")
            .And.Contain("1 run(s) of this strategy belong to other versions and are not shown.");
    }

    [Fact]
    public async Task WithoutAnApprovalHistory_ApprovalLinesAreUnknown_NotEmpty()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true, walkForward: true);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);

        var assessment = (await fixture.Service(withPromotions: false).GetAsync("bt-v1", "bt-v2", ReadScope))!;

        foreach (var kind in new[] { Tokens.KindPaperApproval, Tokens.KindLiveApproval, Tokens.KindLiveAuthorization })
        {
            var line = Line(assessment, kind);
            line.Standing.Should().Be(Tokens.Unavailable);
            line.BaseCount.Should().BeNull();
            line.TargetCount.Should().BeNull();
        }

        Line(assessment, Tokens.KindWalkForward).Standing.Should().Be(Tokens.ToProduceAgain);
        assessment.Summary.Should().Be(
            "Retained for Backtest run bt-v1 and not for Backtest run bt-v2: out-of-sample evidence. 3 kind(s) could not be read.");
    }

    [Fact]
    public async Task ALiveAuthorization_ReportsItsPresentState_OrSaysTheStateWasNotRead()
    {
        using var fixture = new Fixture();
        var paper = await fixture.RunAsync("paper-v1", fixture.VersionOne, RunType.Paper);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);
        fixture.Approve("promo-live", paper, RunType.Live, "live-v1", fixture.VersionOne,
            grant: Grant(expires: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)));

        var unread = (await fixture.Service().GetAsync("paper-v1", "bt-v2", ReadScope))!;
        var read = (await fixture.Service(withAuthorization: true).GetAsync("paper-v1", "bt-v2", ReadScope))!;

        var notRead = Line(unread, Tokens.KindLiveAuthorization).Base.Single();
        notRead.State.Should().Be(Tokens.Unavailable);
        notRead.Detail.Should().Be("Live authorization for 1 symbol(s), expiring 2026-04-01: current state not read.");
        var expired = Line(read, Tokens.KindLiveAuthorization).Base.Single();
        expired.RunId.Should().Be("live-v1");
        expired.State.Should().Be("Expired", "the fixture clock is past the grant's expiry");
        expired.Detail.Should().Be(
            "Live authorization for 1 symbol(s), expiring 2026-04-01: Expired. The live strategy authorization has expired.");
        Line(read, Tokens.KindLiveAuthorization).Standing.Should().Be(Tokens.ToProduceAgain);
    }

    [Fact]
    public async Task ARunOrApprovalOutsideTheCallersCompany_IsNeitherComparedNorCounted()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);
        var foreign = await fixture.RunAsync("bt-foreign", fixture.VersionOne, RunType.Backtest, result: true,
            walkForward: true, company: "another-company");
        fixture.Approve("promo-foreign", foreign, RunType.Paper, "paper-foreign", fixture.VersionOne);

        (await fixture.Service().GetAsync("bt-v1", "bt-foreign", ReadScope)).Should().BeNull();
        (await fixture.Service().GetAsync("bt-foreign", "bt-v2", ReadScope)).Should().BeNull();
        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        Line(assessment, Tokens.KindBacktest).BaseCount.Should().Be(1);
        Line(assessment, Tokens.KindWalkForward).Standing.Should().Be(Tokens.NotHeld);
        Line(assessment, Tokens.KindPaperApproval).Standing.Should().Be(Tokens.NotHeld);
        assessment.UnassignedApprovalCount.Should().Be(0, "another company's approval is not counted, even as unassigned");
    }

    [Fact]
    public async Task ARunThatRetainedNoVersion_CannotBeAssessed_AndReportsNoLines()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-unversioned", artifactId: null, RunType.Backtest, result: true, walkForward: true);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);

        var assessment = (await fixture.Service().GetAsync("bt-unversioned", "bt-v2", ReadScope))!;

        assessment.Status.Should().Be(StrategyVersionDiffTokens.StatusUnversioned);
        assessment.Evidence.Should().BeEmpty("records cannot be assigned to a version the run did not retain");
        assessment.ApprovalReusable.Should().BeFalse();
    }

    [Fact]
    public async Task EachSideListsItsNewestRecordsFirst_UpToTheLimit_WithACompleteCount()
    {
        using var fixture = new Fixture();
        for (var index = 0; index < StrategyRevisionAssessmentService.MaxItemsPerSide + 2; index++)
            await fixture.RunAsync($"bt-v1-{index:00}", fixture.VersionOne, RunType.Backtest, result: true, startedAfterDays: index);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);

        var assessment = (await fixture.Service().GetAsync("bt-v1-00", "bt-v2", ReadScope))!;

        var backtests = Line(assessment, Tokens.KindBacktest);
        backtests.BaseCount.Should().Be(12);
        backtests.Base.Select(item => item.RunId).Should().Equal(
            Enumerable.Range(2, 10).Reverse().Select(index => $"bt-v1-{index:00}"));
    }

    [Fact]
    public async Task ADesignSavedAgainWithoutAChange_IsNotReadAsTheSameVersion_BecausePromotionAsksForANewBacktest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var designer = await StrategyVersionDiffTests.Fixture.CreateAsync(timeout.Token);
        var artifactId = await designer.Artifacts.RetainAsync(
            StrategyArtifact.FromScopedDesigner(designer.Document, designer.Scope, designer.Realism), timeout.Token);
        var run = designer.CreateRun(designer.Document, designer.Realism).WithStrategyArtifact(artifactId) with
        {
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(1.1, 0.06m, 0.8, 4, Start)
        };
        await designer.Runs.RecordRunAsync(run, timeout.Token);
        // A rename does not change a governed input, but it is a new saved revision.
        await designer.Designs.SaveAsync(designer.Scope, "operator",
            designer.Document with { Name = "Renamed design" }, designer.Document.Revision, timeout.Token);
        var service = new StrategyRevisionAssessmentService(designer.Runs, designer.Service, new RecordingPromotionStore());

        var assessment = (await service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        assessment.IsIdentical.Should().BeTrue();
        assessment.ApprovalReusable.Should().BeFalse();
        var walkForward = Line(assessment, Tokens.KindWalkForward);
        walkForward.Standing.Should().Be(Tokens.SameInputsResaved);
        walkForward.Detail.Should().Be(
            "The governed inputs are the same, but the design was saved again after this run. These out-of-sample evidence records " +
            "name the earlier saved revision, and the promotion review asks for a backtest of the latest one.");
        assessment.Evidence.Should().NotContain(line => line.Standing == Tokens.SameVersion);
        assessment.Summary.Should().StartWith("The governed inputs are the same, but the retained records name an earlier saved revision.");
    }

    [Fact]
    public async Task AChangedDesignThatNoRunHasUsed_HoldsNothing_SoEverythingTheRunsVersionHoldsIsToBeProducedAgain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var designer = await StrategyVersionDiffTests.Fixture.CreateAsync(timeout.Token);
        var artifactId = await designer.Artifacts.RetainAsync(
            StrategyArtifact.FromScopedDesigner(designer.Document, designer.Scope, designer.Realism), timeout.Token);
        var run = designer.CreateRun(designer.Document, designer.Realism).WithStrategyArtifact(artifactId) with
        {
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(1.1, 0.06m, 0.8, 4, Start)
        };
        await designer.Runs.RecordRunAsync(run, timeout.Token);
        await designer.Designs.SaveAsync(designer.Scope, "operator",
            designer.Document with { Universe = [.. designer.Document.Universe, "qqq"] }, designer.Document.Revision, timeout.Token);
        var service = new StrategyRevisionAssessmentService(designer.Runs, designer.Service, new RecordingPromotionStore());

        var assessment = (await service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        assessment.IsIdentical.Should().BeFalse();
        assessment.ChangedInputs.Should().Equal("Universe");
        Line(assessment, Tokens.KindWalkForward).Should().BeEquivalentTo(
            new { Standing = Tokens.ToProduceAgain, BaseCount = 1, TargetCount = 0 });
        assessment.Notes.Should().Contain(note => note.StartsWith("The saved design is read under this run's cost and fill assumptions."));
    }

    [Fact]
    public async Task AnApprovalThatCannotBeTiedToAVersionInTheCallersScope_IsCountedAsUnassigned_AndNoneIsNotClaimed()
    {
        using var fixture = new Fixture();
        var one = await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);
        // The paper run this live approval was decided on is no longer in the run store.
        fixture.Approve("promo-orphan", one with { RunId = "paper-gone", RunType = RunType.Paper }, RunType.Live, "live-v1", fixture.VersionOne);
        // A run that names no tenant and company is readable as a run; its approval is not handed to every tenant.
        var legacy = await fixture.RunAsync("bt-legacy", fixture.VersionOne, RunType.Backtest, result: true, scoped: false);
        fixture.Approve("promo-legacy-scope", legacy, RunType.Paper, "paper-legacy", fixture.VersionOne);

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-v2", ReadScope))!;

        assessment.UnassignedApprovalCount.Should().Be(2);
        foreach (var kind in new[] { Tokens.KindPaperApproval, Tokens.KindLiveApproval, Tokens.KindLiveAuthorization })
        {
            var line = Line(assessment, kind);
            line.Standing.Should().Be(Tokens.Unavailable, "an approval that could not be assigned may belong to either version");
            line.BaseCount.Should().BeNull();
            line.Base.Should().BeEmpty();
        }

        Line(assessment, Tokens.KindBacktest).BaseCount.Should().Be(2, "the legacy run itself is visible and carries version one");
        assessment.Notes.Should().Contain(note => note.StartsWith("2 approval(s) of this strategy could not be assigned to a version here"));
    }

    [Fact]
    public async Task AnUnreadableRevocationRecord_LeavesTheAuthorizationListedWithItsStateUnknown()
    {
        using var fixture = new Fixture();
        var paper = await fixture.RunAsync("paper-v1", fixture.VersionOne, RunType.Paper);
        await fixture.RunAsync("bt-v2", fixture.VersionTwo, RunType.Backtest, result: true);
        fixture.Approve("promo-live", paper, RunType.Live, "live-v1", fixture.VersionOne,
            grant: Grant(expires: new DateTimeOffset(2027, 4, 1, 0, 0, 0, TimeSpan.Zero)));
        fixture.CorruptRevocation("live-v1");

        var assessment = (await fixture.Service(withAuthorization: true).GetAsync("paper-v1", "bt-v2", ReadScope))!;

        var grant = Line(assessment, Tokens.KindLiveAuthorization).Base.Single();
        grant.State.Should().Be(Tokens.Unavailable, "a revocation record that cannot be read is never read as no revocation");
        grant.Detail.Should().Be("Live authorization for 1 symbol(s), expiring 2027-04-01: current state could not be verified.");
    }

    [Fact]
    public async Task RunsOfTwoDifferentStrategies_AreSaidToBeSo()
    {
        using var fixture = new Fixture();
        await fixture.RunAsync("bt-v1", fixture.VersionOne, RunType.Backtest, result: true);
        await fixture.RunAsync("bt-other", fixture.VersionTwo, RunType.Backtest, result: true, strategyId: "another-strategy");

        var assessment = (await fixture.Service().GetAsync("bt-v1", "bt-other", ReadScope))!;

        assessment.Notes.Should().Contain("The two runs belong to different strategies. Records of both are read, each under its own version.");
    }

    internal static StrategyRevisionEvidenceLineDto Line(StrategyRevisionAssessmentDto assessment, string kind) =>
        assessment.Evidence.Single(line => line.Kind == kind);

    private static StrategyLiveAuthorization Grant(DateTimeOffset expires) =>
        new(Fixture.Account, "synthetic-gateway", new string('b', 64), ["SPY"], 1_000m, "USD", expires);

    private sealed class Fixture : IDisposable
    {
        public static readonly Guid Account = Guid.Parse("bc6a7728-54da-45d4-94c4-103d612d776a");
        private const string StrategyId = "synthetic-momentum";
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-revision-assessment-");
        private readonly StrategyRunStore _runs = new();
        private readonly StrategyArtifactRegistry _artifacts;

        public Fixture()
        {
            _artifacts = new StrategyArtifactRegistry(_root.FullName);
            VersionOne = RetainAsync("20").GetAwaiter().GetResult();
            VersionTwo = RetainAsync("30").GetAwaiter().GetResult();
        }

        public string VersionOne { get; }
        public string VersionTwo { get; }
        public RecordingPromotionStore Promotions { get; } = new();

        public Task<string> RetainAsync(string lookback) => _artifacts.RetainAsync(new StrategyArtifact(
            StrategyId, StrategyAuthoringRoute.Code, "synthetic-revision",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = lookback },
            ["SPY"], "synthetic-dataset", "synthetic-realism"));

        public StrategyRevisionAssessmentService Service(bool withPromotions = true, bool withAuthorization = false) =>
            new(_runs, new StrategyVersionDiffService(_runs, _artifacts), withPromotions ? Promotions : null,
                withAuthorization
                    ? new StrategyLiveAuthorizationService(_root.FullName, _runs, Promotions, _artifacts, gateway: null,
                        new FixedClock(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)),
                        static (_, _) => Task.FromResult(true))
                    : null);

        public async Task<StrategyRunEntry> RunAsync(
            string runId,
            string? artifactId,
            RunType runType,
            bool result = false,
            bool walkForward = false,
            string? parent = null,
            int validationReferences = 0,
            string company = "synthetic-company",
            string strategyId = StrategyId,
            int startedAfterDays = 0,
            bool scoped = true)
        {
            var run = new StrategyRunEntry(
                runId, strategyId, "Synthetic momentum", runType, Start.AddDays(startedAfterDays),
                EndedAt: result ? Start.AddDays(startedAfterDays).AddHours(1) : null,
                Metrics: result ? PassingResult() : null,
                ParameterSet: scoped
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["workstationTenantId"] = "synthetic-tenant",
                        ["workstationCompanyId"] = company
                    }
                    : null,
                ParentRunId: parent,
                PaperValidationReferences: [.. Enumerable.Range(1, validationReferences).Select(index => $"paper-validation-{index}")],
                WalkForwardEvidence: walkForward
                    ? new StrategyRunWalkForwardEvidence(1.1, 0.06m, 0.8, 4, Start.AddHours(2))
                    : null,
                FundAccountId: Account)
            {
                StrategyArtifactId = artifactId
            };
            await _runs.RecordRunAsync(run);
            return run;
        }

        public void Approve(
            string promotionId,
            StrategyRunEntry source,
            RunType target,
            string? targetRunId,
            string? artifactId,
            string decision = PromotionDecisionKinds.Approved,
            StrategyLiveAuthorization? grant = null) =>
            Promotions.Records.Add(new StrategyPromotionRecord(
                promotionId, source.StrategyId, source.StrategyName, source.RunType, target, source.RunId, targetRunId,
                1.5, 0.02m, 0.10m, decision, Start.AddDays(1), ApprovedBy: "synthetic-reviewer")
            {
                StrategyArtifactId = artifactId,
                LiveAuthorization = grant
            });

        /// <summary>Leaves a revocation record for the run that is not valid JSON.</summary>
        public void CorruptRevocation(string runId)
        {
            var directory = Path.Combine(_root.FullName, "strategies", "authorization-revocations");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, Sha256Digest.ComputeUtf8(runId) + ".json"), "{ not json");
        }

        public void Dispose() => _root.Delete(recursive: true);

        private static BacktestResult PassingResult()
        {
            var request = new BacktestRequest(new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 1), Symbols: ["SPY"],
                InitialCash: 100_000m, DataRoot: "./data");
            var metrics = new BacktestMetrics(
                InitialCapital: 100_000m, FinalEquity: 110_000m, GrossPnl: 10_000m, NetPnl: 9_500m, TotalReturn: 0.10m,
                AnnualizedReturn: 0.25m, SharpeRatio: 1.5d, SortinoRatio: 2.0d, CalmarRatio: 3.0d, MaxDrawdown: 2_000m,
                MaxDrawdownPercent: 0.02m, MaxDrawdownRecoveryDays: 5, ProfitFactor: 2.0d, WinRate: 0.65d, TotalTrades: 20,
                WinningTrades: 13, LosingTrades: 7, TotalCommissions: 500m, TotalMarginInterest: 0m, TotalShortRebates: 0m,
                Xirr: 0.22d, SymbolAttribution: new Dictionary<string, SymbolAttribution>());
            return new BacktestResult(
                request, new HashSet<string>(["SPY"], StringComparer.OrdinalIgnoreCase),
                Snapshots: [], CashFlows: [], Fills: [], Metrics: metrics,
                Ledger: new global::Meridian.Ledger.Ledger(), ElapsedTime: TimeSpan.FromMinutes(5),
                TotalEventsProcessed: 500);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal sealed class RecordingPromotionStore : IPromotionRecordStore
    {
        public List<StrategyPromotionRecord> Records { get; } = [];
        public int Writes { get; private set; }

        public Task<IReadOnlyList<StrategyPromotionRecord>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StrategyPromotionRecord>>([.. Records]);

        public Task AppendAsync(StrategyPromotionRecord record, CancellationToken ct = default)
        {
            Writes++;
            Records.Add(record);
            return Task.CompletedTask;
        }
    }
}
