using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using NSubstitute;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.InvestmentThesisTokens;

namespace Meridian.Tests.Strategies;

/// <summary>A version is retired only once nothing of it can trade, and the record keeps how it ended.</summary>
public sealed partial class InvestmentThesisTests
{
    private const string Lessons = "Costs took the premium.";

    private readonly List<OrderState> _open = [];
    private readonly List<OrderState> _completed = [];
    private readonly List<RiskEscalationEntry> _held = [];
    private readonly List<StrategyPromotionRecord> _promotions = [];

    [Fact]
    public async Task AVersionThatCanStillTrade_IsNotRetired_AndEveryReasonIsGiven()
    {
        var running = Paper("paper-open", Version('a'), 0.01m, 0.02m, "bt-a") with { EndedAt = null };
        var live = Paper("live-a", Version('a'), 0.01m, 0.02m, "bt-a") with { RunType = RunType.Live };
        _promotions.Add(LiveApproval(live.RunId, _time.GetUtcNow().AddDays(1)));
        await JournalAsync(live.RunId, sold: 10m);
        _open.Add(Order("live-a"));
        _held.Add(Held("live-a"));
        var thesis = await ConcludedAsync(running, live);

        var refused = await RetireAsync(thesis);

        refused.Outcome.Should().Be(InvestmentThesisOutcome.Invalid);
        refused.Errors.Should().BeEquivalentTo(
            "1 order(s) of this version are still open. Cancel them or let them finish.",
            "1 order(s) of this version are held for risk approval. Resolve them first.",
            "Paper run paper-open has not ended. Stop it first.",
            "Live run live-a still has a live authorization. Revoke it first.");
        (await _service.GetAsync(thesis.ThesisId, Scope))!.Retirements.Should().BeEmpty();
    }

    [Fact]
    public async Task AFlatFinishedVersion_IsRetiredOnce_WithItsOutcomeAndLastRunBesideResearch()
    {
        var live = Paper("live-a", Version('a'), 0.03m, 0.02m, "bt-a") with { RunType = RunType.Live };
        _promotions.Add(LiveApproval(live.RunId, _time.GetUtcNow().AddDays(-1)));
        await JournalAsync(live.RunId, sold: 10m);
        // Another version's order does not count.
        _open.Add(Order("other-run"));
        var thesis = await ConcludedAsync(live);

        var retired = await RetireAsync(thesis);

        retired.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", retired.Errors));
        var record = (await Service().GetAsync(thesis.ThesisId, Scope))!.Retirements.Should().ContainSingle().Subject;
        record.Should().Match<StrategyRetirementDto>(r =>
            r.StrategyArtifactId == Version('a') && r.Lessons == Lessons && r.RetiredBy == Analyst && r.HoldingsNote == null);
        record.Conclusion.Conclusion.Should().Be(Tokens.ConclusionNotSupported);
        record.Deployed!.RunId.Should().Be("live-a");
        record.Comparison!.ResearchRunId.Should().Be("bt-a");
        record.Comparison.Measures.Should().NotBeEmpty();
        record.Runs.Should().ContainSingle().Which.Should().Be(new StrategyRetirementRunDto(
            "live-a", "Live", live.EndedAt!.Value, true, "Run live-a holds no position by its own fills.", "Expired"));
        (await _service.GetAsync(thesis.ThesisId, OtherScope)).Should().BeNull();

        (await RetireAsync(retired.Thesis!)).Outcome.Should().Be(InvestmentThesisOutcome.Conflict);
    }

    [Fact]
    public async Task ARemainingPosition_NeedsAStatementOfWhatBecameOfIt_AndTheReadingIsKeptBesideIt()
    {
        // Bought 10, sold 7: the run's own fills leave 3.
        await JournalAsync("paper-a", sold: 7m);
        var thesis = await ConcludedAsync(
            Paper("paper-a", Version('a'), 0.03m, 0.02m, "bt-a"), Paper("paper-old", Version('a'), 0.03m, 0.02m, "bt-a"));

        (await RetireAsync(thesis)).Errors.Should().BeEquivalentTo(
            "Run paper-a still holds 3 AAPL by its own fills. Close the position, or state what became of it.",
            "The record of run paper-old's own fills is missing or incomplete, so its positions are unknown. Close the position, or state what became of it.");

        var retired = await RetireAsync(thesis, "Closed at the broker.");
        var record = retired.Thesis!.Retirements.Single();
        record.HoldingsNote.Should().Be("Closed at the broker.");
        record.Runs.Select(run => (run.RunId, run.Flat)).Should().BeEquivalentTo([("paper-a", (bool?)false), ("paper-old", null)]);
    }

