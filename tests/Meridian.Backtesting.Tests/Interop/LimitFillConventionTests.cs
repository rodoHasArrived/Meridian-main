using FluentAssertions;
using Meridian.Backtesting.Interop;
using Xunit;

namespace Meridian.Backtesting.Tests.Interop;

/// <summary>
/// Bar-level limit fill rules. The LEAN cases replay QuantConnect/Lean
/// <c>Tests/Common/Orders/Fills/EquityFillModelTests.LimitFill.cs</c> at commit 0ab297a8e6fe with the
/// same bars and limits, so the port is held to LEAN's own expectations.
/// </summary>
public sealed class LimitFillConventionTests
{
    private static ScenarioBar Bar(decimal open, decimal high, decimal low, decimal close)
        => new(new DateOnly(2018, 9, 24), new DateTimeOffset(2018, 9, 24, 13, 32, 0, TimeSpan.Zero), open, high, low, close, 12_345);

    private static (bool Filled, decimal Price) Lean(ScenarioOrderSide side, decimal limit, ScenarioBar bar)
        => (LeanEquityLimitFillRule.TryFill(side, limit, bar, out var price), price);

    // LEAN PerformsLimitFillBuy / PerformsLimitFillSell: a flat bar away from the limit does not fill;
    // a bar that trades through fills at the limit ("worst case scenario").
    [Fact]
    public void Lean_PerformsLimitFillBuy()
    {
        Lean(ScenarioOrderSide.Buy, 101.5m, Bar(102m, 102m, 102m, 102m)).Filled.Should().BeFalse();
        Lean(ScenarioOrderSide.Buy, 101.5m, Bar(102m, 103m, 101m, 102.3m)).Should().Be((true, 101.5m));
    }

    [Fact]
    public void Lean_PerformsLimitFillSell()
    {
        Lean(ScenarioOrderSide.Sell, 101.5m, Bar(101m, 101m, 101m, 101m)).Filled.Should().BeFalse();
        Lean(ScenarioOrderSide.Sell, 101.5m, Bar(101m, 103m, 101m, 102.3m)).Should().Be((true, 101.5m));
    }

    // LEAN LimitOrderFillsAtLimitPriceWithFavorableGap (issue #963).
    [Theory]
    [InlineData(ScenarioOrderSide.Buy, 290.50)]
    [InlineData(ScenarioOrderSide.Sell, 291.50)]
    public void Lean_LimitOrderFillsAtLimitPriceWhenTheOpenIsNotThroughTheLimit(ScenarioOrderSide side, decimal limit)
    {
        var bar = side == ScenarioOrderSide.Buy
            ? Bar(limit + 1, limit + 1, limit - 2, limit + 1)
            : Bar(limit - 1, limit + 2, limit - 1, limit - 1);

        Lean(side, limit, bar).Should().Be((true, limit));
    }

    // LEAN LimitOrderFillsAtOpenWithFavorableGap (issue #7052).
    [Theory]
    [InlineData(ScenarioOrderSide.Buy, 290.50)]
    [InlineData(ScenarioOrderSide.Sell, 291.50)]
    public void Lean_LimitOrderFillsAtOpenWithFavorableGap(ScenarioOrderSide side, decimal limit)
    {
        var sign = side == ScenarioOrderSide.Buy ? 1 : -1;
        var open = limit - sign;
        var bar = side == ScenarioOrderSide.Buy
            ? Bar(open, limit - 1, limit - 2, limit - 1)
            : Bar(open, limit + 2, limit + 1, limit + 1);

        var (filled, price) = Lean(side, limit, bar);

        filled.Should().BeTrue();
        price.Should().Be(open).And.NotBe(limit);
    }

    [Theory]
    [InlineData(ScenarioOrderSide.Buy)]
    [InlineData(ScenarioOrderSide.Sell)]
    public void Lean_ABareTouchDoesNotFill(ScenarioOrderSide side)
    {
        var bar = side == ScenarioOrderSide.Buy ? Bar(101m, 102m, 100m, 101m) : Bar(99m, 100m, 98m, 99m);

        Lean(side, 100m, bar).Filled.Should().BeFalse();
    }

