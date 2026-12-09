using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;
using Meridian.Contracts.FundStructure;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Rule-level tests for <see cref="PreferredLiquidityHarvestingStrategy"/> over the real
/// simulated portfolio and context, with fills scripted session by session.
/// </summary>
public sealed class PreferredLiquidityHarvestingStrategyTests
{
    private const string Symbol = "PCG-PA";
    private const decimal Cost = 0.0025m;

    // ── Pure pricing and capital rules ──────────────────────────────────────

    [Fact]
    public void ExitLimit_ReturnsTheNetTargetAfterCostsOnBothSides()
    {
        var p = new PreferredLiquidityHarvestingParameters();

        var exit = LadderPricing.ExitLimit(19.70m, p);

        exit.Should().Be(20.20m, "19.70 × 1.0025 × 1.02 / 0.9975 = 20.1947, rounded up to the cent");
        var cost = 100 * 19.70m * (1m + Cost);
        var proceeds = 100 * exit * (1m - Cost);
        (proceeds / cost - 1m).Should().BeGreaterThanOrEqualTo(0.02m);
    }

    [Fact]
    public void RungLimits_RoundDownToTheTick_AndWidenWithInventory()
    {
        var p = new PreferredLiquidityHarvestingParameters();

        LadderPricing.RungLimit(20.00m, 0, heldLots: 0, p).Should().Be(19.80m);
        LadderPricing.RungLimit(20.00m, 3, heldLots: 0, p).Should().Be(19.20m);
        LadderPricing.RungLimit(20.00m, 0, heldLots: 2, p).Should().Be(19.60m);
        LadderPricing.RungLimit(20.03m, 0, heldLots: 0, p).Should().Be(19.82m, "19.8297 rounds down");
        LadderPricing.RungQuantity(19.80m, p).Should().Be(37, "750 / (19.80 × 1.0025) = 37.78 whole shares");
    }

    [Fact]
    public void CompetingBuys_AreAdmittedOnlyWithinTheTradingBudgetAndAboveTheReserve()
    {
        var p = new PreferredLiquidityHarvestingParameters();
        var state = new LadderCapitalState(SettledCash: 7_000m, CoreSpent: 3_000m, TradingSpent: 0m, WorkingCommitments: []);
        var proposals = Enumerable.Range(0, 5)
            .Select(i => new LadderBuyProposal($"rung-{i}", LadderCapitalGate.TradingSleeve, 750m))
            .ToArray();

        var plan = LadderCapitalGate.Evaluate(p, state, proposals, DateTimeOffset.UnixEpoch);

        plan.Decisions.Count(d => d.Outcome == SleeveCapitalReservationOutcome.Granted).Should().Be(4);
        plan.Decisions.Single(d => d.RequestId == "rung-4").Outcome.Should().Be(SleeveCapitalReservationOutcome.RefusedSleeveBudget);

        var thinCash = state with { SettledCash = 5_000m };
        var cashPlan = LadderCapitalGate.Evaluate(p, thinCash, proposals, DateTimeOffset.UnixEpoch);
        cashPlan.Decisions.Count(d => d.Outcome == SleeveCapitalReservationOutcome.Granted)
            .Should().Be(1, "only 1,000 of settled cash is above the 4,000 reserve");
    }

    [Fact]
    public void HeldLotsAndWorkingBuys_ConsumeBudgetAtCost_SoLowerPricesFreeNothing()
    {
        var p = new PreferredLiquidityHarvestingParameters();
        var state = new LadderCapitalState(
            SettledCash: 10_000m,
            CoreSpent: 3_000m,
            TradingSpent: 1_500m,
            WorkingCommitments: [new LadderBuyProposal("working", LadderCapitalGate.TradingSleeve, 750m)]);

        var plan = LadderCapitalGate.Evaluate(p, state,
            [new("a", LadderCapitalGate.TradingSleeve, 750m), new("b", LadderCapitalGate.TradingSleeve, 750m)],
            DateTimeOffset.UnixEpoch);

        plan.Decisions.Select(d => d.Outcome).Should().Equal(
            SleeveCapitalReservationOutcome.Granted, SleeveCapitalReservationOutcome.RefusedSleeveBudget);
    }

    [Fact]
    public void Parameters_RejectALadderThatReachesZero()
    {
        var p = new PreferredLiquidityHarvestingParameters { RungCount = 101, RungSpacingBps = 100m };
        p.Invoking(x => x.Validate()).Should().Throw<ArgumentOutOfRangeException>();
    }

    // ── Strategy behaviour over the real portfolio ──────────────────────────

