using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Tokens = Meridian.Contracts.Workstation.InvestmentThesisTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A thesis reads its stated criteria on retained runs. Every expected reading below is worked by
/// hand from the fixture figures named beside it; none is taken from the service under test.
/// </summary>
public sealed partial class InvestmentThesisTests : IDisposable
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private static readonly StrategyRunReadScope OtherScope = new("tenant-b", "company-b");
    private const string Analyst = "analyst-1";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "theses", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunStore _runs = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly InvestmentThesisService _service;

    public InvestmentThesisTests()
    {
        _service = new InvestmentThesisService(_runs, new JsonlInvestmentThesisStore(_root), _time);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // Research criteria: return at least 10%, drawdown at most 10%, at least 100 fills.
    // Deployed criteria: drawdown at most 12%, return at least 0.
    private static StateInvestmentThesisRequest Momentum(string? candidateRunId = null, string? label = null) => new(
        Title: "Twelve-month momentum persists in large caps",
        Rationale: "Investors under-react to gradual news, so recent winners keep outperforming for some months.",
        ExpectedReturnSource: "Cross-sectional momentum premium",
        Universe: "US large-cap equities",
        Horizon: "One to six months",
        Benchmark: "S&P 500 total return",
        InvalidatedBy: "A drawdown beyond 10% in research, or the premium disappearing after costs.",
        Criteria:
        [
            new(Tokens.MeasureTotalReturn, 0.10m, Tokens.StageResearch),
            new(Tokens.MeasureMaxDrawdown, 0.10m, Tokens.StageResearch),
            new(Tokens.MeasureFillCount, 100m, Tokens.StageResearch),
            new(Tokens.MeasureMaxDrawdown, 0.12m, Tokens.StageDeployed),
            new(Tokens.MeasureTotalReturn, 0m, Tokens.StageDeployed)
        ],
        CandidateRunId: candidateRunId,
        CandidateLabel: label);

    /// <summary>A well-formed artifact identifier for a named fixture version ("a" gives sa1-aaaa…).</summary>
    internal static string Version(char name) => "sa1-" + new string(name, 64);

    // Calendar 2024, 524 fills retained in the cost report, ending 31 December 2024 21:00 UTC.
    private static StrategyRunEntry Backtest(string runId, string? artifact, decimal totalReturn, decimal maxDrawdown)
    {
        var run = Fixture.Run(runId, RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn, maxDrawdown,
            tca: new TcaCostSummary(13_100m, 13_100_000m, 13_100_000m, 26_200_000m, 5.0, 524, 262, 262),
            retainedFillCount: 524);
        return artifact is null ? run : run.WithStrategyArtifact(artifact);
    }

    // 2 to 20 November 2026, 75 fill rows retained.
    private static StrategyRunEntry Paper(string runId, string? artifact, decimal totalReturn, decimal maxDrawdown, string? parent = null)
    {
        var run = Fixture.Run(runId, RunType.Paper, new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20),
            totalReturn, maxDrawdown, fills: Fixture.Fills(75, 200, 250m, 10m), parent: parent, summaryOnly: true);
        return artifact is null ? run : run.WithStrategyArtifact(artifact);
    }

    private async Task<InvestmentThesisDto> StateWithAsync(params StrategyRunEntry[] runs)
    {
        foreach (var run in runs)
            await _runs.RecordRunAsync(run);
        var stated = await _service.StateAsync(Momentum(), Scope, Analyst);
        stated.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", stated.Errors));
        return stated.Thesis!;
    }

    private async Task<InvestmentThesisDto> LinkAsync(string thesisId, string runId, string? label = null)
    {
        var linked = await _service.LinkCandidateAsync(thesisId, new(runId, label), Scope, Analyst);
        linked.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", linked.Errors));
        return linked.Thesis!;
    }

    private static InvestmentThesisCriterionReadingDto Reading(InvestmentThesisStageEvidenceDto stage, string measure) =>
        stage.Readings.Single(reading => reading.Measure == measure);

    [Fact]
    public async Task TwoVariants_AreReadAgainstTheSameStatedCriteria()
    {
        // Variant A: return 13.1% (>= 10% met), drawdown 8% (<= 10% met), 524 fills (>= 100 met).
        // Variant B: return 25% (met), drawdown 22% (> 10% not met), 524 fills (met).
        var thesis = await StateWithAsync(
            Backtest("bt-a", Version('a'), 0.131m, 0.08m),
            Backtest("bt-b", Version('b'), 0.25m, 0.22m));
        await LinkAsync(thesis.ThesisId, "bt-a", "20/50 crossover");
        thesis = await LinkAsync(thesis.ThesisId, "bt-b", "50/200 crossover");

        thesis.Status.Should().Be(Tokens.StatusOpen);
        thesis.Current.Rationale.Should().StartWith("Investors under-react");
        thesis.Current.Criteria.Select(c => (c.Code, c.Measure, c.Comparator, c.Stage)).Should().Equal(
            ("c1", Tokens.MeasureTotalReturn, Tokens.ComparatorAtLeast, Tokens.StageResearch),
            ("c2", Tokens.MeasureMaxDrawdown, Tokens.ComparatorAtMost, Tokens.StageResearch),
            ("c3", Tokens.MeasureFillCount, Tokens.ComparatorAtLeast, Tokens.StageResearch),
            ("c4", Tokens.MeasureMaxDrawdown, Tokens.ComparatorAtMost, Tokens.StageDeployed),
            ("c5", Tokens.MeasureTotalReturn, Tokens.ComparatorAtLeast, Tokens.StageDeployed));

        var a = thesis.Candidates.Single(c => c.Candidate.RunId == "bt-a");
        a.Candidate.StrategyArtifactId.Should().Be(Version('a'));
        a.Candidate.Label.Should().Be("20/50 crossover");
        a.Research!.Readings.Select(r => (r.Measure, r.Observed, r.Reading)).Should().Equal(
            (Tokens.MeasureTotalReturn, 0.131m, Tokens.ReadingMet),
            (Tokens.MeasureMaxDrawdown, 0.08m, Tokens.ReadingMet),
            (Tokens.MeasureFillCount, 524m, Tokens.ReadingMet));
        (a.Research.Met, a.Research.NotMet, a.Research.Unavailable).Should().Be((3, 0, 0));
        a.Research.From.Should().Be(new DateOnly(2024, 1, 1));
        a.Deployed.Should().BeNull("the version has no paper or live run, which is not the same as an unmet criterion");

        var b = thesis.Candidates.Single(c => c.Candidate.RunId == "bt-b");
        Reading(b.Research!, Tokens.MeasureTotalReturn).Reading.Should().Be(Tokens.ReadingMet);
        Reading(b.Research!, Tokens.MeasureMaxDrawdown).Should().Match<InvestmentThesisCriterionReadingDto>(
            r => r.Observed == 0.22m && r.Threshold == 0.10m && r.Reading == Tokens.ReadingNotMet);
        (b.Research!.Met, b.Research.NotMet).Should().Be((2, 1));

        thesis.Trials.CandidateCount.Should().Be(2);
        thesis.Trials.BacktestsOfCandidateVersions.Should().Be(2);
        thesis.Trials.OtherBacktestsOfCandidateStrategies.Should().Be(0);
        thesis.Method.Should().Be(InvestmentThesisService.Method);

        var again = await _service.GetAsync(thesis.ThesisId, Scope);
        again!.EvidenceFingerprint.Should().Be(thesis.EvidenceFingerprint, "reading twice changes nothing");
    }

    [Fact]
    public async Task AFigureEqualToItsThreshold_MeetsTheCriterion()
    {
        // Return exactly 10% against "at least 10%"; drawdown exactly 10% against "at most 10%".
        var thesis = await StateWithAsync(Backtest("bt-edge", Version('a'), 0.10m, 0.10m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-edge");

        var research = thesis.Candidates.Single().Research!;
        Reading(research, Tokens.MeasureTotalReturn).Reading.Should().Be(Tokens.ReadingMet);
        Reading(research, Tokens.MeasureMaxDrawdown).Reading.Should().Be(Tokens.ReadingMet);
    }

    [Fact]
    public async Task AFigureTheResultDoesNotRetain_IsUnavailable_NotZeroAndNotMet()
    {
        // An imported summary: no fill evidence and a placeholder drawdown of zero. A placeholder
        // zero would "meet" a 10% drawdown limit if it were read as a measurement.
        var imported = Fixture.Run("bt-import", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0.30m, maxDrawdown: 0m, summaryOnly: true).WithStrategyArtifact(Version('a'));
        var thesis = await StateWithAsync(imported);
        thesis = await LinkAsync(thesis.ThesisId, "bt-import");

        var research = thesis.Candidates.Single().Research!;
        Reading(research, Tokens.MeasureTotalReturn).Reading.Should().Be(Tokens.ReadingMet);
        Reading(research, Tokens.MeasureMaxDrawdown).Should().Match<InvestmentThesisCriterionReadingDto>(
            r => r.Observed == null && r.Reading == Tokens.ReadingUnavailable);
        Reading(research, Tokens.MeasureFillCount).Should().Match<InvestmentThesisCriterionReadingDto>(
            r => r.Observed == null && r.Reading == Tokens.ReadingUnavailable);
        (research.Met, research.NotMet, research.Unavailable).Should().Be((1, 0, 2));
        thesis.Candidates.Single().BacktestsOfVersionMeetingResearchCriteria.Should().Be(0);

        var refused = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Return is strong.", thesis.EvidenceFingerprint), Scope, Analyst);
        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain(e => e.Contains("0 research criterion(s) not met and 2 unavailable"));
        (await _service.GetAsync(thesis.ThesisId, Scope))!.Conclusion.Should().BeNull("a refused conclusion records nothing");
    }

    [Fact]
    public async Task TrialDisclosure_CountsEveryBacktestOfTheVersion_NotOnlyTheOneNamed()
    {
        // Four backtests of version A. Meeting all three research criteria:
        //   bt-a  13.1% / 8%  -> met
        //   bt-a2  2%   / 20% -> return and drawdown not met
        //   bt-a3 -5%   / 20% -> not met
        //   bt-a4 12%   / 5%  -> met
        // so 2 of 4. One backtest of an unlinked version C of the same strategy is counted apart.
        var thesis = await StateWithAsync(
            Backtest("bt-a", Version('a'), 0.131m, 0.08m),
            Backtest("bt-a2", Version('a'), 0.02m, 0.20m),
            Backtest("bt-a3", Version('a'), -0.05m, 0.20m),
            Backtest("bt-a4", Version('a'), 0.12m, 0.05m),
            Backtest("bt-c", Version('c'), 0.40m, 0.02m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a");

        var candidate = thesis.Candidates.Single();
        candidate.BacktestsOfVersion.Should().Be(4);
        candidate.BacktestsOfVersionMeetingResearchCriteria.Should().Be(2);
        thesis.Trials.BacktestsOfCandidateVersions.Should().Be(4);
        thesis.Trials.OtherBacktestsOfCandidateStrategies.Should().Be(1);
        thesis.Trials.Statement.Should().Contain("1 candidate version(s) with 4 retained backtest(s)")
            .And.Contain("1 further retained backtest(s)")
            .And.Contain("No adjustment is applied");
    }

    [Fact]
    public async Task CriteriaWrittenAfterTheResearchEnded_AreDisclosed()
    {
        // The backtest ended on 31 December 2024. A thesis stated in June 2023 predates it; the
        // class clock (December 2026) does not.
        await _runs.RecordRunAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        var before = new FakeTimeProvider(new DateTimeOffset(2023, 6, 1, 9, 0, 0, TimeSpan.Zero));
        var early = new InvestmentThesisService(_runs, new JsonlInvestmentThesisStore(_root), before);
        var stated = (await early.StateAsync(Momentum("bt-a"), Scope, Analyst)).Thesis!;
        stated.Trials.CriteriaStatedAfterResearchEnded.Should().BeFalse();

        var late = (await _service.StateAsync(Momentum("bt-a"), Scope, Analyst)).Thesis!;
        late.Trials.CriteriaStatedAfterResearchEnded.Should().BeTrue();
        late.Trials.Statement.Should().Contain("written with a result available");

        // Rewording the early thesis without touching its criteria does not move the date they were set.
        var reworded = await _service.ReviseAsync(stated.ThesisId, Revise(stated, criteria: Momentum().Criteria) with
        {
            Rationale = "Under-reaction to gradual news; reworded."
        }, Scope, Analyst);
        reworded.Thesis!.Trials.CriteriaStatedAfterResearchEnded.Should().BeFalse();

        // Loosening the drawdown limit after the result is in does.
        var loosened = await _service.ReviseAsync(stated.ThesisId, Revise(reworded.Thesis,
            criteria: [new(Tokens.MeasureMaxDrawdown, 0.30m, Tokens.StageResearch)]), Scope, Analyst);
        loosened.Thesis!.Trials.CriteriaStatedAfterResearchEnded.Should().BeTrue();
    }

    private static ReviseInvestmentThesisRequest Revise(
        InvestmentThesisDto thesis,
        IReadOnlyList<InvestmentThesisCriterionRequest>? criteria,
        string reason = "Sharpened after discussion.") => new(
        thesis.Current.Revision, reason, thesis.Current.Title, thesis.Current.Rationale,
        thesis.Current.ExpectedReturnSource, thesis.Current.Universe, thesis.Current.Horizon,
        thesis.Current.Benchmark, thesis.Current.InvalidatedBy, criteria);

    [Fact]
    public async Task DeployedCriteria_AreReadOnTheLatestPaperRunOfTheSameVersion()
    {
        // Paper run of version A: return 3% (>= 0 met), drawdown 10% (<= 12% met).
        // A paper run of version B is not read for candidate A.
        var thesis = await StateWithAsync(
            Backtest("bt-a", Version('a'), 0.131m, 0.08m),
            Paper("paper-a", Version('a'), 0.03m, 0.10m, parent: "bt-a"),
            Paper("paper-b", Version('b'), -0.20m, 0.40m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a");

        var candidate = thesis.Candidates.Single();
        candidate.PaperRunsOfVersion.Should().Be(1);
        candidate.LiveRunsOfVersion.Should().Be(0);
        candidate.Deployed!.RunId.Should().Be("paper-a");
        candidate.Deployed.Readings.Select(r => (r.Code, r.Observed, r.Reading)).Should().Equal(
            ("c4", 0.10m, Tokens.ReadingMet),
            ("c5", 0.03m, Tokens.ReadingMet));
    }

    [Fact]
    public async Task SupportedSoFar_IsRefused_WhileADeployedCriterionIsUnmet()
    {
        // Research meets everything, but the paper run fell 15% against a 12% limit.
        var thesis = await StateWithAsync(
            Backtest("bt-a", Version('a'), 0.131m, 0.08m),
            Paper("paper-a", Version('a'), 0.03m, 0.15m, parent: "bt-a"));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a", "20/50");

        var refused = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Research is clean.", thesis.EvidenceFingerprint), Scope, Analyst);

        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain(e => e.Contains("Candidate 20/50: 1 criterion(s) not met on paper run paper-a"));

        var inconclusive = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionInconclusive, "Paper drawdown exceeds the stated limit; keep observing.", thesis.EvidenceFingerprint),
            Scope, Analyst);
        inconclusive.Outcome.Should().Be(InvestmentThesisOutcome.Ok);
        inconclusive.Thesis!.Conclusion!.Conclusion.Should().Be(Tokens.ConclusionInconclusive);
    }

    [Fact]
    public async Task AConclusion_IsTiedToTheFiguresRead_AndIsSupersededWhenTheyChange()
    {
        var thesis = await StateWithAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a");

        var stale = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Meets all research criteria.", "not-the-fingerprint"), Scope, Analyst);
        stale.Outcome.Should().Be(InvestmentThesisOutcome.Conflict);

        _time.Advance(TimeSpan.FromHours(1));
        var concluded = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Meets all research criteria.", thesis.EvidenceFingerprint), Scope, "reviewer-2");
        concluded.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", concluded.Errors));
        var recorded = concluded.Thesis!;
        recorded.Status.Should().Be(Tokens.StatusConcluded);
        recorded.ConclusionCurrency.Should().Be(Tokens.CurrencyCurrent);
        recorded.Conclusion.Should().Match<InvestmentThesisConclusionDto>(c =>
            c.ConcludedBy == "reviewer-2" && c.Revision == 1 && c.CandidateCount == 1 &&
            c.BacktestsOfCandidateVersions == 1 && c.EvidenceFingerprint == thesis.EvidenceFingerprint &&
            c.ConcludedAt == new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        // A second backtest of the same version is one more trial: the conclusion no longer
        // describes what is retained.
        await _runs.RecordRunAsync(Backtest("bt-a2", Version('a'), -0.05m, 0.20m));
        var after = (await _service.GetAsync(thesis.ThesisId, Scope))!;
        after.Status.Should().Be(Tokens.StatusConclusionSuperseded);
        after.ConclusionCurrency.Should().Be(Tokens.CurrencySuperseded);
        after.ConclusionChanges.Should().ContainSingle().Which.Should().Contain("figures read for them changed");
        after.Conclusion!.Conclusion.Should().Be(Tokens.ConclusionSupportedSoFar, "the earlier conclusion stays retained as recorded");
    }

    [Fact]
    public async Task SupportedSoFar_NeedsACandidateMeetingEveryResearchCriterion()
    {
        var thesis = await StateWithAsync(Backtest("bt-b", Version('b'), 0.25m, 0.22m));
        var empty = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Looks right.", thesis.EvidenceFingerprint), Scope, Analyst);
        empty.Errors.Should().Contain("The thesis has no candidate.");

        thesis = await LinkAsync(thesis.ThesisId, "bt-b");
        var refused = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Return is high.", thesis.EvidenceFingerprint), Scope, Analyst);
        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain(e => e.Contains("1 research criterion(s) not met and 0 unavailable"));

        var against = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionNotSupported, "Drawdown is more than twice the stated limit.", thesis.EvidenceFingerprint), Scope, Analyst);
        against.Outcome.Should().Be(InvestmentThesisOutcome.Ok);

        var noReason = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionWithdrawn, " ", against.Thesis!.EvidenceFingerprint), Scope, Analyst);
        noReason.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
    }

    [Fact]
    public async Task ARevision_AddsAWording_KeepsTheEarlierOne_AndSupersedesTheConclusion()
    {
        var thesis = await StateWithAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a");
        thesis = (await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Meets all research criteria.", thesis.EvidenceFingerprint), Scope, Analyst)).Thesis!;

        var wrongRevision = await _service.ReviseAsync(thesis.ThesisId,
            Revise(thesis, Momentum().Criteria) with { ExpectedRevision = 7 }, Scope, Analyst);
        wrongRevision.Outcome.Should().Be(InvestmentThesisOutcome.Conflict);
        var noReason = await _service.ReviseAsync(thesis.ThesisId, Revise(thesis, Momentum().Criteria, reason: ""), Scope, Analyst);
        noReason.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);

        // Tighten the return floor to 15%: variant A's 13.1% no longer meets it.
        _time.Advance(TimeSpan.FromDays(1));
        var revised = (await _service.ReviseAsync(thesis.ThesisId, Revise(thesis,
            [new(Tokens.MeasureTotalReturn, 0.15m, Tokens.StageResearch)], "Costs were understated; raise the floor."),
            Scope, "analyst-2")).Thesis!;

        revised.Current.Revision.Should().Be(2);
        revised.Current.StatedBy.Should().Be("analyst-2");
        revised.Current.RevisionReason.Should().Be("Costs were understated; raise the floor.");
        revised.EarlierRevisions.Should().ContainSingle().Which.Should().Match<InvestmentThesisRevisionDto>(
            r => r.Revision == 1 && r.Criteria.Count == 5 && r.StatedBy == Analyst);
        revised.Candidates.Single().Research!.Readings.Single().Should().Match<InvestmentThesisCriterionReadingDto>(
            r => r.Observed == 0.131m && r.Threshold == 0.15m && r.Reading == Tokens.ReadingNotMet);
        revised.Status.Should().Be(Tokens.StatusConclusionSuperseded);
        revised.ConclusionChanges.Should().Contain("The thesis was revised after the conclusion (revision 1 to 2).");
        revised.Candidates.Single().Candidate.LinkedAtRevision.Should().Be(1);
    }

    [Fact]
    public async Task ACandidate_IsNamedByABacktest_OncePerVersion_AndAWithdrawalStaysInTheHistory()
    {
        var thesis = await StateWithAsync(
            Backtest("bt-a", Version('a'), 0.131m, 0.08m),
            Backtest("bt-a2", Version('a'), 0.20m, 0.05m),
            Paper("paper-a", Version('a'), 0.03m, 0.10m));
        await LinkAsync(thesis.ThesisId, "bt-a");

        (await _service.LinkCandidateAsync(thesis.ThesisId, new("paper-a"), Scope, Analyst))
            .Outcome.Should().Be(InvestmentThesisOutcome.Invalid, "a candidate is named by its research backtest");
        (await _service.LinkCandidateAsync(thesis.ThesisId, new("missing"), Scope, Analyst))
            .Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        var sameVersion = await _service.LinkCandidateAsync(thesis.ThesisId, new("bt-a2"), Scope, Analyst);
        sameVersion.Outcome.Should().Be(InvestmentThesisOutcome.Conflict,
            "naming the better backtest of the same version beside the first would be choosing the result");
        sameVersion.Errors.Single().Should().Contain("bt-a");

        var candidateId = (await _service.GetAsync(thesis.ThesisId, Scope))!.Candidates.Single().Candidate.CandidateId;
        (await _service.WithdrawCandidateAsync(thesis.ThesisId, new(candidateId, null), Scope, Analyst))
            .Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        var withdrawn = (await _service.WithdrawCandidateAsync(thesis.ThesisId, new(candidateId, "Wrong lookback."), Scope, Analyst)).Thesis!;
        withdrawn.Candidates.Should().BeEmpty();
        withdrawn.WithdrawnCandidates.Should().ContainSingle().Which.Should().Match<InvestmentThesisCandidateDto>(
            c => c.RunId == "bt-a" && c.WithdrawalReason == "Wrong lookback." && c.WithdrawnBy == Analyst);
        withdrawn.Trials.WithdrawnCandidateCount.Should().Be(1);
        (await _service.WithdrawCandidateAsync(thesis.ThesisId, new(candidateId, "Again."), Scope, Analyst))
            .Outcome.Should().Be(InvestmentThesisOutcome.NotFound);

        var relinked = await LinkAsync(thesis.ThesisId, "bt-a2");
        relinked.Candidates.Single().Candidate.CandidateId.Should().NotBe(candidateId);
        relinked.Trials.Statement.Should().Contain("1 candidate(s) were withdrawn");
    }

    [Fact]
    public async Task AThesis_IsVisibleOnlyInTheTenantAndCompanyItWasRecordedIn()
    {
        var thesis = await StateWithAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));

        (await _service.GetAsync(thesis.ThesisId, OtherScope)).Should().BeNull();
        (await _service.ListAsync(OtherScope)).Theses.Should().BeEmpty();
        (await _service.LinkCandidateAsync(thesis.ThesisId, new("bt-a"), OtherScope, "intruder"))
            .Outcome.Should().Be(InvestmentThesisOutcome.Invalid, "the run is not visible to the other tenant either");
        (await _service.ReviseAsync(thesis.ThesisId, Revise(thesis, null), OtherScope, "intruder"))
            .Outcome.Should().Be(InvestmentThesisOutcome.NotFound);
        (await _service.ConcludeAsync(thesis.ThesisId, new(Tokens.ConclusionWithdrawn, "x", thesis.EvidenceFingerprint), OtherScope, "intruder"))
            .Outcome.Should().Be(InvestmentThesisOutcome.NotFound);

        // The other tenant's own thesis cannot take this tenant's run as a candidate.
        var foreign = await _service.StateAsync(Momentum("bt-a"), OtherScope, "other-analyst");
        foreign.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        (await _service.ListAsync(OtherScope)).Theses.Should().BeEmpty("a refused statement records nothing");

        var list = await _service.ListAsync(Scope);
        list.Theses.Should().ContainSingle().Which.Should().Match<InvestmentThesisSummaryDto>(
            s => s.ThesisId == thesis.ThesisId && s.Revision == 1 && s.CandidateCount == 0 && s.StatedBy == Analyst);
    }

    [Fact]
    public async Task FromARun_TheAnalystRecoversTheThesisItsVersionWasResearchedUnder()
    {
        await _runs.RecordRunAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        await _runs.RecordRunAsync(Paper("paper-a", Version('a'), 0.03m, 0.10m, parent: "bt-a"));
        await _runs.RecordRunAsync(Backtest("bt-revised", Version('d'), 0.09m, 0.06m));
        await _runs.RecordRunAsync(Backtest("bt-other", Version('e'), 0.09m, 0.06m) with { StrategyId = "carry", StrategyName = "Carry" });
        var thesis = (await _service.StateAsync(Momentum("bt-a", "20/50"), Scope, Analyst)).Thesis!;

        var fromPaper = (await _service.GetForRunAsync("paper-a", Scope))!;
        fromPaper.Theses.Should().ContainSingle().Which.Should().Match<StrategyRunThesisLinkDto>(link =>
            link.ThesisId == thesis.ThesisId && link.Relation == Tokens.RelationCandidateVersion &&
            link.CandidateRunId == "bt-a" && link.CandidateLabel == "20/50" &&
            link.Rationale.StartsWith("Investors under-react") && link.InvalidatedBy!.StartsWith("A drawdown beyond 10%"));

        // A revised version of the same strategy finds the thesis, but is not read as a candidate
        // until its own backtest is linked: the rationale carries forward, the evidence does not.
        var fromRevised = (await _service.GetForRunAsync("bt-revised", Scope))!;
        fromRevised.Theses.Single().Relation.Should().Be(Tokens.RelationSameStrategyOtherVersion);
        fromRevised.Theses.Single().Detail.Should().Contain("has not been linked");
        (await _service.GetAsync(thesis.ThesisId, Scope))!.Candidates.Should().ContainSingle();

        (await _service.GetForRunAsync("bt-other", Scope))!.Theses.Should().BeEmpty();
        (await _service.GetForRunAsync("paper-a", OtherScope)).Should().BeNull();
        (await _service.GetForRunAsync("unknown", Scope)).Should().BeNull();
    }

    [Fact]
    public async Task WalkForwardCriteria_AreUnavailableUntilEvidenceIsRecordedOnTheBacktest()
    {
        await _runs.RecordRunAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        var request = Momentum("bt-a") with
        {
            Criteria =
            [
                new(Tokens.MeasureOutOfSampleSharpe, 0.5m, Tokens.StageResearch),
                new(Tokens.MeasureWalkForwardDegradation, 0.6m, Tokens.StageResearch)
            ]
        };
        var thesis = (await _service.StateAsync(request, Scope, Analyst)).Thesis!;
        thesis.Candidates.Single().Research!.Readings.Should().OnlyContain(r => r.Reading == Tokens.ReadingUnavailable);

        // Out-of-sample Sharpe 0.8 (>= 0.5 met); degradation 0.45 (< 0.6 not met).
        var run = (await _runs.GetRunByIdAsync("bt-a"))!;
        await _runs.RecordRunAsync(run with
        {
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(0.8, 0.09m, 0.45, 6, _time.GetUtcNow())
        });
        var read = (await _service.GetAsync(thesis.ThesisId, Scope))!.Candidates.Single().Research!;
        read.Readings.Select(r => (r.Observed, r.Reading)).Should().Equal(
            (0.8m, Tokens.ReadingMet), (0.45m, Tokens.ReadingNotMet));
        read.Readings[0].Detail.Should().Contain("6 window(s)");
    }

    [Fact]
    public async Task InvalidStatements_AreRefusedWithEachReason_AndRecordNothing()
    {
        var refused = await _service.StateAsync(new StateInvestmentThesisRequest(
            Title: " ",
            Rationale: null,
            Criteria:
            [
                new("alpha", 1m, Tokens.StageResearch),
                new(Tokens.MeasureSharpeRatio, 1m, Tokens.StageDeployed),
                new(Tokens.MeasureMaxDrawdown, 15m, Tokens.StageResearch),
                new(Tokens.MeasureFillCount, 0.5m, Tokens.StageResearch),
                new(Tokens.MeasureTotalReturn, null, Tokens.StageResearch),
                new(Tokens.MeasureTotalReturn, 0.1m, Tokens.StageResearch),
                new(Tokens.MeasureTotalReturn, 0.2m, Tokens.StageResearch),
                new(Tokens.MeasureTotalReturn, 0.2m, "live")
            ]), Scope, Analyst);

        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain("Give the thesis a title.")
            .And.Contain(e => e.StartsWith("State the economic rationale"))
            .And.Contain(e => e.StartsWith("Criterion 1: the measure must be one of"))
            .And.Contain(e => e.StartsWith("Criterion 2: sharpe-ratio is read on a backtest only"))
            .And.Contain(e => e.StartsWith("Criterion 3: a drawdown limit is a fraction"))
            .And.Contain(e => e.StartsWith("Criterion 4: a fill count is a whole number"))
            .And.Contain("Criterion 5: state the threshold.")
            .And.Contain("Criterion 7: total-return is already stated for the research stage.")
            .And.Contain(e => e.StartsWith("Criterion 8: the stage must be"));
        (await _service.ListAsync(Scope)).Theses.Should().BeEmpty();
        File.Exists(Path.Combine(_root, "strategies", "theses", "theses.jsonl")).Should().BeFalse();
    }

    [Fact]
    public async Task AnImportedSummaryWithAZeroReturn_IsNotReadAsAMeasuredReturn()
    {
        // The import writes 0 when its source carried no return. "At least -5%" would be met by
        // that placeholder if it were read as a figure.
        var imported = Fixture.Run("bt-import", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0m, maxDrawdown: 0m, summaryOnly: true).WithStrategyArtifact(Version('a'));
        await _runs.RecordRunAsync(imported);
        var thesis = (await _service.StateAsync(Momentum("bt-import") with
        {
            Criteria =
            [
                new(Tokens.MeasureTotalReturn, -0.05m, Tokens.StageResearch),
                new(Tokens.MeasureAnnualizedReturn, -0.05m, Tokens.StageResearch)
            ]
        }, Scope, Analyst)).Thesis!;

        thesis.Candidates.Single().Research!.Readings.Should().OnlyContain(
            r => r.Observed == null && r.Reading == Tokens.ReadingUnavailable);
        (await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Not negative.", thesis.EvidenceFingerprint), Scope, Analyst))
            .Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
    }

    [Fact]
    public async Task LinkingAndWithdrawingAFailingCandidate_DoesNotBringAnEarlierConclusionBackIntoForce()
    {
        var thesis = await StateWithAsync(
            Backtest("bt-a", Version('a'), 0.131m, 0.08m),
            Backtest("bt-b", Version('b'), 0.25m, 0.22m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a");
        thesis = (await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Meets all research criteria.", thesis.EvidenceFingerprint), Scope, Analyst)).Thesis!;
        thesis.Status.Should().Be(Tokens.StatusConcluded);

        var withB = await LinkAsync(thesis.ThesisId, "bt-b");
        withB.Status.Should().Be(Tokens.StatusConclusionSuperseded);
        var b = withB.Candidates.Single(c => c.Candidate.RunId == "bt-b").Candidate.CandidateId;
        var after = (await _service.WithdrawCandidateAsync(thesis.ThesisId, new(b, "Did not pass."), Scope, Analyst)).Thesis!;

        after.Status.Should().Be(Tokens.StatusConclusionSuperseded,
            "the conclusion was reached before a second version was tried and withdrawn");
        after.Trials.WithdrawnCandidateCount.Should().Be(1);
    }

    [Fact]
    public async Task StatingWithACandidate_IsOneWrite_AndADamagedLineNeverCausesASequenceToBeReused()
    {
        await _runs.RecordRunAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        await _runs.RecordRunAsync(Backtest("bt-b", Version('b'), 0.25m, 0.22m));
        await _runs.RecordRunAsync(Backtest("bt-c", Version('c'), 0.11m, 0.05m));
        var thesis = (await _service.StateAsync(Momentum("bt-a"), Scope, Analyst)).Thesis!;
        var path = Path.Combine(_root, "strategies", "theses", "theses.jsonl");
        (await File.ReadAllLinesAsync(path)).Should().HaveCount(2, "the wording and its first candidate are appended together");

        await LinkAsync(thesis.ThesisId, "bt-b");
        // Damage the third line (the link of bt-b), then link another candidate.
        var lines = await File.ReadAllLinesAsync(path);
        lines[2] = "{ damaged";
        await File.WriteAllLinesAsync(path, lines);
        var relinked = await LinkAsync(thesis.ThesisId, "bt-c");

        relinked.Candidates.Select(c => c.Candidate.CandidateId).Should().OnlyHaveUniqueItems();
        var store = new JsonlInvestmentThesisStore(_root);
        var load = await store.LoadAsync();
        load.UnreadableLines.Should().Be(1);
        load.Events.Select(e => e.Sequence).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task AnImportedAnnualizedReturn_IsReadOnItsOwnFigure_WhenTheTotalReturnIsAbsent()
    {
        // The import kept the source's own annual rate of 9% but had no total return (stored as 0).
        // "Annualized at least 5%" is met by the 9%; "total return at least -5%" stays unavailable.
        var imported = Fixture.Run("bt-import", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0m, maxDrawdown: 0m, summaryOnly: true);
        imported = (imported with
        {
            Metrics = imported.Metrics! with { Metrics = imported.Metrics.Metrics with { AnnualizedReturn = 0.09m } }
        }).WithStrategyArtifact(Version('a'));
        await _runs.RecordRunAsync(imported);
        var thesis = (await _service.StateAsync(Momentum("bt-import") with
        {
            Criteria =
            [
                new(Tokens.MeasureAnnualizedReturn, 0.05m, Tokens.StageResearch),
                new(Tokens.MeasureTotalReturn, -0.05m, Tokens.StageResearch)
            ]
        }, Scope, Analyst)).Thesis!;

        thesis.Candidates.Single().Research!.Readings.Select(r => (r.Observed, r.Reading)).Should().Equal(
            ((decimal?)0.09m, Tokens.ReadingMet), ((decimal?)null, Tokens.ReadingUnavailable));
    }

    [Fact]
    public async Task ALineThatParsesButLostItsPayload_IsCountedUnreadable_AndBlocksSupport()
    {
        var thesis = await StateWithAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        thesis = await LinkAsync(thesis.ThesisId, "bt-a");
        var path = Path.Combine(_root, "strategies", "theses", "theses.jsonl");
        // A revision whose wording was lost: valid JSON, right thesis, no payload. Folding would
        // skip it and leave the earlier, looser criteria in force.
        var damaged = $"{{\"thesisId\":\"{thesis.ThesisId}\",\"sequence\":3,\"kind\":\"revised\",\"tenantId\":\"tenant-a\",\"companyId\":\"company-a\",\"actor\":\"analyst-1\",\"at\":\"2026-12-01T10:00:00+00:00\"}}";
        await File.AppendAllTextAsync(path, damaged + "\n");
        await File.AppendAllTextAsync(path, damaged.Replace("\"revised\"", "\"renamed\"") + "\n");

        var read = (await _service.GetAsync(thesis.ThesisId, Scope))!;
        read.Notes.Should().Contain(n => n.StartsWith("2 stored thesis record(s) could not be read"));
        read.Current.Revision.Should().Be(1);
        var refused = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Meets all research criteria.", read.EvidenceFingerprint), Scope, Analyst);
        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain(e => e.Contains("cannot be confirmed complete"));
    }

    [Fact]
    public async Task TheHistory_IsAppendOnly_AndAnUnreadableLineIsCountedAndBlocksSupport()
    {
        var thesis = await StateWithAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m));
        var path = Path.Combine(_root, "strategies", "theses", "theses.jsonl");
        var firstLine = (await File.ReadAllLinesAsync(path)).Single();

        thesis = await LinkAsync(thesis.ThesisId, "bt-a");
        var lines = await File.ReadAllLinesAsync(path);
        lines.Should().HaveCount(2);
        lines[0].Should().Be(firstLine, "an earlier event is never rewritten");

        await File.AppendAllTextAsync(path, "{ this line was damaged\n");
        var damaged = (await _service.GetAsync(thesis.ThesisId, Scope))!;
        damaged.Notes.Should().Contain(n => n.StartsWith("1 stored thesis record(s) could not be read"));
        (await _service.ListAsync(Scope)).UnreadableRecords.Should().Be(1);

        var refused = await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionSupportedSoFar, "Meets all research criteria.", damaged.EvidenceFingerprint), Scope, Analyst);
        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain(e => e.Contains("cannot be confirmed complete"));
    }

    [Fact]
    public async Task ExpectedSign_IsRetainedPerWordingAndShownWhereTheRunIsLinked()
    {
        await _runs.RecordRunAsync(Backtest("bt-sign", Version('a'), 0.12m, 0.05m));
        var stated = await _service.StateAsync(Momentum("bt-sign") with { ExpectedSign = " Positive " }, Scope, Analyst);
        stated.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", stated.Errors));
        stated.Thesis!.Current.ExpectedSign.Should().Be(Tokens.ExpectedSignPositive);

        var revised = await _service.ReviseAsync(stated.Thesis.ThesisId, new ReviseInvestmentThesisRequest(
            1, "Recast as a hedge that pays carry", "Momentum crashes", "It costs carry in calm markets.",
            ExpectedSign: Tokens.ExpectedSignNegative), Scope, Analyst);
        revised.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", revised.Errors));
        var links = await _service.GetForRunAsync("bt-sign", Scope);

        revised.Thesis!.Current.ExpectedSign.Should().Be(Tokens.ExpectedSignNegative);
        revised.Thesis.EarlierRevisions.Single().ExpectedSign.Should().Be(Tokens.ExpectedSignPositive);
        links!.Theses.Single().ExpectedSign.Should().Be(Tokens.ExpectedSignNegative);
    }

    [Fact]
    public async Task ExpectedSign_IsOptional_AndAnUnknownSignIsRefused()
    {
        var unsigned = await _service.StateAsync(Momentum(), Scope, Analyst);
        var refused = await _service.StateAsync(Momentum() with { ExpectedSign = "sideways" }, Scope, Analyst);

        unsigned.Thesis!.Current.ExpectedSign.Should().BeNull();
        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().Contain(error => error.Contains("expected sign") && error.Contains(Tokens.ExpectedSignNegative));
        (await _service.ListAsync(Scope)).Theses.Should().ContainSingle();
    }
}
