using FluentAssertions;
using Meridian.Backtesting.Portfolio.BrokerFees;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Parity with the upstream LEAN fee-model tests at commit 0ab297a8 (Tests/Common/Orders/Fees):
/// each case below reproduces an upstream assertion through Meridian's explicit request.
/// </summary>
public sealed class LeanBrokerFeeScheduleTests
{
    private static BrokerFeeRequest Equity(decimal quantity, decimal price, string market = "usa", string currency = "USD")
        => new(FeeInstrumentClass.Equity, market, FeeOrderSide.Buy, quantity, price, currency);

    // InteractiveBrokersFeeModelTests.USAEquityMinimumFeeInUSD / USAEquityFeeInUSD /
    // USAEquityFeeIsCappedAtOnePercentOfTradeValue (conversion-rate variants are not applicable).
    [Theory]
    [InlineData(1, 100, 1)]
    [InlineData(1000, 100, 5)]
    [InlineData(10, 0.20, 0.02)]
    [InlineData(1000, 0.80, 5)]
    public void InteractiveBrokers_UsEquity_MatchesLeanFixedPricing(decimal quantity, decimal price, decimal expected)
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(Equity(quantity, price));

        outcome.IsSupported.Should().BeTrue();
        outcome.Amount.Should().Be(expected);
        outcome.Currency.Should().Be("USD");
    }

    [Fact]
    public void InteractiveBrokers_UsEquityMinimum_IsCappedAtOnePercentOfTradeValue_UnlikeAFlatMinimum()
    {
        // 10 shares at $0.20: $0.05 per-share fee is below the $1 minimum, but 1% of the $2 trade
        // is $0.02, which IBKR charges. Meridian's PerShareCommissionModel(min $1) would charge $1.
        var lean = new InteractiveBrokersFixedFeeSchedule().Quote(Equity(10, 0.20m)).Amount;
        var flat = new Meridian.Backtesting.Portfolio.PerShareCommissionModel(0.005m, 1m).Calculate("X", 10, 0.20m);

        lean.Should().Be(0.02m);
        flat.Should().Be(1m);
    }

    // InteractiveBrokersFeeModelTests.IndiaEquityFeeInINR
    [Theory]
    [InlineData(1, 0.20, 6)]
    [InlineData(1000, 100, 10)]
    public void InteractiveBrokers_IndiaEquity_ChargesInInr(decimal quantity, decimal price, decimal expected)
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(Equity(quantity, price, "india", "INR"));

        outcome.Amount.Should().Be(expected);
        outcome.Currency.Should().Be("INR");
    }

    [Fact]
    public void InteractiveBrokers_IndiaEquityQuotedInUsd_IsRefusedRatherThanCharged()
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(Equity(100, 10m, "india", "USD"));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull("a currency mismatch must not produce a fee in the wrong currency");
    }

    // InteractiveBrokersFeeModelTests.USAOptionFee (1000 contracts) and the bid/ask market cases (10 contracts).
    [Theory]
    [InlineData(1000, 0.01, 250)]
    [InlineData(1000, 0.2, 650)]
    [InlineData(1000, 0.07, 500)]
    [InlineData(10, 0.11, 6.5)]
    [InlineData(10, 0.09, 5)]
    [InlineData(10, 0.06, 5)]
    [InlineData(10, 0.04, 2.5)]
    public void InteractiveBrokers_UsOptions_UsePremiumTiers(decimal contracts, decimal premium, decimal expected)
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(
            new BrokerFeeRequest(FeeInstrumentClass.EquityOption, "usa", FeeOrderSide.Buy, contracts, premium, "USD", 100m));

        outcome.Amount.Should().Be(expected);
    }

    [Theory]
    [InlineData(0, 2.00)]
    [InlineData(1_500_000_000, 1.50)]
    [InlineData(6_000_000_000, 1.00)]
    public void InteractiveBrokers_Forex_AppliesVolumeTierMinimum(decimal monthlyVolume, decimal expectedMinimum)
    {
        var schedule = new InteractiveBrokersFixedFeeSchedule(monthlyForexTradeAmountInUsd: monthlyVolume);

        schedule.Quote(new BrokerFeeRequest(FeeInstrumentClass.Forex, "oanda", FeeOrderSide.Buy, 1000, 1.10m, "USD"))
            .Amount.Should().Be(expectedMinimum);
        // 10M notional at the first tier: 0.2 bp = $200, above the minimum.
        new InteractiveBrokersFixedFeeSchedule().Quote(
                new BrokerFeeRequest(FeeInstrumentClass.Forex, "oanda", FeeOrderSide.Buy, 10_000_000, 1m, "USD"))
            .Amount.Should().Be(200m);
    }

    [Theory]
    [InlineData(FeeInstrumentClass.Future)]
    [InlineData(FeeInstrumentClass.FutureOption)]
    [InlineData(FeeInstrumentClass.Cfd)]
    public void InteractiveBrokers_UnportedBranches_AreExplicitlyUnsupported(FeeInstrumentClass instrumentClass)
    {
        var outcome = new InteractiveBrokersFixedFeeSchedule().Quote(
            new BrokerFeeRequest(instrumentClass, "usa", FeeOrderSide.Buy, 1, 100m, "USD"));

        outcome.IsSupported.Should().BeFalse();
        outcome.Amount.Should().BeNull();
    }

    // WebullFeeModelTests index-option cases.
    [Theory]
    [InlineData("SPX", 0.50, 2, 2.14)]
    [InlineData("SPX", 1.50, 3, 3.48)]
    [InlineData("SPXW", 0.80, 1, 1.00)]
    [InlineData("SPXW", 2.00, 4, 4.36)]
    [InlineData("VIX", 0.05, 4, 2.40)]
    [InlineData("VIX", 0.50, 2, 1.50)]
    [InlineData("VIX", 1.50, 1, 0.90)]
    [InlineData("VIX", 3.00, 5, 4.75)]
    [InlineData("XSP", 1.00, 5, 2.50)]
    [InlineData("XSP", 1.00, 10, 5.70)]
    [InlineData("DJX", 2.00, 2, 1.36)]
    [InlineData("NDX", 10.00, 3, 3.00)]
    [InlineData("NDX", 50.00, 2, 2.50)]
    [InlineData("NDXP", 50.00, 2, 2.50)]
    public void Webull_IndexOptions_MatchLean(string underlying, decimal price, decimal quantity, decimal expected)
    {
        var outcome = new WebullFeeSchedule().Quote(new BrokerFeeRequest(
            FeeInstrumentClass.IndexOption, "usa", FeeOrderSide.Buy, quantity, price, "USD", 100m, Underlying: underlying));

        outcome.Amount.Should().Be(expected);
    }

    // AlpacaFeeModelTests: 2 BTC at $40,000; taker for market orders, maker for resting limits.
    [Theory]
    [InlineData(FeeOrderSide.Buy, false, 0.005, "BTC")]
    [InlineData(FeeOrderSide.Sell, false, 200, "USD")]
    [InlineData(FeeOrderSide.Buy, true, 0.003, "BTC")]
    [InlineData(FeeOrderSide.Sell, true, 120, "USD")]
    public void Alpaca_Crypto_ChargesBaseOnBuysAndQuoteOnSells(FeeOrderSide side, bool maker, decimal expected, string currency)
    {
        var outcome = new AlpacaFeeSchedule().Quote(new BrokerFeeRequest(
            FeeInstrumentClass.Crypto, "alpaca", side, 2m, 40_000m, "USD", IsMakerOrder: maker, BaseCurrency: "BTC"));

        outcome.Amount.Should().Be(expected);
        outcome.Currency.Should().Be(currency);
    }

    [Fact]
    public void Tastytrade_Options_ChargeToOpenOnly_AndRefuseWhenPositionEffectIsUnknown()
    {
        var schedule = new TastytradeFeeSchedule();
        BrokerFeeRequest Option(bool? opening) => new(FeeInstrumentClass.EquityOption, "usa", FeeOrderSide.Buy, 3, 1.2m, "USD", 100m, IsOpeningTrade: opening);

        schedule.Quote(Option(true)).Amount.Should().Be(3m);
        schedule.Quote(Option(false)).Amount.Should().Be(0m);
        schedule.Quote(Option(null)).IsSupported.Should().BeFalse();
    }

    [Fact]
    public void TradeStation_ResidencyChangesPerTradeCommission()
    {
        var request = new BrokerFeeRequest(FeeInstrumentClass.EquityOption, "usa", FeeOrderSide.Buy, 2, 1m, "USD", 100m);

        new TradeStationFeeSchedule(usResident: true).Quote(request).Amount.Should().Be(1.2m);
        new TradeStationFeeSchedule(usResident: false).Quote(request).Amount.Should().Be(6.2m);
    }

    [Fact]
    public void Catalog_SchedulesHaveUniqueIdsAndCarryLeanProvenance()
    {
        BrokerFeeScheduleCatalog.All.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        BrokerFeeScheduleCatalog.All.Should().OnlyContain(s =>
            s.Provenance.License == "Apache-2.0" && s.Provenance.ModifiedByMeridian && s.Provenance.UpstreamPath!.StartsWith("Common/Orders/Fees/"));
        BrokerFeeScheduleCatalog.Find("LEAN.INTERACTIVE-BROKERS.FIXED").Should().NotBeNull();
    }

    [Fact]
    public void CommissionModelAdapter_PricesNativeEngineOrdersWithIbkrRules()
    {
        var model = new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule());

        model.Calculate("SPY", 1000, 100m).Should().Be(5m);
        model.Calculate("PENNY", 10, 0.20m).Should().Be(0.02m);
        var india = new BrokerFeeScheduleCommissionModel(new InteractiveBrokersFixedFeeSchedule(), "india", "USD");
        india.Invoking(m => m.Calculate("INFY", 10, 100m)).Should().Throw<NotSupportedException>();
    }
}