    [Fact]
    public async Task WithoutACurrentConclusion_OrAWayToCheck_NothingIsRetired()
    {
        await JournalAsync("paper-a", sold: 10m);
        var open = await StateWithAsync(Backtest("bt-a", Version('a'), 0.131m, 0.08m), Paper("paper-a", Version('a'), 0.03m, 0.02m, "bt-a"));
        open = await LinkAsync(open.ThesisId, "bt-a");
        (await RetireAsync(open)).Errors.Should().ContainSingle().Which.Should().StartWith("Record a conclusion on the current figures first.");

        var concluded = await ConcludeAsync(open);
        var blind = Service(new StrategyRetirementChecks(null, null, null, null));
        (await blind.RetireAsync(concluded.ThesisId, Request(concluded, "Closed."), Scope, Analyst)).Errors.Should().BeEquivalentTo(
            "Open orders could not be read, so it is not known that none is left.",
            "Orders held for risk approval could not be read, so it is not known that none is left.");
        (await _service.RetireAsync(concluded.ThesisId, Request(concluded, "Closed."), Scope, Analyst)).Outcome
            .Should().Be(InvestmentThesisOutcome.Invalid, "this host has no checks at all");

        await File.AppendAllTextAsync(Path.Combine(_root, "strategies", "theses", "theses.jsonl"), "{ this line was damaged\n");
        (await RetireAsync(concluded, "Closed.")).Errors.Should().ContainSingle()
            .Which.Should().Contain("it is not known whether this version was already retired");
    }

    [Fact]
    public async Task ARunThatCouldNotRestart_IsEndedWithTheVersion_ButOnlyWhenNothingElseBlocks()
    {
        var idle = Substitute.For<IStrategyIdleRunCloser>();
        var endedAt = _time.GetUtcNow().AddMinutes(5);
        idle.EndIdleRunAsync("paper-idle", Arg.Any<string>(), Analyst, Arg.Any<CancellationToken>())
            .Returns(call => _runs.GetRunByIdAsync("paper-idle").ContinueWith(run => run.Result! with { EndedAt = endedAt }, TaskScheduler.Default));
        var service = Service(idle);
        var thesis = await ConcludedAsync(Paper("paper-idle", Version('a'), 0.01m, 0.02m, "bt-a") with { EndedAt = null });

        idle.IsExecuting("paper-idle").Returns(true);
        (await service.RetireAsync(thesis.ThesisId, Request(thesis, "Closed."), Scope, Analyst)).Errors.Should().Equal("Paper run paper-idle has not ended. Stop it first.");

        idle.IsExecuting("paper-idle").Returns(false);
        (await service.RetireAsync(thesis.ThesisId, Request(thesis, null), Scope, Analyst)).Errors.Should().BeEquivalentTo(
            "Run paper-idle is not running, but could start again. Confirm that it is ended for good.",
            "The record of run paper-idle's own fills is missing or incomplete, so its positions are unknown. Close the position, or state what became of it.");
        await idle.DidNotReceiveWithAnyArgs().EndIdleRunAsync(default!, default!, default!);

        var confirmed = Request(thesis, "Closed.") with { EndIdleRuns = true };
        var retired = await service.RetireAsync(thesis.ThesisId, confirmed, Scope, Analyst);
        retired.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", retired.Errors));
        retired.Thesis!.Retirements.Single().Runs.Single().EndedAt.Should().Be(endedAt);
    }

    [Fact]
    public async Task AFillTheRunNeverHeardAbout_MakesItsPositionUnknown()
    {
        await JournalAsync("paper-a", sold: 10m);
        _completed.Add(Order("paper-a") with { OrderId = "order-1", Quantity = 10m, FilledQuantity = 10m, Status = OrderStatus.Filled });
        var thesis = await ConcludedAsync(Paper("paper-a", Version('a'), 0.03m, 0.02m, "bt-a"));

        // Filled while the host was down: the order knows, the run's journal does not.
        _completed.Add(Order("paper-a") with { OrderId = "while-down", Quantity = 100m, FilledQuantity = 100m, Status = OrderStatus.Filled });
        (await RetireAsync(thesis)).Errors.Should().ContainSingle().Which.Should().Contain("its positions are unknown");

        _completed.RemoveAt(1);
        (await RetireAsync(thesis)).Outcome.Should().Be(InvestmentThesisOutcome.Ok);
    }

