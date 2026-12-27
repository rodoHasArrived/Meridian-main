using FluentAssertions;
using Meridian.Backtesting.Interop;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Bar-level stop rules. The LEAN cases replay QuantConnect/Lean
/// <c>Tests/Common/Orders/Fills/EquityFillModelTests.StopMarketFill.cs</c> and
/// <c>EquityFillModelTests.StopLimitFill.cs</c> at commit 0ab297a8e6fe with the same bars, stops and
/// limits, so the port is held to LEAN's own expectations.
/// </summary>
public sealed class StopFillConventionTests
{
    private static ScenarioBar Bar(decimal open, decimal high, decimal low, decimal close)
        => new(new DateOnly(2018, 9, 24), new DateTimeOffset(2018, 9, 24, 16, 0, 0, TimeSpan.Zero), open, high, low, close, 100);

    private static (bool, decimal) StopMarket(string convention, ScenarioOrderSide side, decimal stop, ScenarioBar bar)
        => (StopFillConventions.TryFillStopMarket(convention, side, stop, bar, out var price), price);

    // LEAN PerformsStopMarketFillBuy / PerformsStopMarketFillSell.
    [Fact]
    public void Lean_PerformsStopMarketFillBuy()
    {
        LeanEquityStopFillRule.TryFillStopMarket(ScenarioOrderSide.Buy, 101.5m, Bar(101m, 101m, 101m, 101m), out _).Should().BeFalse();
        LeanEquityStopFillRule.TryFillStopMarket(ScenarioOrderSide.Buy, 101.5m, Bar(101m, 102.5m, 101m, 102m), out var price).Should().BeTrue();
        price.Should().Be(101.5m);
    }

    [Fact]
    public void Lean_PerformsStopMarketFillSell()
    {
        LeanEquityStopFillRule.TryFillStopMarket(ScenarioOrderSide.Sell, 101.5m, Bar(102m, 102m, 102m, 102m), out _).Should().BeFalse();
        LeanEquityStopFillRule.TryFillStopMarket(ScenarioOrderSide.Sell, 101.5m, Bar(102m, 102.5m, 101m, 101.5m), out var price).Should().BeTrue();
        price.Should().Be(101.5m);
    }

    // LEAN StopMarketOrderFillsAtOpenWithUnfavourableGap.
    [Theory]
    [InlineData(ScenarioOrderSide.Buy, 290.50)]
    [InlineData(ScenarioOrderSide.Sell, 291.50)]
    public void Lean_StopMarketOrderFillsAtOpenWithUnfavourableGap(ScenarioOrderSide side, decimal stop)
    {
        var gap = side == ScenarioOrderSide.Buy
            ? Bar(stop + 1, stop + 2, stop + 1, stop + 1)
            : Bar(stop - 1, stop - 1, stop - 2, stop - 1);

        LeanEquityStopFillRule.TryFillStopMarket(side, stop, gap, out var price).Should().BeTrue();
        price.Should().Be(gap.Open);
    }

    // LEAN StopLimitDoesNotFillUsingTheTriggerBarRange: the bar trades through stop and limit but
    // closes on the wrong side of the limit, so the stop triggers and nothing fills.
    [Theory]
    [InlineData(ScenarioOrderSide.Buy, 100, 100.25)]
    [InlineData(ScenarioOrderSide.Sell, 100, 99.75)]
    public void Lean_StopLimitDoesNotFillUsingTheTriggerBarRange(ScenarioOrderSide side, decimal stop, decimal limit)
    {
        var trigger = side == ScenarioOrderSide.Buy ? Bar(99.5m, 101.5m, 99.5m, 101m) : Bar(100.5m, 100.5m, 98.5m, 99m);

        LeanEquityStopFillRule.TriggerStopLimit(side, stop, limit, trigger, out var filled, out _).Should().BeTrue("the stop triggers");
        filled.Should().BeFalse();
    }

