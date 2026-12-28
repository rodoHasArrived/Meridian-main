using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

public sealed class FinancialArrangementInterimTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Coupon = new(2027, 1, 1);
    private static readonly FinancialArrangementDefinition Note = new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic note", "USD", Start, Start.AddYears(2),
        100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
        new(ArrangementRepaymentKind.Bullet), FixedRate: 6m);

    [Fact]
    public void HalfYearAccrual_ExcludesFeesAndResetsWhenCouponIsDue()
    {
        var note = Note with { Fees = [new("servicing", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 25m)] };
        var preview = FinancialArrangementBuilder.Preview(new(note));
        // 100,000 × 6% × 180/360 = 3,000. The 25 servicing charge is due only on the coupon date.
        var mid = FinancialArrangementInterim.Calculate(preview, new(2026, 7, 1));
        mid.AccruedCashInterest.Should().Be(3_000m);
        mid.CashInterestDue.Should().Be(0m);
        mid.FeesDue.Should().Be(0m);
        var due = FinancialArrangementInterim.Calculate(preview, Coupon);
        due.AccruedCashInterest.Should().Be(0m);
        due.CashInterestDue.Should().Be(6_000m);
        due.FeesDue.Should().Be(25m);
        due.PrincipalDue.Should().Be(0m);
        due.IsSettledCash.Should().BeFalse();
        due.IsPostable.Should().BeFalse();
        due.GrantsTransactionAuthority.Should().BeFalse();
    }

    [Fact]
    public void EqualPrincipalBorrower_AccruesOnReducedBalanceAndSeparatesFinalPrincipal()
    {
        var loan = Note with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            Perspective = ArrangementPerspective.Borrower,
            Repayment = new(ArrangementRepaymentKind.EqualPrincipal)
        };
        var date = Coupon.AddMonths(6);
        var preview = FinancialArrangementBuilder.Preview(new(loan, date));
        // After the first 50,000 installment, 50,000 × 6% × 1/2 is owed.
        FinancialArrangementInterim.Calculate(preview, date).AccruedCashInterest.Should().Be(-1_500m);
        var end = FinancialArrangementInterim.Calculate(preview, loan.MaturityDate);
        end.CashInterestDue.Should().Be(-3_000m);
        end.PrincipalDue.Should().Be(-50_000m);
        end.AccruedCashInterest.Should().Be(0m);
        FinancialArrangementInterim.Calculate(preview, Coupon).IsCalculated.Should().BeFalse();
    }

    [Fact]
    public void HolidayRoll_HoldsTheEarnedCouponUntilItsActualPaymentDate()
    {
        var note = Note with { Conventions = new("Following", false, ["SYNTH"], null, null, null, null, null, null, null, null, null) };
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYNTH", 1, [Coupon])]);
        var preview = FinancialArrangementBuilder.Preview(new(note), calendars);
        // Friday is a holiday. On Friday the entire first year is accrued and none is yet due.
        var friday = FinancialArrangementInterim.Calculate(preview, Coupon, calendars);
        friday.AccruedCashInterest.Should().Be(6_000m);
        friday.CashInterestDue.Should().Be(0m);
        var monday = FinancialArrangementInterim.Calculate(preview, Coupon.AddDays(3), calendars);
        monday.CashInterestDue.Should().Be(6_000m);
        monday.AccruedCashInterest.Should().Be(50m, "the next year has accrued 3/360 of 6,000");
    }

    [Fact]
    public void MidPeriodRepayment_CannotBeProratedAsAConstantBalance()
    {
        var loan = Note with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(Start.AddMonths(6), 30_000m)])
        };
        var preview = FinancialArrangementBuilder.Preview(new(loan));
        preview.IsCalculated.Should().BeTrue();
        var result = FinancialArrangementInterim.Calculate(preview, Start.AddMonths(8));
        result.AccruedCashInterest.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Code == "InterimApportionment");
    }

    [Fact]
    public void CapitalizationAndInvalidDates_NeverReturnAnAssumedZero()
    {
        var pik = FinancialArrangementBuilder.Preview(new(Note with { CapitalizedInterest = new(50m) }));
        FinancialArrangementInterim.Calculate(pik, Coupon).Diagnostics.Should().Contain(d => d.Code == "InterimTerms");
        var preview = FinancialArrangementBuilder.Preview(new(Note));
        FinancialArrangementInterim.Calculate(preview, Start.AddDays(-1)).AccruedCashInterest.Should().BeNull();
        FinancialArrangementInterim.Calculate(preview, Note.MaturityDate.AddDays(1)).AccruedCashInterest.Should().BeNull();
    }
}
