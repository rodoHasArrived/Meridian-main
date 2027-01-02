using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Security Master review Priority 4 (C3): a coupon correction shows, per payment date, the old and
/// new interest from the impact receipt's retained calculations, and nothing is inferred when a side
/// is missing, blocked, or priced from different market inputs.
/// </summary>
public sealed class SecurityCashFlowReceiptDiffTests
{
    private const decimal Par = 1_000_000m;
    private static readonly DateTimeOffset AsOf = DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    [Fact]
    public async Task CouponCorrection_OnAQuarterlyBond_ShowsEachCouponsOldAndNewInterest_AndNoPrincipalDelta()
    {
        var before = await CalculateAsync(Bond(couponRate: 5.00m));
        var after = await CalculateAsync(Bond(couponRate: 5.25m));

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Available);
        diff.Reason.Should().BeNull();
        diff.Periods.Should().NotBeEmpty();
        var coupons = diff.Periods.Where(period => period.BeforeInterest is > 0m).ToArray();
        coupons.Should().NotBeEmpty();
        foreach (var coupon in coupons)
        {
            // 1,000,000 face × 25 basis points × 90/360.
            coupon.ExactInterestDelta.Should().Be(625m);
            coupon.ExactPrincipalDelta.Should().Be(0m);
            coupon.Change.Should().Be(SecurityCashFlowPeriodChange.Changed);
            coupon.AfterInterest.Should().Be(coupon.BeforeInterest!.Value * 5.25m / 5.00m,
                "a full quarterly coupon scales with the rate");
            coupon.InterestDelta.Should().Be(coupon.AfterInterest!.Value - coupon.BeforeInterest.Value);
        }