    // LEAN StopLimitFillsAsLimitOrderOnBarsAfterTheTriggerBar: the same trigger bar, then the next bar
    // fills like a resting limit, at the limit or at a favourable-gap open.
    [Theory]
    [InlineData(ScenarioOrderSide.Buy, 100, 100.25, 100.6, 100.8, 99.8, 100.6, 100.25)]
    [InlineData(ScenarioOrderSide.Buy, 100, 100.25, 99.9, 100.8, 99.8, 100.6, 99.9)]
    [InlineData(ScenarioOrderSide.Sell, 100, 99.75, 99.4, 100.2, 99.2, 99.4, 99.75)]
    [InlineData(ScenarioOrderSide.Sell, 100, 99.75, 100.1, 100.2, 99.2, 99.4, 100.1)]
    public void Lean_StopLimitFillsAsLimitOrderOnBarsAfterTheTriggerBar(ScenarioOrderSide side, decimal stop, decimal limit,
        decimal open, decimal high, decimal low, decimal close, decimal expected)
    {
        var convention = StopFillConventions.StrictTriggerCloseInsideLimitThenTradeThrough;
        var trigger = side == ScenarioOrderSide.Buy ? Bar(99.5m, 101.5m, 99.5m, 101m) : Bar(100.5m, 100.5m, 98.5m, 99m);
        var triggered = false;

        StopFillConventions.TryFillStopLimit(convention, side, stop, limit, trigger, ref triggered, out _).Should().BeFalse();
        triggered.Should().BeTrue();
        StopFillConventions.TryFillStopLimit(convention, side, stop, limit, Bar(open, high, low, close), ref triggered, out var price)
            .Should().BeTrue();
        price.Should().Be(expected);
    }

    [Fact]
    public void StopMarketConventions_DifferOnlyInPrice_AndTheMidpointCanBeatTheStop()
    {
        // Bar 1 of the ladder touches a 101.20 buy stop. The touch rule pays the stop; the optimistic
        // midpoint pays (100.70 + 100.90) / 2 = 100.80, better than a stop order can execute live.
        var bar = Bar(100.70m, 101.20m, 99.80m, 100.90m);

        StopMarket(StopFillConventions.TouchAtStopGapAtOpen, ScenarioOrderSide.Buy, 101.20m, bar).Should().Be((true, 101.20m));
        StopMarket(StopFillConventions.TouchTriggerBarMidpoint, ScenarioOrderSide.Buy, 101.20m, bar).Should().Be((true, 100.80m));
    }

    [Fact]
    public void TouchAtStop_NeverFillsBetterThanTheStop_AndAlwaysInsideTheBar()
    {
        var prices = Enumerable.Range(0, 17).Select(i => 98m + i * 0.25m).ToArray();
        var checkedFills = 0;
        foreach (var bar in Bars(prices))
        {
            foreach (var side in new[] { ScenarioOrderSide.Buy, ScenarioOrderSide.Sell })
            {
                if (!StopFillConventions.TryFillStopMarket(StopFillConventions.TouchAtStopGapAtOpen, side, 100m, bar, out var price))
                    continue;
                checkedFills++;
                (side == ScenarioOrderSide.Buy ? price >= 100m : price <= 100m).Should().BeTrue($"{side} on {bar}");
                price.Should().BeInRange(bar.Low, bar.High);
            }
        }

        checkedFills.Should().BeGreaterThan(1_000);
    }

    [Fact]
    public void NoStopLimitConvention_EverFillsWorseThanItsLimit_OrOutsideTheBar()
    {
        var prices = Enumerable.Range(0, 13).Select(i => 98.5m + i * 0.25m).ToArray();
        var checkedFills = 0;
        // Each two-bar path: a first bar and a second bar, stop 100 and limit 100.25 for buys (99.75 for sells).
        var bars = Bars(prices).ToList();
        foreach (var convention in StopFillConventions.StopLimit)
            foreach (var side in new[] { ScenarioOrderSide.Buy, ScenarioOrderSide.Sell })
            {
                var limit = side == ScenarioOrderSide.Buy ? 100.25m : 99.75m;
                for (var i = 0; i < bars.Count; i += 7)
                    for (var j = 0; j < bars.Count; j += 11)
                    {
                        var triggered = false;
                        foreach (var bar in new[] { bars[i], bars[j] })
                        {
                            if (!StopFillConventions.TryFillStopLimit(convention, side, 100m, limit, bar, ref triggered, out var price))
                                continue;
                            checkedFills++;
                            LimitFillConventions.IsMarketable(side, limit, price).Should().BeTrue($"{convention} {side} on {bar}");
                            if (convention != StopFillConventions.TouchTriggerThenTouchAtLimit)
                                price.Should().BeInRange(bar.Low, bar.High, $"{convention} {side} must fill at a traded price");
                            break;
                        }
                    }
            }

        checkedFills.Should().BeGreaterThan(1_000);
    }

