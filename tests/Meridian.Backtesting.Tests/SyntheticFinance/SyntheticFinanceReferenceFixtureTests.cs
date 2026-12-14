using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Testing.SyntheticFinance;

namespace Meridian.Backtesting.Tests.SyntheticFinance;

/// <summary>
/// Hand-calculated reference cases. Every expected figure below is worked out in the comment
/// next to it, not derived from the code under test. Each case is run through the production
/// component and, where it applies, through <see cref="SyntheticPortfolioOracle"/> as well, so the
/// oracle itself is checked against arithmetic a reviewer can redo by hand.
/// </summary>
public sealed class SyntheticFinanceReferenceFixtureTests
{
    private const string Symbol = "ZZSYN900";
    private static readonly DateOnly Day = new(2026, 3, 2);
    private static readonly DateTimeOffset At = new(Day.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero);
    private static readonly string Account = BacktestDefaults.DefaultBrokerageAccountId;

    [Fact]
    public void FixtureA_PurchaseWithCommission_ConservesCash()
    {
        // Opening cash 10,000. Buy 100 @ 20 with a 5 commission, settled immediately.
        // Consideration 100 × 20 = 2,000; cash outflow 2,005; closing cash 7,995.
        // At a 20 mark, cash + securities = 7,995 + 2,000 = 9,995 (the commission is the only change).
        var ledger = new Meridian.Ledger.Ledger();
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0, 0, ledger, At.AddHours(-12));
        var buy = new SyntheticTrade(0, Day, Symbol, Guid.NewGuid(), Guid.NewGuid(), 100, 20m, 5m);

        portfolio.ProcessFill(new FillEvent(buy.FillId, buy.OrderId, Symbol, 100, 20m, 5m, At));
        portfolio.UpdateLastPrice(Symbol, 20m);

        portfolio.Cash.Should().Be(7_995m);
        portfolio.GetCurrentPositions()[Symbol].Quantity.Should().Be(100);
        portfolio.GetOpenLots(Symbol).Sum(l => l.CostBasis()).Should().Be(2_000m, "the commission is not securities basis");
        portfolio.ComputeCurrentEquity().Should().Be(9_995m);
        ledger.Journal.Should().OnlyContain(j => j.IsBalanced);

