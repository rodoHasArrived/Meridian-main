using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>Production pricing and rounding kernels with test-owned synthetic cash-flow adapters.</summary>
[Trait("Category", "Unit")]
public sealed class CrossAssetEvidenceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(-50)]
    public void P1_P2_P3_X09_SettlementOriginPreservesSignedSpread(int basisPoints)
    {
        var valuation = new BondWorkflowDiscountedFlow(100m, 1m, .931m);
        BondWorkflowDiscountedFlow[] settlement = [valuation with { DiscountFactor = valuation.DiscountFactor / .98m }];
        var target = 95m * (decimal)Math.Exp(-basisPoints / 10000d);
        Assert.True(BondWorkflowPricing.TrySolveSpread(settlement, target, out var spread, out var issue), issue);
        Assert.InRange(Math.Abs(spread - basisPoints / 10000m), 0m, .0000000001m);
        Assert.InRange(Math.Abs(BondWorkflowPricing.PresentValue(settlement, spread) - target), 0m, .0000001m);
        Assert.Equal(93.1m, BondWorkflowPricing.PresentValue([valuation]));
        Assert.Equal(95m, BondWorkflowPricing.PresentValue(settlement));
    }

    [Fact]
    public void P8_NoPositivePriceRootCannotReusePreviousSpread()
    {
        BondWorkflowDiscountedFlow[] flows = [new(100m, 1m, .95m)];
        Assert.True(BondWorkflowPricing.TrySolveSpread(flows, 95m, out var spread, out _));
        Assert.False(BondWorkflowPricing.TrySolveSpread(flows, -1m, out spread, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    private static (decimal Clean, decimal? Cash, decimal Basis) Consideration(decimal face, decimal price,
        decimal? accrued, decimal fee, bool buy, decimal opening = 0m, decimal held = 1m)
    {
        var clean = BondSettlementConsideration.Round(face * price / 100m, "USD");
        return (clean, clean + accrued + (buy ? fee : -fee),
            buy ? clean + fee : BondSettlementConsideration.Round(opening * face / held, "USD"));
    }

    [Fact]
    public void F4_F5_Wave5Lots_SeparateAccruedAndFees()
    {
        var slice = Consideration(25m, 1000m, 0m, 0m, false, 968m, 100m);
        Assert.Equal(242m, slice.Basis);
        Assert.Equal(726m, 968m - slice.Basis);
        Assert.Equal(8m, slice.Clean - slice.Basis);
        var opening = Consideration(1000m, 98m, 12m, 0m, true);
        Assert.Equal(992m, opening.Cash);
        Assert.Equal(980m, opening.Basis);
        var sale = Consideration(250m, 99m, 3m, 1m, false, 980m, 1000m);
        Assert.Equal(247.50m, sale.Clean);
        Assert.Equal(249.50m, sale.Cash);
        Assert.Equal(245m, sale.Basis);
        Assert.Equal(735m, 980m - sale.Basis);
        Assert.Equal(1.50m, sale.Clean - sale.Basis - 1m);
        var buy = Consideration(200m, 98m, 4m, 2m, true);
        Assert.Equal(196m, buy.Clean);
        Assert.Equal(198m, buy.Basis);
        Assert.Equal(202m, buy.Cash);
        Assert.Equal(47.50m, sale.Cash - buy.Cash);
        var unit = Consideration(1m, 100m, 0m, 0m, false, 100m, 3m).Basis;
        Assert.Equal(33.33m, unit);
        Assert.Equal(33.34m, 100m - 2m * unit);
    }

    [Fact]
    public void P4_X10_MissingAccruedCannotFundAPurchase()
    {
        Assert.Null(Consideration(100m, 98m, null, 0m, true).Cash);
        Assert.Equal(98m, Consideration(100m, 98m, 0m, 0m, true).Cash);
        Assert.Equal(99.25m, Consideration(100m, 98m, 1.25m, 0m, true).Cash);
        var order = Consideration(200m, 98m, 2.5m, 1m, true);
        Assert.Equal(197m, order.Basis);
        Assert.Equal(196m, order.Clean);
        Assert.Equal(-.5m, 199m - order.Cash);
    }

    [Fact]
    public void I6_J1_J2_J3_X07_TransferOnlyTheRecoveryFraction()
    {
        var senior = Math.Min(800m - 50m, 600m);
        var recovery = (800m - 50m - senior) / (200m + 100m);
        Assert.Equal(600m, senior);
        Assert.Equal(100m, 200m * recovery);
        Assert.Equal(50m, 100m * recovery);
        decimal? Value(decimal survival, decimal rate, decimal coupon, bool defaulted = false) => defaulted ? null :
            BondWorkflowPricing.PresentValue([new((100m + coupon) * survival, 1m, .95m),
                new(100m * (1m - survival) * rate, 1m, .95m)]);
        var probability = (decimal)Math.Exp(-(-Math.Log(.9)));
        Assert.Equal(95m, Value(1m, 0m, 0m));
        Assert.Equal(90.25m, Value(probability, recovery, 0m));
        Assert.Null(Value(probability, recovery, 0m, true));
        Assert.Equal(85.5m, Value(probability, 0m, 0m));
        Assert.Equal(89.3m, Value(probability, .4m, 0m));
        Assert.Equal(93.575m, Value(probability, .4m, 5m));
    }

    private static decimal[]? Entitlements(params decimal?[] prices)
    {
        var rows = new List<decimal>();
        decimal memory = 0m;
        foreach (var price in prices.Take(3))
        {
            if (price is null)
                return null;
            memory += 20m;
            var coupon = price >= 80m ? memory : 0m;
            memory -= coupon;
            var called = rows.Count < 2 && price >= 100m;
            var principal = called ? 1000m : rows.Count < 2 ? 0m : price >= 60m ? 1000m : price.Value * 10m;
            rows.Add(coupon + principal);
            if (called || rows.Count == 3)
                return rows.ToArray();
        }
        return null;
    }

    [Fact]
    public void T1_T2_T3_T4_T5_T8_X11_RevisedCallMovesEntitlementWithoutChangingCash()
    {
        decimal[] paid = [0m, 1040m];
        Assert.Equal(paid, Entitlements(75m, 105m, 120m));
        var revised = Entitlements(100m, 105m)!;
        Assert.Equal(new[] { 1020m }, revised);
        Assert.Equal(20m, paid.Sum() - revised.Sum());
        Assert.Equal(1040m, paid[1]);
        Assert.Equal(new[] { 20m, 20m, 1000m }, Entitlements(80m, 90m, 60m));
        Assert.Equal(new[] { 0m, 0m, 590m }, Entitlements(70m, 70m, 59m));
        Assert.Equal(new[] { 0m, 0m, 1060m }, Entitlements(70m, 70m, 80m));
        Assert.Null(Entitlements(null, 105m));
    }

    [Fact]
    public void S5_Wave5_OffsettingBucketRiskDoesNotProveImmunization()
    {
        var residual = new[] { 80m, 120m }.Select(a => AlmEconomics.FirstOrderSurplusChange(a, 100m, -1m)).ToArray();
        Assert.Equal(new[] { -20m, 20m }, residual);
        Assert.Equal(0m, residual.Sum());
        Assert.True(residual.Any(x => Math.Abs(x) > 10m));
        var asset = (1020m - 980m) / 2m;
        var liability = (1015m - 985m) / 2m;
        Assert.Equal(20m, asset);
        Assert.Equal(15m, liability);
        Assert.Equal(5m, AlmEconomics.FirstOrderSurplusChange(asset, liability, -1m));
    }
}
