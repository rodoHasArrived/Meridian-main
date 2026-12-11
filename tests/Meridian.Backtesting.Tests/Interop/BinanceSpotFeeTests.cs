using Meridian.Backtesting.Portfolio.BrokerFees;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

public sealed class BinanceSpotFeeTests
{
    private static readonly IBrokerFeeSchedule Schedule = BrokerFeeScheduleCatalog.Find("lean.binance.spot-tier1")!;
    private static readonly BrokerFeeRequest Spot = new(FeeInstrumentClass.Crypto, "binance", FeeOrderSide.Buy,
        0.125m, 51200m, "USDT", BaseCurrency: "BTC");

    [Theory]
    [InlineData(FeeOrderSide.Buy, false, 0.000125, "BTC")]
    [InlineData(FeeOrderSide.Buy, true, 0.000125, "BTC")]
    [InlineData(FeeOrderSide.Sell, false, 6.4, "USDT")]
    [InlineData(FeeOrderSide.Sell, true, 6.4, "USDT")]
    public void ChargesTierOneRateInReceivedAsset(FeeOrderSide side, bool maker, decimal expected, string currency)
    {
        var quote = Schedule.Quote(Spot with { Side = side, IsMakerOrder = maker });
        Assert.Equal(expected, quote.Amount);
        Assert.Equal(currency, quote.Currency);
    }

    [Fact]
    public void RejectsAmbiguousEconomics()
    {
        foreach (var request in new[] { Spot with { BaseCurrency = null }, Spot with { BaseCurrency = "--maker" }, Spot with { BaseCurrency = "USDT " }, Spot with { BaseCurrency = "usdt" },
            Spot with { InstrumentClass = FeeInstrumentClass.Future }, Spot with { ContractMultiplier = 10 },
            Spot with { IsMultiLeg = true } })
        {
            var quote = Schedule.Quote(request);
            Assert.False(quote.IsSupported);
            Assert.Null(quote.Amount);
        }
    }
}