        var oracle = SyntheticPortfolioOracle.Evaluate(10_000m, [buy], _ => 20m);
        oracle.Cash.Should().Be(7_995m);
        oracle.OpenBasis[Symbol].Should().Be(2_000m);
        oracle.Equity.Should().Be(9_995m);
        oracle.TotalCommissions.Should().Be(5m);
    }

    [Fact]
    public void FixtureB_BalancedJournalPosts_AndADeliberatelyUnbalancedOneIsRejected()
    {
        // Valid: Dr securities 2,000 / Cr cash 2,000. Debits 2,000 = credits 2,000.
        var ledger = new Meridian.Ledger.Ledger();
        var securities = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(Symbol), Account);
        var cash = LedgerAccounts.CashAccount(Account);

        ledger.PostLines(At, "Synthetic purchase", [(securities, 2_000m, 0m), (cash, 0m, 2_000m)]);

        var lines = ledger.Journal.Single().Lines;
        lines.Sum(l => l.Debit).Should().Be(2_000m);
        lines.Sum(l => l.Credit).Should().Be(2_000m);
        ledger.GetBalance(securities).Should().Be(2_000m);
        ledger.GetBalance(cash).Should().Be(-2_000m);

        // Invalid on purpose: Dr 2,000 / Cr 1,999.99. Must be refused and must leave no trace.
        var post = () => ledger.PostLines(At, "Synthetic deliberately unbalanced", [(securities, 2_000m, 0m), (cash, 0m, 1_999.99m)]);
        post.Should().Throw<Exception>();
        ledger.Journal.Should().ContainSingle("the rejected journal must not be partially posted");
        ledger.GetBalance(securities).Should().Be(2_000m);
    }

    [Fact]
    public void FixtureC_TwoForOneSplit_KeepsBasis_AndReapplyingTheSameActionIsANoOp()
    {
        // 100 shares bought at 40 → basis 4,000. A 2:1 split gives 200 shares, basis still 4,000
        // (20 per share). The same corporate action delivered twice must not split twice.
        var securityId = Guid.NewGuid();
        var ledger = new Meridian.Ledger.Ledger();
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0, 0, ledger, At.AddHours(-12))
        {
            SecurityIdentity = _ => securityId,
        };
        portfolio.ConfigureCanonicalActions(new CanonicalBacktestActions(new(At.AddDays(5), "synthetic-snapshot", [])));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), Symbol, 100, 40m, 0m, At));
        portfolio.UpdateLastPrice(Symbol, 40m);
        var action = new BacktestCanonicalAction(Symbol, 1, new CorporateActionDto(
            Guid.NewGuid(), securityId, CorporateActionEventTypes.StockSplit, Day.AddDays(1), null, null, "USD",
            2m, null, null, null, null, null, null));

        portfolio.ApplyCanonicalSplit(action, "synthetic-snapshot");
        portfolio.ApplyCanonicalSplit(action, "synthetic-snapshot");

        portfolio.GetCurrentPositions()[Symbol].Quantity.Should().Be(200);
        var lots = portfolio.GetOpenLots(Symbol);
        lots.Sum(l => l.Quantity).Should().Be(200m);
        lots.Sum(l => l.CostBasis()).Should().Be(4_000m);
        lots.Should().OnlyContain(l => l.EntryPrice == 20m);
        ledger.Journal.Should().OnlyContain(j => j.IsBalanced);

        var oracle = SyntheticPortfolioOracle.Evaluate(10_000m,
        [
            new SyntheticTrade(0, Day, Symbol, Guid.NewGuid(), Guid.NewGuid(), 100, 40m, 0m),
            new SyntheticSplit(1, Day.AddDays(1), Symbol, action.Action.CorpActId, 2m),
        ], _ => 20m);
        oracle.Quantities[Symbol].Should().Be(200);
        oracle.OpenBasis[Symbol].Should().Be(4_000m);
    }

    [Fact]
    public void FixtureD_MarginFinancing_AccruesDailyOnTheBorrowedBalance()
    {
        // Borrow 50,000 by buying 500 @ 100 with no cash, at 6% a year.
        // One day: 50,000 × 0.06 / 365 = 8.2191780821...
        // A full simple-interest year would be 3,000. The simulated broker debits each day's
        // interest to cash, so the next day accrues on the larger debit: 365 days compound to
        // 50,000 × ((1 + 0.06/365)^365 − 1) ≈ 3,091.57. The loop below recomputes that
        // independently; the difference from 3,000 is the engine's stated daily-debit convention.
        var portfolio = new SimulatedPortfolio(0m, new FixedCommissionModel(0m), annualMarginRate: 0.06, annualShortRebateRate: 0);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), Symbol, 500, 100m, 0m, At));
        portfolio.Cash.Should().Be(-50_000m);

        portfolio.AccrueDailyInterest(Day);
        (-50_000m - portfolio.Cash).Should().BeApproximately(8.2191780822m, 0.0000001m);

        for (var d = 1; d < 365; d++)
            portfolio.AccrueDailyInterest(Day.AddDays(d));

        var expectedDebit = 50_000m;
        for (var d = 0; d < 365; d++)
            expectedDebit += expectedDebit * 0.06m / 365m;
        var interest = -portfolio.Cash - 50_000m;
        interest.Should().BeApproximately(expectedDebit - 50_000m, 0.0001m);
        interest.Should().BeApproximately(3_091.57m, 0.01m);
    }

    [Fact]
    public void FixtureH_ReplayingAFailedRunFromItsCheckpoint_DoesNotDuplicateFinancialEffects()
    {
        // A run fails after a known checkpoint (the first half of the activity). The recovery
        // replays only the unacknowledged tail into the surviving portfolio. Expected: the same
        // cash, positions and journal count as an uninterrupted run — no duplicated fills.
        var scenario = SyntheticScenarioGenerator.Generate(new SyntheticScenarioSpec(
            "checkpoint-replay", 9_001UL, new DateOnly(2026, 1, 5), SessionCount: 30, InstrumentCount: 3, TradeCount: 24,
            IncludeSplit: false, IncludeDividend: false));
        var trades = scenario.Activity.Cast<SyntheticTrade>().ToArray();
        var checkpoint = trades.Length / 2;

        var uninterrupted = Replay(trades, new Meridian.Ledger.Ledger(), out var uninterruptedLedger);

        var recoveringLedger = new Meridian.Ledger.Ledger();
        var recovering = new SimulatedPortfolio(scenario.Spec.OpeningCash, new FixedCommissionModel(0m), 0, 0, recoveringLedger, At.AddDays(-30));
        var acknowledged = new HashSet<Guid>();
        foreach (var trade in trades.Take(checkpoint))
            ApplyOnce(recovering, trade, acknowledged);
        // Restart: the recovery source redelivers everything from the start of the run.
        foreach (var trade in trades)
            ApplyOnce(recovering, trade, acknowledged);

        recovering.Cash.Should().Be(uninterrupted.Cash);
        recovering.GetCurrentPositions().ToDictionary(kv => kv.Key, kv => kv.Value.Quantity)
            .Should().BeEquivalentTo(uninterrupted.GetCurrentPositions().ToDictionary(kv => kv.Key, kv => kv.Value.Quantity));
        recoveringLedger.Journal.Should().HaveCount(uninterruptedLedger.Journal.Count);
        recovering.Cash.Should().Be(SyntheticPortfolioOracle.Evaluate(scenario.Spec.OpeningCash, trades, _ => 1m).Cash);
    }

    private static SimulatedPortfolio Replay(IEnumerable<SyntheticTrade> trades, Meridian.Ledger.Ledger ledger, out Meridian.Ledger.Ledger used)
    {
        used = ledger;
        var portfolio = new SimulatedPortfolio(250_000m, new FixedCommissionModel(0m), 0, 0, ledger, At.AddDays(-30));
        foreach (var trade in trades)
            portfolio.ProcessFill(ToFill(trade));
        return portfolio;
    }

    // SimulatedPortfolio.ProcessFill does not de-duplicate on FillId, so idempotent recovery is
    // the caller's job; the acknowledged-fill set models that contract explicitly.
    private static void ApplyOnce(SimulatedPortfolio portfolio, SyntheticTrade trade, HashSet<Guid> acknowledged)
    {
        if (acknowledged.Add(trade.FillId))
            portfolio.ProcessFill(ToFill(trade));
    }

    private static FillEvent ToFill(SyntheticTrade trade)
        => new(trade.FillId, trade.OrderId, trade.Symbol, trade.Quantity, trade.Price, trade.Commission,
            new DateTimeOffset(trade.Session.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero));
}
