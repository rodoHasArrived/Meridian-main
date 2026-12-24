using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Breaking points of the funding ladder. Expected values are walked by hand, and each reported tolerance is confirmed by
/// the separate stress and ladder code: funded exactly at the tolerance and short one step beyond it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilityFundingResilienceTests
{
    private static readonly Guid HeldA = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid HeldB = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateOnly Start = new(2027, 1, 1);

    /// <summary>
    /// Opening 100, reserve 20. A pays 60 on day 10 and B 70 on day 20. A contractual 100 is due on day 25 and a
    /// projected 50 on day 40. Day-end liquidity: 100, 160, 230, 130, 80. The lowest amount above 20 is 60, on day 40.
    /// </summary>
    private static AlmEngineInputs Funded() => Inputs(
        [Flow("loan", 25, 100m), Flow("benefit", 40, 50m) with { Basis = AlmLiabilityBasis.Projected }],
        [Asset(HeldA, (10, 60m)), Asset(HeldB, (20, 70m))], [new("USD", 100m, "statement", 20m)]);

    [Fact]
    public void FundedLadder_ReportsItsHandWorkedBreakingPoints()
    {
        var usd = AssetLiabilityEngine.Build(Funded()).FundingResilience!.Single();

        usd.MethodologyVersion.Should().Be("alm-funding-resilience-v1");
        usd.Status.Should().Be(AlmFundingResilienceStatus.Funded);
        usd.Headroom.Should().Be(60m);
        usd.TightestDate.Should().Be(Start.AddDays(40));
        // On day 25 cash alone leaves 100 - 100 = 0, so A must have arrived: 10 + 15 = 25 is the last day in time.
        usd.ToleratedReceiptDelayDays.Should().Be(15);
        usd.FundedWithoutReceipts.Should().BeFalse();
        // The projected 50 can grow by the 60 of headroom on day 40: 60 / 50 = 120%.
        usd.ToleratedProjectedIncreasePercent.Should().Be(120m);
        // Without A: 80 - 60 = 20 on day 40, exactly the reserve. Without B: 80 - 70 = 10, which is 10 short.
        usd.Holdings.Should().Equal(
            new AlmHoldingRelianceDto(HeldB, 70m, 85.7142m, Start.AddDays(40), 10m),
            new AlmHoldingRelianceDto(HeldA, 60m, 100m, null, null));
        usd.Holdings.Select(h => h.IsCritical).Should().Equal(true, false);
    }

    [Fact]
    public void ReportedTolerances_AreTheExactLimitsOfTheMatchingFundingStresses()
    {
        var stresses = AssetLiabilityEngine.Build(Funded() with
        {
            FundingStresses =
            [
                new("delay at limit", AssetReceiptDelayDays: 15), new("delay past limit", AssetReceiptDelayDays: 16),
                new("increase at limit", ProjectedLiabilityIncreasePercent: 120m), new("increase past limit", ProjectedLiabilityIncreasePercent: 120.01m),
                new("lose A", DefaultedSecurityIds: [HeldA]), new("lose B", DefaultedSecurityIds: [HeldB])
            ]
        }).FundingStresses!.ToDictionary(s => s.Definition.Name, s => s.Currencies.Single());

        stresses["delay at limit"].NewShortfall.Should().BeFalse();
        stresses["delay past limit"].NewShortfall.Should().BeTrue();
        stresses["increase at limit"].NewShortfall.Should().BeFalse();
        stresses["increase past limit"].NewShortfall.Should().BeTrue();
        stresses["lose A"].NewShortfall.Should().BeFalse();
        stresses["lose B"].FirstShortfallDate.Should().Be(Start.AddDays(40));
        stresses["lose B"].LargestShortfall.Should().Be(10m);
    }

    [Fact]
    public void GeneratedLadders_BreakExactlyWhereTheStressLadderSaysTheyDo()
    {
        var random = new Random(20261224);
        var funded = 0;
        for (var run = 0; run < 150; run++)
        {
            var assets = Enumerable.Range(0, 4).Select(_ => Asset(Guid.NewGuid(), Enumerable.Range(0, 3)
                .Select(_ => (random.Next(1, 200), (decimal)random.Next(-40, 200))).ToArray())).ToArray();
            var flows = Enumerable.Range(0, 5).Select(i => new AlmLiabilityCashFlowDto("f" + i, Start.AddDays(random.Next(0, 200)), "USD",
                random.Next(1, 260), i % 2 == 0 ? AlmLiabilityBasis.Projected : AlmLiabilityBasis.Contractual, "Generated payment")).ToArray();
            var inputs = Inputs(flows, assets, [new("USD", random.Next(100, 500), "statement", random.Next(0, 60))]);
            var result = AssetLiabilityEngine.Build(inputs);
            var limits = result.FundingResilience!.Single();
            var ladder = result.Ladders.Single();
            if (ladder.LargestShortfall is { } gap)
            {
                limits.Status.Should().Be(AlmFundingResilienceStatus.AlreadyShort);
                limits.Headroom.Should().Be(-gap);
                continue;
            }
            funded++;
            var opening = inputs.OpeningLiquidity[0];
            Short(inputs with { OpeningLiquidity = [opening with { Amount = opening.Amount - limits.Headroom!.Value }] }).Should().BeFalse();
            Short(inputs with { OpeningLiquidity = [opening with { Amount = opening.Amount - limits.Headroom.Value - 0.01m }] }).Should().BeTrue();
            var increase = limits.ToleratedProjectedIncreasePercent!.Value;
            Stressed(inputs, new("at", ProjectedLiabilityIncreasePercent: increase)).Should().BeFalse();
            if (increase < 999m)
                Stressed(inputs, new("past", ProjectedLiabilityIncreasePercent: increase + 0.0001m)).Should().BeTrue();
            if (limits.ToleratedReceiptDelayDays is { } days)
            {
                if (days > 0)
                    Stressed(inputs, new("at", AssetReceiptDelayDays: days)).Should().BeFalse();
                Stressed(inputs, new("past", AssetReceiptDelayDays: days + 1)).Should().BeTrue();
            }
            else
                Stressed(inputs, new("never", AssetReceiptDelayDays: 3000)).Should().BeFalse();
            foreach (var holding in limits.Holdings)
            {
                Stressed(inputs, new("lost", DefaultedSecurityIds: [holding.SecurityId])).Should().Be(holding.IsCritical);
                Short(Lose(inputs, holding.SecurityId, holding.ToleratedLossPercent)).Should().BeFalse();
                if (holding.IsCritical)
                    Short(Lose(inputs, holding.SecurityId, holding.ToleratedLossPercent + 0.0001m)).Should().BeTrue();
            }
        }
        funded.Should().BeGreaterThan(30, "the comparison must cover funded ladders");

        static AlmEngineInputs Lose(AlmEngineInputs inputs, Guid id, decimal percent) => inputs with
        {
            Assets = inputs.Assets.Select(a => a.SecurityId != id ? a : a with
            { CashFlows = a.CashFlows.Select(f => f.Total <= 0m ? f : f with { Principal = f.Principal * (1m - percent / 100m) }).ToArray() }).ToArray()
        };
        static bool Short(AlmEngineInputs inputs) => AssetLiabilityEngine.Build(inputs).Ladders.Single().FirstShortfallDate is not null;
        static bool Stressed(AlmEngineInputs inputs, AlmFundingStressDto stress)
            => AssetLiabilityEngine.Build(inputs with { FundingStresses = [stress] }).FundingStresses!.Single().Currencies.Single().FirstShortfallDate is not null;
    }

    [Fact]
    public void FixtureA_IsAlreadyShort_AndReportsTheCashNeededRatherThanATolerance()
    {
        // 10,000 + 20,000 - 50,000 = -20,000 in January, although February closes at +20,000.
        var usd = AssetLiabilityEngine.Build(Inputs([Flow("jan", 19, 50_000m), Flow("feb", 50, 40_000m)],
            [Asset(HeldA, (14, 20_000m), (45, 80_000m))], [new("USD", 10_000m, "statement")])).FundingResilience!.Single();

        usd.Status.Should().Be(AlmFundingResilienceStatus.AlreadyShort);
        usd.Headroom.Should().Be(-20_000m);
        usd.TightestDate.Should().Be(Start.AddDays(19));
        usd.ToleratedReceiptDelayDays.Should().BeNull();
        usd.FundedWithoutReceipts.Should().BeNull();
        usd.Holdings.Should().BeEmpty();
    }

    [Fact]
    public void IncompleteLadder_ReportsNoHeadroom()
    {
        var usd = AssetLiabilityEngine.Build(Inputs([Flow("known", 5, 10m), Flow("unknown", 10, null)], [],
            [new("USD", 1_000m, "statement")])).FundingResilience!.Single();

        usd.Status.Should().Be(AlmFundingResilienceStatus.Unavailable);
        usd.Headroom.Should().BeNull("a missing payment is never read as zero");
        usd.Notes.Should().ContainSingle().Which.Should().Contain("incomplete");
    }

    [Fact]
    public void CashThatCoversEverything_NeedsNoReceipt_AndPaymentsAfterTheHorizonAreDisclosed()
    {
        var usd = AssetLiabilityEngine.Build(Inputs([Flow("due", 30, 40m), Flow("later", 400, 500m)],
            [Asset(HeldA, (10, 5m))], [new("USD", 100m, "statement")])).FundingResilience!.Single();

        usd.Headroom.Should().Be(65m, "100 + 5 - 40 after the payment");
        usd.FundedWithoutReceipts.Should().BeTrue("100 - 40 = 60 without the receipt");
        usd.ToleratedReceiptDelayDays.Should().BeNull();
        usd.ToleratedProjectedIncreasePercent.Should().BeNull("contractual payments are never scaled");
        usd.Notes.Should().Contain(n => n.Contains("1 payment(s) after the horizon are not covered"));
    }

    [Fact]
    public void ShortHoldingPayments_AreNeverLostOrDelayed()
    {
        // The short holding owes 30 on day 10 and A pays 50 on day 5. Opening 0: 50, then 20.
        // A can be 5 days late (same-day netting on day 10). The short holding has no receipt to rely on.
        var usd = AssetLiabilityEngine.Build(Inputs([Flow("due", 60, 20m)], [Asset(HeldA, (5, 50m)), Asset(HeldB, (10, -30m))],
            [new("USD", 0m, "statement")])).FundingResilience!.Single();

        usd.Headroom.Should().Be(0m);
        usd.ToleratedReceiptDelayDays.Should().Be(5);
        usd.Holdings.Should().ContainSingle().Which.SecurityId.Should().Be(HeldA);
    }

    [Fact]
    public void FractionalHeadroom_RoundsDownSoItCanBeReleased()
    {
        AssetLiabilityEngine.Build(Inputs([Flow("due", 5, 0.004m)], [], [new("USD", 1m, "statement")]))
            .FundingResilience!.Single().Headroom.Should().Be(0.99m, "releasing 1.00 would leave the 0.004 payment unfunded");
    }

    [Fact]
    public void Currencies_KeepSeparateHeadroom()
    {
        // Fixture E: USD 100,000 does not cover the EUR gap of 20,000 - 35,000 = -15,000.
        var rows = AssetLiabilityEngine.Build(Inputs([Flow("eur", 10, 35_000m) with { Currency = "EUR" }], [],
            [new("USD", 100_000m, "statement"), new("EUR", 20_000m, "statement")])).FundingResilience!;

        rows.Single(r => r.Currency == "USD").Headroom.Should().Be(100_000m);
        rows.Single(r => r.Currency == "EUR").Headroom.Should().Be(-15_000m);
        rows.Single(r => r.Currency == "EUR").Status.Should().Be(AlmFundingResilienceStatus.AlreadyShort);
    }

    [Fact]
    public void EachCurrencyIsValuedOnItsOwnBasis_AndAThirdStaysUnavailable()
    {
        // One year is 365 days: 110 at 10% and 103 at 3% are each worth 100.
        var inputs = Inputs([Flow("usd", 365, 110m), Flow("eur", 365, 103m) with { Currency = "EUR" }, Flow("gbp", 365, 50m) with { Currency = "GBP" }], [],
            [new("USD", 200m, "statement"), new("EUR", 120m, "statement"), new("GBP", 60m, "statement")]) with
        { Discount = Flat("USD", 0.10m), AdditionalDiscounts = [Flat("EUR", 0.03m)] };

        var result = AssetLiabilityEngine.Build(inputs);

        var positions = result.EconomicPositions.ToDictionary(p => p.Currency);
        positions["USD"].LiabilityValue.Should().Be(100m);
        positions["USD"].SurplusIncludingCash.Should().Be(100m);
        positions["EUR"].LiabilityValue.Should().Be(100m);
        positions["EUR"].SurplusIncludingCash.Should().Be(20m);
        positions["EUR"].FundingRatioIncludingCash.Should().Be(1.2m);
        positions["GBP"].LiabilityValue.Should().BeNull("a basis in another currency is never substituted");
        result.Liabilities.Single(l => l.Currency == "GBP").Issue.Should().Contain("No GBP liability discount basis");
        result.LiabilityDiscount!.Currency.Should().Be("USD");
        result.AdditionalLiabilityDiscounts!.Single().Currency.Should().Be("EUR");

        // Naming the same two bases in the other order is not a change of basis; a different EUR rate is.
        var swapped = AssetLiabilityEngine.Build(inputs with { Discount = Flat("EUR", 0.03m), AdditionalDiscounts = [Flat("USD", 0.10m)] });
        AssetLiabilityRunHistory.Compare(result, swapped).DiscountBasisChanged.Should().BeFalse();
        var repriced = AssetLiabilityEngine.Build(inputs with { AdditionalDiscounts = [Flat("EUR", 0.04m)] });
        AssetLiabilityRunHistory.Compare(result, repriced).DiscountBasisChanged.Should().BeTrue();
    }

    [Fact]
    public void RunHistory_ComparesHeadroom_AndLeavesItAbsentForEarlierRuns()
    {
        var current = AssetLiabilityEngine.Build(Funded());
        var tighter = AssetLiabilityEngine.Build(Funded() with { OpeningLiquidity = [new("USD", 90m, "statement", 20m)] });
        var earlier = current with { FundingResilience = null };

        AssetLiabilityRunHistory.Summarize(current).Currencies.Single().FundingHeadroom.Should().Be(60m);
        var delta = AssetLiabilityRunHistory.Compare(current, tighter).Currencies.Single();
        delta.FundingHeadroomBase.Should().Be(60m);
        delta.FundingHeadroomCompare.Should().Be(50m);
        AssetLiabilityRunHistory.Compare(earlier, current).Currencies.Single().FundingHeadroomBase.Should().BeNull();
    }

    private static AlmResolvedDiscount Flat(string currency, decimal rate)
        => new(new("FlatAnnualEffectiveAssumption", currency, "synthetic", null, null, null, null, rate),
            date => (decimal)Math.Pow(1d + (double)rate, -(date.DayNumber - Start.DayNumber) / 365d));

    private static AlmEngineInputs Inputs(AlmLiabilityCashFlowDto[] flows, AlmAssetPositionDto[] assets, AlmOpeningLiquidityDto[] opening)
    {
        var instant = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new("run", new("synthetic-tenant", "synthetic-company", "account", "book", "USD"), new(instant, Start, instant),
            Start, Start.AddDays(365), null, null, new("synthetic", "Synthetic obligations", "v1", "synthetic fixture", ["synthetic assumption"], flows),
            null, assets, opening, AlmBucketFrequency.Quarterly, 100m, [new(Start.AddYears(2), 0m)], 10m, [], instant);
    }

    private static AlmLiabilityCashFlowDto Flow(string id, int day, decimal? amount)
        => new(id, Start.AddDays(day), "USD", amount, AlmLiabilityBasis.Contractual, "Scheduled payment");

    private static AlmAssetPositionDto Asset(Guid id, params (int Day, decimal Amount)[] flows)
        => new(id, "USD", 1m, null, null, [], flows.Select(f => new AlmAssetCashFlowDto(id, Start.AddDays(f.Day), "USD", 0m, f.Amount, false)).ToArray(),
            false, true, []);
}
