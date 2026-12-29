using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

/// <summary>Independent five-year cashflow oracle through real retained-term and curve repricing.</summary>
public sealed class BondPortfolioCombinedStressPricingTests
{
    private static readonly Guid Account = Guid.Parse("9ae10000-0000-0000-0000-000000000001");
    private static readonly Guid Security = Guid.Parse("9ae10000-0000-0000-0000-000000000002");
    private static readonly Guid Batch = Guid.Parse("9ae10000-0000-0000-0000-000000000003");
    private static readonly Guid Curve = Guid.Parse("9ae10000-0000-0000-0000-000000000004");
    private static readonly Guid CurveVersion = Guid.Parse("9ae10000-0000-0000-0000-000000000005");
    private static readonly DateTimeOffset AsOf = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Maturity = new(2030, 12, 31); // Exactly 1825 days: 5 ACT/365 years.
    private static readonly AccountCashForecastScopeDto Scope = new("synthetic-tenant", "synthetic-company",
        Account.ToString("D"), "synthetic-book", "USD");
    private const string Combined = "rates-and-spreads-up";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroCoupon_JointRateAndSpreadStress_RepricesHeldFaceAndRetainsNonlinearInteraction(bool shortPosition)
    {
        var fixture = Fixture(shortPosition);
        var retainedHolding = JsonSerializer.Serialize(fixture.Holding);
        var retainedTerms = fixture.Security.AssetSpecificTerms.GetRawText();

        var result = await fixture.Service.CalculateAsync(Scope, Request());

        result.IsComplete.Should().BeTrue(string.Join("; ", result.Issues.Concat(result.Positions.SelectMany(row => row.Issues))));
        var position = result.Positions.Should().ContainSingle().Which;
        var sign = shortPosition ? -1m : 1m;
        position.PresentValue.Should().Be(sign * 1_000_000m);
        // Independent oracle: a single five-year payment with unit baseline discount factor.
        // Rate-only = 1m * exp(-0.01*5), spread-only = 1m * exp(-0.005*5), joint = 1m * exp(-0.015*5).
        // Values are stated independently of all Meridian pricing/calibration helpers. The tolerance
        // allows the model's double exponential to decimal conversion, well below a currency cent.
        position.Scenarios.Single(row => row.Scenario == "parallel-up").PresentValue
            .Should().BeApproximately(sign * 951_229.424500714m, 0.000001m);
        position.Scenarios.Single(row => row.Scenario == "spread-widening").PresentValue
            .Should().BeApproximately(sign * 975_309.912028333m, 0.000001m);
        position.Scenarios.Single(row => row.Scenario == Combined).PresentValue
            .Should().BeApproximately(sign * 927_743.486328553m, 0.000001m);
        var attribution = position.RateSpreadAttribution!;
        attribution.RateEffect.Should().BeApproximately(sign * -48_770.575499286m, 0.000001m);
        attribution.SpreadEffect.Should().BeApproximately(sign * -24_690.087971667m, 0.000001m);
        attribution.InteractionEffect.Should().BeApproximately(sign * 1_204.149799506m, 0.000001m);
        attribution.CombinedChange.Should().BeApproximately(sign * -72_256.513671447m, 0.000001m);
        (attribution.RateEffect + attribution.SpreadEffect + attribution.InteractionEffect).Should().Be(attribution.CombinedChange);
        var summary = result.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == Combined);
        summary.Currency.Should().Be("USD");
        summary.Positions.Should().Be(1);
        summary.CoveredPositions.Should().Be(1);
        summary.IsComplete.Should().BeTrue();
        summary.RateSpreadAttribution.Should().Be(attribution);
        summary.KnownChange.Should().Be(attribution.CombinedChange);
        fixture.Models.Calls.Should().HaveCount(6);
        fixture.Models.Calls[0].Context.Curves.Should().BeNull("the initial request deliberately allows one eligible curve to resolve");
        fixture.Models.Calls.Skip(1).Should().OnlyContain(request => request.ModelVersion == BondWorkflowModelVersions.Current
            && request.Context.SecurityVersion == 9 && request.Context.KnownAt == AsOf
            && request.Context.SettlementDate == Start && request.OriginalFace == 1_000_000m
            && request.CleanPricePer100 == 100m && request.AccountId == Scope.AccountId);
        foreach (var call in fixture.Models.Calls.Skip(1))
            call.Context.Curves.Should().Equal(new BondPinnedCurveInput("Discount", Curve, CurveVersion));
        await fixture.Curves.Received(1).GetLatestVersionAsOfAsync(Curve, Start, AsOf, Arg.Any<CancellationToken>());
        position.CalculationRequest!.Context.Curves.Should().Equal(new BondPinnedCurveInput("Discount", Curve, CurveVersion));
        position.QuoteAuthority!.ContentSha256.Should().Be(fixture.SourceHash);
        fixture.Models.Results.Should().OnlyContain(model => model.CalibratedSpread == 0m);
        JsonSerializer.Serialize(fixture.Holding).Should().Be(retainedHolding);
        fixture.Security.AssetSpecificTerms.GetRawText().Should().Be(retainedTerms);
    }

    [Fact]
    public async Task ZeroCoupon_ZeroShocks_ProducesConfirmedZeroEffects()
    {
        var fixture = Fixture();

        var result = await fixture.Service.CalculateAsync(Scope, Request() with
        { ParallelShiftBps = 0m, SpreadWideningBps = 0m });

        var position = result.Positions.Single();
        position.Scenarios.Single(row => row.Scenario == Combined).PresentValue.Should().Be(1_000_000m);
        position.RateSpreadAttribution.Should().Be(new BondPortfolioRateSpreadAttribution(0m, 0m, 0m, 0m));
        result.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == Combined).KnownChange.Should().Be(0m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public async Task ZeroCoupon_UnpricedAcceptedInvoice_RequiresCalibrationOnlyForNonzeroSpread(int spread)
    {
        var fixture = Fixture(unknownQuote: true);

        var result = await fixture.Service.CalculateAsync(Scope, Request() with { SpreadWideningBps = spread });

        var position = result.Positions.Single();
        position.PresentValue.Should().Be(1_000_000m, "the retained discount curve still values the contractual payment");
        position.QuoteAuthority.Should().BeNull();
        position.Cs01.Should().BeNull();
        var joint = position.Scenarios.Single(row => row.Scenario == Combined);
        if (spread == 0)
        {
            joint.PresentValue.Should().BeApproximately(951_229.424500714m, 0.000001m);
            position.RateSpreadAttribution!.SpreadEffect.Should().Be(0m);
        }
        else
        {
            joint.PresentValue.Should().BeNull();
            position.RateSpreadAttribution.Should().BeNull();
            var summary = result.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == Combined);
            summary.CoveredPositions.Should().Be(0);
            summary.KnownBaselinePresentValue.Should().BeNull();
            summary.KnownPresentValue.Should().BeNull();
            summary.IsComplete.Should().BeFalse();
        }
        result.IsComplete.Should().BeFalse("an absent accepted quote cannot establish complete credit sensitivity");
    }

    [Fact]
    public async Task ZeroCoupon_DiscountCurveUnavailable_PreservesUnsupportedPositionAndNullScenarioAmounts()
    {
        var fixture = Fixture(missingCurve: true);

        var result = await fixture.Service.CalculateAsync(Scope, Request());

        result.Positions.Should().ContainSingle(row => row.SecurityId == Security && row.PresentValue == null);
        result.Positions.Single().Scenarios.Should().HaveCount(5).And.OnlyContain(row => row.PresentValue == null);
        result.ScenarioAnalysis!.Summaries.Should().HaveCount(5).And.OnlyContain(row => row.Positions == 1
            && row.CoveredPositions == 0 && row.KnownBaselinePresentValue == null && row.KnownPresentValue == null
            && row.KnownChange == null && !row.IsComplete);
        result.IsComplete.Should().BeFalse();
    }

    private static BondPortfolioRiskRequest Request() => new(new(AsOf, Start, AsOf), 100m, 50m)
    { IncludeCombinedRateSpread = true };

    private static (BondPortfolioRiskService Service, RecordedWorkflow Models, ISecurityCurveStore Curves,
        CustodianPositionLineDto Holding, SecurityDetailDto Security, string SourceHash) Fixture(
        bool shortPosition = false, bool unknownQuote = false, bool missingCurve = false)
    {
        var security = new SecurityDetailDto(Security, "Bond", SecurityStatusDto.Active, "Synthetic five-year zero coupon", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new
            {
                assetClassTermsVersion = 2,
                issueDate = "2026-01-01",
                maturity = "2030-12-31",
                couponType = "ZeroCoupon",
                couponRate = 0m,
                dayCount = "ACT/365",
                par = 100m,
                paymentFrequency = "Annual",
                isCallable = false,
                scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
            }), [], [], 9, AsOf, null);
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetRecordedByIdAsOfAsync(Security, AsOf, Arg.Any<CancellationToken>()).Returns(security);
        var definition = new SecurityCurveDefinitionDto(Curve, "USD-SYNTHETIC-ZERO", SecurityCurveKind.Discount,
            "USD", null, null, "ACT/365", SecurityCurveInterpolation.Linear, "synthetic", null, "test", AsOf);
        SecurityCurvePointDto[] points = [new(Start, 1m), new(Maturity, 1m)];
        var curve = new SecurityCurveVersionDto(CurveVersion, Curve, definition.CurveKey, 1, Start, AsOf, AsOf,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points));
        var curves = Substitute.For<ISecurityCurveStore>();
        curves.ListDefinitionsAsync(SecurityCurveKind.Discount, "USD", null, Arg.Any<CancellationToken>()).Returns(new[] { definition });
        curves.GetLatestVersionAsOfAsync(Curve, Start, AsOf, Arg.Any<CancellationToken>()).Returns(curve);
        curves.GetDefinitionAsync(Curve, Arg.Any<CancellationToken>()).Returns(definition);
        curves.GetVersionByIdAsync(Curve, CurveVersion, Arg.Any<CancellationToken>()).Returns(curve);
        var models = new RecordedWorkflow(new BondWorkflowService(securities,
            new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), missingCurve ? null : curves));
        var hash = Sha256Digest.ComputeUtf8("Synthetic accepted 100-per-100 zero coupon: 1000000 original and current face");
        var holding = new CustodianPositionLineDto(Security, Batch, Account, Start, "SYNTHETIC-ZERO", "SecurityId",
            1_000_000m, 1_000_000m, "USD", "Synthetic zero coupon", "Bond", shortPosition, SecurityId: Security,
            Bond: new(1_000_000m, 1_000_000m, 1m, 1m,
                unknownQuote ? BondHoldingQuoteBasis.Unknown : BondHoldingQuoteBasis.PercentOfCurrentFace,
                100m, false, 0m, InvoiceBasis: BondHoldingInvoiceBasis.Nominal));
        var source = Substitute.For<IAccountBondHoldingsSource>();
        source.GetHoldingsAsync(Account, Start, AsOf, Arg.Any<CancellationToken>()).Returns(
            new AccountBondHoldingsSnapshotDto(Account, Start, Batch, hash, "synthetic-reviewed-statement", [holding]));
        var reference = Substitute.For<IBondReferenceService>();
        reference.GetReferenceAsOfAsync(Security, Start, Arg.Any<CancellationToken>()).Returns(new BondReferenceDto(Security,
            "Synthetic zero coupon", "USD", "Synthetic issuer", null, "SYNTHETIC-ZERO",
            new(Security, BondLifecycleStat.Active, Start, null, Maturity, false, 9), null, 9));
        return (new(source, models, reference), models, curves, holding, security, hash);
    }

    private sealed class RecordedWorkflow(IBondWorkflowService inner) : IBondWorkflowService
    {
        public List<BondWorkflowRequest> Calls { get; } = [];
        public List<BondWorkflowResult> Results { get; } = [];
        public async Task<BondWorkflowResult?> CalculateAsync(BondWorkflowRequest request, CancellationToken ct = default)
        {
            Calls.Add(request);
            var result = await inner.CalculateAsync(request, ct);
            if (result is not null)
                Results.Add(result);
            return result;
        }
        public Task<BondWorkflowResult?> CalculateIncomeScheduleAsync(BondWorkflowRequest request, DateOnly freezeIndexAt,
            CancellationToken ct = default) => inner.CalculateIncomeScheduleAsync(request, freezeIndexAt, ct);
    }
}
