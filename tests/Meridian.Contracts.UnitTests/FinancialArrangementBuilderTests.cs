using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Expected amounts below are worked by hand from the stated terms (shown in each test), never by
/// calling the builder or engine under test. 30/360 is used where a fixture says "exact annual
/// periods" so each annual accrual fraction is exactly one.
/// </summary>
public sealed class FinancialArrangementBuilderTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);

    private static FinancialArrangementDefinition Bullet(decimal ratePercent = 6m, DateOnly? maturity = null) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic bullet", "USD", Start, maturity ?? Y2, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: ratePercent);

    private static FinancialArrangementDefinition Floating(decimal? fixingPercent, decimal spreadPercent = 2m,
        decimal? floor = null, decimal? cap = null, ArrangementFloorCapBasis basis = ArrangementFloorCapBasis.AllInRate) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, new DateOnly(2026, 4, 1), 200_000m, 0,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", spreadPercent, floor, cap, basis,
            fixingPercent is { } f ? [new ArrangementRateFixing(Start, f, "synthetic-fixing-feed")] : null));

    private static decimal Sum(FinancialArrangementPreview p, ArrangementCashFlowComponent c) => p.CashFlows.Where(l => l.Component == c).Sum(l => l.Amount);
    private static decimal At(FinancialArrangementPreview p, DateOnly d, ArrangementCashFlowComponent c) => p.CashFlows.Where(l => l.Date == d && l.Component == c).Sum(l => l.Amount);

    [Fact]
    public void A_fixed_rate_bullet_pays_annual_coupons_and_principal_at_maturity()
    {
        // 100,000 × 6% × 1 year = 6,000 each year; 100,000 principal at the end; 112,000 in total.
        var preview = FinancialArrangementBuilder.Preview(new(Bullet()));

        preview.IsCalculated.Should().BeTrue();
        At(preview, Y1, ArrangementCashFlowComponent.Interest).Should().Be(6_000m);
        At(preview, Y1, ArrangementCashFlowComponent.Principal).Should().Be(0m);
        At(preview, Y2, ArrangementCashFlowComponent.Interest).Should().Be(6_000m);
        At(preview, Y2, ArrangementCashFlowComponent.Principal).Should().Be(100_000m);
        preview.Totals!.TotalPayments.Should().Be(112_000m);
        preview.Totals.Interest.Should().Be(12_000m);
        preview.Totals.Principal.Should().Be(100_000m);
        preview.Totals.FinalBalance.Should().Be(0m);
        preview.Totals.WeightedAverageLifeYears.Should().Be(2m, "730 days / 365 for one repayment at maturity");
    }

    [Fact]
    public void B_equal_principal_loan_charges_interest_on_each_opening_balance()
    {
        // Opening balances 100k, 80k, 60k, 40k, 20k at 6% → 6,000; 4,800; 3,600; 2,400; 1,200.
        var definition = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            MaturityDate = new DateOnly(2031, 1, 1),
            Repayment = new(ArrangementRepaymentKind.EqualPrincipal)
        };
        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.IsCalculated.Should().BeTrue();
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount)
            .Should().Equal(6_000m, 4_800m, 3_600m, 2_400m, 1_200m);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Select(l => l.Amount)
            .Should().Equal(20_000m, 20_000m, 20_000m, 20_000m, 20_000m);
        preview.Totals!.Interest.Should().Be(18_000m);
        preview.Totals.Principal.Should().Be(100_000m);
        preview.Totals.TotalPayments.Should().Be(118_000m);
        preview.Totals.FinalBalance.Should().Be(0m);
        preview.CashFlows.Last(l => l.Component == ArrangementCashFlowComponent.Principal).ClosingBalance.Should().Be(0m);
    }

    [Fact]
    public void C_floating_loan_uses_the_observed_fixing_plus_spread_on_actual_360()
    {
        // (4% + 2%) × 200,000 × 90 / 360 = 3,000. 2026-01-01 → 2026-04-01 is 31 + 28 + 31 = 90 days.
        var preview = FinancialArrangementBuilder.Preview(new(Floating(4m)));

        preview.IsCalculated.Should().BeTrue();
        var interest = preview.CashFlows.Single(l => l.Component == ArrangementCashFlowComponent.Interest);
        interest.Amount.Should().Be(3_000m);
        interest.RateBasis.Should().Be("Fixing:2026-01-01:synthetic-fixing-feed");
        preview.Contract!.Streams[0].SpreadBps.Should().Be(200m, "2 percent is 200 basis points");
        preview.Contract.Streams[0].Resets!.Single().FixingRate.Should().Be(.04m);
    }

    [Fact]
    public void D_missing_fixing_blocks_interest_instead_of_using_zero()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Floating(null)));

        preview.IsCalculated.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty("an incomplete calculation never shows partial or zero-rate interest");
        preview.Totals.Should().BeNull();
        preview.Diagnostics.Should().Contain(d => d.Code == "ForwardCurveMissing");
        preview.Capabilities.Single(c => c.Capability == "ContractualCashFlows").Level.Should().Be(ArrangementSupportLevel.Unsupported);
    }

    [Theory]
    // All-in floor: 2% + 1% = 3% is below the 4% floor → 4%: 200,000 × 4% × 90/360 = 2,000.
    [InlineData(2, 2_000)]
    // All-in cap: 8% + 1% = 9% is above the 7% cap → 7%: 200,000 × 7% × 90/360 = 3,500.
    [InlineData(8, 3_500)]
    public void E_floor_and_cap_bound_the_all_in_rate(decimal referencePercent, decimal expectedInterest)
    {
        var preview = FinancialArrangementBuilder.Preview(new(Floating(referencePercent, spreadPercent: 1m, floor: 4m, cap: 7m)));

        preview.IsCalculated.Should().BeTrue();
        At(preview, new DateOnly(2026, 4, 1), ArrangementCashFlowComponent.Interest).Should().Be(expectedInterest);
        preview.Assumptions.Should().Contain(a => a.Contains("bounds the all-in rate (reference plus spread)"));
    }

    [Fact]
    public void E_reference_rate_floor_is_calculated_on_the_reference_not_approximated_as_all_in()
    {
        // Reference 2% floored at 4% on the reference, plus 1% spread: 5% → 200,000 × 0.05 × 90/360 = 2,500.
        var preview = FinancialArrangementBuilder.Preview(new(Floating(2m, 1m, floor: 4m, basis: ArrangementFloorCapBasis.ReferenceRate)));

        preview.IsCalculated.Should().BeTrue();
        At(preview, new DateOnly(2026, 4, 1), ArrangementCashFlowComponent.Interest).Should().Be(2_500m);
        preview.Diagnostics.Should().NotContain(d => d.Code == "FloorCapBasisUnsupported");
    }

    [Fact]
    public void F_interest_only_bullet_pays_105000_in_the_final_year()
    {
        // 100,000 × 5% = 5,000 for three years; final year 5,000 + 100,000; total 115,000.
        var preview = FinancialArrangementBuilder.Preview(new(Bullet(5m, Y3)));

        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(5_000m, 5_000m, 5_000m);
        (At(preview, Y3, ArrangementCashFlowComponent.Interest) + At(preview, Y3, ArrangementCashFlowComponent.Principal)).Should().Be(105_000m);
        preview.Totals!.TotalPayments.Should().Be(115_000m);
    }

    [Fact]
    public void F_interest_only_periods_then_equal_principal_uses_the_engine_payment_dates()
    {
        // 4 annual periods, 2 interest-only: interest 6,000; 6,000; 6,000; 3,000 (on 50,000); principal 50,000 twice.
        var definition = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan,
            MaturityDate = new DateOnly(2030, 1, 1),
            Repayment = new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, InterestOnlyPeriods: 2)
        };
        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.IsCalculated.Should().BeTrue();
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(6_000m, 6_000m, 6_000m, 3_000m);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Select(l => (l.Date, l.Amount))
            .Should().Equal((Y3, 50_000m), (new DateOnly(2030, 1, 1), 50_000m));
        preview.Totals!.Interest.Should().Be(21_000m);

        var tooLong = FinancialArrangementBuilder.Build(definition with { Repayment = new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, 4) });
        tooLong.Contract.Should().BeNull();
        tooLong.Diagnostics.Should().Contain(d => d.Code == "InterestOnlyPeriodsExceedTerm");
    }

    [Theory]
    [InlineData("USD", "33333.33", "33333.34")]
    [InlineData("JPY", "33333", "33334")]
    [InlineData("BYR", "33333", "33334")]
    [InlineData("KWD", "33333.333", "33333.334")]
    [InlineData("CLF", "33333.3333", "33333.3334")]
    [InlineData("jpy", "33333", "33334")]
    public void Equal_repayments_are_whole_minor_units_and_the_last_absorbs_the_rest(string currency, string regular, string last)
    {
        // 100,000 over three annual repayments is 33,333.33…; two regular repayments leave the last to make 100,000.
        var preview = FinancialArrangementBuilder.Preview(new(Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan,
            Currency = currency,
            MaturityDate = new DateOnly(2031, 1, 1),
            Repayment = new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, InterestOnlyPeriods: 2)
        }));

        preview.IsCalculated.Should().BeTrue(string.Join("; ", preview.Diagnostics.Select(d => d.Message)));
        var (each, final) = (decimal.Parse(regular, CultureInfo.InvariantCulture), decimal.Parse(last, CultureInfo.InvariantCulture));
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Select(l => l.Amount).Should().Equal(each, each, final);
        preview.Totals!.Principal.Should().Be(100_000m);
    }

    private static readonly ArrangementFee ServicingFee = new("servicing", ArrangementFeeKind.AnnualOpeningBalance,
        ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m);

    private static FinancialArrangementDefinition ServicedLoan() => Bullet() with
    {
        TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
        MaturityDate = new DateOnly(2031, 1, 1),
        Repayment = new(ArrangementRepaymentKind.EqualPrincipal),
        Fees = [ServicingFee]
    };

    [Fact]
    public void Annual_servicing_fee_replays_on_declining_principal_with_period_evidence()
    {
        var loan = ServicedLoan();
        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(loan, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition),
            FinancialArrangementJsonContext.Default.FinancialArrangementDefinition)!;
        var preview = FinancialArrangementBuilder.Preview(new(restored));
        var fees = preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee).ToArray();

        preview.IsCalculated.Should().BeTrue();
        fees.Select(l => l.Amount).Should().Equal(1_000m, 800m, 600m, 400m, 200m);
        fees.Select(l => l.OpeningBalance).Should().Equal(100_000m, 80_000m, 60_000m, 40_000m, 20_000m);
        fees.Select(l => l.FeeAccrual!.PeriodId).Should().OnlyHaveUniqueItems();
        fees.Should().OnlyContain(l => l.ComponentId == "servicing" && l.FeeAccrual!.YearFraction == 1m
            && l.FeeAccrual.AnnualRate == 1m && l.FeeAccrual.RateUnit == ArrangementRateUnit.Percent
            && l.FeeAccrual.DayCount == DayCountConvention.Thirty360);
        preview.Totals.Should().BeEquivalentTo(new
        {
            Interest = 18_000m,
            Fees = 3_000m,
            Principal = 100_000m,
            TotalPayments = 121_000m,
            FinalBalance = 0m
        });
        preview.Contract.Should().BeNull("the engine contract cannot represent servicing fees");
        preview.EngineResult!.ResolvedContract.Should().BeNull();
        preview.EngineResult.Evidence.SourceVersion.Should().Be("financial-arrangement-opening-balance-fee-v1");
        preview.CashFlows.Should().Equal(FinancialArrangementBuilder.Preview(new(loan)).CashFlows);

        var borrower = FinancialArrangementBuilder.Preview(new(loan with { Perspective = ArrangementPerspective.Borrower }));
        borrower.CashFlows.Select(l => l.Amount).Should().Equal(preview.CashFlows.Select(l => -l.Amount));
        borrower.IsPostable.Should().BeFalse();
        borrower.GrantsTransactionAuthority.Should().BeFalse();
        var remaining = FinancialArrangementBuilder.Preview(new(loan, AsOfDate: Y2.AddDays(1)));
        remaining.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee)
            .Select(l => l.Amount).Should().Equal(600m, 400m, 200m);
    }

    [Fact]
    public void A_level_payment_loan_keeps_its_installments_separate_from_the_fee()
    {
        // Two annual installments of 12,100 repay 21,000 at 10%: 2,100 then 1,100 interest,
        // and 10,000 then 11,000 principal. The 1% fee is additional to each installment.
        var loan = ServicedLoan() with
        {
            MaturityDate = Y2,
            Principal = 21_000m,
            FixedRate = 10m,
            Repayment = new(ArrangementRepaymentKind.LevelPayment)
        };
        var preview = FinancialArrangementBuilder.Preview(new(loan));
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal)
            .Select(l => l.Amount).Should().Equal(10_000m, 11_000m);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee)
            .Select(l => l.Amount).Should().Equal(210m, 110m);
        preview.Totals!.TotalPayments.Should().Be(24_520m);
    }

    [Fact]
    public void Zero_coupon_interest_only_periods_still_owe_their_own_servicing_fees()
    {
        var loan = ServicedLoan() with
        {
            TemplateId = FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan,
            Repayment = new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, InterestOnlyPeriods: 2),
            MaturityDate = new DateOnly(2030, 1, 1),
            FixedRate = 0m
        };
        var preview = FinancialArrangementBuilder.Preview(new(loan));
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee)
            .Select(l => l.Amount).Should().Equal(1_000m, 1_000m, 1_000m, 500m);
        preview.Totals!.Interest.Should().Be(0m);
        preview.Totals.Principal.Should().Be(100_000m);
    }

    [Fact]
    public void Payment_adjustment_preserves_fee_accrual_and_uses_balance_at_next_period_start()
    {
        // Jan 1 2026 to Apr 1 is 90 actual days; Apr 1 to Jul 1 is 91. Apr 1 is a synthetic
        // holiday, so the first 50,000 repayment is still outstanding when period two opens.
        var loan = ServicedLoan() with
        {
            MaturityDate = new DateOnly(2026, 7, 1),
            PaymentMonths = 3,
            DayCount = DayCountConvention.Actual360,
            Conventions = ScheduleConventionTerms.Empty with
            {
                BusinessDayConvention = "Following",
                AccrualAdjusted = false,
                PaymentCalendars = ["SYN"]
            },
            RateUnit = ArrangementRateUnit.BasisPoints,
            FixedRate = 0m,
            Fees = [ServicingFee with { Amount = 100m }]
        };
        var april = new DateOnly(2026, 4, 1);
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYN", 1, [april])]);
        var preview = FinancialArrangementBuilder.Preview(new(loan), calendars);
        var fees = preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee).ToArray();
        fees.Select(l => (l.Date, l.Amount)).Should().Equal((april.AddDays(1), 250m), (loan.MaturityDate, 252.77777778m));
        fees[0].AccrualEnd.Should().Be(april);
        fees[1].AccrualStart.Should().Be(april);
        fees[0].FeeAccrual!.YearFraction.Should().Be(0.25m);
        fees[1].OpeningBalance.Should().Be(100_000m);
        FinancialArrangementBuilder.Preview(new(loan)).IsCalculated.Should().BeFalse("the required calendar is missing");
    }

    [Fact]
    public void A_stub_fee_remains_due_after_maturity_until_its_adjusted_payment_date()
    {
        // Three-month final stub on annual cadence. A synthetic holiday defers the entire
        // maturity payment one day; on that day all 90 actual days of the fee remain due.
        var maturity = new DateOnly(2026, 4, 1);
        var paid = maturity.AddDays(1);
        var loan = ServicedLoan() with
        {
            MaturityDate = maturity,
            DayCount = DayCountConvention.Actual360,
            Conventions = ScheduleConventionTerms.Empty with
            {
                BusinessDayConvention = "Following",
                AccrualAdjusted = false,
                PaymentCalendars = ["SYN"],
                Direction = "Forward",
                StubPolicy = "Short"
            }
        };
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYN", 1, [maturity])]);
        var onPayment = FinancialArrangementBuilder.Preview(new(loan, AsOfDate: paid), calendars);
        onPayment.IsCalculated.Should().BeTrue();
        onPayment.Totals!.Fees.Should().Be(250m);
        onPayment.Totals.Principal.Should().Be(100_000m);
        FinancialArrangementBuilder.Preview(new(loan, AsOfDate: paid.AddDays(1)), calendars).IsCalculated.Should().BeFalse();

        var incomplete = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYN", 1,
            [maturity], coverage: new CalendarCoverage(Start, maturity))]);
        var unavailable = FinancialArrangementBuilder.Preview(new(loan), incomplete);
        unavailable.Diagnostics.Should().Contain(d => d.Code == "FeeCalendarCoverageMissing" && d.Field == "fees");
        unavailable.Totals.Should().BeNull();
    }

    [Fact]
    public void Distinct_fee_periods_survive_a_shared_adjusted_payment_date()
    {
        // A synthetic April closure moves both monthly payments to May 1. The full principal
        // is contractually due on May 1; the two 30/360 accrual periods each earn 1,000 / 12.
        var first = new DateOnly(2026, 4, 1);
        var maturity = new DateOnly(2026, 5, 1);
        var holidays = Enumerable.Range(0, 30).Select(first.AddDays);
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYN", 1, holidays)]);
        var loan = ServicedLoan() with
        {
            StartDate = new DateOnly(2026, 3, 1),
            MaturityDate = maturity,
            PaymentMonths = 1,
            Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(maturity, 100_000m)]),
            Conventions = ScheduleConventionTerms.Empty with
            {
                BusinessDayConvention = "Following",
                AccrualAdjusted = false,
                PaymentCalendars = ["SYN"]
            }
        };
        var preview = FinancialArrangementBuilder.Preview(new(loan), calendars);
        var fees = preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee).ToArray();
        fees.Select(l => (l.Date, l.Amount)).Should().Equal((maturity, 83.33333333m), (maturity, 83.33333333m));
        fees.Select(l => l.FeeAccrual!.PeriodId).Should().OnlyHaveUniqueItems();
        var ambiguous = loan with { Repayment = new(ArrangementRepaymentKind.EqualPrincipal) };
        FinancialArrangementBuilder.Preview(new(ambiguous), calendars).IsCalculated.Should().BeFalse();
    }

    [Fact]
    public void Imported_servicing_fee_requires_an_explicit_amount_even_for_a_zero_fee()
    {
        var context = FinancialArrangementJsonContext.Default.FinancialArrangementDefinition;
        var definition = JsonSerializer.SerializeToNode(ServicedLoan(), context)!;
        var fee = definition["fees"]![0]!.AsObject();
        fee.Remove("amount").Should().BeTrue();
        var read = () => definition.Deserialize(context);
        read.Should().Throw<JsonException>().WithMessage("*amount*");

        fee["amount"] = 0;
        var preview = FinancialArrangementBuilder.Preview(new(definition.Deserialize(context)!));
        preview.IsCalculated.Should().BeTrue();
        preview.Totals!.Fees.Should().Be(0m);
    }

    [Fact]
    public void Servicing_fee_requires_compatible_terms_and_explicit_rate_unit()
    {
        var loan = ServicedLoan();
        FinancialArrangementDefinition[] invalid =
        [
            Bullet() with { Fees = [ServicingFee] },
            loan with { Fees = [ServicingFee with { Amount = -0.5m }] },
            loan with { Fees = [ServicingFee with { Basis = ArrangementFeeBasis.FixedAmount }] },
            loan with { Fees = [ServicingFee with { Kind = ArrangementFeeKind.PeriodicFixed }] },
            loan with { Fees = [ServicingFee, ServicingFee] },
            loan with { FixedRate = -1m },
            loan with { RateRevisions = [new(Y1, -1m, "Synthetic repricing")] },
            loan with { RateUnit = null }
        ];
        foreach (var definition in invalid)
        {
            var preview = FinancialArrangementBuilder.Preview(new(definition));
            preview.IsCalculated.Should().BeFalse();
            preview.Diagnostics.Should().Contain(d => d.Severity == ArrangementDiagnosticSeverity.Error
                || d.Severity == ArrangementDiagnosticSeverity.Unsupported);
            preview.Totals.Should().BeNull();
        }
    }

    [Fact]
    public void Fees_that_would_overflow_the_contract_total_block_the_entire_projection()
    {
        var loan = ServicedLoan() with
        {
            MaturityDate = Y1,
            Principal = decimal.MaxValue,
            FixedRate = 0m,
            Fees = [ServicingFee with { Amount = 100m }]
        };
        var preview = FinancialArrangementBuilder.Preview(new(loan));
        preview.IsCalculated.Should().BeFalse();
        preview.Diagnostics.Should().Contain(d => d.Code == "FeeNumericRangeExceeded");
        preview.CashFlows.Should().BeEmpty();
        preview.Totals.Should().BeNull();
    }

    [Fact]
    public void Comparison_refuses_opposing_interest_direction_in_a_legacy_alternative()
    {
        var comparison = FinancialArrangementAnalysis.Compare(new([ServicedLoan(), Bullet(ratePercent: -1m)]));
        comparison.Diagnostics.Should().Contain(d => d.Code == "NegativeCouponComparisonUnsupported");
        comparison.Rows.Should().BeEmpty();
    }

    [Fact]
    public void G_upfront_fee_is_its_own_component_and_never_changes_principal()
    {
        // 1% × 100,000 = 1,000, charged on the start date.
        var preview = FinancialArrangementBuilder.Preview(new(Bullet() with
        {
            Fees = [new ArrangementFee("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)]
        }));

        var fee = preview.CashFlows.Single(l => l.Component == ArrangementCashFlowComponent.Fee);
        fee.Should().BeEquivalentTo(new { Date = Start, ComponentId = "origination", Amount = 1_000m });
        preview.Totals!.Principal.Should().Be(100_000m);
        preview.Totals.Fees.Should().Be(1_000m);
        preview.Totals.TotalPayments.Should().Be(113_000m);
        preview.Contract!.Streams[0].Principal.Should().Be(100_000m);
        preview.Capabilities.Single(c => c.Capability == "Accounting").Level.Should().Be(ArrangementSupportLevel.Partial);
        preview.Capabilities.Single(c => c.Capability == "Fees").Reason.Should().Contain("accounting recognition");
    }

    [Fact]
    public void G_periodic_and_exit_fees_follow_the_payment_dates()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Bullet() with
        {
            Fees =
            [
                new ArrangementFee("servicing", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 250m),
                new ArrangementFee("exit", ArrangementFeeKind.Exit, ArrangementFeeBasis.PercentOfOriginalPrincipal, .5m)
            ]
        }));

        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee).Select(l => (l.Date, l.ComponentId, l.Amount))
            .Should().Equal((Y1, "servicing", 250m), (Y2, "exit", 500m), (Y2, "servicing", 250m));
    }

    [Fact]
    public void H_call_provision_is_retained_but_never_assumed_exercised()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Bullet() with { Calls = [new ArrangementCallProvision(Y1, 100m)] }));

        preview.IsCalculated.Should().BeTrue();
        preview.Contract!.Exercises.Should().ContainSingle(e => e.Side == CashFlowExerciseSide.Call && e.StartDate == Y1 && e.CleanPrice == 100m);
        preview.EngineResult!.ExerciseEligibility.Single().Dates.Should().Equal(Y1, Y2);
        preview.EngineResult.ExerciseCalculations.Should().BeEmpty();
        At(preview, Y1, ArrangementCashFlowComponent.Principal).Should().Be(0m, "an available call date is not a redemption");
        At(preview, Y2, ArrangementCashFlowComponent.Principal).Should().Be(100_000m);
        preview.Capabilities.Single(c => c.Capability == "CallOptionality").Level.Should().Be(ArrangementSupportLevel.Partial);
        preview.Capabilities.Single(c => c.Capability == "FairValue").Level.Should().Be(ArrangementSupportLevel.Partial);
    }

    [Fact]
    public void I_principal_schedule_above_principal_is_refused()
    {
        var definition = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(Y1, 60_000m), new(Y2, 50_000m)])
        };
        var (contract, diagnostics) = FinancialArrangementBuilder.Build(definition);

        contract.Should().BeNull();
        diagnostics.Should().ContainSingle(d => d.Code == "PrincipalScheduleExceedsPrincipal" && d.Severity == ArrangementDiagnosticSeverity.Error);
    }

    [Fact]
    public void I_explicit_schedule_below_principal_leaves_a_disclosed_balloon()
    {
        // Repay 20k, 20k, then the 60k balloon; interest 6% on 100k, 80k, 60k = 6,000; 4,800; 3,600.
        var definition = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            MaturityDate = Y3,
            Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(Y1, 20_000m), new(Y2, 20_000m)])
        };
        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.Diagnostics.Should().ContainSingle(d => d.Code == "BalloonAtMaturity" && d.Severity == ArrangementDiagnosticSeverity.Info);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Select(l => l.Amount).Should().Equal(20_000m, 20_000m, 60_000m);
        preview.Totals!.Interest.Should().Be(14_400m);
    }

    [Fact]
    public void J_rate_amendment_preserves_the_original_and_history()
    {
        // Original 5%: 5,000 + 5,000. Amended to 6% from 2027-01-01: 5,000 then 6,000.
        var original = Bullet(5m);
        var result = FinancialArrangementAnalysis.PreviewAmendment(new(original, new ArrangementAmendment(Y1, "Synthetic repricing", NewRate: 6m)));

        result.HistoryPreserved.Should().BeTrue();
        result.IsApplied.Should().BeFalse();
        result.Original.Definition.Should().BeSameAs(original);
        original.RateRevisions.Should().BeNull("the original revision is never rewritten");
        result.Original.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(5_000m, 5_000m);
        result.Amended!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(5_000m, 6_000m);
        result.Amended.Definition.RateRevisions.Should().ContainSingle(r => r.EffectiveDate == Y1 && r.Rate == 6m);
        result.Amended.CashFlows.Single(l => l.Date == Y2 && l.Component == ArrangementCashFlowComponent.Interest).RateBasis.Should().Be("RevisedContractRate:2027-01-01");
        result.Deltas.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Date = Y2, Component = ArrangementCashFlowComponent.Interest, Original = 5_000m, Amended = 6_000m });
        result.AccountingImpact.Should().StartWith("NotDetermined");
    }

    [Fact]
    public void J_maturity_extension_moves_principal_without_touching_earlier_cash()
    {
        var result = FinancialArrangementAnalysis.PreviewAmendment(new(Bullet(5m), new ArrangementAmendment(Y1, "Synthetic extension", NewMaturityDate: Y3)));

        result.HistoryPreserved.Should().BeTrue();
        result.Deltas.Select(d => (d.Date, d.Component, d.Delta)).Should().Equal(
            (Y2, ArrangementCashFlowComponent.Principal, -100_000m),
            (Y3, ArrangementCashFlowComponent.Interest, 5_000m),
            (Y3, ArrangementCashFlowComponent.Principal, 100_000m));

        var amortizing = Bullet() with { TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan, Repayment = new(ArrangementRepaymentKind.EqualPrincipal) };
        FinancialArrangementAnalysis.PreviewAmendment(new(amortizing, new ArrangementAmendment(Y1, "x", NewMaturityDate: Y3)))
            .Diagnostics.Should().Contain(d => d.Code == "MaturityAmendmentRequiresBullet");
    }

    [Fact]
    public void K_unsupported_components_are_reported_not_approximated()
    {
        var definition = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            Repayment = new(ArrangementRepaymentKind.EqualPrincipal),
            Calls = [new ArrangementCallProvision(Y1, 101m)],
            Fees = [new ArrangementFee("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.PercentOfOriginalPrincipal, .25m)]
        };
        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.IsValid.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty();
        preview.Diagnostics.Where(d => d.Severity == ArrangementDiagnosticSeverity.Unsupported).Select(d => d.Code)
            .Should().BeEquivalentTo("CallsNotSupportedByTemplate", "CommitmentFeeUnsupported");
        preview.Capabilities.Single(c => c.Capability == "DefinitionAccepted").Level.Should().Be(ArrangementSupportLevel.Supported);
        preview.Capabilities.Single(c => c.Capability == "EconomicValidation").Level.Should().Be(ArrangementSupportLevel.Unsupported);
    }

    [Fact]
    public void L_different_currencies_are_never_compared_or_converted()
    {
        var comparison = FinancialArrangementAnalysis.Compare(new([Bullet(), Bullet() with { Currency = "EUR" }]));

        comparison.Rows.Should().BeEmpty();
        comparison.Diagnostics.Should().ContainSingle(d => d.Code == "CurrencyMismatch");
    }

    [Fact]
    public void M_portable_definition_round_trips_and_reproduces_cash_and_evidence()
    {
        var definition = Bullet() with
        {
            Fees = [new ArrangementFee("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 750m)],
            Calls = [new ArrangementCallProvision(Y1, 100.5m)],
            RateRevisions = [new ArrangementRateRevision(Y1, 6.25m, "Step-up")]
        };
        var json = JsonSerializer.Serialize(definition, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);
        json.Should().Contain("\"templateId\":\"fixed-rate-bullet\"").And.Contain("\"rateUnit\":\"Percent\"").And.Contain("\"schemaVersion\":1");
        var restored = JsonSerializer.Deserialize(json, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition)!;

        var first = FinancialArrangementBuilder.Preview(new(definition));
        var second = FinancialArrangementBuilder.Preview(new(restored));

        FinancialArrangementBuilder.Hash(restored).Should().Be(FinancialArrangementBuilder.Hash(definition));
        second.CashFlows.Should().Equal(first.CashFlows);
        second.EngineResult!.Evidence.OutputHash.Should().Be(first.EngineResult!.Evidence.OutputHash);
        // Interest: 6,000 to 2027 at 6%, then 6,250 at the 6.25% revision.
        second.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).Should().Equal(6_000m, 6_250m);

        var run = new ContractualCashFlowRun(Guid.NewGuid(), "Arrangement", Guid.NewGuid(), DateTimeOffset.UnixEpoch,
            second.Contract!, new ContractualCashFlowRequest(Start, FinancialArrangementBuilder_Midnight(Start).AddDays(1).AddTicks(-1), ContractOverride: second.Contract),
            second.EngineResult);
        ContractualCashFlowEngine.Verify(run).Should().BeTrue("the engine evidence replays from the retained packet alone");
    }

    [Fact]
    public void N_calculating_is_hypothetical_deterministic_and_grants_no_authority()
    {
        var definition = Bullet();
        var first = FinancialArrangementBuilder.Preview(new(definition));
        var second = FinancialArrangementBuilder.Preview(new(definition));

        first.IsHypothetical.Should().BeTrue();
        first.IsPostable.Should().BeFalse();
        first.GrantsTransactionAuthority.Should().BeFalse();
        first.EngineResult!.IsPostable.Should().BeFalse();
        first.EngineResult.Evidence.HasContractOverride.Should().BeTrue();
        first.EngineResult.Evidence.SourceVersion.Should().Be(FinancialArrangementVersions.Builder);
        first.EngineResult.Evidence.SourceTermsHash.Should().Be(first.DefinitionHash);
        second.EngineResult!.Evidence.OutputHash.Should().Be(first.EngineResult.Evidence.OutputHash);
        first.Capabilities.Single(c => c.Capability == "TransactionAuthority").Level.Should().Be(ArrangementSupportLevel.Unsupported);
        first.Capabilities.Single(c => c.Capability == "TreasuryForecast").Level.Should().Be(ArrangementSupportLevel.Partial);
    }

    [Fact]
    public void Rates_require_an_explicit_unit_and_a_plausible_magnitude()
    {
        FinancialArrangementBuilder.Validate(Bullet() with { RateUnit = null })
            .Should().Contain(d => d.Code == "RateUnitRequired");
        FinancialArrangementBuilder.Validate(Bullet() with { RateUnit = ArrangementRateUnit.Fraction })
            .Should().Contain(d => d.Code == "RateOutOfRange", "6 as a fraction is 600%");
        FinancialArrangementBuilder.Validate(Bullet(600m) with { RateUnit = ArrangementRateUnit.BasisPoints })
            .Should().NotContain(d => d.Severity == ArrangementDiagnosticSeverity.Error);
        FinancialArrangementBuilder.Validate(Bullet() with { FixedRate = null })
            .Should().Contain(d => d.Code == "FixedRateRequired");
        FinancialArrangementBuilder.Validate(Bullet() with { DayCount = DayCountConvention.Unknown })
            .Should().Contain(d => d.Code == "DayCountRequired");
        FinancialArrangementBuilder.Validate(Bullet() with { MaturityDate = Start })
            .Should().Contain(d => d.Code == "DateRangeInvalid");
        FinancialArrangementBuilder.Validate(Bullet() with { TemplateId = "anything-goes" })
            .Should().ContainSingle(d => d.Code == "TemplateUnknown");
        FinancialArrangementBuilder.Validate(Bullet() with { Floating = new("SYNTH", 1m) })
            .Should().Contain(d => d.Code == "ComponentNotAllowed");
    }

    [Fact]
    public void Fixings_need_provenance_and_borrower_perspective_flips_signs()
    {
        FinancialArrangementBuilder.Validate(Floating(4m) with
        {
            Floating = new("SYNTH-SOFR", 2m, Fixings: [new ArrangementRateFixing(Start, 4m, " ")])
        }).Should().Contain(d => d.Code == "FixingProvenanceRequired");

        var borrower = FinancialArrangementBuilder.Preview(new(Floating(4m) with { Perspective = ArrangementPerspective.Borrower }));
        borrower.CashFlows.Should().OnlyContain(l => l.Amount < 0);
        borrower.Totals!.Interest.Should().Be(3_000m, "outbound payments use a positive presentation for the borrower");
    }

    [Fact]
    public void Payment_dates_adjust_separately_from_accrual_dates()
    {
        // 2027-01-01 is a declared synthetic holiday (Friday) → Following → Monday 2027-01-04.
        // 2028-01-01 is a Saturday → Monday 2028-01-03.
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYN", 1, [Y1])]);
        ScheduleConventionTerms Conventions(bool accrualAdjusted) => new("Following", accrualAdjusted, ["SYN"], null, null, null, null, null, null, null, null, null);

        // Unadjusted accrual: each 30/360 period is a full year, 6,000 each, paid on the adjusted dates.
        var unadjusted = FinancialArrangementBuilder.Preview(new(Bullet() with { Conventions = Conventions(false) }), calendars);
        unadjusted.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => (l.Date, l.Amount))
            .Should().Equal((new DateOnly(2027, 1, 4), 6_000m), (new DateOnly(2028, 1, 3), 6_000m));

        // Adjusted accrual: 30/360 days 2026-01-01→2027-01-04 = 363 → 6,050;
        // 2027-01-04→2028-01-03 = 359 → 100,000 × 6% × 359/360 = 5,983.33333333.
        var adjusted = FinancialArrangementBuilder.Preview(new(Bullet() with { Conventions = Conventions(true) }), calendars);
        adjusted.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount)
            .Should().Equal(6_050m, 5_983.33333333m);
        adjusted.EngineResult!.Evidence.Calendars.Should().ContainSingle(c => c.CalendarId == "SYN");

        FinancialArrangementBuilder.Preview(new(Bullet() with { Conventions = Conventions(false) }))
            .IsCalculated.Should().BeFalse("a declared calendar that cannot be resolved is never replaced by weekends");
    }

    [Fact]
    public void Comparison_reports_component_deltas_present_value_and_effective_cost()
    {
        var plain = Bullet() with { Name = "6% no fee" };
        var withFee = Bullet(5.5m) with
        {
            Name = "5.5% with 1% fee",
            Fees = [new ArrangementFee("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)]
        };
        var comparison = FinancialArrangementAnalysis.Compare(new([plain, withFee], DiscountRate: 6m, DiscountRateUnit: ArrangementRateUnit.Percent));

        comparison.Diagnostics.Should().BeEmpty();
        comparison.IsFairValue.Should().BeFalse();
        comparison.DiscountRateFraction.Should().Be(.06m);
        var baseline = comparison.Rows[0];
        var alternative = comparison.Rows[1];
        // 6,000/1.06 + 106,000/1.06² = 100,000 exactly; years are 365/365 and 730/365.
        baseline.PresentValue!.Value.Should().BeApproximately(100_000m, .000001m);
        baseline.EffectiveAnnualCost!.Value.Should().BeApproximately(.06m, .00000001m);
        // 1,000 + 5,500/1.06 + 105,500/1.06² = 100,083.30366679 (worked independently).
        alternative.PresentValue!.Value.Should().BeApproximately(100_083.30366679m, .000001m);
        // 99,000 = 5,500/x + 105,500/x² → x = (5,500 + √(5,500² + 4·99,000·105,500)) / 198,000 → 6.04578689%.
        alternative.EffectiveAnnualCost!.Value.Should().BeApproximately(.06045787m, .00000002m);
        alternative.TotalPaymentsDelta.Should().Be(0m, "5,500 + 105,500 + 1,000 = 112,000 = 6,000 + 106,000");
        alternative.InterestDelta.Should().Be(-1_000m);
        alternative.FeesDelta.Should().Be(1_000m);
    }

    [Theory]
    [InlineData(ArrangementPerspective.Lender, -5_000)]
    [InlineData(ArrangementPerspective.Borrower, 5_000)]
    public void Scenario_AnnualNegativeCoupon_ReducesNetPaymentsAndEffectiveCost(ArrangementPerspective perspective, int signedInterest)
    {
        var negative = Bullet(-5m, Y1) with { Perspective = perspective };
        var zero = Bullet(0m, Y1) with { Perspective = perspective };
        var preview = FinancialArrangementBuilder.Preview(new(negative));
        At(preview, Y1, ArrangementCashFlowComponent.Interest).Should().Be(signedInterest);
        preview.Totals!.Interest.Should().Be(-5_000m);
        preview.Totals.TotalPayments.Should().Be(95_000m);

        var comparison = FinancialArrangementAnalysis.Compare(new([zero, negative], DiscountRate: 0m, DiscountRateUnit: ArrangementRateUnit.Fraction));
        var alternative = comparison.Rows[1];
        // One exact 365-day year: 100,000 principal - 5,000 coupon credit = 95,000.
        alternative.PresentValue.Should().Be(95_000m);
        alternative.EffectiveAnnualCost.Should().Be(-0.05m);
        alternative.TotalPaymentsDelta.Should().Be(-5_000m);
    }

    [Fact]
    public void Scenario_InterimCouponReceipt_ComparesNetPaymentsButLeavesAnnualCostUnavailable()
    {
        var comparison = FinancialArrangementAnalysis.Compare(new([Bullet(0m), Bullet(-5m)],
            DiscountRate: 0m, DiscountRateUnit: ArrangementRateUnit.Fraction));
        var alternative = comparison.Rows[1];
        alternative.PresentValue.Should().Be(90_000m, "the first-year coupon reverses 5,000 and the final payment nets to 95,000");
        alternative.EffectiveAnnualCost.Should().BeNull("an interim net receipt is outside the monotonic cost methodology");
    }

    [Theory]
    [InlineData("""{"arrangementDefinition":{"repayment":{"unexpectedFee":100}}}""", "unexpectedFee")]
    [InlineData("""{"arrangementDefinition":{"fixedRate":7,"fixedRate":6}}""", "fixedRate")]
    public void Scenario_UnsupportedFundingTerms_RefusesAmbiguousJson(string json, string property)
    {
        var deserialize = () => JsonSerializer.Deserialize<AssetLiabilityAnalysisRequest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        deserialize.Should().Throw<JsonException>().WithMessage($"*{property}*");
    }

    [Fact]
    public void Scenario_PortableFundingTerms_ReadsExactPrincipal()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(new
        {
            arrangementDefinition = Bullet() with { Principal = 100000.0000000000123456789m }
        }, options);
        var request = JsonSerializer.Deserialize<AssetLiabilityAnalysisRequest>(json, options);
        request!.ArrangementDefinition!.Principal.Should().Be(100000.0000000000123456789m);
    }

    [Fact]
    public void Templates_are_listed_with_their_limitations()
    {
        FinancialArrangementTemplates.All.Select(t => t.TemplateId).Should().OnlyHaveUniqueItems().And.HaveCount(6);
        FinancialArrangementTemplates.All.Should().OnlyContain(t => t.Limitations.Any(l => l.Contains("Hypothetical only")));
        FinancialArrangementTemplates.Find(FinancialArrangementTemplates.FloatingRateLoan)!.FloatingRate.Should().BeTrue();
    }

    [Fact]
    public void Preview_ExplicitRepaymentBetweenPaymentDates_SplitsAccrualAndPaysInterestOnTheNextPaymentDate()
    {
        // 100,000 at 6% 30/360 annual to 2029; repay 30,000 on 2027-06-15 and 20,000 on 2028-01-01; 50,000 balloon.
        // Year 2 accrues 100,000 × 6% × 164/360 = 2,733.33… to the mid-period repayment, then
        // 70,000 × 6% × 196/360 = 2,286.66…; together 5,020.00, paid on 2028-01-01 with the scheduled 20,000.
        // Year 1 interest 6,000; year 3 interest 50,000 × 6% = 3,000. Interest 14,020; principal 100,000.
        var definition = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateAmortizingLoan,
            "Synthetic sculpted loan", "USD", new DateOnly(2026, 1, 1), new DateOnly(2029, 1, 1), 100_000m, 12,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(new DateOnly(2027, 6, 15), 30_000m), new(new DateOnly(2028, 1, 1), 20_000m)]),
            FixedRate: 6m);

        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.IsCalculated.Should().BeTrue(string.Join("; ", preview.Diagnostics.Select(d => d.Message)));
        preview.Diagnostics.Should().ContainSingle(d => d.Code == "BalloonAtMaturity" && d.Severity == ArrangementDiagnosticSeverity.Info);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest)
            .Select(l => (l.Date, l.Amount)).Should().Equal(
                (new DateOnly(2027, 1, 1), 6_000m), (new DateOnly(2028, 1, 1), 5_020m), (new DateOnly(2029, 1, 1), 3_000m));
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal)
            .Select(l => (l.Date, l.Amount)).Should().Equal(
                (new DateOnly(2027, 6, 15), 30_000m), (new DateOnly(2028, 1, 1), 20_000m), (new DateOnly(2029, 1, 1), 50_000m));
        preview.Totals!.Interest.Should().Be(14_020m);
        preview.Totals.Principal.Should().Be(100_000m);
        preview.Totals.FinalBalance.Should().Be(0m);
    }

    private static DateTimeOffset FinancialArrangementBuilder_Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
