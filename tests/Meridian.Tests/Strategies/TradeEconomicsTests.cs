using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Each booking reads into the same per-fill economics with only what it states: the backtest
/// keeps slippage in its price, the paper book and the ledger charge it as cash, and a run's own
/// fills carry commission alone. Unknown parts stay null rather than zero.
/// </summary>
public sealed class TradeEconomicsTests
{
    private static readonly DateTimeOffset At = new(2026, 5, 4, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BacktestFill_KeepsSlippageInThePriceAndMarksItsAmountUnknown()
    {
        var economics = TradeEconomics.FromBacktestFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10, 100.10m, 1m, At));

        economics.Side.Should().Be(OrderSide.Sell);
        economics.Quantity.Should().Be(10m);
        economics.SlippageTreatment.Should().Be(TradeEconomicsSlippageTreatments.InPrice);
        economics.ReferencePrice.Should().BeNull("the price before the modelled slippage is not retained");
        economics.SlippageCost.Should().BeNull();
        economics.ExplicitSlippage.Should().Be(0m, "no slippage was charged as cash");
        economics.Fees.Should().Be(0m);
        // Sold 10 at 100.10 less 1.00 commission.
        economics.NetCash.Should().Be(1_000m);
        economics.UnknownComponents.Should().BeEmpty();
    }

    [Fact]
    public void RunFill_CarriesCommissionOnly_AndListsFeesAndSlippageAsUnknown()
    {
        var fill = new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "ES", 2, 5_000m, 4m, At)
        {
            ObservedCosts = new(Principal: 500_000m, CommissionReported: true)
        };

        var economics = TradeEconomics.FromRunFill(fill);

        economics.Multiplier.Should().Be(50m, "500,000 on 2 at 5,000 is 50 per point");
        economics.Commission.Should().Be(4m);
        economics.Fees.Should().BeNull();
        economics.ExplicitSlippage.Should().BeNull();
        economics.NetCash.Should().BeNull("fees and slippage are not on a run's own fill");
        economics.UnknownComponents.Should().Equal("fees", "slippage");
        TradeEconomics.FromRunFill(fill with { ObservedCosts = new(500_000m, CommissionReported: false) })
            .Commission.Should().BeNull("a commission the report did not give is unknown, not zero");
    }

    [Fact]
    public void JournalFill_ChargesSlippageAsCashBesideAFillPriceThatExcludesIt()
    {
        var economics = TradeEconomics.FromJournalFill(new JournalRunFill("o1", "SPY", OrderSide.Buy, 10m, 100m,
            Commission: 1m, Fees: 0.25m, SlippageCost: 1m, At));

        economics.SlippageTreatment.Should().Be(TradeEconomicsSlippageTreatments.ExplicitCash);
        economics.ReferencePrice.Should().Be(100m);
        economics.SlippageCost.Should().Be(1m);
        // Bought 10 at 100 and paid 1 + 0.25 + 1 in charges.
        economics.NetCash.Should().Be(-1_002.25m);

        var unreported = TradeEconomics.FromJournalFill(new JournalRunFill("o2", "SPY", OrderSide.Buy, 10m, 100m, 1m, 0m, null, At));
        unreported.SlippageTreatment.Should().Be(TradeEconomicsSlippageTreatments.NotReported);
        unreported.ReferencePrice.Should().BeNull();
        unreported.NetCash.Should().BeNull();
    }

    [Fact]
    public void LedgerPosting_ReadsChargesFromAccountingEvidence_AndWithoutItLeavesThemUnknown()
    {
        var posted = new TradeExecutedEvent(Guid.NewGuid(), "o1", "SPY", OrderSide.Sell, 10m, 102m, 1m, 0m, 0m, At)
        {
            AccountingEvidence = new TradeFillAccountingEvidence(Fees: 0.5m, SlippageCost: 1m)
        };

        var economics = TradeEconomics.FromLedgerPosting(posted);

        economics.Source.Should().Be(TradeEconomicsSources.LedgerPosting);
        economics.ReferencePrice.Should().Be(102m);
        economics.NetCash.Should().Be(1_017.5m, "1,020 of proceeds less 1 + 0.5 + 1");

        var bare = TradeEconomics.FromLedgerPosting(posted with { AccountingEvidence = null });
        bare.Fees.Should().BeNull();
        bare.UnknownComponents.Should().Equal("fees", "slippage");

        var futures = TradeEconomics.FromLedgerPosting(posted with { SettlesVariationMargin = true });
        futures.NetCash.Should().BeNull("variation margin moves no notional, so the notional is not its cash");
        futures.UnknownComponents.Should().Contain("cash");
    }

    [Fact]
    public void RunFillWithoutARetainedPrincipal_MarksItsMultiplierUnknown()
    {
        var economics = TradeEconomics.FromRunFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "ES", 2, 5_000m, 4m, At));

        economics.Multiplier.Should().Be(1m);
        economics.MultiplierKnown.Should().BeFalse("nothing on the fill says what scale it was booked at");
        economics.UnknownComponents.Should().Equal("multiplier", "fees", "slippage");
    }

    [Fact]
    public void FaceValueFills_StateAccruedInterestOnlyWhenTheSourceDoes()
    {
        // The ledger posts 100,000 face bought at 101 with 500 of accrued interest paid on top.
        var posted = new TradeExecutedEvent(Guid.NewGuid(), "b1", "BOND1", OrderSide.Buy, 100_000m, 101m, 5m, 0m, 0m, At,
            UsesFaceValuePercentageOfPar: true)
        {
            AccountingEvidence = new TradeFillAccountingEvidence(Fees: 0m, SlippageCost: 0m) { AccruedInterest = 500m },
            SettlementCurrency = "USD"
        };

        var ledger = TradeEconomics.FromLedgerPosting(posted);

        ledger.Multiplier.Should().Be(TradeEconomics.FaceValueFactor);
        ledger.Currency.Should().Be("USD");
        ledger.NetCash.Should().Be(-101_505m, "101,000 clean, 500 accrued and 5 commission");
        TradeEconomics.FromLedgerPosting(posted with { AccountingEvidence = null }).UnknownComponents
            .Should().Contain("accrued interest");

        // A paper journal fill quoting accrued interest does not say whether the paper book settled it dirty.
        var journal = TradeEconomics.FromJournalFill(new JournalRunFill("b1", "BOND1", OrderSide.Buy, 100_000m, 101m, 5m, 0m, 0m, At,
            ValueFactor: TradeEconomics.FaceValueFactor, AccruedInterestPer100: 0.5m));
        journal.AccruedInterest.Should().BeNull();
        journal.UnknownComponents.Should().Equal("accrued interest");
        journal.NetCash.Should().BeNull();
    }

    [Fact]
    public void Combine_OfFillsBookedAtDifferentScales_MarksTheMultiplierUnknown()
    {
        var first = TradeEconomics.FromJournalFill(new JournalRunFill("o1", "ES", OrderSide.Buy, 1m, 5_000m, 0m, 0m, 0m, At, ValueFactor: 50m));
        var second = TradeEconomics.FromJournalFill(new JournalRunFill("o1", "ES", OrderSide.Buy, 1m, 5_000m, 0m, 0m, 0m, At, ValueFactor: 1m));

        TradeEconomics.Combine([first, second]).MultiplierKnown.Should().BeFalse();
        TradeEconomics.Combine([first, first]).MultiplierKnown.Should().BeTrue();
    }

    [Fact]
    public void Combine_AveragesPricesAndKeepsAnyUnknownPartUnknown()
    {
        var first = TradeEconomics.FromJournalFill(new JournalRunFill("o1", "SPY", OrderSide.Buy, 4m, 100m, 1m, 0m, 0.4m, At));
        var second = TradeEconomics.FromJournalFill(new JournalRunFill("o1", "SPY", OrderSide.Buy, 6m, 101m, 1m, null, 0.6m, At.AddSeconds(5)));

        var order = TradeEconomics.Combine([first, second]);

        order.Quantity.Should().Be(10m);
        order.FillPrice.Should().Be(100.6m);
        order.ReferencePrice.Should().Be(100.6m);
        order.SlippageCost.Should().Be(1m);
        order.Commission.Should().Be(2m);
        order.Fees.Should().BeNull("one fill did not report its fees");
        order.At.Should().Be(At);
        FluentActions.Invoking(() => TradeEconomics.Combine([])).Should().Throw<ArgumentException>();
    }
}