    [Fact]
    public void LeanStrictTrigger_IgnoresABareTouchOfTheStop_MeridianTouchTriggers()
    {
        // The ladder's bar 1 high is exactly the 101.20 stop.
        var touch = Bar(100.70m, 101.20m, 99.80m, 100.90m);
        var leanTriggered = false;
        var conservativeTriggered = false;

        StopFillConventions.TryFillStopLimit(StopFillConventions.StrictTriggerCloseInsideLimitThenTradeThrough, ScenarioOrderSide.Buy,
            101.20m, 101.40m, touch, ref leanTriggered, out _).Should().BeFalse();
        StopFillConventions.TryFillStopLimit(StopFillConventions.TouchTriggerWorstInLimitThenOpenOrTradeThrough, ScenarioOrderSide.Buy,
            101.20m, 101.40m, touch, ref conservativeTriggered, out var price).Should().BeTrue();

        leanTriggered.Should().BeFalse();
        price.Should().Be(101.20m, "min(limit 101.40, high 101.20)");
    }

    [Fact]
    public void MeridianConservative_TriggerBarThatOpensBeyondTheLimit_WaitsAndThenRestsAsALimit()
    {
        var triggered = false;
        var convention = StopFillConventions.TouchTriggerWorstInLimitThenOpenOrTradeThrough;

        // Opens at 102 above the 101.50 limit: triggered, no fill on this bar even though the low is 101.
        StopFillConventions.TryFillStopLimit(convention, ScenarioOrderSide.Buy, 101m, 101.50m, Bar(102m, 102.5m, 101m, 101.4m), ref triggered, out _)
            .Should().BeFalse();
        triggered.Should().BeTrue();
        // Next bar opens at the limit: the conservative resting-limit rule fills at the open.
        StopFillConventions.TryFillStopLimit(convention, ScenarioOrderSide.Buy, 101m, 101.50m, Bar(101.5m, 101.9m, 100.5m, 101m), ref triggered, out var price)
            .Should().BeTrue();
        price.Should().Be(101.50m);
    }

    [Fact]
    public void UnknownStopConventions_AreRefused()
    {
        var triggered = false;
        var bar = Bar(100m, 101m, 99m, 100m);

        ((Action)(() => StopFillConventions.TryFillStopMarket("mid", ScenarioOrderSide.Buy, 100m, bar, out _))).Should().Throw<ArgumentOutOfRangeException>();
        ((Action)(() => StopFillConventions.TryFillStopLimit("mid", ScenarioOrderSide.Buy, 100m, 100m, bar, ref triggered, out _)))
            .Should().Throw<ArgumentOutOfRangeException>();
        StopFillConventions.IsKnownStopMarket(StopFillConventions.TouchTriggerThenTouchAtLimit).Should().BeFalse("stop-limit names are not stop-market names");
    }

    [Fact]
    public void LeanStopPort_IsListedWithItsUpstreamPathCommitAndLicense()
    {
        var component = ExternalComponentCatalog.All.Single(c => c.Id == "quantconnect.lean.equity-stop-fill");

        component.UpstreamPath.Should().Be("Common/Orders/Fills/EquityFillModel.cs");
        component.UpstreamCommit.Should().Be(ExternalComponentCatalog.LeanFeeModels.UpstreamCommit);
        component.License.Should().Be("Apache-2.0");
        component.ModifiedByMeridian.Should().BeTrue();
    }

    private static IEnumerable<ScenarioBar> Bars(decimal[] prices)
    {
        foreach (var open in prices)
            foreach (var close in prices)
                foreach (var low in prices.Where(p => p <= Math.Min(open, close)))
                    foreach (var high in prices.Where(p => p >= Math.Max(open, close)))
                        yield return Bar(open, high, low, close);
    }
}
