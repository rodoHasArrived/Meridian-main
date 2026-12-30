using FluentAssertions;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.SecurityMaster.Schedules;
using Meridian.FSharp.DirectLending.Aggregates;

namespace Meridian.DirectLending.Tests;

public sealed class ContractualLoanTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DirectLendingTermsDto Terms = new(
        Start, Start.AddMonths(1), 1_000_000m, CurrencyCode.USD, RateTypeKind.Fixed, 0.10m,
        null, null, null, null, DayCountBasis.Act365F, PaymentFrequency.Monthly,
        AmortizationType.Bullet, null, null, true, null)
    { ProjectionVersion = 2, AccrualFormulaVersion = 2 };

    private static LoanServicingStateDto Drawn(decimal basis) => new(
        Guid.NewGuid(), LoanStatus.Active, 1_000_000m, basis, 1_000_000m - basis,
        new OutstandingBalancesDto(basis, 0, 0, 0, 0), [], null, null, null, 1, [], []);

    [Fact]
    public void ForwardSchedules_MatchTheSharedKernelAtMonthEndsAndInsideCoupons()
    {
        var state = Drawn(1_000_000m);
        foreach (var day in new[] { 1, 28, 29, 30, 31 })
            foreach (var months in new[] { 1, 3, 6, 12 })
            {
                var issue = new DateOnly(2023, 1, day);
                var terms = Terms with
                {
                    OriginationDate = issue,
                    MaturityDate = issue.AddMonths(26).AddDays(5),
                    PaymentFrequency = months switch
                    {
                        1 => PaymentFrequency.Monthly,
                        3 => PaymentFrequency.Quarterly,
                        6 => PaymentFrequency.SemiAnnual,
                        _ => PaymentFrequency.Annual
                    }
                };
                var reference = ScheduleGenerator.Generate(ScheduleSpec.IssueAnchoredForward(
                    issue, terms.MaturityDate, ScheduleTenor.Months(months)));
                reference.Succeeded.Should().BeTrue();
                foreach (var asOf in new[] { issue, issue.AddMonths(1), new DateOnly(2024, 2, 29), terms.MaturityDate.AddDays(-1) })
                {
                    var result = ContractualLoan.Project(terms, state, asOf);
                    var expected = reference.Periods.Where(p => p.PaymentDate > asOf);
                    result.Select(p => p.Due).Should().Equal(expected.Select(p => p.PaymentDate));
                    result.First().Start.Should().Be(asOf);
                    result.Sum(p => p.Principal).Should().Be(1_000_000m);
                }
            }
    }

    [Fact]
    public void StraightLine_AfterLeapMonthInterestOnly_RetainsAnchorAndConservesPrincipal()
    {
        var terms = Terms with
        {
            OriginationDate = new DateOnly(2024, 1, 31),
            MaturityDate = new DateOnly(2024, 5, 31),
            AmortizationType = AmortizationType.StraightLine,
            InterestOnlyMonths = 1
        };

        var payments = ContractualLoan.Project(terms, Drawn(100m), terms.OriginationDate);

        payments.Select(p => p.Due).Should().Equal(
            new DateOnly(2024, 2, 29), new DateOnly(2024, 3, 31),
            new DateOnly(2024, 4, 30), new DateOnly(2024, 5, 31));
        payments.Select(p => p.Principal).Should().Equal(0m, 33.33m, 33.34m, 33.33m);
        payments.Select(p => p.Basis).Should().Equal(100m, 100m, 66.67m, 33.33m);
    }

    [Fact]
    public void RepeatedDayCounts_UseTheCurrentBalanceAfterInterestOnly()
    {
        var terms = Terms with
        {
            MaturityDate = Start.AddMonths(12),
            AmortizationType = AmortizationType.StraightLine,
            InterestOnlyMonths = 3,
            DayCountBasis = DayCountBasis.Thirty360,
            BaseCurrency = CurrencyCode.JPY
        };

        var payments = ContractualLoan.Project(terms, Drawn(90_000m), Start);

        payments.Should().HaveCount(12);
        for (int i = 0; i < payments.Length; i++)
        {
            var expectedBasis = 90_000m - 10_000m * Math.Max(0, i - 3);
            payments[i].Basis.Should().Be(expectedBasis);
            payments[i].Interest.Should().Be(decimal.Round(expectedBasis / 120m, 0, MidpointRounding.AwayFromZero));
            payments[i].YearFraction.Should().Be(30m / 360m);
        }

        var resumed = ContractualLoan.Project(terms, Drawn(70_000m), Start.AddMonths(5));
        resumed.Should().Equal(payments.Skip(5));
    }

    [Fact]
    public void SameCalendarLength_AcrossLeapBoundary_UsesWeightedDays()
    {
        var terms = Terms with
        {
            OriginationDate = new DateOnly(2023, 10, 1),
            MaturityDate = new DateOnly(2024, 2, 1),
            DayCountBasis = DayCountBasis.ActualActualISDA
        };
        var payments = ContractualLoan.Project(terms, Drawn(1_000_000m), terms.OriginationDate);

        payments.Select(p => p.YearFraction).Should().Equal(31m / 365, 30m / 365, 31m / 365, 31m / 366);
        payments.Select(p => p.Interest).Should().Equal(8493.15m, 8219.18m, 8493.15m, 8469.95m);
    }

    [Fact]
    public void PartialThirty360Coupon_UsesTheOriginalAnchorAndDoesNotAlterLaterCoupons()
    {
        var terms = Terms with
        {
            OriginationDate = new DateOnly(2025, 12, 31),
            MaturityDate = new DateOnly(2026, 4, 12),
            DayCountBasis = DayCountBasis.Thirty360
        };
        var payments = ContractualLoan.Project(terms, Drawn(36_000m), new DateOnly(2026, 1, 15));

        // The first coupon has 30 contractual days less 15 elapsed, despite 16 calendar days left.
        payments.Select(p => p.Interest).Should().Equal(150m, 280m, 330m, 120m);
    }

    [Fact]
    public void HalfCentTies_RoundOnceAfterMultiplyingByDayCount()
    {
        var state = Drawn(18.25m);
        ContractualLoan.Project(Terms, state, Start).Single().Interest.Should().Be(0.16m);
        for (int i = 0; i < 31; i++)
        {
            var decision = DirectLendingAggregateInterop.PostDailyAccrual(state, Terms, new(Start.AddDays(i)));
            decision.Entry.InterestAmount.Should().Be(i % 2 == 0 ? 0.01m : 0m);
            state = decision.Servicing;
        }
        state.Balances.InterestAccruedUnpaid.Should().Be(0.16m);
    }

    [Theory]
    [InlineData(DayCountBasis.Act360)]
    [InlineData(DayCountBasis.Act365F)]
    [InlineData(DayCountBasis.ActualActualISDA)]
    [InlineData(DayCountBasis.Thirty360)]
    public void DailyAmountsConserveEveryCouponThroughLeapDayAndShortStub(DayCountBasis basis)
    {
        var start = new DateOnly(2023, 12, 31);
        foreach (var frequency in Enum.GetValues<PaymentFrequency>())
        {
            var state = Drawn(123_456.78m);
            var terms = Terms with
            {
                OriginationDate = start,
                MaturityDate = new DateOnly(2024, 4, 13),
                PaymentFrequency = frequency,
                DayCountBasis = basis
            };
            var payments = ContractualLoan.Project(terms, state, start);
            foreach (var payment in payments)
            {
                decimal total = 0;
                for (var d = payment.Start; d < payment.Due; d = d.AddDays(1))
                {
                    var decision = DirectLendingAggregateInterop.PostDailyAccrual(state, terms, new(d));
                    decision.Entry.PeriodTotals!.PeriodEnd.Should().Be(payment.Due);
                    total += decision.Entry.InterestAmount;
                    state = decision.Servicing;
                }
                total.Should().Be(payment.Interest);
            }
            payments.Sum(p => p.Principal).Should().Be(123_456.78m);
            if (basis == DayCountBasis.ActualActualISDA && frequency == PaymentFrequency.Bullet)
                payments.Single().Interest.Should().Be(decimal.Round(12_345.678m * (1m / 365 + 103m / 366), 2));
        }
    }

    [Fact]
    public void RateMustBeEffectiveAndMatchTheContractIndex()
    {
        var terms = Terms with
        {
            RateTypeKind = RateTypeKind.Floating,
            FixedAnnualRate = null,
            InterestIndexName = "SOFR",
            EffectiveRateCap = 0.06m
        };
        var state = Drawn(100_000m);
        var reset = new RateResetDto(Start, " sofr ", 0.07m, 0, 0.07m, "test");
        foreach (var invalid in new[] { reset with { IndexName = "ESTR" }, reset with { EffectiveDate = Start.AddDays(1) } })
        {
            var stale = state with { CurrentRateReset = invalid };
            Action project = () => ContractualLoan.Project(terms, stale, Start);
            Action accrue = () => DirectLendingAggregateInterop.PostDailyAccrual(stale, terms, new(Start));
            project.Should().Throw<ArgumentException>();
            accrue.Should().Throw<ArgumentException>();
        }
        ContractualLoan.Project(terms, state with { CurrentRateReset = reset }, Start).Single().Rate.Should().Be(0.06m);
    }

    [Fact]
    public void AccrualRefusesMixedCurrencyCarryAndNegativeFees()
    {
        var current = DirectLendingAggregateInterop.PostDailyAccrual(Drawn(100m), Terms, new(Start)).Servicing;
        foreach (var invalid in new[] { Terms with { BaseCurrency = CurrencyCode.JPY }, Terms with { CommitmentFeeRate = -0.03m } })
        {
            Action post = () => DirectLendingAggregateInterop.PostDailyAccrual(current, invalid, new(Start.AddDays(1)));
            post.Should().Throw<ArgumentException>();
        }
    }

    [Fact]
    public void MaturitySettlesDeferredInterestWithoutAnExtraAccrualDay()
    {
        var terms = Terms with
        {
            PikCapitalization = new PikCapitalizationPolicy(PikElection.Always, DeclaredRate.Percent(40m),
                PikCapitalizationFrequency.OnInterestPaymentDate, Terms.MaturityDate)
        };
        var state = Drawn(36_500m);
        for (int i = 0; i < 31; i++)
            state = DirectLendingAggregateInterop.PostDailyAccrual(state, terms, new(Start.AddDays(i))).Servicing;
        state.Balances.InterestAccruedUnpaid.Should().Be(186m);
        state.PikInterestAccruedUnpaid.Should().Be(124m);
        var settled = DirectLendingAggregateInterop.CapitalizePik(state, terms, new(Terms.MaturityDate)).Servicing;
        settled.Balances.PrincipalOutstanding.Should().Be(36_624m);
        settled.PikInterestAccruedUnpaid.Should().Be(0m);
    }
}