    /// <summary>
    /// One buy limit at 100 against five bar shapes. Each row is the independently reasoned outcome
    /// for every convention: (filled, price) for LEAN trade-through, Meridian conservative, touch.
    /// </summary>
    public static IEnumerable<object[]> BuyShapes =>
    [
        // shape,                         O,     H,       L,      C,      LEAN,         conservative,  touch
        ["trades through", 101m, 102m, 99m, 101m, true, 100m, true, 100m, true, 100m],
        ["touch only", 101m, 102m, 100m, 101m, false, 0m, false, 0m, true, 100m],
        ["gaps through", 99m, 100.5m, 98m, 99.5m, true, 99m, true, 99m, true, 100m],
        ["opens at the limit", 100m, 101m, 100m, 100.5m, false, 0m, true, 100m, true, 100m],
        ["never reaches", 101m, 102m, 100.5m, 101m, false, 0m, false, 0m, false, 0m]
    ];

    [Theory]
    [MemberData(nameof(BuyShapes))]
    public void EachConvention_FillsTheBuyShapesAsReasoned(string shape, decimal open, decimal high, decimal low, decimal close,
        bool leanFilled, decimal leanPrice, bool conservativeFilled, decimal conservativePrice, bool touchFilled, decimal touchPrice)
    {
        var bar = Bar(open, high, low, close);

        Evaluate(LimitFillConventions.TradeThroughGapAtOpen, ScenarioOrderSide.Buy, 100m, bar).Should().Be((leanFilled, leanPrice), shape);
        Evaluate(LimitFillConventions.OpenAtOrThroughElseTradeThrough, ScenarioOrderSide.Buy, 100m, bar)
            .Should().Be((conservativeFilled, conservativePrice), shape);
        Evaluate(LimitFillConventions.TouchAtLimit, ScenarioOrderSide.Buy, 100m, bar).Should().Be((touchFilled, touchPrice), shape);
        // Resting NautilusTrader limits fill like touch-at-limit; the difference is only at submission.
        Evaluate(LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit, ScenarioOrderSide.Buy, 100m, bar)
            .Should().Be((touchFilled, touchPrice), shape);
    }

    [Theory]
    [MemberData(nameof(BuyShapes))]
    public void EachConvention_IsSymmetricForSells(string shape, decimal open, decimal high, decimal low, decimal close,
        bool leanFilled, decimal leanPrice, bool conservativeFilled, decimal conservativePrice, bool touchFilled, decimal touchPrice)
    {
        // Mirror the bar around 100: a sell limit at 100 sees the reflected price path.
        static decimal Mirror(decimal price) => 200m - price;
        var mirrored = Bar(Mirror(open), Mirror(low), Mirror(high), Mirror(close));
        static decimal MirrorFill(bool filled, decimal price) => filled ? Mirror(price) : 0m;

        Evaluate(LimitFillConventions.TradeThroughGapAtOpen, ScenarioOrderSide.Sell, 100m, mirrored)
            .Should().Be((leanFilled, MirrorFill(leanFilled, leanPrice)), shape);
        Evaluate(LimitFillConventions.OpenAtOrThroughElseTradeThrough, ScenarioOrderSide.Sell, 100m, mirrored)
            .Should().Be((conservativeFilled, MirrorFill(conservativeFilled, conservativePrice)), shape);
        Evaluate(LimitFillConventions.TouchAtLimit, ScenarioOrderSide.Sell, 100m, mirrored)
            .Should().Be((touchFilled, MirrorFill(touchFilled, touchPrice)), shape);
    }

