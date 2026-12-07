using FluentAssertions;
using Meridian.Contracts.FixedIncome;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>
/// Treasury and fixed-income synthetic worlds run through the production contractual cash-flow
/// engine, the ALM funding ladder and the treasury cash basis. Expected figures are worked by hand
/// in each test and independently by <see cref="SyntheticTreasuryOracle"/>; neither comes from the
/// services under test.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SyntheticTreasuryWorldTests
{
    private const string Bond = "ZZSYN-BOND-AMORT-6";

    [Fact]
    public void WorldB_AmortizingBond_SeparatesCouponFromPrincipalAndCouponsTheReducedFace()
    {
        // Hand-worked, 30/360 semiannual: 1,000,000 × 6% × ½ = 30,000; after the 100,000 repayment
        // 900,000 × 6% × ½ = 27,000; 900,000 redeemed at maturity.
        var world = SyntheticTreasuryWorlds.FixedIncomeCashflow;
        var actual = SyntheticTreasuryHarness.Run(world);

        actual.WasRefused.Should().BeFalse();
        actual.CashFlowBlockers.Should().BeEmpty();
        actual.Receipts.Should().Equal(
            new SyntheticExpectedReceipt(Bond, new(2027, 7, 1), 30_000m, 100_000m),
            new SyntheticExpectedReceipt(Bond, new(2028, 1, 1), 27_000m, 900_000m));
        actual.Receipts.Sum(r => r.Principal).Should().Be(1_000_000m, "principal repaid in total equals face");

        // Horizon ends 2027-12-31, so only the July receipts land: 50,000 + 130,000 = 180,000.
        var usd = actual.Analysis!.Ladders.Should().ContainSingle().Which;
        usd.Currency.Should().Be("USD");
        usd.ClosingLiquidity.Should().Be(180_000m);
        usd.FirstShortfallBucketEnd.Should().BeNull();
        usd.IsComplete.Should().BeTrue();

        // The prompt's 157,000 of receipts (30,000 + 100,000 + 27,000) close at 207,000 once the
        // January coupon is in, excluding the 900,000 redemption.
        var withSecondCoupon = 50_000m + actual.Receipts.Sum(r => r.Interest) + actual.Receipts.Where(r => r.Date.Year == 2027).Sum(r => r.Principal);
        withSecondCoupon.Should().Be(207_000m);

        SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), actual).Should().BeEmpty();
    }

    [Fact]
    public void WorldD_MultiCurrency_EurShortfallIsNotHiddenByUsdSurplus()
    {
        var world = SyntheticTreasuryWorlds.MultiCurrencyFunding;
        var actual = SyntheticTreasuryHarness.Run(world);

        var usd = actual.Analysis!.Ladders.Single(l => l.Currency == "USD");
        var eur = actual.Analysis.Ladders.Single(l => l.Currency == "EUR");
        usd.ClosingLiquidity.Should().Be(70_000m, "100,000 − 30,000");
        usd.FirstShortfallBucketEnd.Should().BeNull();
        eur.ClosingLiquidity.Should().Be(-15_000m, "40,000 − 55,000");
        eur.LargestShortfall.Should().Be(15_000m);
        eur.FirstShortfallBucketEnd.Should().Be(new DateOnly(2027, 2, 28));

        // At an assumed 1.10 USD/EUR the world looks solvent in aggregate (144,000 against 90,500),
        // which is exactly what a converted total would conceal. Production never converts.
        (100_000m + 40_000m * 1.10m).Should().BeGreaterThan(30_000m + 55_000m * 1.10m);
        actual.CashBasis.ReportingCurrency.Should().Be("USD");
        actual.CashBasis.ReportingCash.Should().Be(100_000m, "EUR cash is shown separately, not converted");
        actual.CashBasis.Positions.Single(p => p.Currency == "EUR").ReportedCash.Should().Be(40_000m);
        actual.CashBasis.Highlights.Should().Contain(h => h.Contains("not converted into USD", StringComparison.Ordinal));

        SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), actual).Should().BeEmpty();
    }

    [Fact]
    public void WorldH_ResourceContention_IndividuallyFeasibleObligationsAreNotJointlyFeasible()
    {
        var world = SyntheticTreasuryWorlds.ResourceContention;

        foreach (var single in world.Obligations)
        {
            var alone = SyntheticTreasuryHarness.Run(world with { Obligations = [single] });
            alone.Analysis!.Ladders.Single().FirstShortfallBucketEnd.Should().BeNull($"{single.ObligationId} alone fits in 100,000");
        }

        var both = SyntheticTreasuryHarness.Run(world).Analysis!.Ladders.Single();
        both.ClosingLiquidity.Should().Be(-20_000m, "70,000 + 50,000 = 120,000 against 100,000");
        both.LargestShortfall.Should().Be(20_000m);
        both.FirstShortfallBucketEnd.Should().Be(new DateOnly(2027, 2, 28));
    }

    [Fact]
    public void FundedObligations_CrossDomain_ShortfallBeforeTheRedemptionIsReportedEvenThoughTheHorizonCloses917000()
    {
        // 50,000 → July +130,000 = 180,000 → September −170,000 = 10,000 → November −20,000 = −10,000
        // → January +27,000 +900,000 = 917,000.
        var world = SyntheticTreasuryWorlds.FundedObligations;
        var ladder = SyntheticTreasuryHarness.Run(world).Analysis!.Ladders.Single();

        ladder.Buckets.Should().HaveCount(13);
        ladder.Buckets.Select(b => b.ClosingLiquidity).Should().Equal(
            50_000m, 50_000m, 50_000m, 50_000m, 50_000m, 50_000m, 180_000m, 180_000m, 10_000m, 10_000m, -10_000m, -10_000m, 917_000m);
        ladder.FirstShortfallBucketEnd.Should().Be(new DateOnly(2027, 11, 30));
        ladder.LargestShortfall.Should().Be(10_000m);
        ladder.ClosingLiquidity.Should().Be(917_000m);

        SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), SyntheticTreasuryHarness.Run(world)).Should().BeEmpty();
    }

    [Fact]
    public void Oracle_AgreesWithItsOwnHandWorkedFigures()
    {
        // Guards the oracle itself against drift: these are the same hand figures as above.
        var b = SyntheticTreasuryOracle.Expect(SyntheticTreasuryWorlds.FixedIncomeCashflow);
        b.Receipts.Select(r => (r.Interest, r.Principal)).Should().Equal((30_000m, 100_000m), (27_000m, 900_000m));
        b.For("USD").Closing.Should().Be(180_000m);

        var d = SyntheticTreasuryOracle.Expect(SyntheticTreasuryWorlds.MultiCurrencyFunding);
        d.For("USD").Closing.Should().Be(70_000m);
        d.For("EUR").LargestShortfall.Should().Be(15_000m);

        SyntheticTreasuryOracle.Expect(SyntheticTreasuryWorlds.ResourceContention).For("USD").LargestShortfall.Should().Be(20_000m);
        SyntheticTreasuryOracle.Expect(SyntheticTreasuryWorlds.FundedObligations).For("USD").Closing.Should().Be(917_000m);
    }

    [Fact]
    public void AMutatedExpectation_IsReportedAsADifference()
    {
        var world = SyntheticTreasuryWorlds.MultiCurrencyFunding;
        var expected = SyntheticTreasuryOracle.Expect(world);
        var eur = expected.For("EUR");
        var mutated = expected with
        {
            Liquidity = expected.Liquidity.Select(l => l.Currency == "EUR" ? eur with { LargestShortfall = 14_999.99m } : l).ToArray()
        };

        SyntheticTreasuryHarness.Differences(mutated, SyntheticTreasuryHarness.Run(world)).Should().ContainSingle()
            .Which.Should().Be("EUR largest shortfall: expected 14999.99 actual 15000");
    }

    [Fact]
    public void Catalog_WorldsAreSyntheticAndReproducible()
    {
        foreach (var world in SyntheticTreasuryWorlds.Catalog)
        {
            world.Manifest().Should().StartWith(SyntheticTreasuryWorld.Banner);
            world.Holdings.Should().OnlyContain(h => h.HoldingId.StartsWith("ZZSYN-", StringComparison.Ordinal));
            world.Obligations.Should().OnlyContain(o => o.ObligationId.StartsWith("ZZSYN-", StringComparison.Ordinal));
            world.OpeningCash.Should().OnlyContain(c => c.Institution.StartsWith("ZZSYN ", StringComparison.Ordinal));

            var first = SyntheticTreasuryHarness.Run(world);
            var second = SyntheticTreasuryHarness.Run(world);
            second.Receipts.Should().Equal(first.Receipts);
            second.Analysis!.Ladders.Select(l => (l.Currency, l.ClosingLiquidity, l.LargestShortfall))
                .Should().Equal(first.Analysis!.Ladders.Select(l => (l.Currency, l.ClosingLiquidity, l.LargestShortfall)));
        }
    }

    [Fact]
    public void Catalog_ContentDigestsArePinned()
    {
        // A changed digest means a world's inputs changed. Re-pin only when that is intended and
        // the hand-worked figures above still hold.
        SyntheticTreasuryWorlds.Catalog.Select(w => (w.Name, w.ContentDigest())).Should().Equal(PinnedCatalogDigests);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Generated_ProductionAgreesWithTheOracle(ulong seed)
    {
        var world = SyntheticTreasuryWorldGenerator.Generate(seed);
        var actual = SyntheticTreasuryHarness.Run(world);

        SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), actual)
            .Should().BeEmpty($"reproduce with seed {seed}:\n{world.Manifest()}");
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Generated_ClosingLiquidityConservesCashPerCurrency(ulong seed)
    {
        // Closed-form identity, independent of any bucketing: closing = opening + receipts inside
        // the horizon − obligations inside the horizon, in each currency separately.
        var world = SyntheticTreasuryWorldGenerator.Generate(seed);
        var actual = SyntheticTreasuryHarness.Run(world);
        var holdingCurrency = world.Holdings.ToDictionary(h => h.HoldingId, h => h.Currency);

        foreach (var currency in world.Currencies())
        {
            var expected = world.OpeningCash.Single(c => c.Currency == currency).Amount
                + actual.Receipts.Where(r => holdingCurrency[r.HoldingId] == currency && r.Date > world.AnalysisStart && r.Date <= world.HorizonEnd)
                    .Sum(r => r.Interest + r.Principal)
                - world.Obligations.Where(o => o.Currency == currency && o.DueDate <= world.HorizonEnd).Sum(o => o.Amount!.Value);
            actual.Analysis!.Ladders.Single(l => l.Currency == currency).ClosingLiquidity.Should().Be(expected, $"seed {seed}, {currency}");
        }
        foreach (var holding in world.Holdings)
            actual.Receipts.Where(r => r.HoldingId == holding.HoldingId).Sum(r => r.Principal).Should().Be(holding.Face, $"seed {seed}");
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Generated_MetamorphicTransformationsPreserveTheLadder(ulong seed)
    {
        var world = SyntheticTreasuryWorldGenerator.Generate(seed);
        var baseline = Summary(SyntheticTreasuryHarness.Run(world));

        // Reordering independent obligations changes nothing.
        var reversed = world with { Obligations = world.Obligations.Reverse().ToArray() };
        Summary(SyntheticTreasuryHarness.Run(reversed)).Should().Equal(baseline, $"seed {seed}: reordering");

        // Splitting an obligation into two same-day installments with the same total changes nothing.
        var target = world.Obligations[0];
        var half = Math.Floor(target.Amount!.Value / 2m);
        var split = world with
        {
            Obligations = [.. world.Obligations.Skip(1), target with { Amount = half }, target with { ObligationId = target.ObligationId + "-B", Amount = target.Amount - half }]
        };
        Summary(SyntheticTreasuryHarness.Run(split)).Should().Equal(baseline, $"seed {seed}: splitting");

        // A new obligation in one currency never moves the other currency's ladder.
        var eurOnly = world with
        {
            Obligations = [.. world.Obligations, new("ZZSYN-EXTRA-EUR", world.AnalysisStart.AddDays(40), "EUR", 1_000_000m, "Synthetic extra")]
        };
        Summary(SyntheticTreasuryHarness.Run(eurOnly)).Where(s => s.Currency == "USD")
            .Should().Equal(baseline.Where(s => s.Currency == "USD"), $"seed {seed}: currency independence");
    }

    [Fact]
    public void Generator_IsDeterministicAndPinned()
    {
        SyntheticTreasuryWorldGenerator.Generate(4_217).ContentDigest().Should().Be(SyntheticTreasuryWorldGenerator.Generate(4_217).ContentDigest());
        SyntheticTreasuryWorldGenerator.Generate(4_217).ContentDigest().Should().NotBe(SyntheticTreasuryWorldGenerator.Generate(4_218).ContentDigest());
        SyntheticTreasuryWorldGenerator.Generate(4_217).ContentDigest().Should().Be(PinnedGeneratedDigest,
            $"bump {nameof(SyntheticTreasuryWorldGenerator.GeneratorVersion)} and re-pin when generated output changes on purpose");
    }

    public static TheoryData<ulong> Seeds()
    {
        var data = new TheoryData<ulong>();
        var overridden = Environment.GetEnvironmentVariable("MERIDIAN_SYNTHETIC_SEEDS");
        var seeds = string.IsNullOrWhiteSpace(overridden)
            ? SyntheticTreasuryWorldGenerator.DefaultSeeds
            : overridden.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ulong.Parse).ToArray();
        foreach (var seed in seeds)
            data.Add(seed);
        return data;
    }

    private static (string Currency, decimal? Closing, decimal? Shortfall, DateOnly? First)[] Summary(SyntheticTreasuryActual actual)
        => actual.Analysis!.Ladders.Select(l => (l.Currency, l.ClosingLiquidity, l.LargestShortfall, l.FirstShortfallBucketEnd)).ToArray();

    private static readonly (string, string)[] PinnedCatalogDigests =
    [
        ("world-b-fixed-income-cashflow", "9ba9cc7ab2796ff16708e333a34bc483bf4806f020f8299a165ae6366c96d3c6"),
        ("world-d-multi-currency-funding", "4c3290701fa87b77ab001fa80ea334bc85a48c079a76914cb8c425c792d4806a"),
        ("world-h-resource-contention", "d76753572d37b32c1ca8ad7a6fbd97f20bcca3f01e943bf45e0bf094dbde7bd4"),
        ("world-bh-funded-obligations", "3b6f85884b6c995213eeeb7186a7f897ed80408cb4ba53ee7ef4b3243265a49b")
    ];

    private const string PinnedGeneratedDigest = "e2a7e43f621036e374f52922f84810af3f8bf9dbe290204f7db8b037b6d7dc38";
}
