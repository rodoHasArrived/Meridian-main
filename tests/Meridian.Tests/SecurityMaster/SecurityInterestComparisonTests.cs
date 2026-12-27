using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using NSubstitute;
using static Meridian.Tests.SecurityMaster.SecurityCashFlowReceiptDiffTests;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityInterestComparisonTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly End = new(2027, 1, 1);

    [Fact]
    public void DeferredCoupons_ReallocationWithinOnePaymentDate_IsVisibleDespiteEqualTotals()
    {
        var original = Synthetic(("2027-01-01", 30m, 0m));
        var row = original.Projection.Schedule.Single();
        var first = row with { AccrualStart = Start, AccrualEnd = Start.AddMonths(6), InterestAmount = 10m };
        var second = row with { AccrualStart = first.AccrualEnd, AccrualEnd = End, InterestAmount = 20m };
        var before = original with { Projection = original.Projection with { Schedule = [second, first] } };
        var after = original with
        {
            Projection = original.Projection with { Schedule = [first with { InterestAmount = 15m }, second with { InterestAmount = 15m }] }
        };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.ChangedPeriodCount.Should().Be(1);
        diff.TotalInterestDelta.Should().Be(0m);
        diff.Timing!.Later.ChangedDates.Should().Be(1);
        var changes = diff.Periods.Single().InterestChanges;
        changes.Select(c => c.Before!.Interest).Should().Equal(10m, 20m);
        changes.Select(c => c.After!.Interest).Should().Equal(15m, 15m);
        changes.Should().OnlyContain(c => c.Before!.HasUnsegmentedInterest && c.After!.Segments.Count == 0);
        var reversed = before with { Projection = before.Projection with { Schedule = [first, second] } };
        SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, reversed)).ChangedPeriodCount.Should().Be(0);
    }

    [Fact]
    public void NegativeCoupon_MovingToAnotherInterval_PreservesAbsentAndExplicitZero()
    {
        var side = Synthetic(("2027-01-01", -2.50m, 0m));
        var first = side.Projection.Schedule.Single() with { AccrualStart = Start, AccrualEnd = Start.AddMonths(6) };
        var second = first with { AccrualStart = first.AccrualEnd, AccrualEnd = End };
        var before = side with { Projection = side.Projection with { Schedule = [first] } };
        var after = side with { Projection = side.Projection with { Schedule = [first with { InterestAmount = 0m }, second] } };

        var period = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after)).Periods.Single();

        period.InterestDelta.Should().Be(0m);
        period.InterestChanges[0].After!.Interest.Should().Be(0m);
        period.InterestChanges[1].Before.Should().BeNull();
        period.InterestChanges[1].After!.Interest.Should().Be(-2.50m);
    }

    [Fact]
    public void ZeroCouponPool_EarlierPaydownChangesEarningBasisWithoutChangingCashOnCouponDate()
    {
        var before = Pool(4);
        var after = Pool(7);
        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Timing!.AssetClass.Should().Be("StructuredCredit");
        diff.TotalInterestDelta.Should().Be(0m);
        diff.TotalPrincipalDelta.Should().Be(0m);
        diff.ChangedPeriodCount.Should().Be(1);
        var change = diff.Periods.Single().InterestChanges.Single();
        change.Before!.Segments[0].End.Should().Be(new DateOnly(2026, 4, 1));
        change.After!.Segments[0].End.Should().Be(new DateOnly(2026, 7, 1));
        change.After.Segments[1].FactorAfter.Should().Be(0m);
        change.After.Interest.Should().Be(0m);
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("face")]
    [InlineData("gap")]
    [InlineData("version")]
    [InlineData("closing")]
    [InlineData("interest")]
    public void UnreliablePoolEvidence_RefusesComparison(string defect)
    {
        var before = Pool(4);
        var row = before.Projection.Schedule.Single();
        var first = row.InterestSegments![0];
        var invalid = defect switch
        {
            "face" => first with { ReferencePrincipal = 900m },
            "gap" => first with { End = first.End.AddDays(-1) },
            "closing" => first with { FactorAfter = null },
            "interest" => first with { UnroundedInterestAmount = 1m },
            _ => first
        };
        var last = row.InterestSegments[1];
        if (defect == "terminal")
            last = last with { FactorAfter = 0.5m };
        var changed = row with { InterestSegments = [invalid, last], RowVersion = defect == "version" ? 1 : 2 };
        var after = before with { Projection = before.Projection with { Schedule = [changed] } };

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(before, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Unavailable);
        diff.Reason.Should().Contain("After");
        diff.Periods.Should().BeEmpty();
        diff.Timing.Should().BeNull();
    }

    [Fact]
    public void MixedHistoricalRowVersions_RefuseEvenWhenIndividualRowsAreSupported()
    {
        var side = Pool(4);
        var legacy = Synthetic(("2026-04-01", 0m, 200m)).Projection.Schedule.Single();
        var mixed = side with { Projection = side.Projection with { Schedule = [legacy, .. side.Projection.Schedule] } };
        SecurityCashFlowReceiptDiffCalculator.Compare(Receipt(side, mixed)).Status.Should().Be(SecurityCashFlowDiffStatus.Unavailable);
    }

    private static SecurityCashFlowCalculationReceipt Pool(int month)
    {
        var side = Synthetic(("2027-01-01", 0m, 600m));
        var date = new DateOnly(2026, month, 1);
        var row = side.Projection.Schedule.Single() with
        {
            RowVersion = 2,
            InterestMeasuredFrom = Start,
            InterestMeasuredTo = End,
            Factor = 0m,
            InterestSegments =
            [
                new(Start, date, 800m, 0m, 0.8m, Start, End) { FactorAfter = 0.6m },
                new(date, End, 600m, 0m, 0.6m, Start, End) { FactorAfter = 0m }
            ]
        };
        return side with
        {
            Security = side.Security with { AssetClass = "StructuredCredit", AssetSpecificTerms = JsonSerializer.SerializeToElement(new { par = 1000m, fixedCouponRate = 0m }) },
            Projection = side.Projection with { Schedule = [row], TermsUsed = StructuredCashFlowTerms.Empty with { PrincipalFace = 1000m } }
        };
    }
}