    [Fact]
    public void NoConvention_EverFillsWorseThanTheLimit()
    {
        // Deterministic sweep over bar shapes on a 0.25 grid around a 100 limit.
        var prices = Enumerable.Range(0, 17).Select(i => 98m + i * 0.25m).ToArray();
        var checkedFills = 0;
        foreach (var open in prices)
            foreach (var close in prices)
                foreach (var low in prices.Where(p => p <= Math.Min(open, close)))
                    foreach (var high in prices.Where(p => p >= Math.Max(open, close)))
                    {
                        var bar = Bar(open, high, low, close);
                        foreach (var convention in LimitFillConventions.All)
                        {
                            foreach (var side in new[] { ScenarioOrderSide.Buy, ScenarioOrderSide.Sell })
                            {
                                if (!LimitFillConventions.TryFillWorkingOrder(convention, side, 100m, bar, out var price))
                                    continue;
                                checkedFills++;
                                LimitFillConventions.IsMarketable(side, 100m, price).Should().BeTrue($"{convention} {side} on {bar}");
                                // Trade-through conventions also only fill at prices the bar actually traded.
                                if (convention is LimitFillConventions.TradeThroughGapAtOpen or LimitFillConventions.OpenAtOrThroughElseTradeThrough)
                                    price.Should().BeInRange(low, high, $"{convention} {side} must fill at a price the bar traded");
                            }
                        }
                    }

        checkedFills.Should().BeGreaterThan(1_000);
    }

    [Theory]
    [InlineData(LimitFillConventions.TouchAtLimit)]
    [InlineData(LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit)]
    public void TouchConventions_FillAGappedBarAtTheLimit_APriceTheBarNeverTraded(string convention)
    {
        // Finding: the whole bar trades at 98, below a resting buy at 100. Meridian's optimistic mode
        // and NautilusTrader's L1 bar execution both fill at 100 — never worse than the limit, but at a
        // price no trade printed. The trade-through conventions fill at the 98 open instead.
        var gap = Bar(98m, 98m, 98m, 98m);

        Evaluate(convention, ScenarioOrderSide.Buy, 100m, gap).Should().Be((true, 100m));
        Evaluate(LimitFillConventions.TradeThroughGapAtOpen, ScenarioOrderSide.Buy, 100m, gap).Should().Be((true, 98m));
        Evaluate(LimitFillConventions.OpenAtOrThroughElseTradeThrough, ScenarioOrderSide.Buy, 100m, gap).Should().Be((true, 98m));
    }

    [Fact]
    public void OnlyTheNautilusConvention_FillsAMarketableLimitAtSubmission()
    {
        LimitFillConventions.All.Where(LimitFillConventions.FillsMarketableAtSubmission)
            .Should().Equal(LimitFillConventions.MarketableAtSubmissionElseTouchAtLimit);
    }

    [Fact]
    public void LeanPort_IsListedWithItsUpstreamPathCommitAndLicense()
    {
        var component = ExternalComponentCatalog.All.Single(c => c.Id == "quantconnect.lean.equity-limit-fill");

        component.UpstreamPath.Should().Be("Common/Orders/Fills/EquityFillModel.cs");
        component.UpstreamCommit.Should().Be(ExternalComponentCatalog.LeanFeeModels.UpstreamCommit, "both ports pin the same LEAN commit");
        component.License.Should().Be("Apache-2.0");
        component.Mechanism.Should().Be(ExternalIntegrationMechanism.SelectiveSourcePort);
        component.ModifiedByMeridian.Should().BeTrue();
    }

    [Fact]
    public void UnknownConvention_IsRefusedRatherThanDefaulted()
    {
        var act = () => LimitFillConventions.TryFillWorkingOrder("mid-of-bar", ScenarioOrderSide.Buy, 100m, Bar(101m, 102m, 99m, 101m), out _);

        act.Should().Throw<ArgumentOutOfRangeException>();
        LimitFillConventions.IsKnown("mid-of-bar").Should().BeFalse();
        LimitFillConventions.IsKnown(null).Should().BeFalse();
    }

    private static (bool, decimal) Evaluate(string convention, ScenarioOrderSide side, decimal limit, ScenarioBar bar)
        => (LimitFillConventions.TryFillWorkingOrder(convention, side, limit, bar, out var price), price);
}
