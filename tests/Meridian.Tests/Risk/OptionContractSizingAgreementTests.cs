using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Order admission sizing (Execution) and the pre-trade notional rule (Risk) both read an option
/// contract's multiplier through <see cref="OptionContractSizing"/>. These cases pin that the two
/// measure the same contract the same way, with notionals worked out by hand.
/// </summary>
public sealed class OptionContractSizingAgreementTests
{
    [Theory]
    [InlineData("100", 100, 1000)]
    [InlineData("10", 10, 100)]
    [InlineData("not-a-number", 100, 1000)]
    [InlineData(null, 100, 1000)]
    public void AdmissionSizingAndPreTradeNotional_MeasureTheSameContractWithTheSameMultiplier(
        string? declared, int expectedMultiplier, int expectedNotional)
    {
        // Two contracts limited at $5.00: notional is 2 x 5 x multiplier.
        var order = new OrderRequest
        {
            Symbol = "XYZ-OPTION",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 2m,
            LimitPrice = 5m,
            OptionContract = new OptionContractIdentity { UnderlyingSymbol = "XYZ", Multiplier = declared }
        };
        var snapshot = new PortfolioExposureSnapshot(
            GrossExposure: 0m,
            NetExposure: 0m,
            PortfolioValue: 1_000_000m,
            SymbolExposures: new Dictionary<string, SymbolExposure>(StringComparer.OrdinalIgnoreCase),
            AsOf: DateTimeOffset.UnixEpoch);

        Assert.Equal(expectedMultiplier, OrderRiskSizingPolicy.ResolveContractMultiplier(order));
        Assert.Equal(expectedNotional, OrderNotionalResolver.Resolve(order, snapshot));
    }

    [Fact]
    public void AdmissionSizing_TakesTheLargestLegMultiplier_WhilePreTradeNotionalSumsEachLegAtItsOwn()
    {
        // The two owners still answer different questions from the same per-contract reading:
        // admission sizes the package by its largest multiplier (max(100, 10) = 100); the notional
        // rule sums every leg at its own, 1 x 10 x 100 + 1 x 9 x 10 = 1,090.
        var order = new OrderRequest
        {
            Symbol = "SPREAD",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 1m,
            Legs =
            [
                new OrderLeg
                {
                    Symbol = "LEG-A", Side = OrderSide.Buy, RatioQuantity = 1m,
                    OptionContract = new OptionContractIdentity { Multiplier = "100" }
                },
                new OrderLeg
                {
                    Symbol = "LEG-B", Side = OrderSide.Sell, RatioQuantity = 1m,
                    OptionContract = new OptionContractIdentity { Multiplier = "10" }
                }
            ]
        };
        var snapshot = new PortfolioExposureSnapshot(
            GrossExposure: 0m,
            NetExposure: 0m,
            PortfolioValue: 1_000_000m,
            SymbolExposures: new Dictionary<string, SymbolExposure>(StringComparer.OrdinalIgnoreCase),
            AsOf: DateTimeOffset.UnixEpoch);
        decimal? LegPrice(string symbol, OrderSide side) => symbol == "LEG-A" ? 10m : 9m;

        Assert.Equal(100m, OrderRiskSizingPolicy.ResolveContractMultiplier(order));
        Assert.Equal(1_090m, OrderNotionalResolver.Resolve(order, snapshot, sideAwarePriceLookup: LegPrice));
    }
}
