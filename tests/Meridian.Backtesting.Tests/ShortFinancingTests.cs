using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// backtesting-009: short financing defaults to no rebate, symbol borrow fees are charged net of
/// the account rebate, and the bias disclosure says how shorts were financed.
/// </summary>
public sealed class ShortFinancingTests
{
    [Fact]
    public void Defaults_CreditNoShortRebate()
    {
        new FinancialAccountRules().AnnualShortRebateRate.Should().Be(0d);
        new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3)).AnnualShortRebateRate.Should().Be(0d);
    }

    [Fact]
    public void AccrueDailyInterest_DefaultAccount_LeavesShortCashUnchanged()
    {
        var portfolio = ShortPortfolio(new FinancialAccountRules(AnnualMarginRate: 0));

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 8));

        portfolio.Cash.Should().Be(101_000m);
        portfolio.TakeSnapshot(DateTimeOffset.UnixEpoch, new DateOnly(2024, 1, 8)).DayCashFlows
            .OfType<ShortRebateCashFlow>().Should().BeEmpty();
    }

    [Fact]
    public void AccrueDailyInterest_HardToBorrowFeeForAYear_ChargesTheAnnualRateOnShortValue()
    {
        // 1,000 shares short at $100 with a 5% borrow fee: $5,000 over 365 calendar days.
        var portfolio = ShortPortfolio(new FinancialAccountRules(AnnualMarginRate: 0), new Dictionary<string, double> { ["XYZ"] = 0.05 });

        var day = new DateOnly(2024, 1, 1);
        for (var i = 0; i < 365; i++)
            portfolio.AccrueDailyInterest(day.AddDays(i));

        portfolio.Cash.Should().BeApproximately(101_000m - 5_000m, 0.01m);
    }

    [Fact]
    public void AccrueDailyInterest_FeeAboveRebate_ChargesTheNetRateAsOneFlow()
    {
        var portfolio = ShortPortfolio(
            new FinancialAccountRules(AnnualMarginRate: 0, AnnualShortRebateRate: 0.01),
            new Dictionary<string, double> { ["xyz"] = 0.0465 });

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 8));

        var flow = portfolio.TakeSnapshot(DateTimeOffset.UnixEpoch, new DateOnly(2024, 1, 8)).DayCashFlows
            .OfType<ShortRebateCashFlow>().Should().ContainSingle().Subject;
        flow.AnnualRebateRate.Should().BeApproximately(-0.0365, 1e-12);
        flow.Amount.Should().BeApproximately(-10m, 0.0000001m); // $100,000 × 3.65% / 365
        portfolio.Cash.Should().BeApproximately(100_990m, 0.0000001m);
    }

    [Fact]
    public void AccrueDailyInterest_FeeEqualToRebate_PostsNothing()
    {
        var portfolio = ShortPortfolio(
            new FinancialAccountRules(AnnualMarginRate: 0, AnnualShortRebateRate: 0.02),
            new Dictionary<string, double> { ["XYZ"] = 0.02 });

        portfolio.AccrueDailyInterest(new DateOnly(2024, 1, 8));

        portfolio.Cash.Should().Be(101_000m);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ShortBorrowFeeRates_InvalidRate_IsRefused(double rate)
    {
        var act = () => ShortPortfolio(new FinancialAccountRules(), new Dictionary<string, double> { ["XYZ"] = rate });

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ShortBorrowFeeRates_SymbolGivenTwiceIgnoringCase_IsRefused()
    {
        var act = () => ShortPortfolio(new FinancialAccountRules(), new Dictionary<string, double> { ["XYZ"] = 0.01, ["xyz"] = 0.02 });

        act.Should().Throw<ArgumentException>().WithMessage("*twice*");
    }

    [Fact]
    public void RealismDescriptor_ChangesWithBorrowFeesAndIgnoresSymbolCase()
    {
        var plain = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3));
        var upper = plain with { ShortBorrowFeeRates = new Dictionary<string, double> { ["XYZ"] = 0.05 } };
        var lower = plain with { ShortBorrowFeeRates = new Dictionary<string, double> { [" xyz "] = 0.05 } };
        var higher = plain with { ShortBorrowFeeRates = new Dictionary<string, double> { ["XYZ"] = 0.06 } };

        upper.ToRealismDescriptor().Should().NotBe(plain.ToRealismDescriptor());
        upper.ToRealismDescriptor().Should().Be(lower.ToRealismDescriptor());
        upper.ToRealismDescriptor().Should().NotBe(higher.ToRealismDescriptor());
        (plain with { ShortBorrowFeeRates = new Dictionary<string, double>() }).ToRealismDescriptor()
            .Should().Be(plain.ToRealismDescriptor());
    }

    [Fact]
    public void RealismDescriptor_BorrowFeeSymbolsCannotImpersonateMultipleRates()
    {
        var one = Request() with { ShortBorrowFeeRates = new Dictionary<string, double> { ["ABC=0.01;XYZ"] = 0.02 } };
        var two = Request() with { ShortBorrowFeeRates = new Dictionary<string, double> { ["ABC"] = 0.01, ["XYZ"] = 0.02 } };
        one.ToRealismDescriptor().Should().NotBe(two.ToRealismDescriptor());
    }

    [Fact]
    public void Disclosure_RebateCredited_IsCaution()
    {
        var item = Disclosure(0.02);
        item.Severity.Should().Be(BiasSeverity.Caution);
        item.Title.Should().Be("Short rebate credited");
        item.Detail.Should().Contain("2.00%").And.Contain("No net borrow fee was charged.");
    }

    [Fact]
    public void Disclosure_NoRebateAndNoFee_IsCaution()
    {
        var item = Disclosure(0);
        item.Severity.Should().Be(BiasSeverity.Caution);
        item.Title.Should().Be("Short borrow cost not modelled");
    }

    [Fact]
    public void Disclosure_DoesNotClaimChargesForOtherSymbols()
    {
        var item = Disclosure(0, new() { ["ABC"] = 0.01 });
        item.Severity.Should().Be(BiasSeverity.Caution);
        item.Detail.Should().NotContain("ABC");
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.01)]
    public void Disclosure_SymbolFees_ReportsOnlyNetCharges(double rebate)
    {
        var item = Disclosure(rebate, new() { ["xyz"] = 0.05, ["ABC"] = 0.01, ["ZERO"] = 0 });
        item.Severity.Should().Be(BiasSeverity.Info);
        item.Detail.Should().Be("Net borrow fees were charged on XYZ.");
    }

    [Fact]
    public void Disclosure_NegativeAccountRate_IsInfo()
    {
        var item = Disclosure(-0.01);
        item.Severity.Should().Be(BiasSeverity.Info);
        item.Detail.Should().Be("Net borrow fees were charged on XYZ.");
    }

    private static BiasDisclosureItem Disclosure(double rebate, Dictionary<string, double>? fees = null)
    {
        var portfolio = ShortPortfolio(new FinancialAccountRules(AnnualShortRebateRate: rebate), fees);
        var date = new DateOnly(2024, 1, 8);
        portfolio.AccrueDailyInterest(date);
        return BacktestEngine.BuildShortFinancingDisclosure([portfolio.TakeSnapshot(DateTimeOffset.UnixEpoch, date)])!;
    }

    private static BacktestRequest Request() => new(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3));

    private static SimulatedPortfolio ShortPortfolio(FinancialAccountRules rules, IReadOnlyDictionary<string, double>? borrowFees = null)
    {
        var portfolio = new SimulatedPortfolio(
            [new FinancialAccount(BacktestDefaults.DefaultBrokerageAccountId, "Brokerage", FinancialAccountKind.Brokerage, InitialCash: 1_000m, Rules: rules)],
            BacktestDefaults.DefaultBrokerageAccountId,
            new FixedCommissionModel(0m))
        {
            ShortBorrowFeeRates = borrowFees ?? new Dictionary<string, double>()
        };
        portfolio.ProcessFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "XYZ", -1_000, 100m, 0m, DateTimeOffset.UnixEpoch));
        portfolio.UpdateLastPrice("XYZ", 100m);
        return portfolio;
    }
}
