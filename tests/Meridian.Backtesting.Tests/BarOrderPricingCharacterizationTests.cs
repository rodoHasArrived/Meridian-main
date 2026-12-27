using FluentAssertions;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Pins how the two bar-based fill models decide whether a market, limit, stop-market or
/// stop-limit order executes on a bar and at which base price. Both models are documented to
/// follow the same rules; every case here runs through both.
///
/// Expected prices are worked by hand from the bar in each case, not computed by the code under
/// test. Unless a case says otherwise the bar is open 100, high 104, low 96, close 102, so the
/// open-to-close midpoint is (100 + 102) / 2 = 101. Slippage and impact are zero unless stated,
/// so the fill price is the base price itself.
/// </summary>
public sealed class BarOrderPricingCharacterizationTests
{
    private const FillConservatism Conservative = FillConservatism.Conservative;
    private const FillConservatism Optimistic = FillConservatism.Optimistic;

    /// <param name="Name">Case label shown on failure.</param>
    /// <param name="Price">Expected fill price, or null when the order must not fill on this bar.</param>
    /// <param name="TriggeredAfter">Expected <see cref="Order.IsTriggered"/> on the returned order.</param>
    /// <param name="WasTriggered">Expected "the stop triggered on this bar" flag.</param>
    public sealed record Case(
        string Name,
        OrderType Type,
        long Quantity,
        decimal? Limit,
        decimal? Stop,
        FillConservatism Conservatism,
        decimal? Price,
        bool TriggeredAfter,
        bool WasTriggered,
        bool AlreadyTriggered = false);

    private static readonly Case[] Cases =
    [
        // Market orders: open-to-close midpoint, both sides, both modes.
        new("market buy", OrderType.Market, 10, null, null, Conservative, 101m, true, true),
        new("market sell", OrderType.Market, -10, null, null, Conservative, 101m, true, true),
        new("market buy (optimistic)", OrderType.Market, 10, null, null, Optimistic, 101m, true, true),

        // Resting buy limits. Conservative: an open at or below the limit fills at the open;
        // otherwise the low must be strictly below the limit and the fill is at the limit.
        new("buy limit 98, traded through (low 96 < 98)", OrderType.Limit, 10, 98m, null, Conservative, 98m, true, true),
        new("buy limit 96, bare touch of the low", OrderType.Limit, 10, 96m, null, Conservative, null, true, true),
        new("buy limit 96, bare touch (optimistic fills at the limit)", OrderType.Limit, 10, 96m, null, Optimistic, 96m, true, true),
        new("buy limit 101, open 100 already inside the limit", OrderType.Limit, 10, 101m, null, Conservative, 100m, true, true),
        new("buy limit 101 (optimistic fills at the limit, not the open)", OrderType.Limit, 10, 101m, null, Optimistic, 101m, true, true),
        new("buy limit 100, open exactly at the limit", OrderType.Limit, 10, 100m, null, Conservative, 100m, true, true),
        new("buy limit 95, never reached", OrderType.Limit, 10, 95m, null, Conservative, null, true, true),
        new("buy limit 95, never reached (optimistic)", OrderType.Limit, 10, 95m, null, Optimistic, null, true, true),

        // Resting sell limits, mirrored.
        new("sell limit 103, traded through (high 104 > 103)", OrderType.Limit, -10, 103m, null, Conservative, 103m, true, true),
        new("sell limit 104, bare touch of the high", OrderType.Limit, -10, 104m, null, Conservative, null, true, true),
        new("sell limit 104, bare touch (optimistic)", OrderType.Limit, -10, 104m, null, Optimistic, 104m, true, true),
        new("sell limit 99, open 100 already inside the limit", OrderType.Limit, -10, 99m, null, Conservative, 100m, true, true),
        new("sell limit 99 (optimistic fills at the limit, not the open)", OrderType.Limit, -10, 99m, null, Optimistic, 99m, true, true),
        new("sell limit 105, never reached", OrderType.Limit, -10, 105m, null, Conservative, null, true, true),

        // Stop-market. A buy stop triggers when the high reaches it, a sell stop when the low
        // does. Conservative: on the trigger bar the base is the worse of stop and open.
        new("buy stop 103 triggers in the bar", OrderType.StopMarket, 10, null, 103m, Conservative, 103m, true, true),
        new("buy stop 104 triggers on a bare touch of the high", OrderType.StopMarket, 10, null, 104m, Conservative, 104m, true, true),
        new("buy stop 99, bar opened above it (gap fills at the open 100)", OrderType.StopMarket, 10, null, 99m, Conservative, 100m, true, true),
        new("buy stop 103 (optimistic fills at the midpoint)", OrderType.StopMarket, 10, null, 103m, Optimistic, 101m, true, true),
        new("buy stop 105, not reached", OrderType.StopMarket, 10, null, 105m, Conservative, null, false, false),
        new("sell stop 97 triggers in the bar", OrderType.StopMarket, -10, null, 97m, Conservative, 97m, true, true),
        new("sell stop 96 triggers on a bare touch of the low", OrderType.StopMarket, -10, null, 96m, Conservative, 96m, true, true),
        new("sell stop 101, bar opened below it (gap fills at the open 100)", OrderType.StopMarket, -10, null, 101m, Conservative, 100m, true, true),
        new("sell stop 97 (optimistic fills at the midpoint)", OrderType.StopMarket, -10, null, 97m, Optimistic, 101m, true, true),
        new("sell stop 95, not reached", OrderType.StopMarket, -10, null, 95m, Conservative, null, false, false),
        new("buy stop 103 triggered on an earlier bar fills at the midpoint", OrderType.StopMarket, 10, null, 103m, Conservative, 101m, true, false, AlreadyTriggered: true),
        new("buy stop 110 triggered on an earlier bar stays triggered", OrderType.StopMarket, 10, null, 110m, Conservative, 101m, true, false, AlreadyTriggered: true),

        // Stop-limit on the trigger bar. Conservative: trigger price is the worse of stop and
        // open; if the limit is marketable there, fill at the worst in-range price the limit
        // allows (buy: lower of limit and high; sell: higher of limit and low).
        new("buy stop 103 limit 103.5", OrderType.StopLimit, 10, 103.5m, 103m, Conservative, 103.5m, true, true),
        new("buy stop 103 limit 105 is capped at the high 104", OrderType.StopLimit, 10, 105m, 103m, Conservative, 104m, true, true),
        new("buy stop 103 limit 105 (optimistic fills at the limit, above the high)", OrderType.StopLimit, 10, 105m, 103m, Optimistic, 105m, true, true),
        new("buy stop 99 limit 99.5, bar opened beyond the limit: triggers, no fill", OrderType.StopLimit, 10, 99.5m, 99m, Conservative, null, true, true),
        new("buy stop 99 limit 99.5 (optimistic fills at the limit)", OrderType.StopLimit, 10, 99.5m, 99m, Optimistic, 99.5m, true, true),
        new("buy stop 105 limit 106, stop not reached", OrderType.StopLimit, 10, 106m, 105m, Conservative, null, false, false),
        new("sell stop 97 limit 96.5", OrderType.StopLimit, -10, 96.5m, 97m, Conservative, 96.5m, true, true),
        new("sell stop 97 limit 95 is floored at the low 96", OrderType.StopLimit, -10, 95m, 97m, Conservative, 96m, true, true),
        new("sell stop 101 limit 100.5, bar opened beyond the limit: triggers, no fill", OrderType.StopLimit, -10, 100.5m, 101m, Conservative, null, true, true),
        new("sell stop 95 limit 94, stop not reached", OrderType.StopLimit, -10, 94m, 95m, Conservative, null, false, false),

        // A stop-limit triggered on an earlier bar is an ordinary resting limit.
        new("triggered buy stop-limit, limit 98 traded through", OrderType.StopLimit, 10, 98m, 103m, Conservative, 98m, true, false, AlreadyTriggered: true),
        new("triggered buy stop-limit, limit 96 bare touch", OrderType.StopLimit, 10, 96m, 103m, Conservative, null, true, false, AlreadyTriggered: true),
        new("triggered sell stop-limit, limit 99 fills at the open", OrderType.StopLimit, -10, 99m, 97m, Conservative, 100m, true, false, AlreadyTriggered: true),
    ];