    [Fact]
    public void FirstSession_BuysCoreAndPlacesFourRungsWithinBudget()
    {
        var h = new Harness();

        h.Session(new DateOnly(2024, 1, 2), close: 20.00m);

        h.Working.Should().HaveCount(5);
        var core = h.Working.Single(o => o.Quantity == 149);
        core.LimitPrice.Should().Be(20.00m, "3,000 / (20.00 × 1.0025) = 149.6 shares at the close");
        h.Working.Where(o => o != core).Select(o => o.LimitPrice).Should().Equal(19.80m, 19.60m, 19.40m, 19.20m);
        h.Strategy.Journal.Count(d => d.Action == LadderAction.RungPlaced).Should().Be(4);
    }

    [Fact]
    public void FilledRung_GetsALotLinkedExit_ThatNeverSellsCoreShares()
    {
        var h = new Harness();
        h.Session(new DateOnly(2024, 1, 2), close: 20.00m);
        h.Session(new DateOnly(2024, 1, 3), close: 19.75m, executeAt: 19.75m);   // core + rung 0 fill

        var tradingLot = h.Strategy.TradingLots.Values.Should().ContainSingle().Subject;
        tradingLot.Quantity.Should().Be(37);
        var exit = h.Working.Single(o => o.Quantity < 0);
        exit.TargetLotId.Should().Be(tradingLot.LotId);
        exit.LimitPrice.Should().Be(LadderPricing.ExitLimitForCost(tradingLot.CostPerShare, h.Strategy.Parameters));

        h.Session(new DateOnly(2024, 1, 4), close: 20.30m, executeAt: 20.30m);  // exit fills

        h.Strategy.TradingLots.Should().BeEmpty();
        h.Account.OpenLots!.Should().ContainSingle().Which.LotId.Should().Be(h.Strategy.CoreLots.Single());
        h.Account.Positions[Symbol].Quantity.Should().Be(149);
        h.Account.UnsettledProceeds.Should().BeGreaterThan(0m, "the sale settles T+1");
        h.Strategy.Attribute(20.30m).TradingRealized.Should().BeGreaterThan(0m);
    }

    [Fact]
    public void PartialRungFill_ThenCancel_BooksOnlyTheExecutedShares()
    {
        var h = new Harness(new PreferredLiquidityHarvestingParameters { RepriceAfterSessions = 1 });
        h.Session(new DateOnly(2024, 1, 2), close: 20.00m);

        h.Session(new DateOnly(2024, 1, 3), close: 19.79m, executeAt: 19.79m, maxQuantity: 10);

        var lot = h.Strategy.TradingLots.Values.Should().ContainSingle().Subject;
        lot.Quantity.Should().Be(10);
        h.Working.Single(o => o.Quantity < 0).Quantity.Should().Be(-10, "the exit covers only the shares bought");

        // The partly filled rung is not repriced; an untouched rung is.
        h.Session(new DateOnly(2024, 1, 4), close: 20.00m);
        h.Strategy.Journal.Where(d => d.Action == LadderAction.RungRepriced).Select(d => d.Rung)
            .Should().NotContain(0);
    }

