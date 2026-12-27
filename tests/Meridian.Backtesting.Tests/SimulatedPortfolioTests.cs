using FluentAssertions;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Ledger;

namespace Meridian.Backtesting.Tests;

public sealed class SimulatedPortfolioTests
{
    private static SimulatedPortfolio CreatePortfolio(decimal initialCash = 10_000m)
        => new(initialCash, new FixedCommissionModel(0m), annualMarginRate: 0.05, annualShortRebateRate: 0.02);

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.0365)]
    [InlineData(0.0365)]
    public void AccrueDailyInterest_MarginRates_PostOnlyNonzeroBalancedLines(double rate)
    {
        var ledger = NewLedger();
        var portfolio = new SimulatedPortfolio(1_000m, new FixedCommissionModel(), rate, 0, ledger);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 20, 100m, 0m, DateTimeOffset.UtcNow));
        var journalsBefore = ledger.Journal.Count;

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 6)); // Saturday also accrues.

        portfolio.Cash.Should().BeApproximately(-1_000m - 1_000m * (decimal)(rate / 365.0), 0.00000000001m);
        ledger.Journal.Count.Should().Be(journalsBefore + (rate == 0 ? 0 : 1));
        ledger.Journal.Should().OnlyContain(j => j.IsBalanced);
        ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(portfolio.Cash);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.0365)]
    [InlineData(0.0365)]
    public void AccrueDailyInterest_ShortRebateRates_RespectSignAndSkipZero(double rate)
    {
        var ledger = NewLedger();
        var portfolio = new SimulatedPortfolio(1_000m, new FixedCommissionModel(), 0, rate, ledger);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10, 100m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("SPY", 100m);
        var journalsBefore = ledger.Journal.Count;

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 7));

        portfolio.Cash.Should().BeApproximately(2_000m + 1_000m * (decimal)(rate / 365.0), 0.00000000001m);
        ledger.Journal.Count.Should().Be(journalsBefore + (rate == 0 ? 0 : 1));
        ledger.Journal.Should().OnlyContain(j => j.IsBalanced);
        ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(portfolio.Cash);
    }

    [Fact]
    public void AccrueDailyInterest_BorrowFeeTakingCashNegative_ChargesMarginInterestFromTheNextDay()
    {
        // 3.65 p.a. margin = 1% per day; -36.5 p.a. rebate = a 10% per day borrow fee.
        var portfolio = new SimulatedPortfolio(50m, new FixedCommissionModel(), 3.65, -36.5);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10, 100m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "QQQ", 10, 100m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("SPY", 100m);
        portfolio.Cash.Should().Be(50m);
        portfolio.MarginBalance.Should().Be(0m);

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 8));

        portfolio.Cash.Should().BeApproximately(-50m, 0.00000000001m);
        portfolio.MarginBalance.Should().Be(portfolio.Cash, "a borrow fee that overdraws the account creates a margin debit");

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 9));

        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, new DateOnly(2024, 1, 9));
        snapshot.DayCashFlows.OfType<MarginInterestCashFlow>().Should().ContainSingle()
            .Which.Amount.Should().BeApproximately(-0.5m, 0.00000000001m);
        portfolio.Cash.Should().BeApproximately(-150.5m, 0.00000000001m);
        portfolio.MarginBalance.Should().Be(portfolio.Cash);
    }

    [Fact]
    public void AccrueDailyInterest_RebateLiftingCashPositive_StopsMarginInterest()
    {
        var portfolio = new SimulatedPortfolio(50m, new FixedCommissionModel(), 3.65, 36.5);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10, 100m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "QQQ", 11, 100m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("SPY", 100m);
        portfolio.MarginBalance.Should().Be(-50m);

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 8));

        // Day one: 1% interest on the -50 debit, then a +100 rebate clears it.
        portfolio.Cash.Should().BeApproximately(49.5m, 0.00000000001m);
        portfolio.MarginBalance.Should().Be(0m);

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 9));

        portfolio.Cash.Should().BeApproximately(149.5m, 0.00000000001m, "no interest is owed once the debit is repaid");
    }

    [Fact]
    public void ProcessFill_CommissionCashFlows_ReconcileToActualCashChange()
    {
        var portfolio = CreatePortfolio();
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10, 100m, 5m, DateTimeOffset.UtcNow));
        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, new DateOnly(2024, 1, 2));

        snapshot.DayCashFlows.OfType<TradeCashFlow>().Single().Amount.Should().Be(-1_000m);
        snapshot.DayCashFlows.Sum(flow => flow.Amount).Should().Be(portfolio.Cash - 10_000m);
    }

    [Fact]
    public void ProcessFill_BuyOrder_DeductsCashAndCreatesPosition()
    {
        var portfolio = CreatePortfolio(10_000m);
        var fill = new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow);

        portfolio.ProcessFill(fill);

        portfolio.Cash.Should().Be(10_000m - 10 * 400m);
        portfolio.GetCurrentPositions().Should().ContainKey("SPY");
        portfolio.GetCurrentPositions()["SPY"].Quantity.Should().Be(10);
    }

    [Fact]
    public void ProcessFill_SellLargerThanLong_ShortSellingDisabled_RejectsWithoutChangingState()
    {
        // Long 100, sell 150 would leave a 50-share short. The guard used to fire only when the
        // account started flat or short, so this flip opened a short on a long-only account.
        var portfolio = CreateLongOnlyPortfolio();
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 100L, 50m, 0m, DateTimeOffset.UtcNow, "long-only"));
        var cashBeforeSell = portfolio.Cash;

        var act = () => portfolio.ProcessFill(
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -150L, 55m, 0m, DateTimeOffset.UtcNow, "long-only"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*does not permit short selling*");
        portfolio.Cash.Should().Be(cashBeforeSell);
        portfolio.GetCurrentPositions()["SPY"].Quantity.Should().Be(100);
    }

    [Theory]
    [InlineData(-40L, 60L)]
    [InlineData(-100L, 0L)]
    public void ProcessFill_SellWithinLong_ShortSellingDisabled_IsAllowed(long sellQuantity, long expectedRemaining)
    {
        var portfolio = CreateLongOnlyPortfolio();
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 100L, 50m, 0m, DateTimeOffset.UtcNow, "long-only"));

        portfolio.ProcessFill(
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", sellQuantity, 55m, 0m, DateTimeOffset.UtcNow, "long-only"));

        var positions = portfolio.GetCurrentPositions();
        if (expectedRemaining == 0)
            positions.Should().NotContainKey("SPY");
        else
            positions["SPY"].Quantity.Should().Be(expectedRemaining);
    }

    [Theory]
    [InlineData(0L, long.MinValue)]
    [InlineData(-1L, -long.MaxValue)]
    [InlineData(1L, long.MaxValue)]
    public void ProcessFill_UnrepresentableLotMagnitude_RefusesBeforeCashOrJournalChanges(long held, long execution)
    {
        var ledger = NewLedger();
        var portfolio = new SimulatedPortfolio(1_000m, new FixedCommissionModel(), 0, 0, ledger);
        var proposed = new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", execution, 1m, 0m, DateTimeOffset.UtcNow);
        if (held != 0)
            portfolio.ProcessFill(proposed with { FilledQuantity = held, FillId = Guid.NewGuid() });
        var cash = portfolio.Cash;
        var entries = ledger.Journal.Count;
        var lots = portfolio.GetOpenLots().ToArray();

        var apply = () => portfolio.ProcessFill(proposed);

        apply.Should().Throw<FillRejectedException>().WithMessage("*lot quantity*");
        portfolio.Cash.Should().Be(cash);
        ledger.Journal.Count.Should().Be(entries);
        portfolio.GetOpenLots().Should().Equal(lots);
        (portfolio.GetCurrentPositions().GetValueOrDefault("SPY")?.Quantity ?? 0L).Should().Be(held);
    }

    [Fact]
    public void ProcessFill_AccountRefusals_AreFillRejectedExceptionsRaisedBeforeAnyStateChanges()
    {
        // The engine discards only FillRejectedException and lets every other failure end the run,
        // because a later failure may leave the portfolio half-updated. That contract holds only if
        // every refusal is raised before cash or positions move.
        var portfolio = CreateLongOnlyPortfolio();
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 100L, 50m, 0m, DateTimeOffset.UtcNow, "long-only"));
        var cash = portfolio.Cash;

        var shortSell = () => portfolio.ProcessFill(
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -150L, 55m, 0m, DateTimeOffset.UtcNow, "long-only"));
        var marginBuy = () => portfolio.ProcessFill(
            new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "QQQ", 1_000L, 400m, 0m, DateTimeOffset.UtcNow, "long-only"));

        shortSell.Should().Throw<FillRejectedException>().WithMessage("*short selling*");
        marginBuy.Should().Throw<FillRejectedException>().WithMessage("*margin*");
        portfolio.Cash.Should().Be(cash);
        portfolio.GetCurrentPositions().Keys.Should().BeEquivalentTo(["SPY"]);
        portfolio.GetCurrentPositions()["SPY"].Quantity.Should().Be(100);
    }

    private static SimulatedPortfolio CreateLongOnlyPortfolio()
        => new(
            [
                new FinancialAccount(
                    "long-only",
                    "Long Only",
                    FinancialAccountKind.Brokerage,
                    "Broker",
                    10_000m,
                    new FinancialAccountRules(AllowMargin: false, AllowShortSelling: false))
            ],
            "long-only",
            new FixedCommissionModel(0m));

    [Fact]
    public void ProcessFill_SellOrder_AddsCashAndRemovesPosition()
    {
        var portfolio = CreatePortfolio(10_000m);
        var orderId = Guid.NewGuid();

        // Buy 10 shares at 400
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));
        // Sell 10 shares at 450
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", -10L, 450m, 0m, DateTimeOffset.UtcNow));

        portfolio.Cash.Should().Be(10_000m + (450m - 400m) * 10);
        portfolio.GetCurrentPositions().Should().NotContainKey("SPY");
    }

    [Fact]
    public void ShortPosition_AverageCostAndUnrealisedPnl_ComeFromShortEntryPrice()
    {
        var portfolio = CreatePortfolio(10_000m);
        // Short 10 SPY @ $400, then the price falls to $350
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("SPY", 350m);

        var position = portfolio.GetCurrentPositions()["SPY"];
        position.Quantity.Should().Be(-10);
        position.AverageCostBasis.Should().Be(400m,
            "a net-short position's basis is the average short entry price, not zero");
        position.UnrealizedPnl.Should().Be(500m,
            "shorted at $400 with the market at $350 → 10 × $50 gain");

        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.Today));
        snapshot.TotalEquity.Should().Be(10_500m, "cash $14 000 − short liability $3 500");
    }

    [Fact]
    public void AccrueDailyInterest_ChargesMarginOnDebitBalance()
    {
        var portfolio = CreatePortfolio(1_000m);
        // Buy more than cash → creates debit balance
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 200m, 0m, DateTimeOffset.UtcNow));
        // Now cash = 1000 - 2000 = -1000 (debit balance)

        var cashBefore = portfolio.Cash;
        portfolio.AccrueDailyInterest(DateOnly.FromDateTime(DateTime.Today));

        // Interest uses ACT/365 fixed because every calendar date accrues.
        portfolio.Cash.Should().BeLessThan(cashBefore);
    }

    [Fact]
    public void TakeSnapshot_ReturnsCorrectEquityWithMarkToMarket()
    {
        var portfolio = CreatePortfolio(10_000m);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("SPY", 420m);  // price went up

        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.Today));

        // Cash = 10000 - 4000 = 6000; LongMV = 10 * 420 = 4200; Equity = 10200
        snapshot.TotalEquity.Should().Be(10_200m);
    }

    [Fact]
    public void Commission_IsRecordedAsCashFlow()
    {
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(5m), 0.05, 0.02);
        var fill = new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "AAPL", 5L, 200m, 5m, DateTimeOffset.UtcNow);

        portfolio.ProcessFill(fill);
        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, DateOnly.FromDateTime(DateTime.Today));

        snapshot.DayCashFlows.OfType<CommissionCashFlow>().Should().HaveCount(1);
        snapshot.DayCashFlows.OfType<CommissionCashFlow>().Single().Amount.Should().Be(-5m);
    }

    // ── Ledger tests ─────────────────────────────────────────────────────────

    private static Meridian.Ledger.Ledger NewLedger() => new();

    [Fact]
    public void Ledger_SharedChart_KeepsLongAndShortEconomicsInSeparateBrokerAccounts()
    {
        var ledger = NewLedger();
        var timestamp = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var rules = new FinancialAccountRules(AllowMargin: true, AllowShortSelling: true);
        var portfolio = new SimulatedPortfolio(
            [
                new FinancialAccount("broker-long", "Long Broker", FinancialAccountKind.Brokerage, "Broker One", 10_000m, rules),
                new FinancialAccount("broker-short", "Short Broker", FinancialAccountKind.Brokerage, "Broker Two", 10_000m, rules)
            ],
            "broker-long",
            new FixedCommissionModel(0m),
            ledger,
            timestamp);

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 100m, 2m, timestamp.AddMinutes(1), "broker-long"));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -5L, 120m, 3m, timestamp.AddMinutes(2), "broker-long"));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10L, 100m, 2m, timestamp.AddMinutes(3), "broker-short"));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 4L, 90m, 3m, timestamp.AddMinutes(4), "broker-short"));

        IChartOfAccounts chart = StandardChartOfAccounts.Instance;
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.Cash, "broker-long")).Should().Be(9_595m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.Cash, "broker-short")).Should().Be(10_635m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.Securities, "broker-long", LedgerSecurityKey.Unresolved("SPY"))).Should().Be(500m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.ShortSecuritiesPayable, "broker-short", LedgerSecurityKey.Unresolved("SPY"))).Should().Be(600m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.RealizedGain, "broker-long")).Should().Be(100m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.RealizedGain, "broker-short")).Should().Be(40m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.CommissionExpense, "broker-long")).Should().Be(5m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.CommissionExpense, "broker-short")).Should().Be(5m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.Securities, "broker-short", LedgerSecurityKey.Unresolved("SPY"))).Should().Be(0m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.ShortSecuritiesPayable, "broker-long", LedgerSecurityKey.Unresolved("SPY"))).Should().Be(0m);
        ledger.GetBalance(chart.Resolve(LedgerAccountRole.Cash, "broker-long"))
            .Should().Be(ledger.GetBalance(LedgerAccounts.CashAccount("broker-long")));
        ledger.Accounts.Should().OnlyContain(account => account.FinancialAccountId == "broker-long" || account.FinancialAccountId == "broker-short");
        ledger.Journal.Should().OnlyContain(entry => entry.IsBalanced);
        portfolio.Cash.Should().Be(20_230m);
    }

    [Fact]
    public void Ledger_InitialDeposit_PostsBalancedEntry()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _ = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);

        ledger.Journal.Should().HaveCount(1);
        ledger.Journal[0].IsBalanced.Should().BeTrue();
        ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(10_000m);
        ledger.GetBalance(LedgerAccounts.CapitalAccountFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(10_000m);
        ledger.Journal[0].Timestamp.Should().Be(startTs);
    }

    [Fact]
    public void Ledger_BuyFill_PostsSecuritiesAndCash()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));

        var securities = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("SPY"), BacktestDefaults.DefaultBrokerageAccountId);
        ledger.GetBalance(securities).Should().Be(4_000m);   // DR Securities
        ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(6_000m);  // CR Cash (10k - 4k)
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_SellWithGain_PostsRealizedGain()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);
        var orderId = Guid.NewGuid();

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", -10L, 450m, 0m, DateTimeOffset.UtcNow));

        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(500m);  // (450-400)*10
        ledger.GetBalance(LedgerAccounts.RealizedLossFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_SellWithLoss_PostsRealizedLoss()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);
        var orderId = Guid.NewGuid();

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", -10L, 350m, 0m, DateTimeOffset.UtcNow));

        ledger.GetBalance(LedgerAccounts.RealizedLossFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(500m);  // (400-350)*10
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_SellAtCost_PostsNoGainOrLoss()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);
        var orderId = Guid.NewGuid();

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", -10L, 400m, 0m, DateTimeOffset.UtcNow));

        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.GetBalance(LedgerAccounts.RealizedLossFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_Commission_PostsExpenseEntry()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(5m), 0.05, 0.02, ledger, startTs);

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "AAPL", 5L, 200m, 5m, DateTimeOffset.UtcNow));

        ledger.GetBalance(LedgerAccounts.CommissionExpenseFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(5m);
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_FillEntries_IncludeBacktestAuditMetadata()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(5m), 0.05, 0.02, ledger, startTs);
        var fill = new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "aapl", 5L, 200m, 5m, startTs.AddMinutes(1));

        portfolio.ProcessFill(fill);

        ledger.GetJournalEntries(new LedgerQuery(OrderId: fill.OrderId))
            .Select(entry => entry.Metadata.ActivityType)
            .Should()
            .BeEquivalentTo(["buy", "commission"]);

        ledger.GetJournalEntries(new LedgerQuery(FillId: fill.FillId))
            .Should()
            .OnlyContain(entry => entry.Metadata.Symbol == "AAPL");
    }

    [Fact]
    public void Ledger_SymbolNormalization_SameAccountForDifferentCase()
    {
        var lower = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("spy"));
        var upper = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("SPY"));

        lower.Should().Be(upper);  // record equality; both use "SPY"
    }

    [Fact]
    public void Ledger_ShortSell_PostsShortPayable()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);

        // Short sell 10 SPY @ $400 (no existing position)
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10L, 400m, 0m, DateTimeOffset.UtcNow));

        var shortPayable = LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Unresolved("SPY"), BacktestDefaults.DefaultBrokerageAccountId);
        ledger.GetBalance(shortPayable).Should().Be(4_000m);     // CR Short Payable
        // Proceeds (including a sold option's premium) are owed back until the position closes, not income.
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(14_000m); // 10k + 4k proceeds
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_CoverShortWithGain_PostsRealizedGain()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);
        var orderId = Guid.NewGuid();

        // Short 10 @ $400, cover @ $350 → gain $500
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", -10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", 10L, 350m, 0m, DateTimeOffset.UtcNow));

        var shortPayable = LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Unresolved("SPY"), BacktestDefaults.DefaultBrokerageAccountId);
        ledger.GetBalance(shortPayable).Should().Be(0m);              // payable cleared
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(500m);  // (400-350)*10
        ledger.GetBalance(LedgerAccounts.RealizedLossFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }

    [Fact]
    public void Ledger_CoverShortWithLoss_PostsRealizedLoss()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger, startTs);
        var orderId = Guid.NewGuid();

        // Short 10 @ $400, cover @ $450 → loss $500
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", -10L, 400m, 0m, DateTimeOffset.UtcNow));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), orderId, "SPY", 10L, 450m, 0m, DateTimeOffset.UtcNow));

        var shortPayable = LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Unresolved("SPY"), BacktestDefaults.DefaultBrokerageAccountId);
        ledger.GetBalance(shortPayable).Should().Be(0m);               // payable cleared
        ledger.GetBalance(LedgerAccounts.RealizedLossFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(500m);  // (450-400)*10
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.Journal.All(j => j.IsBalanced).Should().BeTrue();
    }


    [Fact]
    public void MultiAccount_Portfolio_TracksBankAndBrokerageSnapshotsSeparately()
    {
        var portfolio = new SimulatedPortfolio(
            [
                new FinancialAccount(
                    "broker-1",
                    "Margin Broker",
                    FinancialAccountKind.Brokerage,
                    "Broker One",
                    10_000m,
                    new FinancialAccountRules(AllowMargin: true, AllowShortSelling: true, AnnualMarginRate: 0.07, AnnualShortRebateRate: 0.01)),
                new FinancialAccount(
                    "bank-1",
                    "Treasury Sweep",
                    FinancialAccountKind.Bank,
                    "Bank One",
                    5_000m,
                    new FinancialAccountRules(AllowMargin: false, AllowShortSelling: false, AnnualCashInterestRate: 0.03))
            ],
            "broker-1",
            new FixedCommissionModel(0m));

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow, "broker-1"));
        portfolio.UpdateLastPrice("SPY", 410m);
        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 2));

        var snapshot = portfolio.TakeSnapshot(DateTimeOffset.UtcNow, new DateOnly(2024, 1, 2));
        snapshot.Accounts["broker-1"].Cash.Should().Be(6_000m);
        snapshot.Accounts["broker-1"].LongMarketValue.Should().Be(4_100m);
        snapshot.Accounts["bank-1"].Cash.Should().BeGreaterThan(5_000m);
        snapshot.Accounts["bank-1"].Positions.Should().BeEmpty();
        snapshot.Cash.Should().Be(snapshot.Accounts["broker-1"].Cash + snapshot.Accounts["bank-1"].Cash);
    }

    [Fact]
    public void MultiAccount_Ledger_CanFilterByFinancialAccountId()
    {
        var ledger = NewLedger();
        var startTs = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(
            [
                new FinancialAccount("broker-1", "Broker One", FinancialAccountKind.Brokerage, "Broker One", 10_000m),
                new FinancialAccount("broker-2", "Broker Two", FinancialAccountKind.Brokerage, "Broker Two", 15_000m,
                    new FinancialAccountRules(AllowMargin: false, AllowShortSelling: true, AnnualMarginRate: 0.09, AnnualShortRebateRate: 0.03))
            ],
            "broker-1",
            new FixedCommissionModel(0m),
            ledger,
            startTs);

        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 0m, startTs.AddMinutes(1), "broker-1"));
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "QQQ", 5L, 300m, 0m, startTs.AddMinutes(2), "broker-2"));

        ledger.GetJournalEntries(new LedgerQuery(FinancialAccountId: "broker-2"))
            .Should()
            .ContainSingle(entry => entry.Metadata.Symbol == "QQQ");

        ledger.TrialBalance("broker-1").Keys.Should().OnlyContain(account => account.FinancialAccountId == "broker-1");
        ledger.TrialBalance("broker-2").Keys.Should().OnlyContain(account => account.FinancialAccountId == "broker-2");
    }

    [Fact]
    public void ApplyAssetEvent_Dividend_CreditsCash_AndRecordsLedgerIncome()
    {
        var ledger = NewLedger();
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10L, 400m, 0m, DateTimeOffset.UtcNow));

        var exDate = new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
        portfolio.ApplyAssetEvent(new AssetEvent(exDate, "SPY", AssetEventType.Dividend, CashPerShare: 1.25m, Description: "Quarterly dividend"));

        portfolio.Cash.Should().Be(6_012.5m);
        var snapshot = portfolio.TakeSnapshot(exDate, DateOnly.FromDateTime(exDate.Date));
        snapshot.DayCashFlows.OfType<AssetEventCashFlow>().Should().ContainSingle(flow => flow.Amount == 12.5m && flow.EventType == AssetEventType.Dividend);
        ledger.GetBalance(LedgerAccounts.DividendIncomeFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(12.5m);
        ledger.GetJournalEntries(new LedgerQuery(ActivityType: "asset_event_dividend", Symbol: "SPY"))
            .Should()
            .ContainSingle();
    }

    [Fact]
    public void ApplyAssetEvent_Coupon_OnShortPosition_RecordsExpense()
    {
        var ledger = NewLedger();
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "TLT", -5L, 100m, 0m, DateTimeOffset.UtcNow));

        var paymentDate = new DateTimeOffset(2024, 2, 15, 0, 0, 0, TimeSpan.Zero);
        portfolio.ApplyAssetEvent(new AssetEvent(paymentDate, "TLT", AssetEventType.Coupon, CashPerShare: 2m));

        portfolio.Cash.Should().Be(10_490m);
        ledger.GetBalance(LedgerAccounts.CouponExpenseFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(10m);
        var snapshot = portfolio.TakeSnapshot(paymentDate, DateOnly.FromDateTime(paymentDate.Date));
        snapshot.DayCashFlows.OfType<AssetEventCashFlow>().Should().ContainSingle(flow => flow.Amount == -10m && flow.EventType == AssetEventType.Coupon);
    }

    [Fact]
    public void ApplyAssetEvent_Split_AdjustsShareCount_AndAverageCost()
    {
        var portfolio = CreatePortfolio(10_000m);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "AAPL", 3L, 100m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("AAPL", 120m);

        portfolio.ApplyAssetEvent(new AssetEvent(
            new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero),
            "AAPL",
            AssetEventType.Split,
            PositionFactor: 2m));

        var position = portfolio.GetCurrentPositions()["AAPL"];
        position.Quantity.Should().Be(6);
        position.AverageCostBasis.Should().Be(50m);
    }

    [Fact]
    public void ApplyAssetEvent_Acquisition_TransfersPosition_AndBooksCashInLieu()
    {
        var ledger = NewLedger();
        var portfolio = new SimulatedPortfolio(10_000m, new FixedCommissionModel(0m), 0.05, 0.02, ledger);
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "ATVI", 3L, 90m, 0m, DateTimeOffset.UtcNow));
        portfolio.UpdateLastPrice("ATVI", 95m);

        portfolio.ApplyAssetEvent(new AssetEvent(
            new DateTimeOffset(2024, 4, 1, 0, 0, 0, TimeSpan.Zero),
            "ATVI",
            AssetEventType.Acquisition,
            CashPerShare: 5m,
            PositionFactor: 0.5m,
            TargetSymbol: "MSFT",
            ReferencePrice: 400m,
            Description: "ATVI acquired by MSFT"));

        portfolio.GetCurrentPositions().Should().NotContainKey("ATVI");
        var newPosition = portfolio.GetCurrentPositions()["MSFT"];
        newPosition.Quantity.Should().Be(1);
        newPosition.AverageCostBasis.Should().Be(180m);
        newPosition.RealizedPnl.Should().Be(110m);
        portfolio.Cash.Should().Be(9_945m);
        ledger.GetBalance(LedgerAccounts.CorporateActionIncomeFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(15m);
        ledger.GetBalance(LedgerAccounts.RealizedGainFor(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(110m);
        ledger.GetBalance(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("ATVI"), BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(0m);
        ledger.GetBalance(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("MSFT"), BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(180m);
    }

}