    private InvestmentThesisService Service(IStrategyIdleRunCloser idleRuns)
    {
        var orders = Substitute.For<IOrderManager>();
        orders.GetOpenOrders().Returns([]);
        orders.GetUnitReservingOrders().Returns([]);
        orders.GetCompletedOrders(Arg.Any<int>()).Returns([]);
        return Service(new StrategyRetirementChecks(orders, () => [], null, Journals(), idleRuns));
    }

    private InvestmentThesisService Service(StrategyRetirementChecks? checks = null)
    {
        var orders = Substitute.For<IOrderManager>();
        orders.GetOpenOrders().Returns(_ => _open);
        orders.GetUnitReservingOrders().Returns(_ => _open);
        orders.GetCompletedOrders(Arg.Any<int>()).Returns(_ => _completed);
        var promotions = Substitute.For<IPromotionRecordStore>();
        promotions.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(_ => _promotions);
        var authorizations = new StrategyLiveAuthorizationService(
            _root, _runs, promotions, new StrategyArtifactRegistry(_root), null, _time, static (_, _) => Task.FromResult(true));
        return new InvestmentThesisService(_runs, new JsonlInvestmentThesisStore(_root), _time,
            checks ?? new StrategyRetirementChecks(orders, () => _held, authorizations, Journals()));
    }

    private FileLedgerJournalLogFactory Journals() => new(Path.Combine(_root, "journals"));

    private async Task<InvestmentThesisDto> ConcludedAsync(params StrategyRunEntry[] deployed)
    {
        var thesis = await StateWithAsync([Backtest("bt-a", Version('a'), 0.131m, 0.08m), .. deployed]);
        return await ConcludeAsync(await LinkAsync(thesis.ThesisId, "bt-a"));
    }

    private async Task<InvestmentThesisDto> ConcludeAsync(InvestmentThesisDto thesis) =>
        (await _service.ConcludeAsync(thesis.ThesisId,
            new(Tokens.ConclusionNotSupported, "Costs.", thesis.EvidenceFingerprint), Scope, Analyst)).Thesis!;

    private Task<InvestmentThesisResult> RetireAsync(InvestmentThesisDto thesis, string? holdingsNote = null) =>
        Service().RetireAsync(thesis.ThesisId, Request(thesis, holdingsNote), Scope, Analyst);

    private static RetireStrategyVersionRequest Request(InvestmentThesisDto thesis, string? holdingsNote) =>
        new(thesis.Candidates.Single().Candidate.CandidateId, Lessons, thesis.EvidenceFingerprint, holdingsNote);

    /// <summary>Retains a run that bought 10 AAPL and sold <paramref name="sold"/>.</summary>
    private async Task JournalAsync(string runId, decimal sold)
    {
        await using var journal = await LiveRunJournal.OpenAsync(Journals(), runId, "strategy", "account", recovered: false);
        journal.PostOpeningCapital(10_000m, _time.GetUtcNow());
        foreach (var (id, side, quantity) in new[] { (1, OrderSide.Buy, 10m), (2, OrderSide.Sell, sold) })
        {
            journal.PostFill(new Guid(id, 0, 0, new byte[8]), null, new ExecutionReport
            {
                OrderId = $"order-{id}",
                ReportType = ExecutionReportType.Fill,
                Symbol = "AAPL",
                Side = side,
                OrderStatus = OrderStatus.Filled,
                OrderQuantity = quantity,
                FilledQuantity = quantity,
                FillPrice = 100m,
                Timestamp = _time.GetUtcNow().AddMinutes(id)
            }, 1m);
        }

        await journal.FlushAsync();
    }

    private static OrderState Order(string runId) => new()
    {
        OrderId = "open-1",
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = 1m,
        Status = OrderStatus.Accepted,
        RunId = runId,
        StrategyId = "strategy",
        LastUpdatedAt = DateTimeOffset.UnixEpoch
    };

    private static RiskEscalationEntry Held(string runId) => new(
        "held-1", new OrderRequest { Symbol = "AAPL", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1m },
        "Over the limit.", null, null, runId, null, DateTimeOffset.UnixEpoch, RiskEscalationStatus.PendingApproval);

    private static StrategyPromotionRecord LiveApproval(string runId, DateTimeOffset expires) => new(
        "promotion-1", "strategy", "Strategy", RunType.Paper, RunType.Live, "paper-1", runId, 1d, 0.02m, 0.03m,
        PromotionDecisionKinds.Approved, DateTimeOffset.UnixEpoch)
    {
        LiveAuthorization = new(Guid.Empty, "gateway", "scope", ["AAPL"], 1_000m, "USD", expires)
    };
}
