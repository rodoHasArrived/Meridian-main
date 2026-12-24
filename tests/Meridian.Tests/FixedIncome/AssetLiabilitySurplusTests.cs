using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Surplus attribution between retained runs, cash-inclusive coverage, convexity and spread risk. Expected
/// values are worked by hand or with plain Math, never through the arithmetic under test.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilitySurplusTests
{
    private static readonly DateOnly Start = new(2027, 1, 1);
    // 365 and 730 days after Start, so ACT/365 gives exactly one and two years.
    private static readonly DateOnly OneYear = new(2028, 1, 1);
    private static readonly DateOnly TwoYears = new(2028, 12, 31);
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid C = Guid.Parse("cccccccc-0000-0000-0000-000000000003");

    [Fact]
    public void Attribution_SplitsAYearOfChanges_IntoHandWorkedAdditiveEffects()
    {
        // Base at 10%: 110 in one year and 121 in two years are each worth 100.
        var first = Run(Start, 0.10m, 10m, [Flow("due", OneYear, 110m), Flow("benefit", TwoYears, 121m)],
            [Bond(A, 100m, 90m), Bond(B, 50m, 50m, OneYear)]);
        // One year later: "due" has left the profile, "benefit" doubled and the rate is 21%, so 242 is worth 200.
        var second = Run(OneYear, 0.21m, 5m, [Flow("benefit", TwoYears, 242m)], [Bond(A, 150m, 150m), Bond(C, 30m, 30m)]);

        var result = Attribute(first, second, 0.10m);

        result.IsAvailable.Should().BeTrue();
        result.IncludesSettledCash.Should().BeTrue();
        result.SurplusBase.Should().Be(-50m, "90 + 50 + 10 cash - 200");
        result.SurplusCompare.Should().Be(-15m, "150 + 30 + 5 cash - 200");
        result.Change.Should().Be(35m);
        result.Effects.Select(e => (e.Effect, e.Amount)).Should().Equal(
            (AlmSurplusEffect.HoldingsChange, 25m),          // +50 face at 0.90, -50 matured, +30 new
            (AlmSurplusEffect.AssetRevaluation, 15m),        // 150 - 150 × 0.90
            (AlmSurplusEffect.SettledCash, -5m),
            (AlmSurplusEffect.LiabilitiesDue, 100m),
            (AlmSurplusEffect.LiabilityRevision, -100m),     // (242 - 121) / 1.21
            (AlmSurplusEffect.LiabilityTimePassage, -20m),   // 242/1.1 - 242/1.21
            (AlmSurplusEffect.LiabilityDiscountBasis, 20m)); // 242/1.21 - 242/1.1
        result.Effects[0].Detail.Should().Be("1 added, 0 removed, 1 past final scheduled receipt, 1 with changed face.");
        result.Effects.Single(e => e.Effect == AlmSurplusEffect.LiabilityRevision).Detail.Should().StartWith("0 added, 0 removed, 1 re-dated");
    }

    [Fact]
    public void Attribution_RenumberedArrangementFlows_AreNotReportedAsRevisions()
    {
        var first = Run(Start, 0.10m, 0m, [Flow("arrangement-1", OneYear, 110m), Flow("arrangement-2", TwoYears, 121m)], []);
        var second = Run(OneYear, 0.10m, 0m, [Flow("arrangement-1", TwoYears, 121m)], []);

        var effects = Attribute(first, second, 0.10m).Effects.ToDictionary(e => e.Effect, e => e.Amount);

        effects[AlmSurplusEffect.LiabilitiesDue].Should().Be(100m);
        effects[AlmSurplusEffect.LiabilityRevision].Should().Be(0m);
        effects[AlmSurplusEffect.LiabilityTimePassage].Should().Be(-10m, "121 grows from 100 to 110 as one year unwinds");
        effects[AlmSurplusEffect.LiabilityDiscountBasis].Should().Be(0m);
    }

    [Fact]
    public void Attribution_RedatedFlow_IsARevisionOnTheBaseBasis()
    {
        var first = Run(Start, 0.10m, 0m, [Flow("benefit", TwoYears, 121m)], []);
        var second = Run(Start, 0.10m, 0m, [Flow("benefit", OneYear, 121m)], []);
        var result = Attribute(first, second, 0.10m);
        result.Change.Should().Be(-10m);
        result.Effects.Single(e => e.Amount != 0m).Effect.Should().Be(AlmSurplusEffect.LiabilityRevision);
    }

    [Fact]
    public void Attribution_RoundingIsExplicit_AndEffectsAlwaysSumToTheReportedChange()
    {
        var first = Run(Start, 0.0317m, 0.333m, [Flow("a", OneYear, 100.17m), Flow("b", TwoYears, 77.77m)], [Bond(A, 3m, 10.004m)]);
        var second = Run(OneYear, 0.0411m, 0.338m, [Flow("b", TwoYears, 78.13m)], [Bond(A, 7m, 23.3466m)]);
        var result = Attribute(first, second, 0.0317m);
        result.Effects.Sum(e => e.Amount).Should().Be(result.Change);
        (result.SurplusCompare - result.SurplusBase).Should().Be(result.Change);
    }

    [Fact]
    public void Attribution_WithoutSufficientEvidence_IsUnavailableRatherThanPartial()
    {
        var first = Run(Start, 0.10m, 0m, [Flow("benefit", TwoYears, 121m)], [Bond(A, 100m, 90m)]);
        var second = Run(OneYear, 0.10m, 0m, [Flow("benefit", TwoYears, 121m)], [Bond(A, 100m, 95m)]);

        Refused(Attribute(second, first, 0.10m), "starts after the compared run");
        Refused(Attribute(first, second, 0.11m), "cannot be reproduced");
        Refused(AssetLiabilitySurplusAttribution.Build(first, second, new Dictionary<string, AlmRetainedFactor>
        { ["USD"] = new(null, "The curve is gone.") }).Single(), "The curve is gone.");
        Refused(AssetLiabilitySurplusAttribution.Build(first, second, new Dictionary<string, AlmRetainedFactor>
        { ["EUR"] = new((_, _) => 1m, null) }).Single(), "no USD liability discount basis");
        Refused(Attribute(first, Run(OneYear, 0.10m, 0m, [Flow("benefit", TwoYears, null)], []), 0.10m), "liability flow has no retained");
        Refused(Attribute(first, Run(OneYear, 0.10m, 0m, [Flow("benefit", TwoYears, 121m)], [Bond(A, 100m, null)]), 0.10m), "holding has no retained");
        var altered = second with { Assets = [second.Assets[0] with { PresentValue = 96m }] };
        Refused(Attribute(first, altered, 0.10m), "do not reconcile");

        static void Refused(AlmSurplusAttributionDto result, string reason)
        {
            result.IsAvailable.Should().BeFalse();
            result.Effects.Should().BeEmpty();
            result.Change.Should().BeNull();
            result.Notes.Should().ContainSingle().Which.Should().Contain(reason);
        }
    }

    [Fact]
    public void Attribution_WithoutCashInBothRuns_AttributesBondsAndLiabilitiesOnlyAndSaysSo()
    {
        var first = Run(Start, 0.10m, null, [Flow("benefit", OneYear, 110m)], [Bond(A, 100m, 90m)]);
        var second = Run(Start, 0.10m, 40m, [Flow("benefit", OneYear, 110m)], [Bond(A, 100m, 95m)]);
        var result = Attribute(first, second, 0.10m);
        result.IncludesSettledCash.Should().BeFalse();
        result.Change.Should().Be(5m);
        result.Effects.Should().NotContain(e => e.Effect == AlmSurplusEffect.SettledCash);
        result.Notes.Should().Contain(n => n.Contains("cash is not available in both runs", StringComparison.Ordinal));
    }

    [Fact]
    public void SettledCash_CoversALiabilityThatBondsAloneDoNot_WithoutChangingTheBondOnlyMeasures()
    {
        var result = Run(Start, 0.10m, 90m, [Flow("benefit", OneYear, 110m)], [Bond(A, 30m, 30m)]);
        var position = result.EconomicPositions.Single();
        position.Surplus.Should().Be(-70m);
        position.FundingRatio.Should().Be(0.3m);
        position.SettledCash.Should().Be(90m);
        position.SurplusIncludingCash.Should().Be(20m);
        position.FundingRatioIncludingCash.Should().Be(1.2m);
        Check(result, "Present-value coverage").Should().Be(AlmCheckStatus.NotMet);
        Check(result, "Present-value coverage including settled cash").Should().Be(AlmCheckStatus.Met);

        var withoutCash = Run(Start, 0.10m, null, [Flow("benefit", OneYear, 110m)], [Bond(A, 30m, 30m)]);
        withoutCash.EconomicPositions.Single().SurplusIncludingCash.Should().BeNull("missing cash evidence is not zero cash");
        withoutCash.Immunization.Should().NotContain(c => c.Condition == "Present-value coverage including settled cash");
    }

    [Theory]
    [InlineData(true, AlmCheckStatus.Met)]
    [InlineData(false, AlmCheckStatus.NotMet)]
    public void Convexity_DistinguishesDurationMatchedBarbellAndBullet(bool barbellAssets, AlmCheckStatus expected)
    {
        // At 0% both sides are worth 1,000 with duration 5: 500 at 1 year plus 500 at 9 years, or 1,000 at 5 years.
        static double Barbell(double shift) => 500d * Math.Exp(-shift) + 500d * Math.Exp(-9d * shift);
        static double Bullet(double shift) => 1_000d * Math.Exp(-5d * shift);
        Func<double, double> assetValue = barbellAssets ? Barbell : Bullet;
        Func<double, double> liabilityValue = barbellAssets ? Bullet : Barbell;
        AlmLiabilityCashFlowDto[] flows = barbellAssets
            ? [Flow("bullet", Start.AddDays(5 * 365), 1_000m)]
            : [Flow("near", Start.AddDays(365), 500m), Flow("far", Start.AddDays(9 * 365), 500m)];
        var bond = Bond(A, 1_000m, 1_000m) with
        {
            Dv01 = 0.5m,
            Scenarios = [Scenario("parallel-up", assetValue(0.01)), Scenario("parallel-down", assetValue(-0.01)), Scenario("steepening", 1_000d)]
        };

        var result = Run(Start, 0m, 0m, flows, [bond]);

        var position = result.EconomicPositions.Single();
        Check(result, "Dollar-duration match").Should().Be(AlmCheckStatus.Met);
        Check(result, "Asset convexity covers liability convexity").Should().Be(expected);
        position.AssetConvexity!.Value.Should().BeApproximately(Curvature(assetValue), 0.0001m);
        position.LiabilityConvexity!.Value.Should().BeApproximately(Curvature(liabilityValue), 0.0001m);
        var symmetric = assetValue(0.01) + assetValue(-0.01) - liabilityValue(0.01) - liabilityValue(-0.01);
        position.SymmetricShockSurplusChange!.Value.Should().BeApproximately((decimal)symmetric, 0.005m);

        static decimal Curvature(Func<double, double> value) => (decimal)((value(0.01) + value(-0.01) - 2_000d) / 1_000d / 0.0001d);
    }

    [Fact]
    public void Convexity_IsUnavailableWhenAHoldingLacksAComparableRevaluation()
    {
        var result = Run(Start, 0m, 0m, [Flow("bullet", OneYear, 100m)], [Bond(A, 100m, 100m) with { Scenarios = [] }]);
        result.EconomicPositions.Single().AssetConvexity.Should().BeNull();
        Check(result, "Asset convexity covers liability convexity").Should().Be(AlmCheckStatus.Unavailable);
    }

    [Fact]
    public void SpreadWidening_MovesAssetsOnly_AndAnUncalibratedHoldingLeavesItUnavailable()
    {
        var bond = Bond(A, 100m, 105m);
        var widened = bond with { Scenarios = [.. bond.Scenarios, new(AssetLiabilityEngine.SpreadScenario, 97m, -8m)] };
        AlmLiabilityCashFlowDto[] flows = [Flow("benefit", OneYear, 110m)];

        var result = Run(Start, 0.10m, 0m, flows, [widened], spreadBps: 150m);
        result.EconomicPositions.Single().Scenarios.Single(s => s.Scenario == AssetLiabilityEngine.SpreadScenario)
            .Should().Be(new AlmScenarioDto(AssetLiabilityEngine.SpreadScenario, 97m, 100m, -3m, -8m));
        Check(result, "Surplus under asset spread widening 150bp").Should().Be(AlmCheckStatus.NotMet);

        var uncalibrated = Run(Start, 0.10m, 0m, flows, [bond], spreadBps: 150m);
        Check(uncalibrated, "Surplus under asset spread widening 150bp").Should().Be(AlmCheckStatus.Unavailable);
        uncalibrated.IsComplete.Should().BeFalse();

        var notRequested = Run(Start, 0.10m, 0m, flows, [widened]);
        notRequested.EconomicPositions.Single().Scenarios.Should().NotContain(s => s.Scenario == AssetLiabilityEngine.SpreadScenario);
    }

    private static AlmCheckStatus Check(AssetLiabilityAnalysisResult result, string condition)
        => result.Immunization.Single(c => c.Condition == condition).Status;

    private static AlmSurplusAttributionDto Attribute(AssetLiabilityAnalysisResult first, AssetLiabilityAnalysisResult second, decimal baseRate)
        => AssetLiabilitySurplusAttribution.Build(first, second, new Dictionary<string, AlmRetainedFactor>
        { ["USD"] = new((valuation, payment) => Factor(baseRate, valuation, payment), null) }).Single();

    private static decimal? Factor(decimal rate, DateOnly valuation, DateOnly payment)
        => payment <= valuation ? 1m : (decimal)Math.Pow(1d + (double)rate, -(payment.DayNumber - valuation.DayNumber) / 365d);

    private static AlmLiabilityCashFlowDto Flow(string id, DateOnly date, decimal? amount)
        => new(id, date, "USD", amount, AlmLiabilityBasis.Contractual, "Scheduled payment");

    private static BondPortfolioScenarioValue Scenario(string name, double value) => new(name, (decimal)value, null);

    private static AlmAssetPositionDto Bond(Guid id, decimal face, decimal? value, DateOnly? finalReceipt = null)
        => new(id, "USD", face, value, 0m, value is not { } pv ? [] : [Scenario("parallel-up", (double)pv), Scenario("parallel-down", (double)pv),
            Scenario("steepening", (double)pv)], [new(id, finalReceipt ?? new DateOnly(2030, 1, 1), "USD", 0m, face, false)], false, true, []);

    private static AssetLiabilityAnalysisResult Run(DateOnly start, decimal rate, decimal? cash, IReadOnlyList<AlmLiabilityCashFlowDto> flows,
        IReadOnlyList<AlmAssetPositionDto> assets, decimal? spreadBps = null)
    {
        var instant = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return AssetLiabilityEngine.Build(new("run-" + start.DayNumber, new AccountCashForecastScopeDto("synthetic-tenant", "synthetic-company",
                "account", "book", "USD"), new(instant, start, instant), start, start.AddYears(2), null, null,
            new("synthetic", "Synthetic obligations", "v1", "synthetic fixture", [], flows),
            new(new("FlatAnnualEffectiveAssumption", "USD", "synthetic", null, null, null, null, rate), date => Factor(rate, start, date)),
            assets, cash is { } amount ? [new("USD", amount, "synthetic statement")] : [], AlmBucketFrequency.Annual, 100m,
            [new(start.AddYears(2), 0m)], 10m, [], instant)
        { AssetSpreadWideningBps = spreadBps });
    }
}
