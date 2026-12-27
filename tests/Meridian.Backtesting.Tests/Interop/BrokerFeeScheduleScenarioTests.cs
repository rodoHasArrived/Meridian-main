using FluentAssertions;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Scenario coverage for the LEAN-ported broker fee schedules (#4062) beyond the upstream parity
/// cases: the branches a trader hits when they switch broker, trade futures or index options, or
/// run the schedule inside the native engine where one order fills across several bars.
/// </summary>
public sealed class BrokerFeeScheduleScenarioTests
{
    private static readonly DateTimeOffset Session = new(2026, 3, 16, 14, 30, 0, TimeSpan.Zero);

    private static BrokerFeeRequest Request(
        FeeInstrumentClass instrumentClass,
        decimal quantity,
        decimal price,
        string market = "usa",
        string currency = "USD",
        FeeOrderSide side = FeeOrderSide.Buy,
        decimal multiplier = 1m,
        bool? opening = null,
        string? underlying = null,
        bool multiLeg = false,
        string? baseCurrency = null,
        bool maker = false)
        => new(instrumentClass, market, side, quantity, price, currency, multiplier, maker, opening, underlying, multiLeg, baseCurrency);

    // ---------------------------------------------------------------- Charles Schwab

    [Fact]
    public void Schwab_OptionsWriterPaysPerContract_StocksAndFutureOptionsAreFree()
    {
        // A covered-call writer sells 5 AAPL calls and buys 3 SPX puts as a hedge, then trims the stock.
        var schwab = new CharlesSchwabFeeSchedule();

        var calls = schwab.Quote(Request(FeeInstrumentClass.EquityOption, 5, 2.35m, side: FeeOrderSide.Sell, multiplier: 100m));
        var spxPuts = schwab.Quote(Request(FeeInstrumentClass.IndexOption, 3, 18.40m, multiplier: 100m, underlying: "SPX"));
        var stock = schwab.Quote(Request(FeeInstrumentClass.Equity, 500, 212.10m, side: FeeOrderSide.Sell));
        var futureOption = schwab.Quote(Request(FeeInstrumentClass.FutureOption, 2, 14.25m, multiplier: 50m));

        calls.Amount.Should().Be(3.25m, "5 equity-option contracts at $0.65");
        spxPuts.Amount.Should().Be(3.00m, "3 index-option contracts at $1.00");
        stock.Amount.Should().Be(0m);
        stock.IsSupported.Should().BeTrue("a commission-free stock trade is a priced zero, not a missing schedule");
        futureOption.Amount.Should().Be(0m);
        new[] { calls, spxPuts, stock, futureOption }.Should().OnlyContain(outcome => outcome.Currency == "USD");
    }

    [Theory]
    [InlineData(FeeInstrumentClass.Future)]
    [InlineData(FeeInstrumentClass.Forex)]
    [InlineData(FeeInstrumentClass.Crypto)]
    [InlineData(FeeInstrumentClass.Cfd)]
    public void Schwab_InstrumentsLeanDoesNotDescribe_AreRefusedNotPricedAtZero(FeeInstrumentClass instrumentClass)
    {
        var outcome = new CharlesSchwabFeeSchedule().Quote(Request(instrumentClass, 2, 5_000m));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull("an undescribed branch is not evidence that the broker charges nothing");
        outcome.Currency.Should().BeNull();
        outcome.UnsupportedReason.Should().Contain(instrumentClass.ToString());
    }

    // ---------------------------------------------------------------- TradeStation

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TradeStation_FuturesChargePerContractWithNoResidencyTicketFee(bool usResident)
    {
        // 4 ES contracts: $1.50 each; the non-resident $5 ticket applies to stocks and options only.
        var outcome = new TradeStationFeeSchedule(usResident).Quote(Request(FeeInstrumentClass.Future, 4, 5_210.25m, multiplier: 50m));

        outcome.Amount.Should().Be(6.00m);
        outcome.Currency.Should().Be("USD");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(10_000)]
    public void TradeStation_NonResidentPaysAFlatTicketOnStockOrdersOfAnySize(decimal shares)
    {
        var request = Request(FeeInstrumentClass.Equity, shares, 48.60m);

        new TradeStationFeeSchedule(usResident: true).Quote(request).Amount.Should().Be(0m);
        new TradeStationFeeSchedule(usResident: false).Quote(request).Amount.Should().Be(5.00m);
    }

    [Fact]
    public void TradeStation_NonResidentIndexOptionsAddTheTicketToThePerContractFee()
    {
        var outcome = new TradeStationFeeSchedule(usResident: false)
            .Quote(Request(FeeInstrumentClass.IndexOption, 2, 31.50m, multiplier: 100m, underlying: "SPX"));

        outcome.Amount.Should().Be(7.00m, "$5 ticket + 2 contracts at $1.00");
    }

    [Theory]
    [InlineData(FeeInstrumentClass.Forex)]
    [InlineData(FeeInstrumentClass.FutureOption)]
    [InlineData(FeeInstrumentClass.Crypto)]
    public void TradeStation_UndescribedInstruments_AreRefused(FeeInstrumentClass instrumentClass)
    {
        var outcome = new TradeStationFeeSchedule().Quote(Request(instrumentClass, 1, 100m));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull();
    }

    [Fact]
    public void TradeStation_ResidencyVariantsAreDistinctCatalogEntries()
    {
        BrokerFeeScheduleCatalog.Find("lean.tradestation.us-resident").Should().NotBeNull();
        BrokerFeeScheduleCatalog.Find("lean.tradestation.non-us-resident")!
            .Quote(Request(FeeInstrumentClass.Equity, 1, 10m)).Amount.Should().Be(5.00m);
    }

    // ---------------------------------------------------------------- Tastytrade

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void Tastytrade_FuturesChargeBothWays_WhateverThePositionEffect(bool? opening)
    {
        // Rolling 2 /ES contracts: the close and the open both pay $1.25 per contract, and futures
        // do not need a position effect to be priced.
        var outcome = new TastytradeFeeSchedule().Quote(Request(FeeInstrumentClass.Future, 2, 5_210.25m, multiplier: 50m, opening: opening));

        outcome.IsSupported.Should().BeTrue();
        outcome.Amount.Should().Be(2.50m);
    }

    [Fact]
    public void Tastytrade_FutureOptionsChargeToOpenAtTheirOwnRate_AndClosingIsFree()
    {
        var schedule = new TastytradeFeeSchedule();
        BrokerFeeRequest FutureOption(bool? opening) => Request(
            FeeInstrumentClass.FutureOption, 3, 22.75m, side: FeeOrderSide.Sell, multiplier: 50m, opening: opening);

        schedule.Quote(FutureOption(true)).Amount.Should().Be(7.50m, "3 contracts at $2.50 to open");
        schedule.Quote(FutureOption(false)).Amount.Should().Be(0m);
        schedule.Quote(FutureOption(null)).IsSupported.Should().BeFalse();
    }

    [Fact]
    public void Tastytrade_IndexOptionsUseTheEquityOptionOpenRate()
    {
        var outcome = new TastytradeFeeSchedule().Quote(Request(
            FeeInstrumentClass.IndexOption, 2, 41.10m, multiplier: 100m, opening: true, underlying: "SPX"));

        outcome.Amount.Should().Be(2.00m);
    }

    [Theory]
    [InlineData(FeeInstrumentClass.Forex)]
    [InlineData(FeeInstrumentClass.Crypto)]
    [InlineData(FeeInstrumentClass.Cfd)]
    public void Tastytrade_UndescribedInstruments_AreRefused(FeeInstrumentClass instrumentClass)
        => new TastytradeFeeSchedule().Quote(Request(instrumentClass, 1, 1.10m)).IsSupported.Should().BeFalse();

    // ---------------------------------------------------------------- Interactive Brokers

    [Theory]
    // At or under 10,000 contracts a month: $0.65 for premiums of $0.10 and above.
    [InlineData(10_000, 0.12, 6.50)]
    // Above 10,000: $0.50 for premiums of $0.05 and above, $0.25 below.
    [InlineData(10_001, 0.12, 5.00)]
    [InlineData(20_000, 0.07, 5.00)]
    [InlineData(20_000, 0.03, 2.50)]
    [InlineData(50_000, 0.05, 5.00)]
    // 50,001 to 100,000: $0.25 flat, whatever the premium.
    [InlineData(75_000, 2.00, 2.50)]
    [InlineData(100_000, 0.01, 2.50)]
    // Above 100,000: $0.15.
    [InlineData(200_000, 3.40, 1.50)]
    public void InteractiveBrokers_OptionsRateFollowsTheMonthlyContractTier(decimal monthlyContracts, decimal premium, decimal expected)
    {
        var schedule = new InteractiveBrokersFixedFeeSchedule(monthlyOptionsContracts: monthlyContracts);

        var outcome = schedule.Quote(Request(FeeInstrumentClass.EquityOption, 10, premium, multiplier: 100m));

        outcome.Amount.Should().Be(expected);
        outcome.Currency.Should().Be("USD");
    }

    [Fact]
    public void InteractiveBrokers_OptionsMinimumIsOneDollarPerOrderEvenAtTheLowestTier()
    {
        var highVolume = new InteractiveBrokersFixedFeeSchedule(monthlyOptionsContracts: 250_000m);

        highVolume.Quote(Request(FeeInstrumentClass.IndexOption, 1, 12.00m, multiplier: 100m, underlying: "SPX"))
            .Amount.Should().Be(1.00m, "one contract at $0.15 is lifted to the $1 order minimum");
        highVolume.Quote(Request(FeeInstrumentClass.IndexOption, 7, 12.00m, multiplier: 100m, underlying: "SPX"))
            .Amount.Should().Be(1.05m);
    }

    [Theory]
    [InlineData(1_000_000_000, 100_000_000, 2_000)]
    [InlineData(1_000_000_001, 100_000_000, 1_500)]
    [InlineData(3_000_000_000, 50_000_000, 500)]
    [InlineData(5_000_000_001, 50_000_000, 400)]
    public void InteractiveBrokers_ForexBasisPointRateFollowsTheMonthlyVolumeTier(
        decimal monthlyVolume, decimal notional, decimal expected)
    {
        // EUR/USD at 1.0000 so units equal USD notional: 0.20, 0.15, 0.10 and 0.08 bp.
        var schedule = new InteractiveBrokersFixedFeeSchedule(monthlyForexTradeAmountInUsd: monthlyVolume);

        schedule.Quote(Request(FeeInstrumentClass.Forex, notional, 1.0000m, market: "oanda")).Amount.Should().Be(expected);
    }

    [Fact]
    public void InteractiveBrokers_ForexQuotedOutsideUsd_IsRefusedRatherThanChargedAtAGuessedRate()
    {
        // EUR/GBP is quoted in GBP; the schedule has no GBP->USD rate to value the order.
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(Request(FeeInstrumentClass.Forex, 1_000_000, 0.8450m, market: "oanda", currency: "GBP"));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull();
        outcome.UnsupportedReason.Should().Contain("USD");
    }

    [Theory]
    [InlineData(FeeInstrumentClass.Equity, "hkfe", "HKD")]
    [InlineData(FeeInstrumentClass.EquityOption, "india", "INR")]
    [InlineData(FeeInstrumentClass.IndexOption, "eurex", "EUR")]
    public void InteractiveBrokers_MarketsWithoutAPortedTable_AreRefused(FeeInstrumentClass instrumentClass, string market, string currency)
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(Request(instrumentClass, 100, 25m, market, currency));

        outcome.IsSupported.Should().BeFalse();
        outcome.UnsupportedReason.Should().Contain(market);
    }

    [Fact]
    public void InteractiveBrokers_MarketKeyIsCaseInsensitive()
        => new InteractiveBrokersFixedFeeSchedule().Quote(Request(FeeInstrumentClass.Equity, 1000, 100m, market: "USA"))
            .Amount.Should().Be(5.00m);

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void InteractiveBrokers_NonPositiveQuantity_IsRefused(decimal quantity)
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(Request(FeeInstrumentClass.Equity, quantity, 100m));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull();
    }

    [Fact]
    public void InteractiveBrokers_LargeUsEquityOrderIsNotCappedWhenThePerShareFeeIsBelowOnePercent()
    {
        // 25,000 shares of a $40 stock: $125.00 per-share fee, far below 1% of $1,000,000.
        new InteractiveBrokersFixedFeeSchedule().Quote(Request(FeeInstrumentClass.Equity, 25_000, 40m))
            .Amount.Should().Be(125.00m);
    }

    // ---------------------------------------------------------------- Webull

    [Fact]
    public void Webull_IndexOptionOnAnUnlistedUnderlying_ChargesOnlyTheContractFee()
    {
        // RUT has no exchange-fee row in the LEAN table: only Webull's $0.50 per contract applies.
        var schedule = new WebullFeeSchedule();

        schedule.Quote(Request(FeeInstrumentClass.IndexOption, 4, 22.00m, multiplier: 100m, underlying: "RUT"))
            .Amount.Should().Be(2.00m);
        schedule.Quote(Request(FeeInstrumentClass.IndexOption, 4, 22.00m, multiplier: 100m, underlying: null))
            .Amount.Should().Be(2.00m);
    }

    [Fact]
    public void Webull_UnderlyingIsMatchedCaseInsensitively()
    {
        var lower = new WebullFeeSchedule().Quote(Request(FeeInstrumentClass.IndexOption, 2, 0.50m, multiplier: 100m, underlying: "spx"));

        lower.Amount.Should().Be(2.14m, "the same as SPX: 2 x ($0.57 exchange + $0.50)");
    }

    [Theory]
    [InlineData(false, 10.00, 2.00)]
    [InlineData(true, 10.00, 2.30)]
    [InlineData(true, 30.00, 2.80)]
    public void Webull_NdxComboOrdersPayTheHigherMultiLegExchangeFee(bool multiLeg, decimal price, decimal expected)
    {
        var outcome = new WebullFeeSchedule().Quote(Request(
            FeeInstrumentClass.IndexOption, 2, price, multiplier: 100m, underlying: "NDX", multiLeg: multiLeg));

        outcome.Amount.Should().Be(expected);
    }

    [Fact]
    public void Webull_XspExchangeFeeStartsAtTenContracts()
    {
        var schedule = new WebullFeeSchedule();

        schedule.Quote(Request(FeeInstrumentClass.IndexOption, 9, 1.00m, multiplier: 100m, underlying: "XSP")).Amount.Should().Be(4.50m);
        schedule.Quote(Request(FeeInstrumentClass.IndexOption, 10, 1.00m, multiplier: 100m, underlying: "XSP")).Amount.Should().Be(5.70m);
    }

    [Theory]
    [InlineData(FeeInstrumentClass.Future)]
    [InlineData(FeeInstrumentClass.FutureOption)]
    [InlineData(FeeInstrumentClass.Crypto)]
    public void Webull_UndescribedInstruments_AreRefused(FeeInstrumentClass instrumentClass)
        => new WebullFeeSchedule().Quote(Request(instrumentClass, 1, 100m)).IsSupported.Should().BeFalse();

    // ---------------------------------------------------------------- Alpaca

    [Fact]
    public void Alpaca_CryptoBuyWithoutABaseCurrency_IsRefusedBecauseTheFeeIsTakenInTheBaseAsset()
    {
        var outcome = new AlpacaFeeSchedule().Quote(Request(FeeInstrumentClass.Crypto, 0.5m, 64_000m, market: "alpaca"));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull();
    }

    [Fact]
    public void Alpaca_CryptoFeeCurrenciesAreNormalisedToUpperCaseCodes()
    {
        var schedule = new AlpacaFeeSchedule();

        var buy = schedule.Quote(Request(FeeInstrumentClass.Crypto, 10m, 3_200m, market: "alpaca", currency: "usd", baseCurrency: "eth"));
        var sell = schedule.Quote(Request(FeeInstrumentClass.Crypto, 10m, 3_200m, market: "alpaca", currency: "usd", side: FeeOrderSide.Sell));

        buy.Amount.Should().Be(0.025m, "10 ETH x 0.25% taker, deducted from the ETH bought");
        buy.Currency.Should().Be("ETH");
        sell.Amount.Should().Be(80m, "$32,000 proceeds x 0.25% taker");
        sell.Currency.Should().Be("USD");
    }

    [Fact]
    public void Alpaca_StocksAreCommissionFree()
        => new AlpacaFeeSchedule().Quote(Request(FeeInstrumentClass.Equity, 10_000, 412.50m, side: FeeOrderSide.Sell))
            .Should().BeEquivalentTo(new { Amount = 0m, Currency = "USD", IsSupported = true });

    // ---------------------------------------------------------------- Provenance

    [Fact]
    public void EveryCatalogOutcome_CarriesTheScheduleIdentityAndPinnedLeanVersion()
    {
        foreach (var schedule in BrokerFeeScheduleCatalog.All)
        {
            var priced = schedule.Quote(Request(FeeInstrumentClass.Equity, 100, 50m));
            var refused = schedule.Quote(Request(FeeInstrumentClass.Cfd, 100, 50m));

            priced.ScheduleId.Should().Be(schedule.Id);
            priced.ScheduleVersion.Should().Be("lean-" + schedule.Provenance.UpstreamCommit![..12]);
            refused.ScheduleId.Should().Be(schedule.Id);
            refused.ScheduleVersion.Should().Be(schedule.Version);
        }
    }

    // ---------------------------------------------------------------- Native engine adapter

    [Fact]
    public void Adapter_IbkrOrderFilledAcrossThreeBarsPaysTheFeeOfOneOrder_NotThreeMinimums()
    {
        // 1,000 SPY bought over three bars (400 @ 500.00, 400 @ 501.00, 200 @ 502.00).
        // One IBKR order: 1,000 x $0.005 = $5.00. Three separately priced executions would cost $2 + $2 + $1
        // only by coincidence; the increments must sum to the whole-order fee.
        var fills = FillAcrossBars(new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule()),
            "SPY", 1_000, volumePerBar: 400, 500.00m, 501.00m, 502.00m);

        fills.Select(fill => fill.FilledQuantity).Should().Equal(400, 400, 200);
        fills.Select(fill => fill.Commission).Should().Equal(2.00m, 2.00m, 1.00m);
        fills.Sum(fill => fill.Commission).Should().Be(5.00m);
    }

    [Fact]
    public void Adapter_IbkrSmallOrderPaysOneDollarMinimumOnce()
    {
        // 100 shares of a $50 stock in two fills of 50: $0.50 per-share fee lifted to $1 once.
        var fills = FillAcrossBars(new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule()),
            "XYZ", 100, volumePerBar: 50, 50m, 50m);

        fills.Select(fill => fill.Commission).Should().Equal(1.00m, 0m);
    }

    [Fact]
    public void Adapter_IbkrPennyStockCapIsOnePercentOfTheWholeOrderAtActualFillPrices()
    {
        // 100 shares filled 40 @ $0.20, 40 @ $0.30, 20 @ $0.25 = $25.00 notional.
        // Per-share $0.50 is below the $1 minimum, and 1% of $25 is $0.25, which IBKR charges.
        var fills = FillAcrossBars(new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule()),
            "PNNY", 100, volumePerBar: 40, 0.20m, 0.30m, 0.25m);

        fills.Sum(fill => fill.FilledQuantity * fill.FillPrice).Should().Be(25.00m);
        fills.Select(fill => fill.Commission).Should().Equal(0.08m, 0.12m, 0.05m);
        fills.Sum(fill => fill.Commission).Should().Be(0.25m);
    }

    [Fact]
    public void Adapter_SellOrderIsChargedTheSameAsTheBuy()
    {
        var model = new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule());

        var fills = FillAcrossBars(model, "SPY", -1_000, volumePerBar: 400, 502.00m, 501.00m, 500.00m);

        fills.Sum(fill => fill.FilledQuantity).Should().Be(-1_000);
        fills.Sum(fill => fill.Commission).Should().Be(5.00m);
        model.Calculate("SPY", -1_000, 500m).Should().Be(model.Calculate("SPY", 1_000, 500m));
    }

    [Fact]
    public void Adapter_NonResidentTradeStationTicketIsChargedOncePerOrderAcrossPartialFills()
    {
        var fills = FillAcrossBars(new BrokerFeeScheduleCommissionModel(new TradeStationFeeSchedule(usResident: false)),
            "MSFT", 100, volumePerBar: 40, 410.00m, 410.50m, 411.00m);

        fills.Select(fill => fill.Commission).Should().Equal(5.00m, 0m, 0m);
    }

    [Fact]
    public void Adapter_CommissionFreeBrokerChargesNothingAcrossPartialFills()
    {
        var fills = FillAcrossBars(new BrokerFeeScheduleCommissionModel(new AlpacaFeeSchedule()),
            "AAPL", 100, volumePerBar: 40, 212.00m, 212.10m, 212.20m);

        fills.Should().HaveCount(3).And.OnlyContain(fill => fill.Commission == 0m);
    }

    [Fact]
    public void Adapter_ZeroQuantityIsFreeWithoutAskingTheSchedule()
    {
        // A schedule that would refuse every order for this market still prices a zero quantity at zero.
        var model = new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule(), market: "hkfe", accountCurrency: "HKD");

        model.Calculate("0700.HK", 0, 380m).Should().Be(0m);
        model.Invoking(m => m.Calculate("0700.HK", 100, 380m)).Should().Throw<NotSupportedException>()
            .WithMessage("*0700.HK*hkfe*");
    }

    [Fact]
    public void Adapter_RefusesAFeeChargedInACurrencyOtherThanTheAccountCurrency()
    {
        // A EUR-denominated backtest account cannot book Schwab's USD-priced fee without a conversion.
        var model = new BrokerFeeScheduleCommissionModel(new CharlesSchwabFeeSchedule(), market: "usa", accountCurrency: "EUR");

        model.Invoking(m => m.Calculate("SAP", 100, 180m)).Should().Throw<NotSupportedException>()
            .WithMessage("*USD*EUR*");
    }

    [Fact]
    public void Adapter_RejectsANullSchedule()
        => FluentActions.Invoking(() => new BrokerFeeScheduleCommissionModel(null!))
            .Should().Throw<ArgumentNullException>();

    private static IReadOnlyList<FillEvent> FillAcrossBars(
        ICommissionModel commission, string symbol, long quantity, long volumePerBar, params decimal[] prices)
    {
        var model = new BarMidpointFillModel(commission, slippageBasisPoints: 0m, maxParticipationRate: 1m);
        var order = new Order(Guid.NewGuid(), symbol, OrderType.Market, quantity, null, null, Session, AllowPartialFills: true);
        var fills = new List<FillEvent>();
        for (var i = 0; i < prices.Length; i++)
        {
            var at = Session.AddMinutes(i);
            var bar = MarketEvent.HistoricalBar(at, symbol,
                new HistoricalBar(symbol, DateOnly.FromDateTime(at.UtcDateTime), prices[i], prices[i], prices[i], prices[i], volumePerBar, "TEST"),
                source: "TEST");
            var result = model.TryFill(order, bar);
            fills.AddRange(result.Fills);
            order = result.UpdatedOrder;
        }

        order.Status.Should().Be(OrderStatus.Filled, "the scenario sizes each bar so the order completes");
        order.CommissionCharged.Should().Be(fills.Sum(fill => fill.Commission));
        return fills;
    }
}
