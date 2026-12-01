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
        var terms = Bond(5m);
        return new SecurityMasterImpactPreviewReceipt("security-master-impact-v1", new SecurityMasterImpactScope("tenant"),
            terms.SecurityId, Guid.NewGuid(), 1, "revision", "terms", terms, terms, AsOf, AsOf,
            new SecurityAffectedLedgerBooksResult(SecurityImpactCompleteness.Unavailable, [], "none", []), [],
            new SecurityReleasedReportImpact(SecurityImpactCompleteness.Unavailable, [], "none", []),
            before, after, [], "dependencies", new string('a', 64));
    }
}
