using FluentAssertions;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Opt-in cash-account rules on <see cref="SimulatedPortfolio"/>: sales that settle T+N, buys
/// limited to settled cash, and closing sells limited to the lot they nominate.
/// </summary>
public sealed class CashAccountRulesTests
{
    private const string AccountId = "cash";
    // Friday, so T+1 settles on the following Monday.
    private static readonly DateTimeOffset Friday = new(2024, 1, 5, 21, 0, 0, TimeSpan.Zero);

    private static SimulatedPortfolio Create(FinancialAccountRules rules, decimal cash = 1_000m) =>
        new(
            [new FinancialAccount(AccountId, "Cash", FinancialAccountKind.Brokerage, InitialCash: cash, Rules: rules)],
            AccountId,
            new FixedCommissionModel(0m));

    private static FillEvent Fill(long quantity, decimal price, DateTimeOffset at, Guid? targetLotId = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "PCG-PA", quantity, price, 0m, at, AccountId, targetLotId);

    private static FinancialAccountSnapshot Account(SimulatedPortfolio portfolio) =>
        portfolio.GetAccountSnapshots()[AccountId];

    private static FinancialAccountRules CashAccount(int settlementDays = 1) =>
        new(AllowMargin: false, AllowShortSelling: false, LotSelection: LotSelectionMethod.SpecificId)
        {
            RequireNominatedLot = true,
            SettlementDays = settlementDays,
            BuysRequireSettledCash = true
        };

    [Fact]
    public void SaleProceeds_SettleOnTheNextWeekday_AndOnlyThenFundBuys()
    {
        var portfolio = Create(CashAccount());
        portfolio.ProcessFill(Fill(50, 20m, Friday.AddDays(-1)));   // 1,000 spent, 0 settled left
        portfolio.SettleProceeds(DateOnly.FromDateTime(Friday.UtcDateTime));
        portfolio.ProcessFill(Fill(-10, 21m, Friday));              // 210 unsettled

        Account(portfolio).Cash.Should().Be(210m);
        Account(portfolio).UnsettledProceeds.Should().Be(210m);
        Account(portfolio).SettledCash.Should().Be(0m);

        var buyBeforeSettlement = () => portfolio.ProcessFill(Fill(5, 20m, Friday.AddHours(1)));
        buyBeforeSettlement.Should().Throw<FillRejectedException>("unsettled proceeds cannot fund a buy");

        portfolio.SettleProceeds(new DateOnly(2024, 1, 7));         // Sunday: nothing settles
        Account(portfolio).UnsettledProceeds.Should().Be(210m);

        portfolio.SettleProceeds(new DateOnly(2024, 1, 8));         // Monday = T+1
        Account(portfolio).UnsettledProceeds.Should().Be(0m);
        Account(portfolio).SettledCash.Should().Be(210m);

        portfolio.ProcessFill(Fill(5, 20m, new DateTimeOffset(2024, 1, 8, 15, 0, 0, TimeSpan.Zero)));
        Account(portfolio).Cash.Should().Be(110m);
    }

    [Fact]
    public void AllOrNone_BuysCannotReuseSettledCashAcrossSlices()
    {
        var portfolio = Create(CashAccount());
        portfolio.ProcessFill(Fill(40, 20m, Friday));
        portfolio.ProcessFill(Fill(-10, 20m, Friday));
        var first = Fill(6, 20m, Friday);

        var validate = () => portfolio.ValidateFullFill([first, first with { FillId = Guid.NewGuid() }]);

        validate.Should().Throw<FillRejectedException>().WithMessage("*settled cash*");
        Account(portfolio).SettledCash.Should().Be(200m);
        Account(portfolio).UnsettledProceeds.Should().Be(200m);
    }

