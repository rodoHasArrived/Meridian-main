using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Optimization;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Liability-driven dedicated funding proposals over the real bond model and the governed HiGHS seam.
/// Securities, holdings and liabilities are synthetic. Expected amounts are worked by hand from the
/// stated coupons; none is computed with the service under test.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssetLiabilityDedicationServiceTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);

    [Fact]
    public void FixtureA_CurrentLedger_CarriesTheJanuaryDeficitPastAPositiveFebruaryClose()
    {
        var jan = new DateOnly(2026, 1, 31);
        var feb = new DateOnly(2026, 2, 28);

        var ledger = AssetLiabilityDedicationService.CurrentLedger(Start, 10_000m, 0m,
            new Dictionary<DateOnly, decimal> { [jan] = 20_000m, [feb] = 80_000m },
            new Dictionary<DateOnly, decimal> { [jan] = 50_000m, [feb] = 40_000m });

        ledger.Single(r => r.Date == jan).ClosingCash.Should().Be(-20_000m);
        ledger.Single(r => r.Date == feb).ClosingCash.Should().Be(20_000m);
        ledger.First(r => r.Shortfall > 0m).Date.Should().Be(jan, "a positive final balance must not hide the January deficit");
    }

    [Fact]
    public async Task ShortfallOverExistingHoldings_ProposesMinimumNewMoneyAndLeavesHoldingsUntouched()
    {
        var f = Fixture.Create();
        var request = f.Request(liabilities: [("y1", Y1, 500m), ("y2", Y2, 1_500m)], openingCash: 100m) with { RunId = "dedication-1" };

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.Proposed, string.Join(" ", result.Diagnostics.Concat(result.Issues)));
        result.MethodologyVersion.Should().Be(AssetLiabilityDedicationService.MethodologyVersion);
        result.HoldingsContentHash.Should().Be(f.HoldingsHash);
        // Current: 100 opening; 2027 +50 coupon −500 → −350; 2028 +1,050 −1,500 → −800.
        result.CurrentFirstShortfallDate.Should().Be(Y1);
        result.CurrentLedger.Single(r => r.Date == Y1).ClosingCash.Should().Be(-350m);
        result.CurrentLargestShortfall.Should().Be(800m);

        // Hand-solved: the 2-year 6% bond is the cheaper way to fund 2028 (106 + 6 per 100 against 104 carried),
        // so b = 450 / 106 funds 2028 exactly and the 1-year 4% bond covers the rest of 2027:
        // a = (450 − 6b) / 104. Purchases cost 100 per 100 face and 100 of opening cash pays for part of them.
        var b = 450m / 106m;
        var a = (450m - 6m * b) / 104m;
        var expectedCost = 100m * (a + b);
        result.TotalPurchaseCost!.Value.Should().BeApproximately(expectedCost, 0.01m);
        result.NewMoney!.Value.Should().BeApproximately(expectedCost - 100m, 0.01m);
        result.Purchases.Single(p => p.SecurityId == f.TwoYear).Face.Should().BeApproximately(100m * b, 0.001m);
        result.Purchases.Single(p => p.SecurityId == f.OneYear).Face.Should().BeApproximately(100m * a, 0.001m);
        result.ProposedLedger.Should().OnlyContain(r => r.Shortfall <= 0.005m);
        result.Solver!.Name.Should().Be("HiGHS");
        result.Limitations.Should().Contain(l => l.Contains("no order authority"));

        // Authoritative holdings were only read.
        f.Holdings.ReceivedCalls().Should().OnlyContain(call => call.GetMethodInfo().Name == nameof(IAccountBondHoldingsSource.GetHoldingsAsync));
    }

    [Fact]
    public async Task FixtureG_IssuerLimitsAndAvailableFundingThatCannotBothHold_AreInfeasibleWithoutRelaxation()
    {
        // Two issuers each capped at 40% of purchase cost allow no purchase at all, so the shortfall needs
        // 800 of new money held as cash. Only 750 is available; unconstrained, bonds would need ≈ 732.73.
        var f = Fixture.Create();
        var request = f.Request(liabilities: [("y1", Y1, 500m), ("y2", Y2, 1_500m)], openingCash: 100m) with
        { MaxIssuerCostShare = 0.4m, MaxNewMoney = 750m };

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.Infeasible);
        result.Purchases.Should().BeEmpty();
        result.NewMoney.Should().BeNull();
        result.ProposedLedger.Should().BeEmpty();
        result.Diagnostics.Should().Contain(d => d.Contains("no limit was relaxed"));
        result.Diagnostics.Should().Contain(d => d.Contains("concentration limits block funding"));
    }

    [Fact]
    public async Task PurchaseCostCeilingBelowTheRequiredCost_IsInfeasibleAndNamesTheCeiling()
    {
        var f = Fixture.Create();
        // 100 of purchases saves at most 12 against cash (the 2-year bond pays 6 + 106 per 100), leaving
        // about 788 of new money; only 750 is available.
        var request = f.Request(liabilities: [("y1", Y1, 500m), ("y2", Y2, 1_500m)], openingCash: 100m) with
        { MaxPurchaseCost = 100m, MaxNewMoney = 750m };

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.Infeasible);
        result.Diagnostics.Should().Contain(d => d.Contains("cost ceiling of 100"));
        result.Diagnostics.Should().Contain(d => d.Contains("Without any limit the minimum new money is 732.73"));
    }

    [Fact]
    public async Task WithoutANewMoneyLimit_ConcentrationLimitsChangeTheMixButCashStillFunds()
    {
        var f = Fixture.Create();
        var request = f.Request(liabilities: [("y1", Y1, 500m), ("y2", Y2, 1_500m)], openingCash: 100m) with { MaxIssuerCostShare = 0.4m };

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.Proposed);
        result.Purchases.Should().BeEmpty("two issuers each capped at 40% admit no purchase");
        result.NewMoney!.Value.Should().BeApproximately(800m, 0.01m, "the largest current shortfall must be held as cash");
    }

    [Fact]
    public async Task FixtureF_UnavailableLiabilityAmount_KeepsFundingUnavailableRatherThanZero()
    {
        var f = Fixture.Create();
        var request = f.Request(liabilities: [("y1", Y1, 500m), ("y2", Y2, null)], openingCash: 100m);

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.Unavailable);
        result.Purchases.Should().BeEmpty();
        result.Solver.Should().BeNull();
        result.Issues.Should().Contain(i => i.Contains("y2") && i.Contains("not treated as zero"));
    }

    [Fact]
    public async Task FixtureE_EuroLiabilityIsNotFundedFromDollarCash()
    {
        var f = Fixture.Create();
        var profile = new AlmLiabilityProfileDto("eur-obligation", "Euro obligation", "v1", "synthetic", [],
            [new("eur-1", Y1, "EUR", 35_000m, AlmLiabilityBasis.Contractual, "Scheduled payment")]);
        var request = new AssetLiabilityDedicationRequest(f.Context, profile, "EUR",
            [new("USD", 100_000m, "synthetic statement"), new("EUR", 20_000m, "synthetic statement")], [], Y2,
            IncludeExistingHoldings: false);

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.Proposed);
        result.OpeningCash.Should().Be(20_000m);
        result.CurrentLargestShortfall.Should().Be(15_000m, "dollar cash is not converted without an explicit assumption");
        result.NewMoney.Should().Be(15_000m);
        result.Purchases.Should().BeEmpty();
        result.ProposedLedger.Should().OnlyContain(r => r.Shortfall == 0m);
    }

    [Fact]
    public async Task SufficientCash_IsAlreadyFundedAndProposesNothing()
    {
        var f = Fixture.Create();
        var request = f.Request(liabilities: [("y1", Y1, 500m), ("y2", Y2, 1_500m)], openingCash: 1_000m);

        var result = await f.Service.ProposeAsync(f.Scope, request);

        result.Status.Should().Be(AlmDedicationStatus.AlreadyFunded);
        result.Purchases.Should().BeEmpty();
        result.NewMoney.Should().Be(0m);
    }

    [Fact]
    public async Task ReserveRaisesTheRequiredNewMoneyByTheReserveHeldFromTheStart()
    {
        var f = Fixture.Create();
        var baseline = await f.Service.ProposeAsync(f.Scope, f.Request([("y1", Y1, 500m), ("y2", Y2, 1_500m)], 100m));
        var reserved = await f.Service.ProposeAsync(f.Scope, f.Request([("y1", Y1, 500m), ("y2", Y2, 1_500m)], 100m, reserve: 50m));

        reserved.Status.Should().Be(AlmDedicationStatus.Proposed);
        // 50 must stay in cash every day from the start; it earns nothing, so it adds exactly 50.
        reserved.NewMoney!.Value.Should().BeApproximately(baseline.NewMoney!.Value + 50m, 0.01m);
        reserved.ProposedLedger.Should().OnlyContain(r => r.ClosingCash >= 50m - 0.005m);
    }

    private sealed record Fixture(AssetLiabilityDedicationService Service, AccountCashForecastScopeDto Scope,
        BondCalculationContext Context, IAccountBondHoldingsSource Holdings, string HoldingsHash, Guid OneYear, Guid TwoYear)
    {
        public AssetLiabilityDedicationRequest Request(IReadOnlyList<(string Id, DateOnly Date, decimal? Amount)> liabilities,
            decimal openingCash, decimal reserve = 0m) =>
            new(Context, new AlmLiabilityProfileDto("synthetic-obligations", "Synthetic obligations", "v1", "synthetic fixture", [],
                    liabilities.Select(l => new AlmLiabilityCashFlowDto(l.Id, l.Date, "USD", l.Amount, AlmLiabilityBasis.Contractual, "Scheduled payment")).ToArray()),
                "USD", [new("USD", openingCash, "synthetic settled statement", reserve)],
                [new(OneYear, 100m), new(TwoYear, 100m)], Y2);

        public static Fixture Create()
        {
            var account = Guid.NewGuid();
            var held = Guid.NewGuid();
            var oneYear = Guid.NewGuid();
            var twoYear = Guid.NewGuid();
            var batch = Guid.NewGuid();
            var asOf = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var scope = new AccountCashForecastScopeDto("synthetic-tenant", "synthetic-company", account.ToString("D"), Guid.NewGuid().ToString("D"), "USD");
            var securities = Substitute.For<ISecurityMasterQueryService>();
            var reference = Substitute.For<IBondReferenceService>();
            void Bond(Guid id, string maturity, decimal coupon, string issuer)
            {
                securities.GetRecordedByIdAsOfAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(id, "Bond",
                    SecurityStatusDto.Active, $"Synthetic {coupon}% {maturity}", "USD", JsonSerializer.SerializeToElement(new { }),
                    JsonSerializer.SerializeToElement(new
                    {
                        assetClassTermsVersion = 2,
                        issueDate = "2026-01-01",
                        maturity,
                        couponType = "Fixed",
                        couponRate = coupon,
                        dayCount = "30/360",
                        par = 100m,
                        paymentFrequency = "Annual",
                        isCallable = false,
                        scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
                    }), [], [], 9, asOf, null));
                reference.GetReferenceAsOfAsync(id, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(new BondReferenceDto(id,
                    $"Synthetic {coupon}%", "USD", issuer, null, "SYNTHETIC", new(id, BondLifecycleStat.Active, Start, null,
                        DateOnly.Parse(maturity, System.Globalization.CultureInfo.InvariantCulture), false, 9), null, 9));
            }
            Bond(held, "2028-01-01", 5m, "Held issuer");
            Bond(oneYear, "2027-01-01", 4m, "Issuer A");
            Bond(twoYear, "2028-01-01", 6m, "Issuer B");
            var bonds = new BondWorkflowService(securities, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]));
            var hash = Sha256Digest.ComputeUtf8("Synthetic accepted 5% holding for dedication");
            var holdings = Substitute.For<IAccountBondHoldingsSource>();
            holdings.GetHoldingsAsync(account, Start, asOf, Arg.Any<CancellationToken>()).Returns(new AccountBondHoldingsSnapshotDto(account, Start,
                batch, hash, "synthetic-reviewed-statement",
                [new(Guid.NewGuid(), batch, account, Start, "SYNTHETIC", "CUSIP", 1000m, 1000m, "USD", "Synthetic 5% bond", "Bond", false,
                    SecurityId: held, Bond: new(1000m, 1000m, 1m, 1m, BondHoldingQuoteBasis.PercentOfCurrentFace, 100m, false, 0m,
                        InvoiceBasis: BondHoldingInvoiceBasis.Nominal))]));
            var context = new BondCalculationContext(asOf, Start, asOf, 9);
            var service = new AssetLiabilityDedicationService(new BondPortfolioRiskService(holdings, bonds, reference), bonds,
                OptimizationEngine.CreateDefault(), reference);
            return new(service, scope, context, holdings, hash, oneYear, twoYear);
        }
    }
}
