using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Time.Testing;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityPrincipalFactorConsistencyAmendmentTests
{
    private const StructuredCashFlowScenario Base = StructuredCashFlowScenario.Base;
    private static readonly DateOnly Issue = new(2026, 1, 1);

    [Theory]
    [InlineData("factorDate", 10, 25)]
    [InlineData("currentFactorDate", 25, 10)]
    [InlineData("factorDate", 19, 25)]
    public async Task ScalarDateCannotMoveAPaydownAcrossAnAmendmentOrWithinAnEarnedCoupon(
        string field, int oldDay, int newDay)
    {
        var original = WithTerms(Bond(), ("factorScheduleEntries", null), ("currentFactor", 0.90m),
            (field, new DateOnly(2026, 9, oldDay)));
        var amendment = WithTerms(original, (field, new DateOnly(2026, 9, newDay))) with
        { Version = 2, EffectiveFrom = KnownNovember1.AddMonths(-2).AddDays(14) };
        var observations = await PublishedOpening();
        var clock = new FakeTimeProvider(KnownNovember5);
        foreach (var pool in new[] { original, amendment })
        {
            var standalone = await Service(observations, clock: clock, pool: pool).GetProjectionAsOfAsync(BondId, Base, AsOf);
            standalone!.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        }

        // Without the boundary check the first two cases pay 1.1m and 0.9m. The third
        // conserves principal but accrues against the wrong paydown date.
        var service = Service(observations, clock: clock, timeline: await TimelineAsync(original, amendment),
            updated: KnownNovember1, pool: amendment);
        RefusesComposition((await service.GetProjectionAsOfAsync(BondId, Base, AsOf))!);
    }

    [Fact]
    public async Task MovingADatedOpeningFactorToOctoberCannotReissuePrincipalInAugust()
    {
        var original = WithTerms(DeclaredBond(),
            ("factorScheduleEntries", new[] { new StructuredFactorScheduleEntry(Issue.AddMonths(-2), 1m) }),
            ("currentFactor", 0.8m), ("factorDate", Issue.AddMonths(-1)),
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(October, 200_000m) }));
        var amendment = WithTerms(original, ("factorDate", October)) with
        { Version = 2, EffectiveFrom = AsOf.AddMonths(2) };
        var clock = new FakeTimeProvider(KnownNovember5);
        var opening = await Service(null, clock: clock, pool: original).GetProjectionAsOfAsync(BondId, Base, AsOf);
        opening!.Schedule.Sum(row => row.PrincipalAmount).Should().Be(800_000m);

        var service = Service(null, clock: clock, timeline: await TimelineAsync(original, amendment), pool: amendment);
        RefusesComposition((await service.GetProjectionAsOfAsync(BondId, Base, AsOf))!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MidCouponInstallmentChangeCannotDuplicateOrDropTheFinalCouponAndRedemption(bool addPayment)
    {
        var bullet = WithTerms(DeclaredBond(),
            ("factorScheduleEntries", new[] { new StructuredFactorScheduleEntry(Issue, 1m) }));
        var installment = WithTerms(bullet, ("factorScheduleEntries", null),
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(new DateOnly(2026, 12, 20), 100_000m) }));
        var first = addPayment ? bullet : installment;
        var amendment = (addPayment ? installment : bullet) with
        { Version = 2, EffectiveFrom = KnownNovember1.AddMonths(1).AddDays(14) };
        var clock = new FakeTimeProvider(amendment.EffectiveFrom.AddDays(6));
        var observations = await PublishedOpening();
        foreach (var bond in new[] { first, amendment })
        {
            var single = await Service(observations, clock: clock, pool: bond).GetProjectionAsOfAsync(BondId, Base, AsOf);
            single!.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        }
        var service = Service(observations, clock: clock, timeline: await TimelineAsync(first, amendment), pool: amendment);
        RefusesComposition((await service.GetProjectionAsOfAsync(BondId, Base, AsOf))!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardInstallmentAfterAnEarnedCouponKeepsOneCouponAndOneRedemption(bool addPayment)
    {
        var bullet = WithTerms(DeclaredBond(), ("factorScheduleEntries", null));
        var installment = WithTerms(bullet,
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(new DateOnly(2026, 12, 20), 100_000m) }));
        var first = addPayment ? bullet : installment;
        var amendment = (addPayment ? installment : bullet) with { Version = 2, EffectiveFrom = KnownNovember1 };
        var service = Service(await PublishedOpening(), clock: new FakeTimeProvider(KnownNovember5),
            timeline: await TimelineAsync(first, amendment), pool: amendment);
        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);

        result!.BlockedReason.Should().BeNull();
        result.Schedule.Should().ContainSingle(row => row.PeriodDate == KnownNovember1 && row.InterestAmount == 5_000m);
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        var last = result.Schedule.Should().ContainSingle(row => row.PeriodDate == KnownNovember1.AddMonths(2)).Which;
        last.PrincipalAmount.Should().Be(addPayment ? 900_000m : 1_000_000m);
        last.InterestAmount.Should().Be(addPayment ? 4_816.6667m : 5_000m);
    }

    [Fact]
    public async Task ScalarDateCanMoveWhenBothDatesFollowTheEarnedCoupon()
    {
        var original = WithTerms(Bond(), ("factorScheduleEntries", null), ("currentFactor", 0.90m),
            ("factorDate", new DateOnly(2026, 11, 10)));
        var amendment = WithTerms(original, ("factorDate", new DateOnly(2026, 11, 25))) with
        { Version = 2, EffectiveFrom = KnownNovember1.AddMonths(-2).AddDays(14) };
        var service = Service(await PublishedOpening(), clock: new FakeTimeProvider(KnownNovember5),
            timeline: await TimelineAsync(original, amendment), pool: amendment);
        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);

        result!.BlockedReason.Should().BeNull();
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        result.Schedule.Should().ContainSingle(row => row.PrincipalAmount == 100_000m)
            .Which.PeriodDate.Should().Be(KnownNovember1.AddDays(24));
    }

    [Fact]
    public async Task ChangingIssueCannotRemoveAnAlreadyPaidInstallmentFromTheContract()
    {
        var original = WithTerms(DeclaredBond(), ("factorScheduleEntries", null),
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(Issue.AddDays(14), 100_000m) }));
        var amendment = WithTerms(original, ("issueDate", Issue.AddMonths(1))) with
        { Version = 2, EffectiveFrom = AsOf.AddMonths(-2) };
        var service = Service(null, clock: new FakeTimeProvider(KnownNovember5),
            timeline: await TimelineAsync(original, amendment), pool: amendment);
        RefusesComposition((await service.GetProjectionAsOfAsync(BondId, Base, AsOf))!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompositionCannotLoseDeclaredScheduleEvidenceAtTheLedgerGate(bool declareFirst)
    {
        var declared = WithTerms(DeclaredBond(), ("factorScheduleEntries", null),
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(new DateOnly(2026, 12, 20), 100_000m) }));
        var plain = WithTerms(declared, ("scheduleConventions", null), ("couponRate", 0m), ("principalSchedule", null));
        var first = declareFirst ? declared : plain;
        var amendment = (declareFirst ? plain : declared) with { Version = 2, EffectiveFrom = KnownNovember1 };
        var service = Service(null, clock: new FakeTimeProvider(KnownNovember5), updated: KnownNovember5,
            timeline: await TimelineAsync(first, amendment), pool: amendment);
        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        result!.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("evidence");
        result.Schedule.Should().BeEmpty();
        StructuredCashFlowLedgerGate.IsPostable(result).Should().BeFalse();
    }

    [Fact]
    public async Task TwoCouponsPayingOnTheSameMondayKeepTheirOwnAccrualTerms()
    {
        // The regular coupon rolls from Sunday. The one-day final stub starts at the rate change.
        var original = WithTerms(DeclaredBond(), ("factorScheduleEntries", null), ("issueDate", October),
            ("maturity", October.AddMonths(1).AddDays(1)),
            ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(October.AddDays(14), 100_000m) }),
            ("scheduleConventions", new
            {
                couponRateUnit = "Percent",
                accrualAdjusted = false,
                businessDayConvention = "Following",
                paymentCalendars = new[] { "WEEKENDS" }
            }));
        var amendment = WithTerms(original, ("couponRate", 12m)) with { Version = 2, EffectiveFrom = KnownNovember1 };
        var service = Service(null, clock: new FakeTimeProvider(KnownNovember5), pool: amendment,
            timeline: await TimelineAsync(original, amendment),
            calendars: new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]));
        var result = await service.GetProjectionAsOfAsync(BondId, Base, KnownNovember1.AddMonths(-1));
        result!.BlockedReason.Should().BeNull();
        var coupons = result.Schedule.Where(row => row.PeriodDate == KnownNovember1.AddDays(1)).ToArray();
        coupons.Select(row => row.InterestAccrualStart).Should().Equal(October, October.AddMonths(1));
        coupons.Select(row => row.InterestAmount).Should().Equal(4_733.3333m, 300m);
        coupons.Select(row => row.PrincipalAmount).Should().Equal(0m, 900_000m);
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
    }

    private static async Task<FixedObservations> PublishedOpening()
    {
        var observation = (await Restated().ListAsync(BondId)).First() with { EffectiveDate = Issue, Factor = 1m };
        return new([observation]);
    }

    private static void RefusesComposition(StructuredCashFlowProjectionDto result)
    {
        result.BlockedReason.Should().StartWith(SecurityMasterCashFlowService.ValidTimeCompositionUnsupportedCode)
            .And.Contain("principal");
        result.Schedule.Should().BeEmpty();
        result.FactorSchedule.Should().BeNull();
        result.TermsPeriods.Should().BeNull();
        StructuredCashFlowLedgerGate.IsPostable(result).Should().BeFalse();
    }
}
