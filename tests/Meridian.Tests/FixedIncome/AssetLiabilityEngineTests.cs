using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// ALM regression fixtures. Every expected value is worked by hand (or with plain Math) in the test,
/// never through the engine arithmetic under test.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilityEngineTests
{
    private static readonly Guid SecurityId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateOnly Start = new(2027, 1, 1);
    private static readonly AccountCashForecastScopeDto Scope = new("synthetic-tenant", "synthetic-company",
        Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("D"), Guid.Parse("22222222-2222-2222-2222-222222222222").ToString("D"), "USD");

    [Fact]
    public void FixtureA_TimingMismatch_FinalSurplusDoesNotHideTheJanuaryDeficit()
    {
        var asset = Asset("USD", null, null, [Receipt("USD", new(2027, 1, 15), 20_000m), Receipt("USD", new(2027, 2, 15), 80_000m)]);
        var result = AssetLiabilityEngine.Build(Inputs(
            Profile(Flow("jan", new(2027, 1, 20), "USD", 50_000m), Flow("feb", new(2027, 2, 20), "USD", 40_000m)),
            [asset], [new("USD", 10_000m, "synthetic settled statement")], horizon: new(2027, 2, 28)));

        var ladder = result.Ladders.Should().ContainSingle(l => l.Currency == "USD").Which;
        ladder.Buckets.Should().HaveCount(2);
        ladder.Buckets[0].End.Should().Be(new DateOnly(2027, 1, 31));
        ladder.Buckets[0].ClosingLiquidity.Should().Be(-20_000m);
        ladder.Buckets[0].BelowMinimum.Should().BeTrue();
        ladder.Buckets[1].ClosingLiquidity.Should().Be(20_000m);
        ladder.ClosingLiquidity.Should().Be(20_000m);
        ladder.FirstShortfallBucketEnd.Should().Be(new DateOnly(2027, 1, 31));
        ladder.LargestShortfall.Should().Be(20_000m);
        ladder.IsComplete.Should().BeTrue();
        result.Immunization.Single(c => c.Condition == "Every interim payment funded").Status.Should().Be(AlmCheckStatus.NotMet);
    }

    [Theory]
    [InlineData(AlmBucketFrequency.Monthly)]
    [InlineData(AlmBucketFrequency.Quarterly)]
    [InlineData(AlmBucketFrequency.Annual)]
    public void DatedShortfall_PreservesFirstBreachAndWorstDeficitAcrossReportingFrequencies(AlmBucketFrequency frequency)
    {
        var firstPayment = Start.AddDays(4);
        var profile = Profile(Flow("first", firstPayment, "USD", 80m), Flow("second", Start.AddDays(9), "USD", 40m));
        var asset = Asset("USD", null, null, [Receipt("USD", Start.AddDays(19), 150m)]);
        var result = AssetLiabilityEngine.Build(Inputs(profile, [asset], [new("USD", 60m, "statement", 10m)],
            horizon: new(2027, 4, 30)) with
        { Frequency = frequency });

        // Balances 60 -> -20 -> -60 -> 90. The worst gap against the reserve of 10 is 70.
        var ladder = result.Ladders.Single();
        ladder.FirstShortfallDate.Should().Be(firstPayment);
        ladder.FirstShortfallBucketEnd.Should().Be(ladder.Buckets[0].End);
        ladder.LargestShortfall.Should().Be(70m);
        ladder.Buckets[0].BelowMinimum.Should().BeFalse();
        ladder.ClosingLiquidity.Should().Be(90m);
        result.Immunization.Single(c => c.Condition == "Every interim payment funded").Status.Should().Be(AlmCheckStatus.NotMet);
    }

    [Fact]
    public void TwoBreachesInOneBucket_ExactReserveRecoveryAndSignedFlowsSplitEpisodes()
    {
        var profile = Profile(Flow("first", Start.AddDays(1), "USD", 15m),
            Flow("second", Start.AddDays(5), "USD", 4m));
        var asset = Asset("USD", null, null, [
            Receipt("USD", Start.AddDays(2), -3m),
            Receipt("USD", Start.AddDays(3), 8m),
            Receipt("USD", Start.AddDays(6), 4m)]);
        var ladder = AssetLiabilityEngine.Build(Inputs(profile, [asset], [new("USD", 20m, "statement", 10m)],
            horizon: Start.AddDays(10))).Ladders.Single();

        // Day-end balances 20, 5, 2, 10, 6, 10. Both breaches disappear from the close.
        ladder.Buckets.Single().BelowMinimum.Should().BeFalse();
        ladder.ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(Start.AddDays(1), 8m, Start.AddDays(2), Start.AddDays(3), AlmReserveBreachStatus.Recovered),
            new AlmReserveBreachEpisodeDto(Start.AddDays(5), 4m, Start.AddDays(5), Start.AddDays(6), AlmReserveBreachStatus.Recovered));
    }

    [Fact]
    public void MissingPayment_InterruptsOnlyTheActiveCurrency_EvenWithLaterReceipts()
    {
        var day = Start.AddDays(1);
        var profile = Profile(Flow("usd", day, "USD", 15m), Flow("eur", day, "EUR", 18m),
            Flow("unknown", day.AddDays(1), "USD", null));
        var later = Start.AddMonths(1);
        var result = AssetLiabilityEngine.Build(Inputs(profile,
            [Asset("USD", null, null, [Receipt("USD", later, 100m)]), Asset("EUR", null, null, [Receipt("EUR", later, 8m)])],
            [new("USD", 10m, "statement"), new("EUR", 10m, "statement")], horizon: later));

        result.Ladders.Single(l => l.Currency == "USD").ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(day, 5m, day, null, AlmReserveBreachStatus.Indeterminate));
        result.Ladders.Single(l => l.Currency == "EUR").ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(day, 8m, day, later, AlmReserveBreachStatus.Recovered));
    }

    [Fact]
    public void SameDateReceiptsAndPayments_AreNettedAtDayEndAgainstTheReserve()
    {
        var day = Start.AddDays(7);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("payment", day, "USD", 90m)),
            [Asset("USD", null, null, [Receipt("USD", day, 90m)])], [new("USD", 10m, "statement", 10m)],
            horizon: day));

        var ladder = result.Ladders.Single();
        ladder.FirstShortfallDate.Should().BeNull();
        ladder.LargestShortfall.Should().BeNull();
        ladder.ReserveBreachEpisodes.Should().BeEmpty();
        ladder.ClosingLiquidity.Should().Be(10m);
    }

    [Fact]
    public void OpeningReserveBreach_IsDatedEvenWhenALaterReceiptRestoresLiquidity()
    {
        var day = Start.AddDays(8);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("payment", day, "USD", 5m)),
            [Asset("USD", null, null, [Receipt("USD", day, 20m)])], [new("USD", 5m, "statement", 10m)],
            horizon: day));

        var ladder = result.Ladders.Single();
        ladder.FirstShortfallDate.Should().Be(Start);
        ladder.LargestShortfall.Should().Be(5m);
        ladder.ClosingLiquidity.Should().Be(20m);
    }

    [Fact]
    public void UnknownLaterInSameBucket_PreservesAnObservedEarlierShortfall()
    {
        var day = Start.AddDays(1);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("known", day, "USD", 12m),
            Flow("unknown", Start.AddDays(2), "USD", null), Flow("later", Start.AddDays(3), "USD", 1_000m)),
            [], [new("USD", 10m, "statement")], horizon: Start.AddDays(5)));

        var ladder = result.Ladders.Single();
        ladder.IsComplete.Should().BeFalse();
        ladder.FirstShortfallDate.Should().Be(day);
        ladder.LargestShortfall.Should().Be(2m);
        ladder.ClosingLiquidity.Should().BeNull();
        result.Immunization.Single(c => c.Condition == "Every interim payment funded").Status.Should().Be(AlmCheckStatus.NotMet);
    }

    [Fact]
    public void OverduePayment_IsChargedOnStartDateAndStartDateAssetReceiptIsNotCountedTwice()
    {
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("unsettled", Start.AddDays(-2), "USD", 25m)),
            [Asset("USD", null, null, [Receipt("USD", Start, 20m)])], [new("USD", 20m, "settled opening statement")],
            horizon: Start));

        var ladder = result.Ladders.Single();
        ladder.FirstShortfallDate.Should().Be(Start);
        ladder.LargestShortfall.Should().Be(5m);
        ladder.ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(Start, 5m, Start, null, AlmReserveBreachStatus.Open));
        ladder.Buckets.Single().AssetContractualReceipts.Should().Be(0m);
        ladder.Issues.Should().Contain(issue => issue.Contains("settled", StringComparison.Ordinal));
    }

    [Fact]
    public void UnavailableAssetSchedule_BlocksOnlyItsOwnCurrencyAssessment()
    {
        var day = Start.AddDays(5);
        var missing = Asset("USD", null, null, []) with { CashFlowsUnavailable = true };
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("dollars", day, "USD", 20m), Flow("euros", day, "EUR", 30m)),
            [missing], [new("USD", 10m, "statement"), new("EUR", 25m, "statement")], horizon: day));

        var usd = result.Ladders.Single(l => l.Currency == "USD");
        usd.IsComplete.Should().BeFalse();
        usd.ClosingLiquidity.Should().BeNull();
        usd.LargestShortfall.Should().BeNull();
        usd.Buckets.Single().NetFlow.Should().BeNull();
        var eur = result.Ladders.Single(l => l.Currency == "EUR");
        eur.IsComplete.Should().BeTrue();
        eur.FirstShortfallDate.Should().Be(day);
        eur.LargestShortfall.Should().Be(5m);
    }

    [Fact]
    public void FixtureB_PresentValue_KeepsContractualAmountAndEconomicValueDistinct()
    {
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("one-year", new(2028, 1, 1), "USD", 110_000m)), [],
            [new("USD", 0m, "none held")], discount: Flat(0.10m, "USD")));

        var flow = result.Liabilities.Should().ContainSingle().Which;
        flow.Amount.Should().Be(110_000m);
        flow.PresentValue!.Value.Should().BeApproximately(100_000m, 0.000001m);
        result.EconomicPositions.Single().LiabilityValue.Should().Be(100_000m);
        result.LiabilityDiscount!.Kind.Should().Be("FlatAnnualEffectiveAssumption");
    }

    [Fact]
    public void FixtureC_DurationMismatch_FirstOrderSurplusRisesWhenLiabilitiesAreLonger()
    {
        // Independent arithmetic: DV01 = PV × modified duration × 0.0001.
        const decimal assetDv01 = 1_200_000m * 5m * 0.0001m;      // 600
        const decimal liabilityDv01 = 1_000_000m * 8m * 0.0001m;  // 800
        (-assetDv01 * 100m).Should().Be(-60_000m);
        (-liabilityDv01 * 100m).Should().Be(-80_000m);

        AlmEconomics.FirstOrderSurplusChange(assetDv01, liabilityDv01, 100m).Should().Be(20_000m);
        (200_000m + AlmEconomics.FirstOrderSurplusChange(assetDv01, liabilityDv01, 100m)).Should().Be(220_000m);
        AlmEconomics.Duration(assetDv01, 1_200_000m).Should().Be(5m);
        AlmEconomics.Duration(liabilityDv01, 1_000_000m).Should().Be(8m);
        AlmEconomics.DurationGap(5m, 8m, 1_200_000m, 1_000_000m)!.Value.Should().BeApproximately(5m - 8m / 1.2m, 0.0000001m);
    }

    [Fact]
    public void FixtureC_Engine_LiabilityDurationAndFullRevaluationMatchIndependentFormulas()
    {
        // An eight-year zero-coupon liability under a 0% flat assumption: PV = amount; with the shared
        // continuous zero shift, DV01 = PV·sinh(0.0001·8) and the +100bp value is PV·e^(−0.08).
        var payment = Start.AddDays(365 * 8);
        var assetPv = 1_200_000m;
        var assetUp = assetPv * (decimal)Math.Exp(-0.05);
        var asset = Asset("USD", assetPv, 600m, [], ("parallel-up", assetUp), ("parallel-down", assetPv * (decimal)Math.Exp(0.05)), ("steepening", assetPv));
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("long", payment, "USD", 1_000_000m)), [asset],
            [new("USD", 0m, "none held")], discount: Flat(0m, "USD"), horizon: Start));

        var position = result.EconomicPositions.Single();
        position.LiabilityValue.Should().Be(1_000_000m);
        position.Surplus.Should().Be(200_000m);
        position.FundingRatio.Should().Be(1.2m);
        var expectedLiabilityDv01 = (decimal)(1_000_000d * Math.Sinh(0.0008));
        position.LiabilityDv01!.Value.Should().BeApproximately(expectedLiabilityDv01, 0.00001m);
        position.LiabilityDuration!.Value.Should().BeApproximately(8m, 0.00001m);
        position.FirstOrderSurplusChange!.Value.Should().BeApproximately(-(600m - expectedLiabilityDv01) * 100m, 0.01m);
        position.FirstOrderSurplusChange.Should().BePositive("a longer liability loses more value than the assets when rates rise");
        var up = position.Scenarios.Single(s => s.Scenario == "parallel-up");
        var expectedLiabilityUp = 1_000_000m * (decimal)Math.Exp(-0.08);
        up.LiabilityValue!.Value.Should().BeApproximately(expectedLiabilityUp, 0.01m);
        up.Surplus!.Value.Should().BeApproximately(assetUp - expectedLiabilityUp, 0.01m);
        result.Limitations.Should().Contain(l => l.Contains("approximation", StringComparison.Ordinal));
    }

    [Fact]
    public void FixtureD_FundingRatio_IsEconomicAndNotRegulatoryEvidence()
    {
        var asset = Asset("USD", 1_200_000m, 0m, []);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("one-year", new(2028, 1, 1), "USD", 1_100_000m)), [asset],
            [new("USD", 0m, "none held")], discount: Flat(0.10m, "USD"), horizon: Start));

        var position = result.EconomicPositions.Single();
        position.FundingRatio.Should().Be(1.2m);
        position.Surplus.Should().Be(200_000m);
        result.Limitations.Should().Contain(l => l.Contains("not book values", StringComparison.Ordinal)
            && l.Contains("statutory surplus", StringComparison.Ordinal) && l.Contains("regulatory capital", StringComparison.Ordinal));
        result.Immunization.Single(c => c.Condition == "Present-value coverage").Status.Should().Be(AlmCheckStatus.Met);
    }

    [Fact]
    public void FixtureE_CurrencySpecificFunding_EurGapIsNotCoveredByUsdCash()
    {
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("eur-payment", new(2027, 1, 10), "EUR", 35_000m)), [],
            [new("USD", 100_000m, "synthetic USD statement"), new("EUR", 20_000m, "synthetic EUR statement")], horizon: new(2027, 1, 31)));

        var eur = result.Ladders.Single(l => l.Currency == "EUR");
        eur.ClosingLiquidity.Should().Be(-15_000m);
        eur.LargestShortfall.Should().Be(15_000m);
        result.Ladders.Single(l => l.Currency == "USD").ClosingLiquidity.Should().Be(100_000m);
        result.Limitations.Should().Contain(l => l.Contains("never netted", StringComparison.Ordinal));
    }

    [Fact]
    public void FixtureF_UnavailableAmountAndDiscount_StayUnavailableInsteadOfZero()
    {
        var profile = Profile(Flow("known", new(2027, 1, 10), "USD", 1_000m), Flow("unknown", new(2027, 2, 10), "USD", null),
            Flow("later", new(2027, 3, 10), "USD", 500m));
        var result = AssetLiabilityEngine.Build(Inputs(profile, [], [new("USD", 10_000m, "statement")], horizon: new(2027, 3, 31)));

        var ladder = result.Ladders.Single();
        ladder.Buckets[0].ClosingLiquidity.Should().Be(9_000m);
        ladder.Buckets[1].UnavailableLiabilityFlows.Should().Be(1);
        ladder.Buckets[1].ClosingLiquidity.Should().BeNull();
        ladder.Buckets[2].ClosingLiquidity.Should().BeNull();
        ladder.IsComplete.Should().BeFalse();
        var position = result.EconomicPositions.Single();
        position.LiabilityValue.Should().BeNull("no discount basis was selected and one amount is unavailable");
        position.FundingRatio.Should().BeNull();
        position.Surplus.Should().BeNull();
        result.Liabilities.Should().OnlyContain(f => f.PresentValue == null);
        result.IsComplete.Should().BeFalse();
        result.Immunization.Single(c => c.Condition == "Every interim payment funded").Status.Should().Be(AlmCheckStatus.Unavailable);
    }

    [Fact]
    public void DiscountBasisInAnotherCurrency_IsNotAppliedToForeignLiabilities()
    {
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("eur", new(2028, 1, 1), "EUR", 100m)), [],
            [new("EUR", 0m, "none")], discount: Flat(0.03m, "USD")));
        result.Liabilities.Single().PresentValue.Should().BeNull();
        result.Liabilities.Single().Issue.Should().Contain("no EUR discount basis");
    }

    [Fact]
    public void NegativeFlatRate_ValuesLiabilityAboveItsAmount()
    {
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("one-year", new(2028, 1, 1), "USD", 100_000m)), [],
            [new("USD", 0m, "none")], discount: Flat(-0.005m, "USD")));
        result.Liabilities.Single().PresentValue!.Value.Should().BeApproximately(100_000m / 0.995m, 0.0001m);
    }

    [Fact]
    public void OptionalAssetsAndProjectedLiabilities_AreFlaggedInTheImmunizationChecks()
    {
        var asset = Asset("USD", 100m, 0.01m, [], ("parallel-up", 99m), ("parallel-down", 101m), ("steepening", 100m)) with { HasEmbeddedOptionality = true };
        var profile = Profile(Flow("benefit", new(2028, 1, 1), "USD", 100m) with { Basis = AlmLiabilityBasis.Projected }) with
        { Assumptions = ["Synthetic projection: level benefit, no lapse modeled"] };
        var result = AssetLiabilityEngine.Build(Inputs(profile, [asset], [new("USD", 0m, "none")], discount: Flat(0m, "USD")));
        result.Immunization.Single(c => c.Condition == "No embedded asset optionality").Status.Should().Be(AlmCheckStatus.NotMet);
        result.Immunization.Single(c => c.Condition == "Liability amounts are contractual").Status.Should().Be(AlmCheckStatus.NotMet);
        result.Limitations.Should().Contain(l => l.Contains("not confirmed obligations", StringComparison.Ordinal));
    }

    [Fact]
    public void ProfileValidation_RefusesProjectionsWithoutAssumptionsAndNegativePayments()
    {
        AssetLiabilityEngine.ValidateProfile(Profile(Flow("p", Start, "USD", 1m) with { Basis = AlmLiabilityBasis.Projected }))
            .Should().Contain(e => e.Contains("assumptions", StringComparison.Ordinal));
        AssetLiabilityEngine.ValidateProfile(Profile(Flow("n", Start, "USD", -1m))).Should().Contain(e => e.Contains("negative", StringComparison.Ordinal));
        AssetLiabilityEngine.ValidateProfile(Profile(Flow("d", Start, "USD", 1m), Flow("d", Start, "USD", 2m)))
            .Should().Contain(e => e.Contains("more than once", StringComparison.Ordinal));
    }

    [Fact]
    public void History_RevisedProfileIsANewRunAndTheEarlierRunKeepsItsOriginalProjection()
    {
        var original = Profile(Flow("benefit", new(2028, 1, 1), "USD", 110_000m));
        var revised = original with { Version = "v2", Flows = [Flow("benefit", new(2028, 1, 1), "USD", 121_000m)] };
        var first = AssetLiabilityEngine.Build(Inputs(original, [], [new("USD", 0m, "none")], discount: Flat(0.10m, "USD")) with { RunId = "run-1" });
        var second = AssetLiabilityEngine.Build(Inputs(revised, [], [new("USD", 0m, "none")], discount: Flat(0.10m, "USD")) with { RunId = "run-2" });

        first.LiabilityProfileContentSha256.Should().NotBe(second.LiabilityProfileContentSha256);
        AssetLiabilityEngine.ProfileContentSha256(original).Should().Be(first.LiabilityProfileContentSha256);
        var comparison = AssetLiabilityRunHistory.Compare(first, second);
        comparison.LiabilityProfileChanged.Should().BeTrue();
        comparison.HoldingsChanged.Should().BeFalse();
        comparison.DiscountBasisChanged.Should().BeFalse();
        var usd = comparison.Currencies.Single();
        usd.SurplusBase!.Value.Should().BeApproximately(-100_000m, 0.01m);
        usd.SurplusCompare!.Value.Should().BeApproximately(-110_000m, 0.01m);
        comparison.Notes.Should().Contain(n => n.Contains("keeps its original projection", StringComparison.Ordinal));
        first.EconomicPositions.Single().LiabilityValue.Should().Be(100_000m, "the earlier run is not rewritten by the revision");
    }

    [Fact]
    public void KeyRatePillars_SumToAParallelShiftAtEveryDate()
    {
        var keyRates = AlmEconomics.KeyRates(Start, [10, 1, 5, 2]);
        keyRates.Select(k => k.Tenor).Should().Equal("1Y", "2Y", "5Y", "10Y");
        foreach (var date in new[] { Start, Start.AddMonths(6), Start.AddYears(3), Start.AddDays(2_000), Start.AddYears(10), Start.AddYears(40) })
            Enumerable.Range(0, keyRates.Count).Sum(k => AlmEconomics.PillarShiftBps(AlmEconomics.KeyRatePillars(keyRates, k, 1m), date))
                .Should().Be(1m, "triangular key-rate bumps partition a 1bp parallel shift on {0:yyyy-MM-dd}", date);
    }

    [Fact]
    public void ParallelDv01Match_ConcealsKeyRateMismatch_BarbellAgainstABulletLiability()
    {
        // A 10-year zero-coupon liability under a 0% flat assumption sits entirely on the 10Y vertex:
        // its key-rate DV01 there is amount × sinh(0.0001 × t) with t = 3653/365 years (ACT/365).
        var payment = Start.AddYears(10);
        var years = (payment.DayNumber - Start.DayNumber) / 365d;
        var liabilityDv01 = (decimal)(1_000_000d * Math.Sinh(0.0001 * years));
        // A synthetic barbell with the same total DV01, split between the 2Y and 30Y vertices.
        var asset = Asset("USD", 1_000_000m, liabilityDv01, [], ("parallel-up", 1m), ("parallel-down", 1m), ("steepening", 1m)) with
        {
            KeyRateDv01s = [new("2Y", liabilityDv01 / 2m), new("10Y", 0m), new("30Y", liabilityDv01 / 2m)]
        };
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("bullet", payment, "USD", 1_000_000m)), [asset],
            [new("USD", 0m, "none held")], discount: Flat(0m, "USD"), horizon: Start) with
        { KeyRates = AlmEconomics.KeyRates(Start, [2, 10, 30]) });

        var position = result.EconomicPositions.Single();
        position.LiabilityDv01!.Value.Should().BeApproximately(liabilityDv01, 0.00001m);
        var keyRates = position.KeyRates!;
        keyRates.Select(k => k.Tenor).Should().Equal("2Y", "10Y", "30Y");
        keyRates[0].LiabilityDv01.Should().Be(0m);
        keyRates[1].LiabilityDv01!.Value.Should().BeApproximately(liabilityDv01, 0.00001m);
        keyRates[2].LiabilityDv01.Should().Be(0m);
        keyRates.Sum(k => k.LiabilityDv01!.Value).Should().BeApproximately(position.LiabilityDv01.Value, 0.00001m);
        keyRates[1].NetDv01!.Value.Should().BeApproximately(-liabilityDv01, 0.00001m);
        keyRates[0].NetDv01!.Value.Should().BeApproximately(liabilityDv01 / 2m, 0.00001m);

        result.Immunization.Single(c => c.Condition == "Dollar-duration match").Status.Should().Be(AlmCheckStatus.Met);
        var keyRateCheck = result.Immunization.Single(c => c.Condition == "Key-rate exposures matched");
        keyRateCheck.Status.Should().Be(AlmCheckStatus.NotMet, "a parallel DV01 match does not hedge a non-parallel move");
        keyRateCheck.Detail.Should().Contain("10Y");
        result.Limitations.Should().Contain(l => l.Contains("Key-rate DV01s", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingAssetKeyRate_LeavesTheProfileAndCheckUnavailable()
    {
        var asset = Asset("USD", 100m, 0.01m, [], ("parallel-up", 99m), ("parallel-down", 101m), ("steepening", 100m)) with
        {
            KeyRateDv01s = [new("2Y", null), new("10Y", 0.01m)]
        };
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("p", Start.AddYears(5), "USD", 100m)), [asset],
            [new("USD", 0m, "none")], discount: Flat(0m, "USD"), horizon: Start) with
        { KeyRates = AlmEconomics.KeyRates(Start, [2, 10]) });

        result.EconomicPositions.Single().KeyRates![0].AssetDv01.Should().BeNull();
        result.EconomicPositions.Single().KeyRates![0].NetDv01.Should().BeNull();
        result.Immunization.Single(c => c.Condition == "Key-rate exposures matched").Status.Should().Be(AlmCheckStatus.Unavailable);
        result.EconomicPositions.Single().IsComplete.Should().BeFalse("a requested key rate could not be repriced");
        result.EconomicPositions.Single().Issues.Should().Contain(i => i.Contains("2Y", StringComparison.Ordinal));
        result.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(AlmBucketFrequency.Annual)]
    [InlineData(AlmBucketFrequency.Quarterly)]
    [InlineData(AlmBucketFrequency.Monthly)]
    public void NegativeReinvestment_EqualityAtOneYearIsStillFunded(AlmBucketFrequency frequency)
    {
        // A 50% annual decline leaves exactly the 50 reserve on day 365.
        var day = Start.AddDays(370);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("payment", day, "USD", 1m)),
            [Asset("USD", null, null, [Receipt("USD", day, 10m)])], [new("USD", 100m, "statement", 50m)],
            horizon: day) with
        { Frequency = frequency, Reinvestment = [new("USD", -0.50m, "Negative rate")] });

        result.Ladders.Single().Reinvestment!.FirstShortfallDate.Should().Be(Start.AddDays(366));
    }

    [Fact]
    public void NegativeReinvestment_ReportsFirstBreachBeforeAReceiptRestoresLiquidity()
    {
        var day = Start.AddDays(5);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("payment", day, "USD", 1m)),
            [Asset("USD", null, null, [Receipt("USD", day, 10m)])], [new("USD", 100m, "statement", 99.90m)],
            horizon: day) with
        { Reinvestment = [new("USD", -0.50m, "Negative rate")] });

        var path = result.Ladders.Single().Reinvestment!;
        path.FirstShortfallDate.Should().Be(Start.AddDays(1));
        path.LargestShortfall.Should().Be(0.66m);
        path.ClosingLiquidity.Should().BeGreaterThan(99.90m);
    }

    [Fact]
    public void Reinvestment_IsASeparateHypotheticalPath_AndTheContractualFundingCheckIgnoresIt()
    {
        // 100,000 settled at a declared 10% annual-effective rate for 365 days grows to 110,000 before a
        // 105,000 payment. The contractual ladder, with no reinvestment, is 5,000 short.
        var payment = Start.AddDays(365);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("due", payment, "USD", 105_000m)), [],
            [new("USD", 100_000m, "synthetic statement")], horizon: payment) with
        { Reinvestment = [new("USD", 0.10m, "Synthetic 10% reinvestment assumption")] });

        var ladder = result.Ladders.Single();
        ladder.ClosingLiquidity.Should().Be(-5_000m);
        ladder.ReserveBreachEpisodes.Should().ContainSingle().Which.Status.Should().Be(AlmReserveBreachStatus.Open);
        ladder.LargestShortfall.Should().Be(5_000m);
        var path = ladder.Reinvestment!;
        path.Label.Should().Be("Synthetic 10% reinvestment assumption");
        path.ReinvestmentIncome!.Value.Should().BeApproximately(10_000m, 0.01m);
        path.ClosingLiquidity!.Value.Should().BeApproximately(5_000m, 0.01m);
        path.FirstShortfallDate.Should().BeNull();
        path.FundingDependsOnReinvestment.Should().BeTrue();
        ladder.Buckets.Sum(b => b.ReinvestmentIncome!.Value).Should().BeApproximately(10_000m, 0.05m);
        ladder.Buckets[0].ReinvestedClosingLiquidity!.Value.Should().BeApproximately(100_000m * (decimal)Math.Pow(1.1, 30 / 365d), 0.01m);
        result.Immunization.Single(c => c.Condition == "Every interim payment funded").Status.Should().Be(AlmCheckStatus.NotMet);
        result.Limitations.Should().Contain(l => l.Contains("deficits are neither funded nor charged", StringComparison.Ordinal));
    }

    [Fact]
    public void Reinvestment_DoesNotAccrueOnDeficits_OrApplyToOtherCurrencies()
    {
        // Balances: 0 → −50 on day 10 → +50 on day 100 (the horizon). Nothing is positive before the horizon.
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("due", Start.AddDays(10), "USD", 50m), Flow("eur", Start.AddDays(10), "EUR", 1m)),
            [Asset("USD", null, null, [Receipt("USD", Start.AddDays(100), 100m)])], [new("USD", 0m, "statement"), new("EUR", 10m, "statement")],
            horizon: Start.AddDays(100)) with
        { Reinvestment = [new("USD", 0.10m, "Synthetic assumption")] });

        var usd = result.Ladders.Single(l => l.Currency == "USD").Reinvestment!;
        usd.ReinvestmentIncome.Should().Be(0m);
        usd.LargestShortfall.Should().Be(50m);
        usd.FundingDependsOnReinvestment.Should().BeFalse();
        result.Ladders.Single(l => l.Currency == "EUR").Reinvestment.Should().BeNull();
        result.Ladders.Single(l => l.Currency == "EUR").Buckets.Should().OnlyContain(b => b.ReinvestedClosingLiquidity == null);
    }

    [Theory]
    [InlineData(AlmBucketFrequency.Monthly)]
    [InlineData(AlmBucketFrequency.Annual)]
    public void NegativeReinvestmentRate_DetectsAReserveBreachBetweenMovements(AlmBucketFrequency frequency)
    {
        // 100 decays at −50% a year: 100 × 0.5^(d/365) < 99 first when d > 365·ln(0.99)/ln(0.5) ≈ 5.29, i.e. day 6.
        // The lowest end-of-day balance is on day 19, before the day-20 receipt restores it.
        var firstBreachDay = (int)Math.Floor(365d * Math.Log(0.99) / Math.Log(0.5)) + 1;
        firstBreachDay.Should().Be(6);
        var lowest = 100m * (decimal)Math.Pow(0.5, 19 / 365d);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("later", Start.AddDays(200), "USD", 1m)),
            [Asset("USD", null, null, [Receipt("USD", Start.AddDays(20), 100m)])], [new("USD", 100m, "statement", 99m)],
            horizon: Start.AddDays(30)) with
        { Frequency = frequency, Reinvestment = [new("USD", -0.5m, "Synthetic negative-rate assumption")] });

        var ladder = result.Ladders.Single();
        ladder.FirstShortfallDate.Should().BeNull("contractually liquidity never falls below 100");
        ladder.Reinvestment!.FirstShortfallDate.Should().Be(Start.AddDays(firstBreachDay));
        ladder.Reinvestment.LargestShortfall!.Value.Should().BeApproximately(99m - lowest, 0.01m);
        ladder.Reinvestment.FundingDependsOnReinvestment.Should().BeFalse();
    }

    [Fact]
    public void Reinvestment_StaysUnavailableAfterAnUnavailablePayment()
    {
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("unknown", Start.AddDays(40), "USD", null)), [],
            [new("USD", 1_000m, "statement")], horizon: Start.AddDays(90)) with
        { Reinvestment = [new("USD", 0.05m, "Synthetic assumption")] });

        var ladder = result.Ladders.Single();
        ladder.Reinvestment!.ClosingLiquidity.Should().BeNull();
        ladder.Reinvestment.ReinvestmentIncome.Should().BeNull();
        ladder.Reinvestment.FundingDependsOnReinvestment.Should().BeNull();
        ladder.Buckets[0].ReinvestedClosingLiquidity.Should().NotBeNull();
        ladder.Buckets[^1].ReinvestedClosingLiquidity.Should().BeNull();
    }

    private static AlmEngineInputs Inputs(AlmLiabilityProfileDto profile, IReadOnlyList<AlmAssetPositionDto> assets,
        IReadOnlyList<AlmOpeningLiquidityDto> opening, AlmResolvedDiscount? discount = null, DateOnly? horizon = null)
        => new("run", Scope, new(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), Start, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Start, horizon ?? new DateOnly(2028, 1, 31), null, null, profile, discount, assets, opening, AlmBucketFrequency.Monthly, 100m,
            [new(Start.AddYears(2), -25m), new(Start.AddYears(10), 25m)], 10m, [], new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private static AlmResolvedDiscount Flat(decimal rate, string currency)
        => new(new("FlatAnnualEffectiveAssumption", currency, "synthetic flat assumption", null, null, null, null, rate),
            date => (decimal)Math.Pow((double)(1m + rate), -(date.DayNumber - Start.DayNumber) / 365d));

    private static AlmLiabilityProfileDto Profile(params AlmLiabilityCashFlowDto[] flows)
        => new("synthetic-profile", "Synthetic obligations", "v1", "synthetic fixture", [], flows);

    private static AlmLiabilityCashFlowDto Flow(string id, DateOnly date, string currency, decimal? amount)
        => new(id, date, currency, amount, AlmLiabilityBasis.Contractual, "Scheduled payment");

    private static AlmAssetCashFlowDto Receipt(string currency, DateOnly date, decimal amount)
        => new(SecurityId, date, currency, 0m, amount, false);

    private static AlmAssetPositionDto Asset(string currency, decimal? pv, decimal? dv01, IReadOnlyList<AlmAssetCashFlowDto> flows,
        params (string Name, decimal Value)[] scenarios)
        => new(SecurityId, currency, 1m, pv, dv01, scenarios.Select(s => new BondPortfolioScenarioValue(s.Name, s.Value, s.Value - pv)).ToArray(),
            flows, false, true, []);
}
