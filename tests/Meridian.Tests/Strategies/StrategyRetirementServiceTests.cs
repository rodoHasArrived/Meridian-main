using FluentAssertions;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Retiring a run stops it when open, requires a reason from the taxonomy and in words, and
/// retains one post-mortem with what was known at that moment.
/// </summary>
public sealed class StrategyRetirementServiceTests : IDisposable
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private static readonly StrategyRunReadScope OtherScope = new("tenant-b", "company-b");
    private static readonly string Version = InvestmentThesisTests.Version('a');

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "retirements", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunStore _runs = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(null, "Edge has gone.", "Choose a retirement reason")]
    [InlineData("Sideways", "Edge has gone.", "Decay, Data, ExecutionCost, Capacity, Operator, Other")]
    [InlineData("Decay", "   ", "in your own words")]
    public async Task RetireAsync_WithoutATaxonomyReasonAndText_IsRefusedAndRetainsNothing(
        string? code, string text, string expectedError)
    {
        await _runs.RecordRunAsync(EndedPaper("paper-1"));
        var service = Build();

        var result = await service.RetireAsync("paper-1", new RetireStrategyRunRequest(code, text), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Invalid);
        result.Errors.Should().Contain(error => error.Contains(expectedError));
        (await service.ListAsync(Scope)).PostMortems.Should().BeEmpty();
    }

    [Fact]
    public async Task RetireAsync_EndedPaperRun_RetainsAPostMortemWithThesisEnvelopeAndRealizedFigures()
    {
        var backtest = Fixture.Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 0.12m, 0.05m)
            .WithStrategyArtifact(Version);
        var paper = EndedPaper("paper-1", parent: "bt-1") with
        {
            Metrics = PromotionServiceTests.RoundTripResult(trades: 25, winningEvery: 2)
        };
        await _runs.RecordRunAsync(backtest);
        await _runs.RecordRunAsync(paper);
        var theses = new InvestmentThesisService(_runs, new JsonlInvestmentThesisStore(_root), _time);
        var stated = await theses.StateAsync(new StateInvestmentThesisRequest(
            "Mean reversion after earnings gaps",
            "Overreaction to earnings news reverses as liquidity returns.",
            InvalidatedBy: "Gaps that keep running for a week.",
            CandidateRunId: "bt-1",
            ExpectedSign: InvestmentThesisTokens.ExpectedSignPositive), Scope, "analyst-1");
        stated.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", stated.Errors));
        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-1"], null,
            [PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3)], _time.GetUtcNow());
        var promotions = new RecordedPromotions(Approved("promo-1", "bt-1", "paper-1") with { ExpectedBehaviour = envelope });
        var service = Build(promotions, theses);

        var result = await service.RetireAsync(
            "paper-1", new RetireStrategyRunRequest("executioncost", "  Slippage ate the edge.  "), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", result.Errors));
        var postMortem = result.PostMortem!;
        postMortem.ReasonCode.Should().Be(StrategyRetirementReasons.ExecutionCost);
        postMortem.ReasonText.Should().Be("Slippage ate the edge.");
        postMortem.RetiredBy.Should().Be("ops");
        postMortem.RetiredAt.Should().Be(_time.GetUtcNow());
        postMortem.StrategyArtifactId.Should().Be(Version);
        postMortem.StoppedByRetirement.Should().BeFalse();
        postMortem.Theses.Should().ContainSingle().Which.ThesisId.Should().Be(stated.Thesis!.ThesisId);
        postMortem.ExpectedBehaviour!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.Compared);
        postMortem.ExpectedBehaviour.PromotionId.Should().Be("promo-1");
        postMortem.ExpectedBehaviour.Comparison!.Measures
            .Single(m => m.Measure == ExpectedBehaviourTokens.MeasureTradeReturnBps).RealizedSampleSize.Should().Be(25);
        postMortem.Realized.FillCount.Should().Be(50);
        postMortem.Realized.EndedAt.Should().Be(paper.EndedAt);

        var reread = await Build().GetAsync("paper-1", Scope);
        reread.Should().BeEquivalentTo(postMortem, "the post-mortem is retained, not recomputed");
        (await Build().GetAsync("paper-1", OtherScope)).Should().BeNull();
        (await Build().ListAsync(OtherScope)).PostMortems.Should().BeEmpty();
    }

    [Fact]
    public async Task RetireAsync_ComparedRun_RetainsTheEnvelopeReadingWithoutTheLiveReadsRealizedPath()
    {
        var backtest = Fixture.Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 0.12m, 0.05m)
            .WithStrategyArtifact(Version);
        var paper = EndedPaper("paper-1", parent: "bt-1") with
        {
            Metrics = PromotionServiceTests.RoundTripResult(trades: 25, winningEvery: 2)
        };
        await _runs.RecordRunAsync(backtest);
        await _runs.RecordRunAsync(paper);
        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-1"], null,
            [PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3)], _time.GetUtcNow());
        var promotions = new RecordedPromotions(Approved("promo-1", "bt-1", "paper-1") with { ExpectedBehaviour = envelope });
        var liveRead = await new StrategyRunReadService(_runs, new PortfolioReadService(), new LedgerReadService(), promotions)
            .GetExpectedBehaviourAsync("paper-1", Scope);
        liveRead!.RealizedPath.Should().NotBeNull("the live read of this run carries a path, so its absence below is meaningful");

        var result = await Build(promotions).RetireAsync(
            "paper-1", new RetireStrategyRunRequest("Decay", "Edge has gone."), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", result.Errors));
        result.PostMortem!.ExpectedBehaviour!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.Compared);
        result.PostMortem.ExpectedBehaviour.RealizedPath.Should().BeNull(
            "a retained post-mortem keeps the envelope reading as recorded, never the live read's day-end path");
        (await Build().GetAsync("paper-1", Scope))!.ExpectedBehaviour!.RealizedPath.Should().BeNull();
        var retained = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
        retained.Should().NotBeEmpty();
        retained.Should().OnlyContain(text => !text.Contains("realizedPath", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RetireAsync_OpenRun_StopsItFirstAndRecordsThatItDid()
    {
        await _runs.RecordRunAsync(EndedPaper("paper-open") with { EndedAt = null });
        var stops = new List<string>();
        var service = Build(stopRun: async (strategyId, runId, ct) =>
        {
            stops.Add($"{strategyId}/{runId}");
            var open = (await _runs.GetRunByIdAsync("paper-open", ct))!;
            await _runs.RecordRunAsync(open with { EndedAt = _time.GetUtcNow() }, ct);
            return Outcome(OperationTerminalState.Succeeded);
        });

        var result = await service.RetireAsync("paper-open", new RetireStrategyRunRequest("Decay", "Hit rate halved."), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", result.Errors));
        stops.Should().Equal("mean-reversion/paper-open");
        result.PostMortem!.StoppedByRetirement.Should().BeTrue();
        result.PostMortem.StopOperationId.Should().Be("op-stop");
        result.PostMortem.ExpectedBehaviour.Should().BeNull("no promotion store is wired");
    }

    [Fact]
    public async Task RetireAsync_OpenRunWhoseStopFails_IsNotRetired()
    {
        await _runs.RecordRunAsync(EndedPaper("paper-open") with { EndedAt = null });
        var service = Build(stopRun: (_, _, _) => Task.FromResult<VerifiedOperationOutcome?>(Outcome(OperationTerminalState.Failed, "Broker refused the cancel.")));

        var result = await service.RetireAsync("paper-open", new RetireStrategyRunRequest("Decay", "Hit rate halved."), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.StopFailed);
        result.Errors.Should().Contain("Broker refused the cancel.");
        (await service.GetAsync("paper-open", Scope)).Should().BeNull();
    }

    [Fact]
    public async Task RetireAsync_OpenRunThatIsNotTheStrategysCurrentRun_StopsNothingAndIsRefused()
    {
        // An orphaned open paper run; the lifecycle manager holds another run of the same strategy.
        await _runs.RecordRunAsync(EndedPaper("paper-orphan") with { EndedAt = null });
        var asked = new List<string>();
        var service = Build(stopRun: (_, runId, _) =>
        {
            asked.Add(runId);
            return Task.FromResult<VerifiedOperationOutcome?>(null);
        });

        var result = await service.RetireAsync("paper-orphan", new RetireStrategyRunRequest("Operator", "Clearing an orphan."), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Conflict);
        result.Errors.Single().Should().Contain("not the run its strategy is currently running");
        asked.Should().Equal("paper-orphan");
        (await service.ListAsync(Scope)).PostMortems.Should().BeEmpty();
    }

    [Fact]
    public async Task RetireAsync_AccountBoundPaperSession_WithholdsWholeAccountFiguresInThePostMortem()
    {
        var realized = PromotionServiceTests.RoundTripResult(trades: 25, winningEvery: 2);
        await _runs.RecordRunAsync(EndedPaper("paper-account") with
        {
            FundAccountId = Guid.NewGuid(),
            Metrics = realized with { Request = realized.Request with { DataRoot = "live-feed" } }
        });
        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-1"], null,
            [PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3)], _time.GetUtcNow());
        var promotions = new RecordedPromotions(Approved("promo-1", "bt-1", "paper-account") with { ExpectedBehaviour = envelope });

        var result = await Build(promotions).RetireAsync(
            "paper-account", new RetireStrategyRunRequest("Decay", "Drifted."), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Ok, string.Join("; ", result.Errors));
        result.PostMortem!.ExpectedBehaviour!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.FiguresWithheld);
        result.PostMortem.ExpectedBehaviour.Comparison.Should().BeNull();
        result.PostMortem.Realized.TotalReturn.Should().BeNull();
        result.PostMortem.Realized.TotalCommissions.Should().BeNull();
        result.PostMortem.Realized.FillCount.Should().Be(50);
    }

    [Fact]
    public async Task RetireAsync_OpenRunWithoutAStopper_IsRefusedRatherThanMarkedRetiredWhileTrading()
    {
        await _runs.RecordRunAsync(EndedPaper("paper-open") with { EndedAt = null });
        var service = Build();

        var result = await service.RetireAsync("paper-open", new RetireStrategyRunRequest("Operator", "Reallocating."), Scope, "ops");

        result.Outcome.Should().Be(StrategyRetirementOutcome.Conflict);
        result.Errors.Single().Should().Contain("still open");
        (await service.ListAsync(Scope)).PostMortems.Should().BeEmpty();
    }

    [Fact]
    public async Task RetireAsync_Twice_KeepsTheFirstPostMortem()
    {
        await _runs.RecordRunAsync(EndedPaper("paper-1"));
        var service = Build();
        var first = await service.RetireAsync("paper-1", new RetireStrategyRunRequest("Capacity", "Too small to matter."), Scope, "ops");

        var second = await service.RetireAsync("paper-1", new RetireStrategyRunRequest("Other", "Changed my mind."), Scope, "ops");

        second.Outcome.Should().Be(StrategyRetirementOutcome.Conflict);
        second.PostMortem!.PostMortemId.Should().Be(first.PostMortem!.PostMortemId);
        (await service.ListAsync(Scope)).PostMortems.Should().ContainSingle().Which.ReasonCode.Should().Be(StrategyRetirementReasons.Capacity);
    }

    [Fact]
    public async Task RetireAsync_Backtest_IsRefusedAndAForeignRunIsNotFound()
    {
        await _runs.RecordRunAsync(Fixture.Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 0.1m, 0.05m));
        await _runs.RecordRunAsync(EndedPaper("paper-1"));
        var service = Build();

        (await service.RetireAsync("bt-1", new RetireStrategyRunRequest("Decay", "No."), Scope, "ops")).Outcome
            .Should().Be(StrategyRetirementOutcome.Invalid);
        (await service.RetireAsync("paper-1", new RetireStrategyRunRequest("Decay", "No."), OtherScope, "ops")).Outcome
            .Should().Be(StrategyRetirementOutcome.NotFound);
    }

    private StrategyRetirementService Build(
        IPromotionRecordStore? promotions = null,
        InvestmentThesisService? theses = null,
        Func<string, string, CancellationToken, Task<VerifiedOperationOutcome?>>? stopRun = null) =>
        new(_runs, new JsonlStrategyRetirementStore(_root), promotions, theses, stopRun, timeProvider: _time);

    private static StrategyRunEntry EndedPaper(string runId, string? parent = null) =>
        Fixture.Run(runId, RunType.Paper, new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20), 0.01m, 0.02m, parent: parent)
            .WithStrategyArtifact(Version);

    private VerifiedOperationOutcome Outcome(OperationTerminalState state, string? issue = null) => new(
        "op-stop", "stop", state, _time.GetUtcNow(), _time.GetUtcNow(), 1, null, null,
        [], [], [], issue is null ? [] : [new OperationIssue("STOP_FAILED", issue, OperationIssueSeverity.Error)], []);

    private static StrategyPromotionRecord Approved(string promotionId, string sourceRunId, string targetRunId) => new(
        promotionId, "mean-reversion", "Mean reversion", RunType.Backtest, RunType.Paper, sourceRunId, targetRunId,
        1d, 0.05m, 0.12m, PromotionDecisionKinds.Approved, new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));

    private sealed class RecordedPromotions(params StrategyPromotionRecord[] records) : IPromotionRecordStore
    {
        public Task<IReadOnlyList<StrategyPromotionRecord>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StrategyPromotionRecord>>(records);

        public Task<PromotionDecisionReservation> ReserveFirstDecisionAsync(StrategyPromotionRecord record, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task AppendAsync(StrategyPromotionRecord record, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