    [Fact]
    public void AllOrNone_SellsCannotReuseTheNominatedLotAcrossSlices()
    {
        var portfolio = Create(CashAccount());
        portfolio.ProcessFill(Fill(30, 20m, Friday));
        portfolio.ProcessFill(Fill(5, 19m, Friday));
        var lot = Account(portfolio).OpenLots!.Single(l => l.Quantity == 5);
        var first = Fill(-3, 21m, Friday, lot.LotId);

        var validate = () => portfolio.ValidateFullFill([first, first with { FillId = Guid.NewGuid() }]);

        validate.Should().Throw<FillRejectedException>().WithMessage("*nominated lot*");
        Account(portfolio).OpenLots.Should().Contain(lot);
        Account(portfolio).Cash.Should().Be(305m);
    }

    [Fact]
    public void DefaultRules_KeepImmediateSettlement()
    {
        var portfolio = Create(new FinancialAccountRules(AllowMargin: false));
        portfolio.ProcessFill(Fill(50, 20m, Friday));
        portfolio.ProcessFill(Fill(-10, 21m, Friday));

        Account(portfolio).UnsettledProceeds.Should().Be(0m);
        portfolio.ProcessFill(Fill(10, 21m, Friday));
        Account(portfolio).Cash.Should().Be(0m);
    }

    [Fact]
    public void NominatedExit_ForAMissingLot_IsRefusedAndLeavesCoreLotsUntouched()
    {
        var portfolio = Create(CashAccount(settlementDays: 0));
        portfolio.ProcessFill(Fill(30, 20m, Friday));               // core lot
        var coreLot = Account(portfolio).OpenLots!.Single();

        var exit = () => portfolio.ProcessFill(Fill(-10, 21m, Friday.AddHours(1), targetLotId: Guid.NewGuid()));

        exit.Should().Throw<FillRejectedException>();
        Account(portfolio).OpenLots.Should().ContainSingle().Which.Should().Be(coreLot);
        Account(portfolio).Cash.Should().Be(400m);
    }

    [Fact]
    public void NominatedExit_LargerThanTheLot_IsRefused()
    {
        var portfolio = Create(CashAccount(settlementDays: 0));
        portfolio.ProcessFill(Fill(30, 20m, Friday));
        portfolio.ProcessFill(Fill(5, 19m, Friday.AddHours(1)));
        var tradingLot = Account(portfolio).OpenLots!.Single(lot => lot.Quantity == 5);

        var exit = () => portfolio.ProcessFill(Fill(-6, 21m, Friday.AddHours(2), tradingLot.LotId));

        exit.Should().Throw<FillRejectedException>();
        Account(portfolio).Positions["PCG-PA"].Quantity.Should().Be(35);
    }

    [Fact]
    public void PartialNominatedExit_RelievesOnlyTheNominatedLot()
    {
        var portfolio = Create(CashAccount(settlementDays: 0));
        portfolio.ProcessFill(Fill(30, 20m, Friday));
        portfolio.ProcessFill(Fill(5, 19m, Friday.AddHours(1)));
        var lots = Account(portfolio).OpenLots!;
        var coreLot = lots.Single(lot => lot.Quantity == 30);
        var tradingLot = lots.Single(lot => lot.Quantity == 5);

        portfolio.ProcessFill(Fill(-3, 21m, Friday.AddHours(2), tradingLot.LotId));

        var after = Account(portfolio).OpenLots!;
        after.Single(lot => lot.LotId == coreLot.LotId).Quantity.Should().Be(30m);
        after.Single(lot => lot.LotId == tradingLot.LotId).Quantity.Should().Be(2m);
        Account(portfolio).ClosedLots!.Should().ContainSingle()
            .Which.RealizedPnl.Should().Be(6m);
    }

    [Fact]
    public void SettlementDays_CannotBeNegative()
    {
        var act = () => new FinancialAccountRules { SettlementDays = -1 };
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void AddWeekdays_SkipsWeekends()
    {
        SimulatedPortfolio.AddWeekdays(new DateOnly(2024, 1, 5), 1).Should().Be(new DateOnly(2024, 1, 8));
        SimulatedPortfolio.AddWeekdays(new DateOnly(2024, 1, 4), 2).Should().Be(new DateOnly(2024, 1, 8));
        SimulatedPortfolio.AddWeekdays(new DateOnly(2024, 1, 8), 0).Should().Be(new DateOnly(2024, 1, 8));
    }
}