public sealed partial class StructuredCashFlowScheduleRowVersionTests
{
    [Fact]
    public async Task PoolPaydownDelayedOneQuarter_ReopenedImpactRetainsExactEarningBasisAndOriginalDigest()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var original = FactoredSecurity();
            var corrected = FactoredSecurity("2026-10-01");
            async Task<SecurityCashFlowCalculationReceipt> Capture(SecurityDetailDto security) =>
                (await Service(Substitute.For<ISecurityCashFlowReceiptStore>(), security)
                    .CaptureProjectionAsync(security.SecurityId, StructuredCashFlowScenario.Base, new BondCalculationContext(AsOf)))!;
            var receipt = Receipt(await Capture(original), await Capture(corrected));
            receipt = receipt with { ContentSha256 = FileSecurityMasterImpactPreviewStore.ReceiptHash(receipt) };
            await new FileSecurityMasterImpactPreviewStore(directory.FullName).RetainAsync(receipt);

            var reopened = new FileSecurityMasterImpactPreviewStore(directory.FullName);
            var stored = await reopened.GetAsync(receipt.Scope, receipt.ContentSha256);
            var diff = SecurityCashFlowReceiptDiffCalculator.Compare(stored!);

            diff.Status.Should().Be(SecurityCashFlowDiffStatus.Available, diff.Reason);
            var coupon = diff.Periods.Single(p => p.PaymentDate == new DateOnly(2027, 1, 1));
            // 30/360 at 5%: 800 for half a year then 600 for half, versus 3/4 and 1/4.
            coupon.BeforeInterest.Should().Be(35m);
            coupon.AfterInterest.Should().Be(37.5m);
            coupon.InterestDelta.Should().Be(2.5m);
            var change = coupon.InterestChanges.Single();
            change.After!.Segments.Select(s => s.UnroundedInterestAmount).Should().Equal(30m, 7.5m);
            change.Before!.Segments.Select(s => s.ReferencePrincipal).Should().Equal(800m, 600m);
            change.After.Segments[0].FactorAfter.Should().Be(0.6m);
            FileSecurityMasterImpactPreviewStore.ReceiptHash(stored!).Should().Be(receipt.ContentSha256);
            (await reopened.GetAsync(new("other"), receipt.ContentSha256)).Should().BeNull();
        }
        finally { directory.Delete(true); }
    }
}