        // A full quarter at 30/360 on 1,000,000: 12,500 at 5.00% and 13,125 at 5.25%.
        coupons.Should().Contain(coupon => coupon.BeforeInterest == 12_500m && coupon.AfterInterest == 13_125m && coupon.InterestDelta == 625m);
        diff.Periods.Should().OnlyContain(period => period.PrincipalDelta == 0m, "a coupon correction leaves principal alone");
        diff.TotalPrincipalDelta.Should().Be(0m);
        diff.TotalInterestDelta.Should().Be(coupons.Sum(coupon => coupon.InterestDelta));
        diff.ChangedPeriodCount.Should().Be(coupons.Length);
        diff.Periods.Select(period => period.PaymentDate).Should().BeInAscendingOrder();
        diff.Periods.Where(period => period.PaymentDate <= DateOnly.FromDateTime(AsOf.UtcDateTime))
            .Should().OnlyContain(period => period.Paid);
    }

    [Fact]
    public async Task CouponCorrection_OnOneMillionFace_SeparatesAnnualContractualChangeFromPrincipal()
    {
        var before = await CalculateAsync(Bond(couponRate: 5.00m));
        var after = await CalculateAsync(Bond(couponRate: 5.50m));

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Available);
        var year = diff.Periods.Where(period => period.PaymentDate.Year == 2027).ToArray();
        year.Should().HaveCount(4);
        year.Sum(period => period.BeforeInterest).Should().Be(50_000m);
        year.Sum(period => period.AfterInterest).Should().Be(55_000m);
        year.Sum(period => period.ExactInterestDelta).Should().Be(5_000m);
        diff.Periods.Should().OnlyContain(period => period.ExactPrincipalDelta == 0m);
    }

    [Fact]
    public async Task IdenticalTerms_ShowEveryPeriodUnchanged_WithZeroDeltas()
    {
        var before = await CalculateAsync(Bond(couponRate: 5.00m));
        var after = await CalculateAsync(Bond(couponRate: 5.00m));

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Available);
        diff.Periods.Should().NotBeEmpty().And.OnlyContain(period =>
            period.Change == SecurityCashFlowPeriodChange.Unchanged && period.InterestDelta == 0m && period.PrincipalDelta == 0m);
        diff.ChangedPeriodCount.Should().Be(0);
    }

    [Fact]
    public async Task MaturityExtension_ShowsAddedPeriods_AndMovesThePrincipal()
    {
        var before = await CalculateAsync(Bond(couponRate: 5.00m, maturity: "2028-01-01"));
        var after = await CalculateAsync(Bond(couponRate: 5.00m, maturity: "2028-07-01"));

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Available);
        var added = diff.Periods.Where(period => period.Change == SecurityCashFlowPeriodChange.Added).ToArray();
        added.Should().NotBeEmpty();
        added.Should().OnlyContain(period => period.BeforeInterest == null && period.BeforePrincipal == null);
        var oldMaturity = diff.Periods.Single(period => period.PaymentDate == new DateOnly(2028, 1, 1));
        oldMaturity.PrincipalDelta.Should().Be(-Par, "the old maturity no longer repays the principal");
        diff.Timing!.PeakPrincipalDelta.Should().Be(-Par);
        diff.Timing.PeakDate.Should().Be(new DateOnly(2028, 1, 1));
        diff.TotalPrincipalDelta.Should().Be(0m, "the principal moves to the new maturity");
    }

    [Fact]
    public void ARemovedPaymentDate_IsReportedWithoutAnAfterSide()
    {
        var before = Synthetic(("2027-01-01", 12_500m, 0m), ("2027-04-01", 12_500m, Par));
        var after = Synthetic(("2027-01-01", 12_500m, Par));

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        var removed = diff.Periods.Single(period => period.Change == SecurityCashFlowPeriodChange.Removed);
        removed.PaymentDate.Should().Be(new DateOnly(2027, 4, 1));
        removed.AfterInterest.Should().BeNull();
        removed.InterestDelta.Should().Be(-12_500m);
        removed.PrincipalDelta.Should().Be(-Par);
    }

    [Fact]
    public void RowsOnTheSameDate_AreComparedAsOneDate()
    {
        var before = Synthetic(("2027-01-01", 12_500m, 0m), ("2027-01-01", 0m, Par));
        var after = Synthetic(("2027-01-01", 12_500m, Par));

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Periods.Should().ContainSingle().Which.Change.Should().Be(SecurityCashFlowPeriodChange.Unchanged);
    }

    [Fact]
    public void AMissingSide_IsUnavailable_AndImpliesNoZeroDelta()
    {
        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(null, Synthetic(("2027-01-01", 1m, 0m))));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Unavailable);
        diff.Reason.Should().Contain("Before");
        diff.Periods.Should().BeEmpty();
    }

    [Fact]
    public void ABlockedSide_IsUnavailable_WithTheBlockedReason()
    {
        var blocked = Synthetic(("2027-01-01", 1m, 0m));
        blocked = blocked with { Projection = blocked.Projection with { BlockedReason = "coupon unit undeclared" } };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(Synthetic(("2027-01-01", 1m, 0m)), blocked));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Unavailable);
        diff.Reason.Should().Contain("After").And.Contain("coupon unit undeclared");
    }

    [Fact]
    public void DifferentMarketInputs_RefuseTheComparison()
    {
        var side = Synthetic(("2027-01-01", 1m, 0m));
        var receipt = Receipt(side, side) with
        {
            Issues = [new SecurityImpactIssue("MarketInputsDiffer", "A shared index resolved to different market inputs.")]
        };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(receipt);

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.MarketInputsDiffer);
        diff.Periods.Should().BeEmpty();
    }

    [Fact]
    public void ANonBond_IsNotCompared()
    {
        var side = Synthetic(("2027-01-01", 1m, 0m));
        var receipt = Receipt(side, side);
        receipt = receipt with { ProposedTerms = receipt.ProposedTerms with { AssetClass = "Swap" } };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(receipt);

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.NotBond);
        diff.Reason.Should().Contain("Swap");
    }

    [Fact]
    public async Task RetainedSchedule_SeparatesUtcDates_PreservesSignedPeakAndLeavesEvidenceUnchanged()
    {
        var before = Synthetic(("2026-09-01", 1m, 10m), ("2026-07-01", 3m, 10m), ("2026-08-01", 4m, 0m));
        var after = Synthetic(("2026-07-01", 2m, 0m), ("2026-08-01", 4.125m, 20m), ("2026-09-01", 2m, 0m));
        var receipt = Receipt(before, after);
        receipt = receipt with { ContentSha256 = FileSecurityMasterImpactPreviewStore.ReceiptHash(receipt) };
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileSecurityMasterImpactPreviewStore(directory.FullName);
            await store.RetainAsync(receipt);
            var reopened = new FileSecurityMasterImpactPreviewStore(directory.FullName);
            var retained = await reopened.GetAsync(receipt.Scope, receipt.ContentSha256);

            var diff = SecurityCashFlowReceiptDiffCalculator.Compare(retained!);

            diff.Timing!.Earlier.Should().Be(new SecurityCashFlowWindow(1, -1m, -10m));
            diff.Timing.OnDate.Should().Be(new SecurityCashFlowWindow(1, 0.125m, 20m));
            diff.Timing.Later.Should().Be(new SecurityCashFlowWindow(1, 1m, -10m));
            diff.Timing.PeakPrincipalDelta.Should().Be(-10m, "equal magnitudes retain the earliest signed peak");
            diff.Timing.PeakDate.Should().Be(new DateOnly(2026, 7, 1));
            diff.Periods.Select(p => p.CumulativePrincipalDelta).Should().Equal(-10m, 10m, 0m);
            diff.TotalPrincipalDelta.Should().Be(0m);
            diff.TotalInterestDelta.Should().Be(0.125m);
            FileSecurityMasterImpactPreviewStore.ReceiptHash(retained!).Should().Be(receipt.ContentSha256);
            (await store.GetAsync(receipt.Scope, receipt.ContentSha256))!.ContentSha256.Should().Be(receipt.ContentSha256);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SameTotalAndOuterDates_ExposeChangedInternalAccrualBoundary()
    {
        var side = Synthetic(("2027-01-01", 10m, 0m));
        var row = side.Projection.Schedule.Single();
        var start = new DateOnly(2026, 7, 1);
        var end = new DateOnly(2027, 1, 1);
        SecurityCashFlowCalculationReceipt Split(DateOnly boundary) => side with
        {
            Projection = side.Projection with
            {
                Schedule = [row with { AccrualStart = start, AccrualEnd = boundary }, row with { AccrualStart = boundary, AccrualEnd = end }]
            }
        };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(Split(start.AddMonths(3)), Split(start.AddMonths(4))));

        var period = diff.Periods.Should().ContainSingle().Which;
        period.InterestDelta.Should().Be(0m);
        period.Change.Should().Be(SecurityCashFlowPeriodChange.Changed);
        period.BeforeAccruals[0].End.Should().Be(new DateOnly(2026, 10, 1));
        period.AfterAccruals[0].End.Should().Be(new DateOnly(2026, 11, 1));
    }

    [Fact]
    public void ForeignLegCurrency_IsReadFromRetainedTermsEvenWhenOmittedFromProjectionJson()
    {
        var side = Synthetic(("2027-01-01", 10m, Par));
        var security = side.Security with
        {
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new { termsFormat = "flat", legs = new[] { new { currency = "EUR" } } })
        };
        var terms = StructuredCashFlowTermsResolver.Resolve(security);
        terms.Legs.Should().ContainSingle().Which.Currency.Should().Be("EUR");
        var restored = JsonSerializer.Deserialize<StructuredCashFlowTerms>(JsonSerializer.Serialize(terms));
        var after = side with { Security = security, Projection = side.Projection with { TermsUsed = restored } };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(side, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Unavailable);
        diff.Reason.Should().Contain("leg currency");
    }

    [Fact]
    public void UnobservedFactor_IsDistinctFromAnObservedZero()
    {
        var side = Synthetic(("2027-01-01", 0m, Par));
        var date = new DateOnly(2027, 1, 1);
        var after = side with { FactorObservations = [new(date, 0m)] };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(side, after));

        diff.Timing!.FactorChanges.Should().ContainSingle().Which.Should().Be(new SecurityFactorInputChange(date, null, 0m));
        diff.Timing.PeakDate.Should().BeNull();
    }

    [Theory]
    [InlineData("currency")]
    [InlineData("missing currency")]
    [InlineData("class")]
    [InlineData("identity")]
    [InlineData("revision")]
    [InlineData("model")]
    [InlineData("scenario")]
    [InlineData("cutoff")]
    [InlineData("per 100")]
    [InlineData("empty")]
    [InlineData("blocked")]
    [InlineData("duplicate observations")]
    public void IncompatibleEvidence_RefusesAmountsAndTiming(string mismatch)
    {
        var side = Synthetic(("2027-01-01", 1m, Par));
        var date = new DateOnly(2026, 8, 1);
        var after = mismatch switch
        {
            "currency" => side with { Security = side.Security with { Currency = "EUR" } },
            "missing currency" => side with { Security = side.Security with { Currency = "" } },
            "class" => side with { Security = side.Security with { AssetClass = "StructuredCredit" } },
            "identity" => side with { Projection = side.Projection with { SecurityId = Guid.Empty } },
            "revision" => side with { Context = side.Context with { SecurityVersion = 99 } },
            "model" => side with { ModelVersion = "another" },
            "scenario" => side with { Scenario = StructuredCashFlowScenario.Up100 },
            "cutoff" => side with { Context = side.Context with { AsOf = AsOf.AddDays(1) } },
            "per 100" => side with { Projection = side.Projection with { IsNormalizedPer100 = true } },
            "empty" => side with { Projection = side.Projection with { Schedule = [] } },
            "blocked" => side with { Projection = side.Projection with { Blocker = new("missing", "No fixing") } },
            "duplicate observations" => side with { FactorObservations = [new(date, 0.85m), new(date, 0.9m)] },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(side, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Unavailable);
        diff.Reason.Should().NotBeNullOrWhiteSpace();
        diff.Periods.Should().BeEmpty();
        diff.Timing.Should().BeNull();
    }

    [Fact]
    public void IndependentCheck_PreservesDecimalsBeyondBrowserNumberPrecision()
    {
        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(
            Synthetic(("2027-01-01", 0m, 100m)), Synthetic(("2027-01-01", 0.123456789012345678m, 99m))));
        var row = JsonSerializer.SerializeToElement(diff.Periods.Single(), JsonSerializerOptions.Web);
        row.GetProperty("exactInterestDelta").GetString().Should().Be("0.123456789012345678");
        row.GetProperty("exactPrincipalDelta").GetString().Should().Be("-1");
    }

    private static async Task<SecurityCashFlowCalculationReceipt> CalculateAsync(SecurityDetailDto bond)
    {
        var service = new SecurityMasterCashFlowService(Substitute.For<ISecurityMasterCashFlowStore>(), [],
            Substitute.For<ISecurityMasterQueryService>(), NullLogger<SecurityMasterCashFlowService>.Instance,
            receiptStore: Substitute.For<ISecurityCashFlowReceiptStore>());
        var source = new SecurityCashFlowSourceDto(bond.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet,
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"), false, null, null);
        var calculation = await service.EvaluateProjectionAsync(bond, source, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf));
        calculation.Projection.BlockedReason.Should().BeNull();
        return calculation;
    }

    private static readonly Guid BondId = Guid.NewGuid();

    // A quarterly 30/360 bullet bond, par 1,000,000, 2026-01-01 to the given maturity, coupon in Percent.
    private static SecurityDetailDto Bond(decimal couponRate, string maturity = "2028-01-01")
    {
        var terms = JsonDocument.Parse(
            "{\"termsFormat\":\"flat\",\"assetClassTermsVersion\":2,\"issueDate\":\"2026-01-01\",\"maturity\":\"" + maturity + "\"," +
            "\"couponType\":\"Fixed\",\"couponRate\":" + couponRate.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," +
            "\"dayCount\":\"30/360\",\"isCallable\":false,\"issuerName\":\"ACME Corp\",\"subclass\":\"Corporate\",\"par\":1000000," +
            "\"paymentFrequency\":\"Quarterly\",\"scheduleConventions\":{\"couponRateUnit\":\"Percent\"}}").RootElement.Clone();
        return new SecurityDetailDto(BondId, "Bond", SecurityStatusDto.Active, "Quarterly bond", "USD",
            JsonSerializer.SerializeToElement(new { displayName = "Quarterly bond", currency = "USD" }), terms,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, "123456783", true, AsOf.AddYears(-1))], [],
            1, AsOf.AddYears(-1), null);
    }

    internal static SecurityCashFlowCalculationReceipt Synthetic(params (string Date, decimal Interest, decimal Principal)[] rows)
    {
        var schedule = rows.Select(row => new StructuredCashFlowScheduleEntry(
            DateTimeOffset.Parse(row.Date + "T00:00:00Z"), row.Principal, row.Interest, 1m)).ToArray();
        var bond = Bond(5m);
        return new SecurityCashFlowCalculationReceipt("synthetic", bond,
            new SecurityCashFlowSourceDto(bond.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet, AsOf, false, null, null),
            StructuredCashFlowScenario.Base, new BondCalculationContext(AsOf), [],
            new StructuredCashFlowProjectionDto(bond.SecurityId, StructuredCashFlowSourceKind.CalculatedBullet,
                StructuredCashFlowScenario.Base, AsOf, schedule),
            "synthetic");
    }

    internal static SecurityMasterImpactPreviewReceipt Receipt(
        SecurityCashFlowCalculationReceipt? before, SecurityCashFlowCalculationReceipt? after)
    {
        var terms = before?.Security ?? after?.Security ?? Bond(5m);
        var asOf = before?.Context.AsOf ?? after?.Context.AsOf ?? AsOf;
        return new SecurityMasterImpactPreviewReceipt("security-master-impact-v1", new SecurityMasterImpactScope("tenant"),
            terms.SecurityId, Guid.NewGuid(), terms.Version, "revision", "terms", terms, after?.Security ?? terms, asOf, asOf,
            new SecurityAffectedLedgerBooksResult(SecurityImpactCompleteness.Unavailable, [], "none", []), [],
            new SecurityReleasedReportImpact(SecurityImpactCompleteness.Unavailable, [], "none", []),
            before, after, [], "dependencies", new string('a', 64));
    }
}
