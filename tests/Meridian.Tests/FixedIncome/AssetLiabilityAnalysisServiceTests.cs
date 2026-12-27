using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.FixedIncome;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// End-to-end ALM workflow over the real bond model: accepted synthetic holdings, a retained discount
/// curve, a supplied liability profile, a funding ladder, economic valuation, retention, history and
/// comparison. Holdings authority is only read.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilityAnalysisServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-alm-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task SyntheticBondPortfolio_AgainstSuppliedLiabilities_LaddersValuesRetainsAndCompares()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic scheduled obligations", "v1", "synthetic fixture", [],
        [
            new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment"),
            new("y2", new DateOnly(2028, 1, 1), "USD", 900m, AlmLiabilityBasis.Contractual, "Scheduled payment")
        ]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "synthetic settled statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2028, 1, 1), AlmBucketFrequency.Annual)
        { RunId = "alm-run-1" };

        var result = await service.AnalyzeAsync(f.Scope, request);

        result.MethodologyVersion.Should().Be(AssetLiabilityEngine.MethodologyVersion);
        result.HoldingsContentHash.Should().Be(f.HoldingsHash);
        result.LiabilityDiscount!.CurveVersionId.Should().Be(f.VersionId);
        result.LiabilityDiscount.CurveContentSha256.Should().Be(f.CurveHash);
        var asset = result.Assets.Should().ContainSingle().Which;
        asset.PresentValue!.Value.Should().BeApproximately(825m, 0.000001m);
        asset.IsCurveDiscounted.Should().BeTrue();
        // 5% annual coupon on 800 current face, then 800 principal at maturity.
        asset.CashFlows.GroupBy(c => c.PaymentDate).Select(g => (g.Key, g.Sum(c => c.Total))).Should().Equal(
            (new DateOnly(2027, 1, 1), 40m), (new DateOnly(2028, 1, 1), 840m));

        // Hand-worked: 40 × 0.95 + 900 × 0.90 = 848 on the retained pillars.
        var usd = result.EconomicPositions.Single(p => p.Currency == "USD");
        usd.LiabilityValue.Should().Be(848m);
        usd.Surplus.Should().Be(825m - 848m);
        usd.Scenarios.Should().OnlyContain(s => s.Surplus != null);

        var ladder = result.Ladders.Single();
        ladder.Buckets.Select(b => b.ClosingLiquidity).Should().Equal(0m, 0m, -60m);
        ladder.FirstShortfallBucketEnd.Should().Be(new DateOnly(2028, 1, 1));
        result.Immunization.Single(c => c.Condition == "Present-value coverage").Status.Should().Be(AlmCheckStatus.NotMet);

        // Authoritative holdings were only read.
        f.Holdings.ReceivedCalls().Should().OnlyContain(call => call.GetMethodInfo().Name == nameof(IAccountBondHoldingsSource.GetHoldingsAsync));

        // Retain, revise the liability projection and compare: the first run is not rewritten.
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", result.RunId, new AssetLiabilityAnalysisSnapshotDto(request, result));
        var revisedRequest = request with
        {
            Liabilities = profile with { Version = "v2", Flows = [profile.Flows[0], profile.Flows[1] with { Amount = 1_000m }] },
            RunId = "alm-run-2"
        };
        var revised = await service.AnalyzeAsync(f.Scope, revisedRequest);
        await store.RetainAsync(f.Scope, "asset-liability", revised.RunId, new AssetLiabilityAnalysisSnapshotDto(revisedRequest, revised));
        await store.RetainAsync(f.Scope, "risk", "unrelated", new { Unrelated = true });

        var history = await store.ListAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability");
        history.Select(h => h.Id).Should().BeEquivalentTo(["alm-run-1", "alm-run-2"]);
        var reopened = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", "alm-run-1");
        reopened!.Result.EconomicPositions.Single().LiabilityValue.Should().Be(848m);
        var maturity = new DateOnly(2028, 1, 1);
        reopened.Result.Ladders.Single().ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(maturity, 60m, maturity, null, AlmReserveBreachStatus.Open));
        revised.Ladders.Single().ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(maturity, 160m, maturity, null, AlmReserveBreachStatus.Open));
        var comparison = AssetLiabilityRunHistory.Compare(reopened.Result, revised);
        comparison.LiabilityProfileChanged.Should().BeTrue();
        comparison.HoldingsChanged.Should().BeFalse();
        comparison.Currencies.Single().SurplusChange.Should().Be(-90m, "the revised final payment adds 100 × 0.90 of liability value");
        AssetLiabilityRunHistory.Summarize(reopened.Result).Currencies.Single().FirstShortfallBucketEnd.Should().Be(new DateOnly(2028, 1, 1));
    }

    [Fact]
    public async Task DelayedCoupon_ReopensWithDisplacedReceiptAndTemporaryDeficit()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var due = new DateOnly(2027, 1, 5);
        var profile = new AlmLiabilityProfileDto("scheduled", "Synthetic", "v1", "fixture", [],
            [new("claim", due, "USD", 40m, AlmLiabilityBasis.Contractual, "Claim")]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2027, 1, 31))
        {
            RunId = "delayed-coupon",
            FundingStresses = [new("late", AssetReceiptDelayDays: 10)]
        };
        var result = await service.AnalyzeAsync(f.Scope, request);
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", result.RunId, new AssetLiabilityAnalysisSnapshotDto(request, result));
        var saved = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", result.RunId);
        saved!.Result.Ladders.Single().FirstShortfallDate.Should().BeNull();
        var row = saved.Result.FundingStresses!.Single().Currencies.Single();
        row.NewShortfall.Should().BeTrue();
        row.ClosingLiquidityChange.Should().Be(0m);
        row.ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(due, 40m, due, new DateOnly(2027, 1, 11), AlmReserveBreachStatus.Recovered));
        var movements = row.Movements!;
        movements.Should().HaveCount(2);
        movements.Should().OnlyContain(m => m.Currency == "USD" && m.Scenario == "late");
        var receipt = movements.Single(m => m.SecurityId == result.Assets.Single().SecurityId);
        receipt.FlowId.Should().Be("asset:0:0");
        receipt.OriginalEffectiveDate.Should().Be(new DateOnly(2027, 1, 1));
        receipt.StressedEffectiveDate.Should().Be(new DateOnly(2027, 1, 11));
        receipt.OriginalAmount.Should().Be(40m);
        receipt.StressedAmount.Should().Be(40m);
        receipt.Reason.Should().Be("Receipt delayed");
        var claim = movements.Single(m => m.FlowId == "claim");
        claim.StressedEffectiveDate.Should().Be(due);
        claim.StressedAmount.Should().Be(-40m);
        row.Should().BeEquivalentTo(result.FundingStresses!.Single().Currencies.Single());
    }

    [Fact]
    public async Task EarlierPaymentInCouponBucket_RetainsTheDatedBreachAfterLiquidityRecovers()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        // The bond pays 40 on January 1. A prior 40 payment falls in the same annual
        // bucket as the receipt when the selected settlement date is shifted to February.
        var context = f.Context with { SettlementDate = new DateOnly(2026, 2, 1) };
        var due = new DateOnly(2026, 12, 30);
        var profile = new AlmLiabilityProfileDto("early", "Synthetic payment", "v1", "fixture", [],
            [new("payment", due, "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var request = new AssetLiabilityAnalysisRequest(context, profile, [new("USD", 0m, "synthetic statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2027, 1, 31), AlmBucketFrequency.Annual);
        var result = await service.AnalyzeAsync(f.Scope, request);
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", result.RunId, new AssetLiabilityAnalysisSnapshotDto(request, result));

        var retained = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", result.RunId);
        var ladder = retained!.Result.Ladders.Single();
        ladder.FirstShortfallDate.Should().Be(due);
        ladder.ReserveBreachEpisodes.Should().Equal(
            new AlmReserveBreachEpisodeDto(due, 40m, due, new DateOnly(2027, 1, 1), AlmReserveBreachStatus.Recovered));
        ladder.LargestShortfall.Should().Be(40m);
        ladder.ClosingLiquidity.Should().Be(0m);
        ladder.Buckets.Single().BelowMinimum.Should().BeFalse();
    }

    [Fact]
    public async Task LegacyRunWithoutEpisodeField_ReopensWithoutInferredRecovery()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("legacy", "Synthetic", "v1", "fixture", [],
            [new("payment", new(2026, 12, 30), "USD", 40m, AlmLiabilityBasis.Contractual, "Payment")]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new(2027, 1, 31), AlmBucketFrequency.Annual);
        var result = await service.AnalyzeAsync(f.Scope, request);
        var legacy = result with
        {
            MethodologyVersion = "alm-analysis-v3",
            Ladders = [result.Ladders.Single() with { ReserveBreachEpisodes = null }]
        };
        JsonSerializer.Serialize(legacy).Should().NotContain("ReserveBreachEpisodes");
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", legacy.RunId, new AssetLiabilityAnalysisSnapshotDto(request, legacy));
        var reopened = await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", legacy.RunId);
        var ladder = reopened!.Result.Ladders.Single();
        ladder.FirstShortfallDate.Should().Be(new DateOnly(2026, 12, 30));
        ladder.ReserveBreachEpisodes.Should().BeNull();
    }

    [Theory]
    [InlineData("missing snapshot")]
    [InlineData("excluded holding")]
    [InlineData("conflicting face")]
    [InlineData("conflicting currency")]
    public async Task UnresolvedAssetPopulationOrTerms_CannotEstablishFundingOrOptionality(string problem)
    {
        var f = Fixture.Create();
        var account = Guid.Parse(f.Scope.AccountId);
        var start = f.Context.SettlementDate!.Value;
        var accepted = (await f.Holdings.GetHoldingsAsync(account, start, f.Context.KnownAt))!;
        var row = accepted.Positions.Single();
        AccountBondHoldingsSnapshotDto? snapshot = problem switch
        {
            "missing snapshot" => null,
            "excluded holding" => accepted with { Positions = [row with { SecurityId = null }] },
            "conflicting face" => accepted with { Positions = [row with { Bond = row.Bond! with { CurrentFace = 750m } }] },
            "conflicting currency" => accepted with { Positions = [row with { Currency = "EUR" }] },
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        f.Holdings.GetHoldingsAsync(account, start, f.Context.KnownAt, Arg.Any<CancellationToken>()).Returns(snapshot);
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var day = start.AddDays(1);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "fixture", [],
            [new("due", day, "USD", 10m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var result = await service.AnalyzeAsync(f.Scope, new AssetLiabilityAnalysisRequest(f.Context, profile,
            [new("USD", 100m, "statement")], null, day));

        var ladder = result.Ladders.Single(l => l.Currency == "USD");
        ladder.IsComplete.Should().BeFalse();
        ladder.ClosingLiquidity.Should().BeNull();
        result.Immunization.Single(c => c.Condition == "Every interim payment funded").Status.Should().Be(AlmCheckStatus.Unavailable);
        result.Immunization.Single(c => c.Condition == "No embedded asset optionality").Status.Should().Be(AlmCheckStatus.Unavailable);
    }

    [Fact]
    public async Task RetainedRuns_AttributeTheSurplusChangeOnTheExactBaseCurve_AndReportAMissingOrAlteredCurve()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic scheduled obligations", "v1", "synthetic fixture", [],
            [new("y2", new DateOnly(2028, 1, 1), "USD", 900m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 50m, "synthetic settled statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2028, 1, 1), AlmBucketFrequency.Annual)
        { RunId = "base" };
        var first = await service.AnalyzeAsync(f.Scope, request);
        var second = await service.AnalyzeAsync(f.Scope, request with
        {
            RunId = "later",
            Context = f.Context with { SettlementDate = new DateOnly(2026, 7, 2) },
            Liabilities = profile with { Version = "v2", Flows = [profile.Flows[0] with { Amount = 1_000m }] }
        });
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", "base", new AssetLiabilityAnalysisSnapshotDto(request, first));
        var reopened = (await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", "base"))!.Result;

        var comparison = await service.CompareAsync(reopened, second);

        var attribution = comparison.SurplusAttribution!.Single();
        attribution.IsAvailable.Should().BeTrue();
        var effects = attribution.Effects.ToDictionary(e => e.Effect, e => e.Amount);
        effects[AlmSurplusEffect.LiabilityRevision].Should().Be(-90m, "100 more in two years at the retained 0.90 factor");
        // July 2 is 182 of 365 days to the 0.95 pillar: the factor to that date is 1 - 0.05 × 182/365.
        var toStart = 1m - 0.05m * 182m / 365m;
        effects[AlmSurplusEffect.LiabilityTimePassage].Should().Be(decimal.Round(-(1_000m * 0.90m / toStart - 900m), 2, MidpointRounding.AwayFromZero));
        effects[AlmSurplusEffect.LiabilityDiscountBasis].Should().Be(0m, "both runs use the same curve version");
        effects[AlmSurplusEffect.HoldingsChange].Should().Be(0m);
        effects[AlmSurplusEffect.SettledCash].Should().Be(0m);
        attribution.Effects.Sum(e => e.Amount).Should().Be(attribution.Change);

        var altered = await service.CompareAsync(reopened with
        { LiabilityDiscount = reopened.LiabilityDiscount! with { CurveContentSha256 = new string('0', 64) } }, second);
        altered.SurplusAttribution!.Single().Notes.Single().Should().Contain("no longer matches its retained hash");
        var missing = await service.CompareAsync(reopened with
        { LiabilityDiscount = reopened.LiabilityDiscount! with { CurveVersionId = Guid.NewGuid() } }, second);
        missing.SurplusAttribution!.Single().Notes.Single().Should().Contain("no longer available");
        missing.Currencies.Single().SurplusChange.Should().NotBeNull("the measured difference does not depend on the attribution");
    }

    [Fact]
    public async Task AssetSpreadWidening_RepricesTheCalibratedHoldingAndHoldsTheLiability()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "synthetic", [],
            [new("y2", new DateOnly(2028, 1, 1), "USD", 900m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2028, 1, 1), AlmBucketFrequency.Annual)
        { AssetSpreadWideningBps = 100m };

        var result = await service.AnalyzeAsync(f.Scope, request);

        // The accepted 825 price fixes x = e^-spread in 40×0.95·x + 840×0.90·x² = 825; widening multiplies x by e^-0.01.
        var x = (-38d + Math.Sqrt(38d * 38d + 4d * 756d * 825d)) / (2d * 756d) * Math.Exp(-0.01);
        var row = result.EconomicPositions.Single().Scenarios.Single(s => s.Scenario == "spread-widening");
        row.AssetValue!.Value.Should().BeApproximately((decimal)(38d * x + 756d * x * x), 0.01m);
        row.LiabilityValue.Should().Be(810m);
        row.SurplusChange.Should().BeNegative();

        foreach (var invalid in new[] { 0m, -5m, 1_001m })
        {
            var act = () => service.AnalyzeAsync(f.Scope, request with { AssetSpreadWideningBps = invalid });
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task CurveRecordedAfterTheKnowledgeCutoff_IsRefusedRatherThanUsed()
    {
        var f = Fixture.Create(curveRecordedLater: true);
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "synthetic", [],
            [new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var result = await service.AnalyzeAsync(f.Scope, new AssetLiabilityAnalysisRequest(f.Context, profile,
            [new("USD", 0m, "statement")], new AlmLiabilityDiscountDto(f.LiabilityCurveId, f.LiabilityVersionId), new DateOnly(2027, 6, 30)));

        result.LiabilityDiscount.Should().BeNull();
        result.Issues.Should().Contain(i => i.Contains("after the knowledge cutoff", StringComparison.Ordinal));
        result.EconomicPositions.Single().LiabilityValue.Should().BeNull();
        result.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task KeyRateProfile_RepricesBothSidesThroughTheSharedModels_AndReinvestmentIsCarriedSeparately()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic scheduled obligations", "v1", "synthetic fixture", [],
        [
            new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment"),
            new("y2", new DateOnly(2028, 1, 1), "USD", 900m, AlmLiabilityBasis.Contractual, "Scheduled payment")
        ]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 100m, "synthetic settled statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2028, 1, 1), AlmBucketFrequency.Annual)
        {
            KeyRateTenorsYears = [1, 2],
            Reinvestment = [new("USD", 0.04m, "Synthetic 4% money-market assumption")]
        };

        var result = await service.AnalyzeAsync(f.Scope, request);

        result.MethodologyVersion.Should().Be("alm-analysis-v5");
        var usd = result.EconomicPositions.Single();
        var keyRates = usd.KeyRates!;
        keyRates.Select(k => (k.Tenor, k.Date)).Should().Equal(("1Y", new DateOnly(2027, 1, 1)), ("2Y", new DateOnly(2028, 1, 1)));
        // Each liability flow lies on a vertex: KR DV01 = discounted amount × sinh(0.0001 × t), t in ACT/365 years.
        keyRates[0].LiabilityDv01!.Value.Should().BeApproximately((decimal)(40d * 0.95 * Math.Sinh(0.0001)), 0.000001m);
        keyRates[1].LiabilityDv01!.Value.Should().BeApproximately((decimal)(900d * 0.90 * Math.Sinh(0.0002)), 0.000001m);
        // The asset side is repriced by the bond model; the bumps partition a parallel shift.
        var asset = result.Assets.Single();
        asset.KeyRateDv01s.Should().HaveCount(2).And.OnlyContain(k => k.Dv01 > 0m);
        asset.KeyRateDv01s!.Sum(k => k.Dv01!.Value).Should().BeApproximately(asset.Dv01!.Value, Math.Abs(asset.Dv01.Value) * 0.0001m);
        keyRates.Sum(k => k.AssetDv01!.Value).Should().BeApproximately(usd.AssetDv01!.Value, Math.Abs(usd.AssetDv01.Value) * 0.0001m);
        keyRates[1].AssetDv01.Should().BeGreaterThan(keyRates[0].AssetDv01!.Value, "principal is repaid at the 2Y vertex");
        result.Immunization.Should().Contain(c => c.Condition == "Key-rate exposures matched" && c.Status != AlmCheckStatus.Unavailable);

        var path = result.Ladders.Single().Reinvestment!;
        path.Label.Should().Be("Synthetic 4% money-market assumption");
        // 100 earns 4% for 365 days (104); the 2027 receipt and payment net to zero; 104 earns 4% for
        // another 365 days (108.16); the 2028 net is 840 − 900, leaving 48.16. Contractually: 100 − 60 = 40.
        path.ReinvestmentIncome!.Value.Should().BeApproximately(8.16m, 0.000001m);
        path.ClosingLiquidity.Should().Be(48.16m);
        path.FundingDependsOnReinvestment.Should().BeFalse();
        result.Ladders.Single().ClosingLiquidity.Should().Be(40m);
    }

    [Theory]
    [InlineData(new[] { 0 })]
    [InlineData(new[] { 2, 2 })]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 })]
    public async Task InvalidKeyRateTenors_AreRejected(int[] tenors)
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "synthetic", [],
            [new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var act = () => service.AnalyzeAsync(f.Scope, new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
            null, new DateOnly(2027, 6, 30))
        { KeyRateTenorsYears = tenors });
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*key-rate tenors*");
    }

    [Fact]
    public async Task DuplicateOrUnlabelledReinvestmentAssumptions_AreRejected()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "synthetic", [],
            [new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        AlmReinvestmentAssumptionDto[][] invalid =
        [
            [new("USD", 0.03m, "a"), new("USD", 0.04m, "b")],
            [new("USD", 0.03m, " ")],
            [new("usd", 0.03m, "lower-case")],
            [new("USD", -1m, "total loss")]
        ];
        foreach (var rows in invalid)
        {
            var act = () => service.AnalyzeAsync(f.Scope, new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
                null, new DateOnly(2027, 6, 30))
            { Reinvestment = rows });
            await act.Should().ThrowAsync<ArgumentException>().WithMessage("*reinvestment*");
        }
    }

    [Fact]
    public async Task AmbiguousDiscountSelection_IsRejected()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "synthetic", [],
            [new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var act = () => service.AnalyzeAsync(f.Scope, new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId, 0.03m, "USD", "also flat"), new DateOnly(2027, 6, 30)));
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*exactly one*");
    }

    [Fact]
    public async Task LiabilitiesInTwoCurrencies_AreValuedAndAttributedOnTheirOwnRetainedBases()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("two-currencies", "Synthetic", "v1", "synthetic", [],
        [
            new("usd", new DateOnly(2028, 1, 1), "USD", 900m, AlmLiabilityBasis.Contractual, "Scheduled payment"),
            new("eur", new DateOnly(2027, 1, 1), "EUR", 103m, AlmLiabilityBasis.Contractual, "Scheduled payment")
        ]);
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 50m, "statement"), new("EUR", 110m, "statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2028, 1, 1), AlmBucketFrequency.Annual)
        { AdditionalLiabilityDiscounts = [new(FlatAnnualEffectiveRate: 0.03m, Currency: "EUR", AssumptionLabel: "Synthetic EUR rate")] };
        var first = await service.AnalyzeAsync(f.Scope, request);
        var second = await service.AnalyzeAsync(f.Scope, request with
        { Liabilities = profile with { Version = "v2", Flows = [profile.Flows[0], profile.Flows[1] with { Amount = 206m }] } });

        first.EconomicPositions.Single(p => p.Currency == "EUR").LiabilityValue.Should().Be(100m);
        first.EconomicPositions.Single(p => p.Currency == "USD").LiabilityValue.Should().Be(810m, "900 at the retained 0.90 factor");
        var store = new BondWorkspaceSnapshotStore(_root);
        await store.RetainAsync(f.Scope, "asset-liability", first.RunId, new AssetLiabilityAnalysisSnapshotDto(request, first));
        var reopened = (await store.ReadAsync<AssetLiabilityAnalysisSnapshotDto>(f.Scope, "asset-liability", first.RunId))!;
        reopened.Result.Should().BeEquivalentTo(first);

        var comparison = await service.CompareAsync(reopened.Result, second);

        comparison.DiscountBasisChanged.Should().BeFalse();
        comparison.SurplusAttribution.Should().OnlyContain(a => a.IsAvailable);
        comparison.SurplusAttribution!.Single(a => a.Currency == "EUR").Effects
            .Single(e => e.Effect == AlmSurplusEffect.LiabilityRevision).Amount.Should().Be(-100m, "another 103 in one year at 3%");
    }

    [Fact]
    public async Task ConflictingAdditionalDiscountBases_AreRejected()
    {
        var f = Fixture.Create();
        var service = new AssetLiabilityAnalysisService(new BondPortfolioRiskService(f.Holdings, f.Bonds, f.Reference), f.Bonds, f.Curves);
        var profile = new AlmLiabilityProfileDto("p", "Synthetic", "v1", "synthetic", [],
            [new("y1", new DateOnly(2027, 1, 1), "USD", 40m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var dollars = new AlmLiabilityDiscountDto(FlatAnnualEffectiveRate: 0.03m, Currency: "USD", AssumptionLabel: "flat");
        var request = new AssetLiabilityAnalysisRequest(f.Context, profile, [new("USD", 0m, "statement")],
            new AlmLiabilityDiscountDto(f.CurveId, f.VersionId), new DateOnly(2027, 6, 30))
        { AdditionalLiabilityDiscounts = [dollars] };

        var duplicate = () => service.AnalyzeAsync(f.Scope, request);
        await duplicate.Should().ThrowAsync<ArgumentException>().WithMessage("*More than one*USD*");
        var withoutFirst = () => service.AnalyzeAsync(f.Scope, request with { LiabilityDiscount = null });
        await withoutFirst.Should().ThrowAsync<ArgumentException>().WithMessage("*first liability discount basis*");
    }

    private sealed record Fixture(AccountCashForecastScopeDto Scope, BondCalculationContext Context, IAccountBondHoldingsSource Holdings,
        IBondWorkflowService Bonds, IBondReferenceService Reference, ISecurityCurveStore Curves, Guid CurveId, Guid VersionId,
        string CurveHash, string HoldingsHash, Guid LiabilityCurveId, Guid LiabilityVersionId)
    {
        public static Fixture Create(bool curveRecordedLater = false)
        {
            var account = Guid.NewGuid();
            var securityId = Guid.NewGuid();
            var batch = Guid.NewGuid();
            var asOf = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var date = new DateOnly(2026, 1, 1);
            var maturity = new DateOnly(2028, 1, 1);
            var hash = Sha256Digest.ComputeUtf8("Synthetic accepted 0.8 factor holding for ALM");
            var scope = new AccountCashForecastScopeDto("synthetic-tenant", "synthetic-company", account.ToString("D"), Guid.NewGuid().ToString("D"), "USD");
            var security = new SecurityDetailDto(securityId, "Bond", SecurityStatusDto.Active, "Synthetic fixed bond", "USD",
                JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new
                {
                    assetClassTermsVersion = 2,
                    issueDate = "2026-01-01",
                    maturity = "2028-01-01",
                    couponType = "Fixed",
                    couponRate = 5m,
                    dayCount = "30/360",
                    par = 100m,
                    paymentFrequency = "Annual",
                    isCallable = false,
                    currentFactor = 0.8m,
                    factorDate = "2026-01-01",
                    scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
                }), [], [], 9, asOf, null);
            var securities = Substitute.For<ISecurityMasterQueryService>();
            securities.GetRecordedByIdAsOfAsync(securityId, asOf, Arg.Any<CancellationToken>()).Returns(security);
            var curveId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var definition = new SecurityCurveDefinitionDto(curveId, "USD-SYNTHETIC-ALM", SecurityCurveKind.Discount,
                "USD", null, null, "ACT/365", SecurityCurveInterpolation.Linear, "synthetic", null, "operator", asOf);
            SecurityCurvePointDto[] points = [new(date, 1m), new(date.AddYears(1), 0.95m), new(maturity, 0.9m)];
            var curveHash = SecurityCurveRules.ContentSha256(date, points);
            var curve = new SecurityCurveVersionDto(versionId, curveId, definition.CurveKey, 1, date, asOf, asOf,
                "synthetic", "operator", points, curveHash);
            var curves = Substitute.For<ISecurityCurveStore>();
            curves.GetDefinitionAsync(curveId, Arg.Any<CancellationToken>()).Returns(definition);
            curves.GetVersionByIdAsync(curveId, versionId, Arg.Any<CancellationToken>()).Returns(curve);
            var liabilityCurveId = Guid.NewGuid();
            var liabilityVersionId = Guid.NewGuid();
            curves.GetDefinitionAsync(liabilityCurveId, Arg.Any<CancellationToken>()).Returns(definition with { CurveId = liabilityCurveId });
            curves.GetVersionByIdAsync(liabilityCurveId, liabilityVersionId, Arg.Any<CancellationToken>()).Returns(curve with
            {
                CurveId = liabilityCurveId,
                CurveVersionId = liabilityVersionId,
                RecordedAt = curveRecordedLater ? asOf.AddDays(1) : asOf
            });
            var context = new BondCalculationContext(asOf, date, asOf, 9, [new("Discount", curveId, versionId)]);
            var bonds = new BondWorkflowService(securities, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), curves);
            var holdings = Substitute.For<IAccountBondHoldingsSource>();
            var snapshot = new AccountBondHoldingsSnapshotDto(account, date, batch, hash, "synthetic-reviewed-statement",
                [new(Guid.NewGuid(), batch, account, date, "SYNTHETIC", "CUSIP", 1000m, 825m, "USD", "Synthetic fixed bond", "Bond", false,
                    SecurityId: securityId, Bond: new(1000m, 800m, 0.8m, 1m, BondHoldingQuoteBasis.PercentOfCurrentFace,
                        103.125m, false, 0m, InvoiceBasis: BondHoldingInvoiceBasis.Nominal))]);
            holdings.GetHoldingsAsync(account, date, asOf, Arg.Any<CancellationToken>()).Returns(snapshot);
            var reference = Substitute.For<IBondReferenceService>();
            reference.GetReferenceAsOfAsync(securityId, date, Arg.Any<CancellationToken>()).Returns(new BondReferenceDto(securityId,
                "Synthetic fixed bond", "USD", "Synthetic issuer", null, "SYNTHETIC",
                new(securityId, BondLifecycleStat.Active, date, null, maturity, false, 9), null, 9));
            return new(scope, context, holdings, bonds, reference, curves, curveId, versionId, curveHash, hash, liabilityCurveId, liabilityVersionId);
        }
    }
}