    public static TheoryData<string, int> AllCases()
    {
        var data = new TheoryData<string, int>();
        foreach (var model in new[] { "midpoint", "impact" })
        {
            for (var i = 0; i < Cases.Length; i++)
                data.Add(model, i);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllCases))]
    public void Order_ExecutesAtTheExpectedBasePrice(string model, int index)
    {
        var c = Cases[index];
        var order = new Order(
            Guid.NewGuid(), "SPY", c.Type, c.Quantity, c.Limit, c.Stop,
            new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero),
            IsTriggered: c.AlreadyTriggered);

        var result = Create(model, c.Conservatism).TryFill(order, Bar(100m, 104m, 96m, 102m));

        var because = $"case '{c.Name}' on the {model} model";
        if (c.Price is { } expected)
        {
            result.Fills.Should().ContainSingle(because).Which.FillPrice.Should().Be(expected, because);
            result.Fills[0].FilledQuantity.Should().Be(c.Quantity, because);
            result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled, because);
            result.RemoveOrder.Should().BeTrue(because);
        }
        else
        {
            result.Fills.Should().BeEmpty(because);
            result.UpdatedOrder.Status.Should().Be(OrderStatus.Pending, because);
            result.RemoveOrder.Should().BeFalse(because);
        }

        result.UpdatedOrder.IsTriggered.Should().Be(c.TriggeredAfter, because);
        result.WasTriggered.Should().Be(c.WasTriggered, because);
    }

    [Fact]
    public void BothModels_AgreeOnEveryCase()
    {
        foreach (var c in Cases)
        {
            var order = new Order(
                Guid.NewGuid(), "SPY", c.Type, c.Quantity, c.Limit, c.Stop,
                new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero),
                IsTriggered: c.AlreadyTriggered);
            var bar = Bar(100m, 104m, 96m, 102m);

            var midpoint = Create("midpoint", c.Conservatism).TryFill(order, bar);
            var impact = Create("impact", c.Conservatism).TryFill(order, bar);

            impact.Fills.Select(static f => (f.FilledQuantity, f.FillPrice))
                .Should().Equal(midpoint.Fills.Select(static f => (f.FilledQuantity, f.FillPrice)), c.Name);
            impact.UpdatedOrder.Should().Be(midpoint.UpdatedOrder, c.Name);
            impact.RemoveOrder.Should().Be(midpoint.RemoveOrder, c.Name);
            impact.WasTriggered.Should().Be(midpoint.WasTriggered, c.Name);
        }
    }

    // Fixed slippage of 10 bps moves a buy up and a sell down by price × 0.001.
    //   market buy:               101 × 1.001 = 101.101
    //   market sell:              101 × 0.999 = 100.899
    //   buy stop 103 (trigger):   103 × 1.001 = 103.103   (slippage is on the stop, not the midpoint)
    //   sell stop 97 (trigger):    97 × 0.999 =  96.903
    //   buy limit 98:              98            (limit fills take no slippage)
    [Theory]
    [InlineData("midpoint", OrderType.Market, 10, null, null, 101.101)]
    [InlineData("impact", OrderType.Market, 10, null, null, 101.101)]
    [InlineData("midpoint", OrderType.Market, -10, null, null, 100.899)]
    [InlineData("impact", OrderType.Market, -10, null, null, 100.899)]
    [InlineData("midpoint", OrderType.StopMarket, 10, null, 103.0, 103.103)]
    [InlineData("impact", OrderType.StopMarket, 10, null, 103.0, 103.103)]
    [InlineData("midpoint", OrderType.StopMarket, -10, null, 97.0, 96.903)]
    [InlineData("impact", OrderType.StopMarket, -10, null, 97.0, 96.903)]
    [InlineData("midpoint", OrderType.Limit, 10, 98.0, null, 98.0)]
    [InlineData("impact", OrderType.Limit, 10, 98.0, null, 98.0)]
    public void FixedSlippage_AppliesToMarketAndStopFills_NotLimitFills(
        string model, OrderType type, long quantity, double? limit, double? stop, double expectedPrice)
    {
        var order = new Order(
            Guid.NewGuid(), "SPY", type, quantity, (decimal?)limit, (decimal?)stop,
            new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero));

        var result = Create(model, Conservative, slippageBasisPoints: 10m).TryFill(order, Bar(100m, 104m, 96m, 102m));

        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be((decimal)expectedPrice);
    }

    // Spread-aware slippage exists only on the midpoint model: basis points are scaled by
    // 1 + (high − low) / reference × 50, and the reference is the price being slipped.
    // Bar: open 90, high 110, low 90, close 100.
    //   buy stop 100 triggers; reference is the stop (100), not the midpoint (95):
    //     10 bps × (1 + 20/100 × 50) = 110 bps → 100 × 1.011 = 101.1
    //   market buy at midpoint 95 on bar open 95, high 96.9, low 95, close 95:
    //     10 bps × (1 + 1.9/95 × 50) = 20 bps → 95 × 1.002 = 95.19
    [Fact]
    public void SpreadAwareSlippage_ScalesFromTheStopPrice_OnTheTriggerBar()
    {
        var model = new BarMidpointFillModel(new FixedCommissionModel(0m), slippageBasisPoints: 10m, spreadAware: true);
        var order = new Order(Guid.NewGuid(), "SPY", OrderType.StopMarket, 10, null, 100m, DateTimeOffset.UnixEpoch);

        var result = model.TryFill(order, Bar(90m, 110m, 90m, 100m));

        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(101.1m);
    }

    [Fact]
    public void SpreadAwareSlippage_ScalesFromTheMidpoint_ForAMarketOrder()
    {
        var model = new BarMidpointFillModel(new FixedCommissionModel(0m), slippageBasisPoints: 10m, spreadAware: true);
        var order = new Order(Guid.NewGuid(), "SPY", OrderType.Market, 10, null, null, DateTimeOffset.UnixEpoch);

        var result = model.TryFill(order, Bar(95m, 96.9m, 95m, 95m));

        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(95.19m);
    }

    private static IFillModel Create(string model, FillConservatism conservatism, decimal slippageBasisPoints = 0m) => model switch
    {
        "midpoint" => new BarMidpointFillModel(
            new FixedCommissionModel(0m), slippageBasisPoints: slippageBasisPoints, conservatism: conservatism),
        _ => new MarketImpactFillModel(
            new FixedCommissionModel(0m), impactCoefficient: 0m, slippageBasisPoints: slippageBasisPoints, conservatism: conservatism)
    };

    private static MarketEvent Bar(decimal open, decimal high, decimal low, decimal close) =>
        MarketEvent.HistoricalBar(
            new DateTimeOffset(2024, 1, 2, 21, 0, 0, TimeSpan.Zero),
            "SPY",
            new HistoricalBar("SPY", new DateOnly(2024, 1, 2), open, high, low, close, 1_000_000L, "test"),
            source: "TEST");
}
