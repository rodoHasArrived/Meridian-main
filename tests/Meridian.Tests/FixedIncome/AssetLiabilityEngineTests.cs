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
    public void SameDateReceiptsAndPayments_AreNettedAtDayEndAgainstTheReserve()
    {
        var day = Start.AddDays(7);
        var result = AssetLiabilityEngine.Build(Inputs(Profile(Flow("payment", day, "USD", 90m)),
            [Asset("USD", null, null, [Receipt("USD", day, 90m)])], [new("USD", 10m, "statement", 10m)],
            horizon: day));

        var ladder = result.Ladders.Single();
        ladder.FirstShortfallDate.Should().BeNull();
        ladder.LargestShortfall.Should().BeNull();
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