    [Fact]
    public void Exit_IsBlocked_WhenItsNominatedLotIsNoLongerHeld()
    {
        var h = new Harness();
        h.Session(new DateOnly(2024, 1, 2), close: 20.00m);
        h.Session(new DateOnly(2024, 1, 3), close: 19.75m, executeAt: 19.75m);
        var lot = h.Strategy.TradingLots.Values.Single();
        var exit = h.Working.Single(o => o.Quantity < 0);

        // The exit is cancelled and the lot is sold outside the strategy.
        h.Cancel(exit.OrderId);
        h.Portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), Symbol, -lot.Quantity, 19.90m, 0m,
            h.Ctx.CurrentTime, Harness.AccountId, lot.LotId));
        h.Session(new DateOnly(2024, 1, 4), close: 19.90m);

        h.Strategy.Journal.Should().Contain(d => d.Action == LadderAction.ExitBlocked && d.LotId == lot.LotId);
        h.Working.Should().NotContain(o => o.Quantity < 0);
        h.Account.Positions[Symbol].Quantity.Should().Be(149, "core shares are untouched");
    }

    [Fact]
    public void Decline_PausesBuying_CancelsWorkingBuys_AndResumesWhenCleared()
    {
        var h = new Harness(new PreferredLiquidityHarvestingParameters { FiveSessionDeclinePause = 0.04m, CoreBudget = 0m });
        var day = new DateOnly(2024, 1, 2);
        foreach (var close in new[] { 20.00m, 20.00m, 20.00m, 20.00m, 20.00m })
        {
            h.Session(day, close);
            day = NextWeekday(day);
        }

        h.Session(day, close: 19.10m);   // 4.5% below the close five sessions ago

        h.Strategy.PauseReason.Should().Be("five_session_decline");
        h.Working.Should().BeEmpty("working buys are cancelled and none are placed");

        foreach (var close in new[] { 19.20m, 19.30m, 19.40m, 19.50m, 19.60m })
        {
            day = NextWeekday(day);
            h.Session(day, close);
        }

        h.Strategy.PauseReason.Should().BeNull();
        h.Strategy.Journal.Should().Contain(d => d.Action == LadderAction.Resumed && d.Reason == "cleared_five_session_decline");
        h.Working.Should().NotBeEmpty();
    }

    [Fact]
    public void ReclassifiedLot_JoinsTheCore_AndItsExitIsCancelled()
    {
        var h = new Harness();
        h.Session(new DateOnly(2024, 1, 2), close: 20.00m);
        h.Session(new DateOnly(2024, 1, 3), close: 19.75m, executeAt: 19.75m);
        var lot = h.Strategy.TradingLots.Values.Single();

        h.Strategy.RequestReclassifyToCore(lot.LotId, "long_term_hold");
        h.Session(new DateOnly(2024, 1, 4), close: 19.75m);

        h.Strategy.TradingLots.Should().NotContainKey(lot.LotId);
        h.Strategy.CoreLots.Should().Contain(lot.LotId);
        h.Working.Should().NotContain(o => o.TargetLotId == lot.LotId);
        h.Strategy.Journal.Should().Contain(d => d.Action == LadderAction.LotReclassifiedToCore && d.Reason == "long_term_hold");
    }

    private static DateOnly NextWeekday(DateOnly date)
    {
        do
            date = date.AddDays(1);
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        return date;
    }

    /// <summary>
    /// Drives one session the way the engine does: settle proceeds, execute working orders at a
    /// scripted price, deliver the bar, run day end, then collect new orders and cancellations.
    /// </summary>
    private sealed class Harness
    {
        public const string AccountId = "cash";

        public Harness(PreferredLiquidityHarvestingParameters? parameters = null)
        {
            var ledger = new BacktestLedger(LedgerPolicy.Trading());
            var start = new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero);
            Portfolio = new SimulatedPortfolio(
                [new FinancialAccount(AccountId, "Cash", FinancialAccountKind.Brokerage, InitialCash: 10_000m,
                    Rules: PreferredLiquidityHarvestingParameters.RequiredAccountRules())],
                AccountId, new FixedCommissionModel(0m), ledger, start);
            Ctx = new BacktestContext(Portfolio, new HashSet<string> { Symbol }, ledger, AccountId);
            Strategy = new PreferredLiquidityHarvestingStrategy(parameters ?? new PreferredLiquidityHarvestingParameters());
            Ctx.CurrentTime = start;
            Ctx.CurrentDate = DateOnly.FromDateTime(start.UtcDateTime);
            Strategy.Initialize(Ctx);
        }

        public SimulatedPortfolio Portfolio { get; }
        public BacktestContext Ctx { get; }
        public PreferredLiquidityHarvestingStrategy Strategy { get; }
        public List<Order> Working { get; } = [];
        public FinancialAccountSnapshot Account => Portfolio.GetAccountSnapshots()[AccountId];

        public void Session(DateOnly date, decimal close, decimal? executeAt = null, long? maxQuantity = null)
        {
            Ctx.CurrentDate = date;
            Ctx.CurrentTime = new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero);
            Portfolio.SettleProceeds(date);
            if (executeAt is { } price)
                Execute(price, maxQuantity);

            Portfolio.UpdateLastPrice(Symbol, close);
            var bar = new HistoricalBar(Symbol, date, close, close, close, close, 10_000L, "test");
            Strategy.OnBar(bar, Ctx);
            Strategy.OnDayEnd(date, Ctx);
            Working.AddRange(Ctx.DrainPendingOrders());
            foreach (var cancelled in Ctx.ApplyCancellations(Working))
                Strategy.OnOrderTerminated(cancelled.OrderId);
        }

        public void Cancel(Guid orderId)
        {
            Ctx.CancelOrder(orderId);
            foreach (var cancelled in Ctx.ApplyCancellations(Working))
                Strategy.OnOrderTerminated(cancelled.OrderId);
        }

        private void Execute(decimal price, long? maxQuantity)
        {
            foreach (var order in Working.ToArray())
            {
                var marketable = order.Quantity > 0 ? order.LimitPrice >= price : order.LimitPrice <= price;
                if (!marketable)
                    continue;

                var quantity = Math.Min(order.RemainingQuantity, maxQuantity ?? long.MaxValue) * Math.Sign(order.Quantity);
                var fill = new FillEvent(Guid.NewGuid(), order.OrderId, Symbol, quantity, price,
                    Math.Abs(quantity) * price * Cost, Ctx.CurrentTime, AccountId, order.TargetLotId);
                Portfolio.ProcessFill(fill);
                Strategy.OnOrderFill(fill, Ctx);
                var updated = order with { FilledQuantity = order.FilledQuantity + quantity };
                Working.Remove(order);
                if (updated.IsComplete)
                    Strategy.OnOrderTerminated(order.OrderId);
                else
                    Working.Add(updated);
            }
        }
    }
}
