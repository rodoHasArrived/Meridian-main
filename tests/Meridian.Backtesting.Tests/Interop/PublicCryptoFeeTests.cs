using Meridian.Backtesting.Portfolio.BrokerFees;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

public sealed class PublicCryptoFeeTests
{
    private static readonly IBrokerFeeSchedule Schedule = BrokerFeeScheduleCatalog.Find("lean.public.crypto")!;
    private static readonly BrokerFeeRequest Spot = new(FeeInstrumentClass.Crypto, "usa", FeeOrderSide.Buy, 0.25m, 100m, "USD", 4m);

    [Theory]
    [InlineData(10, 0.49)]
    [InlineData(10.01, 0.69)]
    [InlineData(25, 0.69)]
    [InlineData(25.01, 1.19)]
    [InlineData(50, 1.19)]
    [InlineData(50.01, 1.69)]
    [InlineData(100, 1.69)]
    [InlineData(100.01, 3.29)]
    [InlineData(250, 3.29)]
    [InlineData(250.01, 6.29)]
    [InlineData(500, 6.29)]
    [InlineData(500.01, 6.250125)]
    public void QuotesWholeOrderAtTierBoundary(decimal price, decimal expected)
    {
        var result = Schedule.Quote(Spot with { Price = price });
        Assert.Equal(expected, result.Amount);
        Assert.Equal("USD", result.Currency);
        Assert.Equal("lean-58c3d0e53eae", result.ScheduleVersion);
    }

    [Fact]
    public void IncompatibleInputsHaveNoFeeOrCurrency()
    {
        foreach (var request in new[] { Spot with { QuoteCurrency = "USDT" }, Spot with { Quantity = 0 },
            Spot with { ContractMultiplier = -1 }, Spot with { Price = decimal.MaxValue },
            Spot with { InstrumentClass = FeeInstrumentClass.Equity }, Spot with { IsMultiLeg = true } })
        {
            var result = Schedule.Quote(request);
            Assert.False(result.IsSupported);
            Assert.Null(result.Amount);
            Assert.Null(result.Currency);
        }
    }
}
