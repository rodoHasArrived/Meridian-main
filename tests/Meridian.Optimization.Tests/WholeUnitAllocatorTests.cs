using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.Optimization.Tests;

/// <summary>
/// Whole-unit allocation. Inputs are synthetic. Optima come from hand arithmetic or exhaustive enumeration written
/// here, never from the allocator's own figures.
/// </summary>
public sealed class WholeUnitAllocatorTests
{
    private static readonly WholeUnitAllocator Allocator = new(OptimizationEngine.CreateDefault());

    private static WholeUnitAsset Asset(string id, decimal weight, decimal price) => new(id, "USD", weight, price);
    private static WholeUnitAllocationRequest Request(decimal cash, params WholeUnitAsset[] assets) => new("USD", cash, assets) { AcceptUncheckedPrices = true };
    private static decimal[] Quantities(WholeUnitPlan plan) => [.. plan.Lines.Select(static l => l.FinalQuantity)];
    private static WholeUnitPlan Solved(WholeUnitAllocationResult result)
    {
        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        return result.Plan!;
    }

    [Fact]
    public void HandCheckedAllocation_BeatsRoundingAndGreedy()
    {
        // 1,000 split 50/50 between prices 300 and 240. Values off target (A, B, leftover cash):
        //   A1 B2: 200 + 20 + 220 = 440    A2 B1: 100 + 260 + 160 = 520    A1 B1: 200 + 260 + 460 = 920
        //   A0 B4: 500 + 460 + 40 = 1000   A2 B0, A3 B0, A0 B2 and A0 B3 are worse than 440.
        var result = Allocator.Allocate(Request(1000m, Asset("A", 0.5m, 300m), Asset("B", 0.5m, 240m)));

        var plan = Solved(result);
        Quantities(plan).Should().Equal(1m, 2m);
        plan.PurchaseCash.Should().Be(780m);
        plan.EndingCash.Should().Be(220m);
        plan.TrackingCost.Should().Be(440m);
        result.Optimization.Solver!.Name.Should().Be("HiGHS");
        result.ModelVersion.Should().Be("whole-unit-allocation-v1");

        // With 80 / 20 at 300 and 90: rounding down buys A2 B2 (deviation 200 + 20 + 220 = 440). Greedy adds B, then B again
        // (A2 B4: 200 + 160 + 40 = 400). Buying A3 B1 leaves 10 in cash: 100 + 110 + 10 = 220.
        var improved = Allocator.Allocate(Request(1000m, Asset("A", 0.8m, 300m), Asset("B", 0.2m, 90m)));
        Quantities(Solved(improved)).Should().Equal(3m, 1m);
        improved.Plan!.TrackingCost.Should().Be(220m);
        improved.Comparison.Single(static m => m.Method == WholeUnitAllocator.RoundDownMethod).TrackingCost.Should().Be(440m);
        improved.Comparison.Single(static m => m.Method == WholeUnitAllocator.GreedyMethod).TrackingCost.Should().BeGreaterThan(220m);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void SeededSmallProblems_MatchExhaustiveEnumeration(int seed, bool shorts)
    {
        var random = new Random(20261222 + seed);
        var (infeasible, traded) = (0, 0);
        for (var i = 0; i < 250; i++)
        {
            bool Chance(int oneIn) => random.Next(oneIn) == 0;
            var weights = new[] { random.Next(5, 40) / 100m, random.Next(5, 35) / 100m, shorts ? random.Next(-30, 0) / 100m : random.Next(0, 25) / 100m };
            var dated = Chance(2);
            var assets = weights.Select((w, k) =>
            {
                var price = random.Next(3_000, 30_000) / 100m;
                var taxed = w >= 0m && Chance(3);
                return Asset($"S{k}", w, price) with
                {
                    FeePerUnit = random.Next(0, 50) / 100m,
                    FeeRate = random.Next(0, 30) / 10_000m,
                    MinimumFee = Chance(2) ? random.Next(0, 800) / 100m : 0m,
                    FeePerOrder = Chance(3) ? random.Next(0, 1500) / 100m : 0m,
                    Bid = Chance(2) ? decimal.Round(price * 0.99m, 2) : null,
                    Ask = Chance(2) ? decimal.Round(price * 1.01m, 2) : null,
                    AccruedInterestPerUnit = Chance(3) ? random.Next(0, 300) / 100m : 0m,
                    PurchaseTaxRate = Chance(3) ? 0.005m : 0m,
                    GainTaxRate = taxed ? 0.25m : 0m,
                    CostPrice = taxed ? decimal.Round(price * random.Next(50, 130) / 100m, 2) : null,
                    Multiplier = k == 2 ? 2m : 1m,
                    QuantityIncrement = Chance(4) ? 2m : 1m,
                    CurrentQuantity = shorts && k == 2 ? random.Next(-2, 2) : random.Next(0, 4),
                    MinQuantity = Chance(6) ? 1m : null,
                    MaxQuantity = Chance(4) ? 5m : null,
                    SettlesOn = dated ? new DateOnly(2026, 12, 23).AddDays(random.Next(0, 3)) : null,
                };
            }).ToArray();
            var request = Request(random.Next(30_000, 120_000) / 100m, assets) with
            {
                MinimumCash = Chance(4) ? random.Next(200, 1500) : random.Next(0, 80),
                AllowSales = shorts || Chance(2),
                AllowShortPositions = shorts,
                ShortMarginRate = shorts ? 1.5m : null,
                MaximumGrossExposure = shorts ? random.Next(60, 160) / 100m : null,
            };
            request = request with { SaleProceedsFundPurchases = request.AllowSales && Chance(2) };

            // Shorts can outweigh everything held. A worthless portfolio has no weights to allocate and is refused, not infeasible.
            if (request.AvailableCash + assets.Sum(static a => a.CurrentQuantity * (a.Price * a.Multiplier + a.AccruedInterestPerUnit)) <= 0m)
                continue;
            var best = Enumerate(request);
            var result = Allocator.Allocate(request);
            var why = $"case {seed}/{i}: {string.Join("; ", result.Diagnostics)}";
            if (best is null)
            {
                infeasible++;
                result.Status.Should().Be(OptimizationStatus.Infeasible, why);
                continue;
            }
            result.Status.Should().Be(OptimizationStatus.Optimal, why);
            result.Plan!.TrackingCost.Should().BeApproximately(best.Value, 0.0001m, why);
            result.Plan.Breaches.Should().BeEmpty();
            traded += result.Plan.Lines.Count(static l => l.TradeQuantity != 0m);
        }
        infeasible.Should().BeGreaterThan(0, "the sweep must reach infeasible requests too");
        traded.Should().BeGreaterThan(100);
    }

    /// <summary>Brute force over final quantities, with the financial rules restated from the contract.</summary>
    private static decimal? Enumerate(WholeUnitAllocationRequest r)
    {
        var a = r.Assets;
        decimal Unit(int k) => a[k].Price * a[k].Multiplier + a[k].AccruedInterestPerUnit;
        var value = r.AvailableCash + Enumerable.Range(0, 3).Sum(k => a[k].CurrentQuantity * Unit(k));
        var cashTarget = value * (1m - a.Sum(static x => x.TargetWeight));
        var budget = Math.Max(0m, r.AvailableCash - r.MinimumCash);
        var options = Enumerable.Range(0, 3).Select(k =>
        {
            var x = a[k];
            var list = new List<(decimal Off, decimal Cost, decimal Out, decimal In, decimal Change, decimal Value)>();
            var top = (int)Math.Max(x.CurrentQuantity, decimal.Ceiling(value / Unit(k))) + 1;
            var bottom = r.AllowShortPositions && x.GainTaxRate == 0m ? -(int)decimal.Ceiling(2m * value / Unit(k)) : 0;
            for (var q = bottom; q <= top; q++)
            {
                if ((q - x.CurrentQuantity) % x.QuantityIncrement != 0m)
                    continue;
                if (q < x.MinQuantity || q > x.MaxQuantity || (q < x.CurrentQuantity && !r.AllowSales))
                    continue;
                var (units, buying) = (Math.Abs(q - x.CurrentQuantity), q > x.CurrentQuantity);
                var quote = (buying ? x.Ask : x.Bid) ?? x.Price;
                var gross = units * quote * x.Multiplier;
                var fee = units == 0m ? 0m : Math.Max(x.MinimumFee, units * x.FeePerUnit + gross * x.FeeRate) + x.FeePerOrder;
                var tax = buying ? gross * x.PurchaseTaxRate : units * Math.Max(0m, (quote - (x.CostPrice ?? 0m)) * x.Multiplier) * x.GainTaxRate;
                var interest = units * x.AccruedInterestPerUnit;
                list.Add((Math.Abs(q * Unit(k) - x.TargetWeight * value), fee + tax + Math.Abs(gross - units * x.Price * x.Multiplier),
                    buying ? gross + interest + fee + tax : 0m, buying || units == 0m ? 0m : gross + interest - fee - tax,
                    (q - x.CurrentQuantity) * Unit(k), q * Unit(k)));
            }
            return list;
        }).ToArray();

        decimal? best = null;
        foreach (var x in options[0])
            foreach (var y in options[1])
                foreach (var z in options[2])
                {
                    var score = x.Off + y.Off + z.Off + x.Cost + y.Cost + z.Cost + Math.Abs(r.AvailableCash - x.Change - y.Change - z.Change - cashTarget);
                    if (best is not null && score >= best)
                        continue;
                    var paid = x.Out + y.Out + z.Out;
                    var shorted = -(Math.Min(0m, x.Value) + Math.Min(0m, y.Value) + Math.Min(0m, z.Value));
                    if (r.AvailableCash - paid + x.In + y.In + z.In < r.MinimumCash + shorted * (r.ShortMarginRate ?? 0m)
                        || (!r.SaleProceedsFundPurchases && paid > budget)
                        || Math.Abs(x.Value) + Math.Abs(y.Value) + Math.Abs(z.Value) > (r.MaximumGrossExposure ?? 1000m) * value)
                        continue;
                    if (a[0].SettlesOn is not null && !EverySettlementDateHolds(r, [(x.Out - x.In, x.Value), (y.Out - y.In, y.Value), (z.Out - z.In, z.Value)], Unit))
                        continue;
                    best = score;
                }
        return best;
    }

    /// <summary>Walks the calendar: each day, cash less the reserve and margin on that day's shorts must be nonnegative, or no worse than at the start.</summary>
    private static bool EverySettlementDateHolds(WholeUnitAllocationRequest r, (decimal Net, decimal After)[] trades, Func<int, decimal> unit)
    {
        var cash = r.AvailableCash;
        var positions = r.Assets.Select((asset, k) => asset.CurrentQuantity * unit(k)).ToArray();
        decimal Headroom() => cash - r.MinimumCash - (r.ShortMarginRate ?? 0m) * positions.Sum(static p => p < 0m ? -p : 0m);
        var floor = Math.Min(0m, Headroom());
        foreach (var day in r.Assets.Select(static asset => asset.SettlesOn!.Value).Distinct().Order())
        {
            for (var k = 0; k < trades.Length; k++)
                if (r.Assets[k].SettlesOn == day)
                {
                    cash -= trades[k].Net;
                    positions[k] = trades[k].After;
                }
            if (Headroom() < floor)
                return false;
        }
        return true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MarginOnAnExistingShort_CannotBeSpentUntilLaterProceedsArrive(bool proceeds)
    {
        // 1,000 cash with four short S needs 600 at 150%. B is sold for 1,000 on the 24th; ten A for the 23rd would leave no margin overnight.
        var request = Request(1000m,
            Asset("S", -0.25m, 100m) with { CurrentQuantity = -4m, SettlesOn = new DateOnly(2026, 12, 23) },
            Asset("A", 0.625m, 100m) with { SettlesOn = new DateOnly(2026, 12, 23) },
            Asset("B", 0m, 100m) with { CurrentQuantity = 10m, SettlesOn = new DateOnly(2026, 12, 24) }) with
        { AllowSales = true, SaleProceedsFundPurchases = proceeds, AllowShortPositions = true, ShortMarginRate = 1.5m, MaximumGrossExposure = 1m };

        var plan = Solved(Allocator.Allocate(request));
        var overnight = 1000m - plan.PurchaseCash;
        overnight.Should().BeGreaterThanOrEqualTo(1.5m * -plan.Lines[0].FinalValue);
        plan.Lines[1].FinalQuantity.Should().BeLessThan(10m);
    }

    [Fact]
    public void SubCentOverspend_IsSearchedAgain_NotRefused()
    {
        // Three units cost 100.00000002: a rounding error above the cash, and nearly whole to the solver. Two are affordable.
        var result = Allocator.Allocate(Request(100m, Asset("A", 1m, 33.33333334m)));

        Quantities(Solved(result)).Should().Equal(2m);
        result.Plan!.EndingCash.Should().BeGreaterThanOrEqualTo(0m);
    }

    [Fact]
    public void OrderFee_IsChargedOnASmallSaleFromAVeryLargeHolding()
    {
        // Selling 50 of 90 million units improves tracking by 2 x 50, less than the 500 charge, so nothing should trade.
        var held = Asset("A", 0m, 1m) with { CurrentQuantity = 90_000_000m, FeePerOrder = 500m };
        var request = Request(0m, held with { TargetWeight = 89_999_950m / 90_000_000m }) with { AllowSales = true };
        Solved(Allocator.Allocate(request)).Lines[0].TradeQuantity.Should().Be(0m);

        var tooMany = Allocator.Allocate(Request(0m, held with { TargetWeight = 0.5m, CurrentQuantity = 200_000_000m }) with { AllowSales = true });
        tooMany.Diagnostics.Should().Contain(static d => d.Contains("per-order fee"));
    }

    [Fact]
    public void OddLotSale_CanCrossZeroWhenShortsAreAllowed()
    {
        // 70 held in lots of 100, no cash and a 500 reserve. Selling one lot raises 1,000 and leaves 30 short, needing 450.
        var plan = Solved(Allocator.Allocate(Request(0m, Asset("A", 1m, 10m) with { CurrentQuantity = 70m, QuantityIncrement = 100m }) with
        { MinimumCash = 500m, AllowSales = true, AllowShortPositions = true, ShortMarginRate = 1.5m, MaximumGrossExposure = 1m }));

        plan.Lines[0].FinalQuantity.Should().Be(-30m);
        plan.EndingCash.Should().Be(1000m);
    }

    [Fact]
    public void GainTax_ReadsCostInTheSameQuoteAsPrice()
    {
        // 1,000 face at 98 with cost 95: a gain of 30, taxed at 20%.
        var bond = Asset("BOND", 0m, 98m) with { Multiplier = 0.01m, QuantityIncrement = 1000m, CurrentQuantity = 1000m, CostPrice = 95m, GainTaxRate = 0.2m };
        Solved(Allocator.Allocate(Request(0m, bond) with { AllowSales = true })).Taxes.Should().Be(6m);
    }

    [Fact]
    public void MinimumAndPerOrderFees_DecideWhetherAnOrderIsWorthPlacing()
    {
        // 1,000 at 80% A and 10% B, both at 50, wants 16 and 2. Two B move 100 to its target and 100 out of spare cash: a gain of 200,
        // so a charge of 250 for the order is not worth paying.
        var b = Asset("B", 0.1m, 50m);
        Quantities(Solved(Allocator.Allocate(Request(1000m, Asset("A", 0.8m, 50m), b)))).Should().Equal(16m, 2m);
        Quantities(Solved(Allocator.Allocate(Request(1000m, Asset("A", 0.8m, 50m), b with { FeePerOrder = 250m })))).Should().Equal(16m, 0m);

        // Two units cost 0.02 in proportional fees, so the 5.00 minimum applies; the flat 1.00 is added to it.
        var plan = Solved(Allocator.Allocate(Request(1000m, Asset("A", 0.1m, 50m) with { FeePerUnit = 0.01m, MinimumFee = 5m, FeePerOrder = 1m })));
        plan.Lines[0].TradeQuantity.Should().Be(2m);
        plan.Fees.Should().Be(6m);
        plan.EndingCash.Should().Be(894m);
    }

    [Fact]
    public void SpreadTaxAndAccruedInterest_AreChargedToTheRightSide()
    {
        // Buying ten at an ask of 101 with 2.00 accrued and 0.5% stamp duty: 1,010 + 20 + 5.05.
        var buy = Solved(Allocator.Allocate(Request(10_000m, Asset("BOND", 0.102m, 100m) with { Bid = 99m, Ask = 101m, AccruedInterestPerUnit = 2m, PurchaseTaxRate = 0.005m })));
        buy.Lines[0].TradeQuantity.Should().Be(10m);
        buy.PurchaseCash.Should().Be(1035.05m);
        buy.SpreadCost.Should().Be(10m);
        buy.Taxes.Should().Be(5.05m);
        buy.Lines[0].FinalValue.Should().Be(1020m);

        // Selling ten at a bid of 99 with cost 60 and a 20% gains tax: 990 + 20 accrued - 78 tax.
        var held = Asset("BOND", 0m, 100m) with { Bid = 99m, AccruedInterestPerUnit = 2m, CurrentQuantity = 10m, CostPrice = 60m, GainTaxRate = 0.2m };
        var sell = Solved(Allocator.Allocate(Request(0m, held) with { AllowSales = true }));
        sell.Lines[0].TradeQuantity.Should().Be(-10m);
        sell.SaleCash.Should().Be(932m);
        sell.Taxes.Should().Be(78m);
        Solved(Allocator.Allocate(Request(0m, held with { CostPrice = 120m }) with { AllowSales = true })).Taxes.Should().Be(0m, "a loss earns no credit");
    }

    [Fact]
    public void Proceeds_FundOnlyPurchasesThatSettleNoEarlier()
    {
        // Everything is in A; half should be B. B settling a day before A cannot be paid for by A.
        WholeUnitAllocationRequest Switch(int a, int b) => Request(0m,
            Asset("A", 0.5m, 100m) with { CurrentQuantity = 10m, SettlesOn = new DateOnly(2026, 12, a) },
            Asset("B", 0.5m, 100m) with { SettlesOn = new DateOnly(2026, 12, b) }) with
        { AllowSales = true, SaleProceedsFundPurchases = true };

        Solved(Allocator.Allocate(Switch(23, 24))).Lines[1].FinalQuantity.Should().Be(5m);
        Solved(Allocator.Allocate(Switch(23, 23))).Lines[1].FinalQuantity.Should().Be(5m);
        Solved(Allocator.Allocate(Switch(24, 23))).Lines[1].FinalQuantity.Should().Be(0m);

        // Shorting C on the 23rd would raise the missing cash for a day. Its proceeds are margin, so B still waits.
        var bridged = Switch(24, 23);
        bridged = bridged with
        {
            Assets = [.. bridged.Assets, Asset("C", 0m, 100m) with { SettlesOn = new DateOnly(2026, 12, 23) }],
            AllowShortPositions = true,
            ShortMarginRate = 1m,
            MaximumGrossExposure = 2m,
        };
        Quantities(Solved(Allocator.Allocate(bridged))).Skip(1).Should().Equal(0m, 0m);
    }

    [Fact]
    public void Shorts_KeepTheirMarginInCash_AndStayInsideTheExposureLimit()
    {
        // 1,000 with 60% long A and 40% short B at 100. Six A cost 600; four short B add 400 and require 600 at 150%: 800 remains.
        var request = Request(1000m, Asset("A", 0.6m, 100m), Asset("B", -0.4m, 100m)) with
        { AllowSales = true, AllowShortPositions = true, ShortMarginRate = 1.5m, MaximumGrossExposure = 1m };
        var plan = Solved(Allocator.Allocate(request));
        Quantities(plan).Should().Equal(6m, -4m);
        plan.EndingCash.Should().Be(800m);
        plan.ShortMargin.Should().Be(600m);
        plan.GrossExposure.Should().Be(1m);

        var tight = Solved(Allocator.Allocate(request with { ShortMarginRate = 3m }));
        tight.EndingCash.Should().BeGreaterThanOrEqualTo(tight.ShortMargin);
        tight.Lines.Should().Contain(static l => Math.Abs(l.FinalValue) < Math.Abs(l.TargetValue), "the margin cannot be met at both targets");
        Solved(Allocator.Allocate(request with { MaximumGrossExposure = 0.7m })).GrossExposure.Should().BeLessThanOrEqualTo(0.7m);
    }

    [Fact]
    public void StaleUndatedOrFuturePrices_AreRefused()
    {
        var now = new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.Zero);
        var request = new WholeUnitAllocationRequest("USD", 1000m, [Asset("A", 1m, 100m)])
        { EvaluatedAt = now, MaximumPriceAge = TimeSpan.FromHours(24), PricesAsOf = now.AddHours(-24) };

        Solved(Allocator.Allocate(request));
        void Refused(WholeUnitAllocationRequest changed, string reason) =>
            string.Join(" ", Allocator.Allocate(changed).Diagnostics).Should().Contain(reason);
        Refused(request with { PricesAsOf = now.AddHours(-25) }, "is stale");
        Refused(request with { PricesAsOf = now.AddSeconds(1) }, "after the evaluation time");
        Refused(request with { PricesAsOf = null }, "no price time");
        Refused(request with { MaximumPriceAge = null }, "accept unchecked prices explicitly");
        Refused(request with { Assets = [Asset("A", 1m, 100m) with { PriceAsOf = now.AddDays(-3) }] }, "72 hours");
    }

    [Fact]
    public void Fees_AreCountedBeforeAPurchaseIsCalledAffordable()
    {
        // Ten shares at 100 cost exactly 1,000; a one-cent unit fee makes the tenth unaffordable.
        Quantities(Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 100m))))).Should().Equal(10m);
        var plan = Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 100m) with { FeePerUnit = 0.01m })));
        Quantities(plan).Should().Equal(9m);
        plan.Fees.Should().Be(0.09m);
        plan.EndingCash.Should().Be(99.91m);
    }

    [Fact]
    public void SpareCash_IsNeverSpentOnFeesByTradingAnAssetAgainstItself()
    {
        // A is exactly on target and 500 is meant to be cash but 1,500 is held: B cannot be bought (limit 0), so nothing helps.
        // If fees counted toward the cash target, selling and rebuying A would look like progress.
        var plan = Solved(Allocator.Allocate(Request(1500m,
            Asset("A", 0.4m, 100m) with { CurrentQuantity = 10m, FeePerUnit = 5m },
            Asset("B", 0.4m, 100m) with { MaxQuantity = 0m }) with
        { AllowSales = true, SaleProceedsFundPurchases = true }));

        plan.Lines[0].TradeQuantity.Should().Be(0m);
        plan.Fees.Should().Be(0m);
        plan.TrackingCost.Should().Be(2000m);
    }

    [Fact]
    public void MultipliersIncrementsAndWeightsBelowOne_KeepTheirMeaning()
    {
        // A per-100 bond price of 98 on 1,000-face increments costs 980 each. 40% of 10,000 is 4,000: four cost 3,920.
        // 0.25-share increments at 50 cost 12.50. 30% is 3,000: exactly 60 shares. The other 30% stays in cash.
        var plan = Solved(Allocator.Allocate(Request(10_000m,
            Asset("BOND", 0.4m, 98m) with { Multiplier = 0.01m, QuantityIncrement = 1000m },
            Asset("ETF", 0.3m, 50m) with { QuantityIncrement = 0.25m })));

        plan.TargetCash.Should().Be(3000m);
        plan.Lines[0].FinalQuantity.Should().Be(4000m);
        // Spending the bond's unused 80 on ETF or leaving it in cash deviates equally, so only the total is unique.
        plan.TrackingCost.Should().Be(160m);
        (plan.Lines[1].FinalQuantity % 0.25m).Should().Be(0m);
        plan.EndingCash.Should().Be(10_000m - plan.PurchaseCash);
    }

    [Fact]
    public void ExistingHoldings_AreSoldOnlyWhenAllowed_AndProceedsWaitForPermission()
    {
        // 20 A at 100 and 100 cash is 2,100 in total; 50/50 targets 1,050 each.
        var request = Request(100m, Asset("A", 0.5m, 100m) with { CurrentQuantity = 20m }, Asset("B", 0.5m, 50m));

        var buyOnly = Solved(Allocator.Allocate(request));
        Quantities(buyOnly).Should().Equal(20m, 2m);
        buyOnly.SaleCash.Should().Be(0m);

        var unfunded = Solved(Allocator.Allocate(request with { AllowSales = true }));
        unfunded.Lines[1].FinalQuantity.Should().BeLessThanOrEqualTo(2m, "only the 100 already in cash may be spent");
        unfunded.PurchaseCash.Should().BeLessThanOrEqualTo(100m);

        var funded = Solved(Allocator.Allocate(request with { AllowSales = true, SaleProceedsFundPurchases = true }));
        funded.Lines[1].FinalQuantity.Should().BeGreaterThanOrEqualTo(20m);
        funded.TrackingCost.Should().Be(100m, "A at 1,000 or 1,100 with B at 1,050 leaves 50 on A and 50 in cash or on B");
    }

    [Fact]
    public void ImpossibleMinimumsAndReserves_AreInfeasible_NotPartlyFilled()
    {
        var minimum = Allocator.Allocate(Request(1000m, Asset("A", 1m, 300m) with { MinQuantity = 4m }));
        minimum.Status.Should().Be(OptimizationStatus.Infeasible);
        minimum.Plan.Should().BeNull();
        minimum.Comparison.Should().HaveCount(2).And.OnlyContain(static m => m.Breaches.Count > 0);
        minimum.Diagnostics.Should().Contain(static d => d.Contains("Relax a limit"));

        Allocator.Allocate(Request(1000m, Asset("A", 1m, 300m)) with { MinimumCash = 1001m }).Status.Should().Be(OptimizationStatus.Infeasible);
        Quantities(Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 300m)) with { MinimumCash = 200m }))).Should().Equal(2m);
    }

    [Fact]
    public void ReserveAboveCash_IsRestoredBySales()
    {
        // 100 cash and 10 A at 100 with a 200 reserve: 80% of 1,100 is 880, so selling one leaves A at 900 and cash at 200.
        var result = Allocator.Allocate(Request(100m, Asset("A", 0.8m, 100m) with { CurrentQuantity = 10m }) with { MinimumCash = 200m, AllowSales = true });

        var plan = Solved(result);
        plan.Lines[0].FinalQuantity.Should().Be(9m);
        plan.EndingCash.Should().Be(200m);
        result.Comparison.Should().OnlyContain(static m => m.Breaches.Count == 0);
    }

    [Fact]
    public void NearlyWholeSolverQuantities_DoNotHideAFeasiblePlan()
    {
        // B costs 40 cents more than half the cash, so 0.9999992 of it fits beside A and is integral to within 1e-6.
        // Only one whole lot of either is affordable.
        var plan = Solved(Allocator.Allocate(Request(1_000_000m, Asset("A", 0.5m, 500_000m), Asset("B", 0.5m, 500_000.40m))));

        plan.Lines.Sum(static l => l.FinalQuantity).Should().Be(1m);
        plan.EndingCash.Should().BeGreaterThanOrEqualTo(0m);
    }

    [Fact]
    public void FineIncrementsAndSentinelLimits_AreUsable()
    {
        var coin = Asset("BTC", 1m, 100_000m) with { QuantityIncrement = 0.00000001m };
        Solved(Allocator.Allocate(Request(1_100_000m, coin with { MaxQuantity = 0.5m }))).Lines[0].FinalQuantity.Should().Be(0.5m);
        Solved(Allocator.Allocate(Request(1000m, Asset("A", 1m, 10m) with { QuantityIncrement = 0.01m, MaxQuantity = decimal.MaxValue })))
            .Lines[0].FinalQuantity.Should().Be(100m);
        Solved(Allocator.Allocate(Request(0m, Asset("A", 1m, 10m) with { CurrentQuantity = 9m, MaxQuantity = 4m }) with { AllowSales = true }))
            .Lines[0].FinalQuantity.Should().Be(4m);
    }

    [Fact]
    public void LimitsWithNoWholeIncrementBetweenThem_AreInfeasible()
    {
        var result = Allocator.Allocate(Request(100_000m, Asset("A", 1m, 10m) with { QuantityIncrement = 100m, MinQuantity = 50m, MaxQuantity = 60m }));

        result.Status.Should().Be(OptimizationStatus.Infeasible);
        result.Diagnostics.Should().Contain(static d => d.Contains("'A'") && d.Contains("whole increment"));
    }

    [Fact]
    public void ExtremeInput_IsRefusedWithoutThrowing()
    {
        var a = Asset("A", 0.5m, 10m);
        WholeUnitAllocationRequest[] requests =
        [
            Request(100m, a, null!),
            Request(100m, a with { Price = 1e-10m, Multiplier = 1e-10m, QuantityIncrement = 1e-10m }),
            Request(100m, a with { CurrentQuantity = 100m, TargetWeight = 0m, FeePerUnit = 1e28m, FeeRate = 0m }) with { AllowSales = true },
            Request(100m, a with { MinQuantity = decimal.MaxValue, QuantityIncrement = 0.01m }),
            Request(105m, a) with { MonetaryTolerance = decimal.MaxValue },
        ];
        foreach (var request in requests)
        {
            var result = Allocator.Allocate(request);
            result.Status.Should().Be(OptimizationStatus.InvalidProblem);
            result.Diagnostics.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void InvalidRequests_AreRefusedWithReasonsBeforeTheSolverRuns()
    {
        void Refused(WholeUnitAllocationRequest request, string reason)
        {
            var result = Allocator.Allocate(request);
            result.Status.Should().Be(OptimizationStatus.InvalidProblem);
            result.IsUsable.Should().BeFalse();
            result.Diagnostics.Should().Contain(d => d.Contains(reason));
            result.Optimization.Solver.Should().BeNull();
        }

        var a = Asset("A", 0.6m, 10m);
        Refused(Request(100m, a with { Currency = "EUR" }), "is in EUR, not USD");
        Refused(Request(100m, a, Asset("B", 0.5m, 10m)), "not rescaled");
        Refused(Request(100m, a, a), "more than once");
        Refused(Request(100m, a with { TargetWeight = -0.1m }), "without short positions");
        Refused(Request(100m, a) with { AllowSales = true, AllowShortPositions = true }, "margin rate of at least 1");
        Refused(Request(100m, a with { GainTaxRate = 0.2m, CurrentQuantity = 1m }) with { AllowSales = true }, "but no cost");
        Refused(Request(100m, a with { Bid = 11m }), "at or below its price");
        Refused(Request(100m, a with { SettlesOn = new DateOnly(2026, 12, 24) }, Asset("B", 0.1m, 10m)), "every asset or for none");
        Refused(Request(100m, a with { Price = 0m }), "positive price");
        Refused(Request(100m, a with { CurrentQuantity = -1m }), "held short");
        Refused(Request(100m, a with { MinQuantity = 5m, MaxQuantity = 4m }), "contradictory");
        Refused(Request(100m, a) with { SaleProceedsFundPurchases = true }, "sales are not allowed");
        Refused(Request(0m, a), "must be positive");
        Refused(Request(100m), "At least one");
        Refused(Request(100m, a with { Price = decimal.MaxValue, CurrentQuantity = 2m }), "decimal range");
        Refused(Request(1_000_000_000m, a with { Price = 0.0001m }), "larger quantity increment");
    }

    [Fact]
    public void WeightsFromAnUpstreamSolver_AreAcceptedWithinTolerance()
    {
        var plan = Solved(Allocator.Allocate(Request(1000m, Asset("A", 1.0000000001m, 100m), Asset("B", -0.0000000001m, 100m))));
        Quantities(plan).Should().Equal(10m, 0m);
    }

    [Theory]
    [InlineData(11, "Ending cash")]   // overspends
    [InlineData(1, "dominated")]      // affordable, but far worse than rounding down
    public void BadSolverQuantities_AreWithheld(int lots, string reason)
    {
        var result = new WholeUnitAllocator(new OptimizationEngine(new StubBackend(lots))).Allocate(Request(1000m, Asset("A", 1m, 100m)));

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        if (lots == 1)
            result.Diagnostics.Should().Contain(d => d.Contains(reason));
        result.Comparison.Should().OnlyContain(static m => m.TrackingCost == 0m);
    }

    [Fact]
    public void UnavailableSolverAndCancellation_LeaveTheSimpleMethodsReadable()
    {
        var request = Request(1000m, Asset("A", 1m, 300m));
        var unavailable = new WholeUnitAllocator(new OptimizationEngine(new StubBackend(null))).Allocate(request);
        unavailable.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        unavailable.Plan.Should().BeNull();
        Quantities(unavailable.Comparison[0]).Should().Equal(3m);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Allocator.Allocate(request, cancellationToken: cancelled.Token).Status.Should().Be(OptimizationStatus.Cancelled);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    public void RealisticSizes_FinishWithinTheTimeLimit(int count)
    {
        var random = new Random(7);
        var raw = Enumerable.Range(0, count).Select(_ => random.Next(1, 100)).ToArray();
        var assets = raw.Select((w, i) => Asset($"S{i}", decimal.Round(w * 0.98m / raw.Sum(), 6), random.Next(500, 60_000) / 100m) with { FeePerUnit = 0.005m, MinimumFee = 1m }).ToArray();
        var result = Allocator.Allocate(Request(1_000_000m, assets));
        Solved(result).TrackingCost.Should().BeLessThanOrEqualTo(result.Comparison[1].TrackingCost + 0.01m);
    }

    private sealed class StubBackend(int? lots) : IOptimizationBackend
    {
        public SolverIdentity Identify() => lots is null
            ? throw new DllNotFoundException("highs")
            : new("stub", "0", null, "stub", "0", "none", "none", "none");

        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances)
        {
            double[] x = [lots!.Value, 0, Math.Abs(1000d - 100d * lots.Value), Math.Abs(1000d - 100d * lots.Value)];
            return new(BackendTermination.Optimal, x, problem.EvaluateObjective(x), "kOptimal", 0);
        }
    }
}
