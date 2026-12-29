using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class FixedBondForecastTests
{
    private static readonly Guid BondId = Guid.Parse("41945f3b-d012-4092-aa2c-290edccbe845");
    private static readonly DateTimeOffset Issue = ValuationTestSecurities.AsOf;
    private static readonly DateTimeOffset April = Issue.AddMonths(3);
    private static readonly DateTimeOffset July = Issue.AddMonths(6);

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task CouponAndPaydown_CarryUnpaidInterestAndOnlyRedeemRemainingFace(int valuationMonth)
    {
        var reader = Reader(Revision(1, Issue, 10), Revision(2, April, 5), Revision(3, July, 7.5m));
        var forecast = await FixedBondForecast.CalculateAsync(reader, BondId,
            ValuationTestSecurities.AsOfDate.AddMonths(valuationMonth), Issue);
        forecast.Projection.Blockers.Should().BeEmpty();
        var rows = forecast.Projection.Events;
        rows.Select(row => row.Date).Should().OnlyHaveUniqueItems();
        if (valuationMonth <= 3)
        {
            rows.Should().HaveCount(3);
            rows[0].Date.Should().Be(new DateOnly(2026, 4, 1));
            rows[0].OpeningBalance.Should().Be(36_000m);
            rows[0].ScheduledPrincipal.Should().Be(7_200m);
            rows[0].ClosingBalance.Should().Be(28_800m);
            rows[0].CashInterest.Should().Be(0m);
        }
        else
            rows.Should().HaveCount(2);

        // ACT/360. Jan-Apr earns 36,000 x 10% x 90/360 = 900.
        // Apr-Jul earns 28,800 x 5% x 91/360 = 364. Both pay once on July 1.
        rows[^2].Date.Should().Be(new DateOnly(2026, 7, 1));
        rows[^2].OpeningBalance.Should().Be(28_800m);
        rows[^2].CashInterest.Should().Be(1_264m);
        rows[^2].ScheduledPrincipal.Should().Be(0m);
        // The July change applies only to Jul-Jan, 28,800 x 7.5% x 184/360 = 1,104.
        rows[^1].Date.Should().Be(new DateOnly(2027, 1, 1));
        rows[^1].CashInterest.Should().Be(1_104m);
        rows[^1].ScheduledPrincipal.Should().Be(28_800m);
        rows[^1].ClosingBalance.Should().Be(0m);
        rows.Sum(row => row.ScheduledPrincipal).Should().Be(valuationMonth <= 3 ? 36_000m : 28_800m);
        rows.Sum(row => row.CashInterest).Should().Be(2_368m);

        forecast.Inputs.Select(input => input.Version).Should().Equal(1L, 2L, 3L);
        forecast.Inputs.Select(input => input.AsOf).Should().Equal(Issue, April, July);
        forecast.Inputs.Should().OnlyContain(input => input.Id == BondId && input.RecordedAt == Issue
            && input.ContentSha256 != null && input.ContentSha256.Length == 64);
        forecast.Inputs.Select(input => input.ContentSha256).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Correction_ReplacesOnlyTheRevisionKnownAtTheCutoff()
    {
        var reader = Reader(Revision(1, Issue, 10), Revision(2, April, 5),
            Revision(3, April, 10) with { EventTimestamp = July });
        var before = await FixedBondForecast.CalculateAsync(reader, BondId, new(2026, 5, 1), July.AddTicks(-1));
        var after = await FixedBondForecast.CalculateAsync(reader, BondId, new(2026, 5, 1), July);

        before.Inputs.Select(input => input.Version).Should().Equal(1L, 2L);
        after.Inputs.Select(input => input.Version).Should().Equal(1L, 3L);
        before.Projection.Events.Select(row => row.CashInterest).Should().Equal(1_264m, 736m);
        after.Projection.Events.Select(row => row.CashInterest).Should().Equal(1_628m, 1_472m);
    }

    [Theory]
    [InlineData(0, 3600)]
    [InlineData(1, 7200)]
    public async Task ChangedPrincipalHistoryOrIntradayTransition_Refuses(int hours, int repayment)
    {
        var reader = Reader(Revision(1, Issue, 10), Revision(2, April.AddHours(hours), 5, repayment));
        var calculate = () => FixedBondForecast.CalculateAsync(reader, BondId, new(2026, 1, 1), Issue);
        await calculate.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task AmendmentOnRedemptionDate_DoesNotAssumeOldPrincipalRemainsDue()
    {
        var reader = Reader(Revision(1, Issue, 10), Revision(2, Issue.AddYears(1), 5, 3600));
        var calculate = () => FixedBondForecast.CalculateAsync(reader, BondId, new(2026, 1, 1), Issue);
        await calculate.Should().ThrowAsync<NotSupportedException>().WithMessage("*redemption*");
    }

    [Fact]
    public async Task MissingOpeningHistory_CannotBackfillIssueFromLaterTerms()
    {
        var reader = Reader(Revision(1, April, 5));
        var calculate = () => FixedBondForecast.CalculateAsync(reader, BondId, new(2026, 5, 1), Issue);
        await calculate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*coverage from issue*");
    }

    private static SecurityMasterValidTimeQuery Reader(params SecurityMasterEventEnvelope[] events)
    {
        var store = Substitute.For<ISecurityMasterEventStore>();
        store.LoadAsync(BondId, Arg.Any<CancellationToken>()).Returns(events);
        return new(store);
    }

    private static SecurityMasterEventEnvelope Revision(long version, DateTimeOffset from, decimal rate, int repayment = 7200)
    {
        var bond = ValuationTestSecurities.Bond(BondId);
        var empty = JsonSerializer.SerializeToElement(new { });
        var terms = SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
        {
            assetClassTermsVersion = 2,
            issueDate = "2026-01-01",
            maturity = "2027-01-01",
            par = 36_000m,
            couponRate = rate,
            paymentFrequency = "SemiAnnual",
            dayCountConvention = "ACT/360",
            principalSchedule = new[] { new { paymentDate = "2026-04-01", amount = repayment } },
            scheduleConventions = new { couponRateUnit = "Percent", accrualAdjusted = false }
        }));
        var definition = new SecurityEconomicDefinitionRecord(BondId, "FixedIncome", null, "Bond", "Bond",
            null, null, bond.Status, bond.DisplayName, bond.Currency, empty, bond.CommonTerms, empty, empty,
            version, Issue, null, bond.Identifiers, "Bond", terms);
        return SecurityMasterMapping.ToEventEnvelope(definition, version == 1 ? "SecurityCreated" : "TermsAmended",
            "test", "synthetic", "coupon review", version, from) with
        { EventTimestamp = Issue };
    }
}
