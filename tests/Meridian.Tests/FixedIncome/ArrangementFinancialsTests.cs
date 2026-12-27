using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Tests.FixedIncome;

/// <summary>
/// Discounted value, sensitivity and amortized cost of hypothetical arrangements. Every expected number is
/// worked outside the code under test. The bond pays 6% on USD 100,000 for two years; the discount curve
/// is 0.95 after one year and 0.90 after two, both exact 365-day years, so its value is
/// 6,000 × 0.95 + 106,000 × 0.90 = 101,100.
/// </summary>
public sealed class ArrangementFinancialsTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly CashFlowCurvePin Discount = new("Discount", Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0501"), Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0502"));
    private static readonly CashFlowCurvePin Forward = new("SYNTH-SOFR", Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0503"), Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0504"));

    private static FinancialArrangementDefinition Bond(ArrangementPerspective perspective = ArrangementPerspective.Lender, params ArrangementFee[] fees) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic bond", "USD", Start, Y2, 100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
        new(ArrangementRepaymentKind.Bullet), FixedRate: 6m, Fees: fees.Length > 0 ? fees : null, Perspective: perspective);

    private static CashFlowCurveSnapshot Curve(CashFlowCurvePin pin, SecurityCurveKind kind, string currency, params SecurityCurvePointDto[] points)
    {
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(new(pin.CurveId, pin.BenchmarkKey, kind, currency, kind == SecurityCurveKind.Forward ? pin.BenchmarkKey : null, null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded),
            new(pin.CurveVersionId, pin.CurveId, pin.BenchmarkKey, 1, Start, recorded, recorded, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
    }

    private static readonly CashFlowCurveSnapshot[] Curves =
        [Curve(Discount, SecurityCurveKind.Discount, "USD", new(Y1, 0.95m), new(Y2, 0.90m)), Curve(Forward, SecurityCurveKind.Forward, "USD", new SecurityCurvePointDto(new(2028, 12, 31), 0.04m))];

    private static ArrangementValuation Value(FinancialArrangementDefinition d, decimal spread = 0m, DateOnly? date = null, params int[] tenors)
        => ArrangementValuationEngine.Value(new(d, date ?? Start, new(Discount, spread, "Synthetic desk assumption"), CurvePins: d.Floating is null ? null : [Forward], KeyRateTenorsYears: tenors), curves: Curves);

    [Fact]
    public void A_bond_is_discounted_on_the_curve_and_its_sensitivities_come_from_full_revaluation()
    {
        var value = Value(Bond(), tenors: [1, 2]);

        value.Value.Should().Be(101_100m);
        value.AccruedInterest.Should().Be(0m);
        value.OutstandingPrincipal.Should().Be(100_000m);
        value.CleanPricePercentOfOutstanding.Should().Be(101.1m);
        value.IsCompleteEstimate.Should().BeTrue();
        value.UsesUnobservableInputs.Should().BeTrue();
        value.IsPostable.Should().BeFalse();
        // 5,700 × 1 year + 95,400 × 2 years = 196,500 value-years, times 0.0001.
        value.Risk!.Dv01.Should().BeApproximately(19.65m, 0.00001m);
        value.Risk.SpreadDv01.Should().Be(value.Risk.Dv01);
        value.Risk.EffectiveDuration.Should().BeApproximately(196_500m / 101_100m, 0.000001m);
        value.Risk.ValueUp100.Should().BeApproximately(99_154.2375m, 0.0001m);
        value.Risk.ValueDown100.Should().BeApproximately(103_084.4938m, 0.0001m);
        value.Risk.Convexity.Should().BeApproximately(3.830987m, 0.000001m);
        // Each vertex carries its own payment: 0.57 and 19.08, which add to the parallel DV01.
        value.Risk.KeyRates.Select(k => decimal.Round(k.Dv01, 4)).Should().Equal(0.57m, 19.08m);
    }

    [Fact]
    public void A_credit_spread_lowers_value_and_a_borrower_sees_the_same_amounts_as_a_liability()
    {
        Value(Bond(), spread: 100m).Value.Should().BeApproximately(99_154.2375m, 0.0001m);

        var owed = Value(Bond(ArrangementPerspective.Borrower));
        owed.Value.Should().Be(-101_100m);
        owed.OutstandingPrincipal.Should().Be(100_000m);
        owed.CleanPricePercentOfOutstanding.Should().Be(101.1m);
        owed.Risk!.Dv01.Should().BeNegative();
        owed.Risk.EffectiveDuration.Should().BeApproximately(196_500m / 101_100m, 0.000001m);
    }

    [Fact]
    public void Accrued_interest_is_separated_between_payment_dates_and_cash_due_that_day_is_not_in_the_value()
    {
        // Half a 30/360 year has accrued: 3,000.
        var mid = Value(Bond(), date: new(2026, 7, 1));
        mid.AccruedInterest.Should().Be(3_000m);
        mid.CleanValue.Should().Be(mid.Value - 3_000m);

        var onCoupon = Value(Bond(), date: Y1);
        onCoupon.CashDueOnValuationDate.Should().Be(6_000m);
        // 106,000 × 0.90 / 0.95.
        onCoupon.Value.Should().BeApproximately(100_421.0526m, 0.0001m);
    }

    [Fact]
    public void Options_floors_and_undrawn_commitments_are_named_as_missing_value()
    {
        Value(Bond() with { Calls = [new(Y1, 102m)] }).Should().Match<ArrangementValuation>(v => v.IsCalculated && !v.IsCompleteEstimate && v.ExcludedValue.Count == 1);
        var facility = Bond() with { TemplateId = FinancialArrangementTemplates.FixedRateDelayedDrawLoan, DelayedDraw = new(new(2026, 12, 1), [new(Start, 60_000m)]) };
        var drawn = Value(facility);
        drawn.UndrawnCommitment.Should().Be(40_000m);
        drawn.OutstandingPrincipal.Should().Be(60_000m);
        drawn.IsCompleteEstimate.Should().BeFalse();
        // The start-date draw is already funded: 3,600 × 0.95 + 63,600 × 0.90.
        drawn.Value.Should().Be(60_660m);
    }

    [Fact]
    public void A_floating_loan_moves_its_forward_and_discount_curves_together()
    {
        var floater = Bond() with
        {
            TemplateId = FinancialArrangementTemplates.FloatingRateLoan,
            FixedRate = null,
            Floating = new("SYNTH-SOFR", 2m, Floor: 1m, Fixings: [new(Start, 4m, "synthetic")])
        };
        // The first coupon is fixed at 6%; the second projects 4% + 2%. Only the second moves: +1bp pays 10 more in year two.
        var value = Value(floater);
        value.Value.Should().Be(101_100m);
        value.Risk!.Dv01.Should().BeApproximately(19.65m - 10m * 0.90m, 0.001m);
        value.Risk.SpreadDv01.Should().BeApproximately(19.65m, 0.00001m);
        value.ExcludedValue.Should().ContainSingle(x => x.Contains("floor", StringComparison.Ordinal));
        Value(floater, tenors: [1]).Diagnostics.Should().Contain(x => x.Code == "KeyRatesFixedOnly");
    }

    [Fact]
    public void A_missing_or_unsuitable_basis_gives_no_value()
    {
        string[] Codes(ArrangementValuationRequest request, params CashFlowCurveSnapshot[] curves)
        {
            var result = ArrangementValuationEngine.Value(request, curves: curves);
            result.Value.Should().BeNull();
            result.Risk.Should().BeNull();
            return result.Diagnostics.Select(d => d.Code).ToArray();
        }
        var request = new ArrangementValuationRequest(Bond(), Start, new(Discount, 0m, "Desk"));
        Codes(request).Should().Contain("DiscountCurveUnavailable");
        Codes(request, Curve(Discount, SecurityCurveKind.Forward, "USD", new SecurityCurvePointDto(Y2, 0.9m))).Should().Contain("DiscountCurveUnsuitable");
        Codes(request, Curve(Discount, SecurityCurveKind.Discount, "EUR", new SecurityCurvePointDto(Y2, 0.9m))).Should().Contain("DiscountCurveUnsuitable");
        Codes(request, Curve(Discount, SecurityCurveKind.Discount, "USD", new SecurityCurvePointDto(Y1, 0.95m))).Should().Contain("DiscountCurveCoverage");
        Codes(request with { Basis = request.Basis with { CreditSpreadSource = " " } }, Curves).Should().Contain("CreditSpreadSourceRequired");
        Codes(request with { ValuationDate = Y2 }, Curves).Should().Contain("ValuationDateOutsideTerm");
    }

    [Fact]
    public void Portfolio_risk_adds_within_a_currency_and_keeps_lending_and_borrowing_exposure_apart()
    {
        var loan = Bond() with { Principal = 300_000m };
        var result = ArrangementValuationEngine.Portfolio([(ArrangementPerspective.Lender, Value(Bond())), (ArrangementPerspective.Lender, Value(loan)),
            (ArrangementPerspective.Borrower, Value(Bond(ArrangementPerspective.Borrower)))]);

        var usd = result.Currencies.Should().ContainSingle().Which;
        usd.NetValue.Should().Be(303_300m);
        usd.NetDv01.Should().BeApproximately(58.95m, 0.0001m);
        (usd.LentOutstanding, usd.BorrowedOutstanding, usd.LargestLendingSharePercent).Should().Be((400_000m, 100_000m, 75m));
        usd.LendingMaturities.Should().Equal(new ArrangementMaturityBucket(2028, 400_000m, 100m));
        result.IsComplete.Should().BeTrue();

        ArrangementValuationEngine.Portfolio([(ArrangementPerspective.Lender, Value(Bond() with { Calls = [new(Y1, 102m)] }))]).IsComplete.Should().BeFalse();
        ArrangementValuationEngine.Portfolio([(ArrangementPerspective.Lender, Value(Bond())), (ArrangementPerspective.Lender, Value(Bond(), date: Y1))])
            .Diagnostics.Should().ContainSingle(d => d.Code == "ValuationDatesDiffer");
    }

    private static ArrangementAccountingPreview Account(FinancialArrangementDefinition d, params ArrangementFeeElection[] elections)
        => ArrangementAmortizedCostPreview.Build(new(d, "Synthetic policy v1", elections));

    [Fact]
    public void A_deferred_upfront_fee_is_earned_over_the_loan_at_one_yield()
    {
        // 99,000 = 6,000 / (1 + y) + 106,000 / (1 + y)²  gives  1 + y = (6 + √42,012) / 198, so y = 6.54964153%.
        // Year one earns 99,000 × y = 6,484.15; year two closes the balance with 6,515.85.
        var result = Account(Bond(fees: new ArrangementFee("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)), new ArrangementFeeElection("upfront", ArrangementFeeTreatment.EffectiveInterest));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.NominalAnnualYield.Should().BeApproximately(0.0654964153m, 0.0000000001m);
        result.InitialCarryingAmount.Should().Be(99_000m);
        result.Schedule.Select(r => (r.EffectiveInterest, r.Amortization, r.ClosingCarryingAmount, r.UnamortizedDeferral)).Should().Equal(
            (6_484.15m, 484.15m, 99_484.15m, 515.85m), (6_515.85m, 515.85m, 0m, 0m));
        result.TotalAmortization.Should().Be(1_000m);
        result.Entries.Should().NotBeEmpty().And.OnlyContain(e => e.Balances);
        // Everything lent comes back, so the loan account ends at zero.
        result.Entries.SelectMany(e => e.Lines).Where(l => l.AccountRole == "LoanPrincipal").Sum(l => l.Debit - l.Credit).Should().Be(0m);
        result.Entries.SelectMany(e => e.Lines).Where(l => l.AccountRole == "UnamortizedDeferral").Sum(l => l.Debit - l.Credit).Should().Be(0m);
        result.Unresolved.Should().Contain(u => u.Contains("chart-of-accounts", StringComparison.Ordinal));
        result.IsPostable.Should().BeFalse();
    }

    [Fact]
    public void Without_a_deferred_fee_the_yield_is_the_coupon_and_nothing_is_amortized()
    {
        var result = Account(Bond(fees: new ArrangementFee("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 1_000m)), new ArrangementFeeElection("upfront", ArrangementFeeTreatment.AsIncurred));

        result.NominalAnnualYield.Should().Be(0.06m);
        result.TotalAmortization.Should().Be(0m);
        result.FeesAsIncurred.Should().Be(1_000m);
        result.Entries.SelectMany(e => e.Lines).Should().OnlyContain(l => l.HasRegisteredRole);
    }

    [Fact]
    public void Capitalized_interest_grows_the_carrying_amount_and_an_amortizing_loan_closes_to_zero()
    {
        var pik = Account(Bond() with { CapitalizedInterest = new(100m) });
        // 6,000, then 6% of 106,000.
        pik.Schedule.Select(r => (r.EffectiveInterest, r.ClosingCarryingAmount)).Should().Equal((6_000m, 106_000m), (6_360m, 0m));

        var loan = Bond() with { TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan, MaturityDate = new(2029, 1, 1), Repayment = new(ArrangementRepaymentKind.LevelPayment) };
        var level = Account(loan);
        level.Schedule[^1].ClosingCarryingAmount.Should().Be(0m);
        level.TotalAmortization.Should().Be(0m);
    }

    private static ArrangementAccountingPreview LongLoan(string currency, decimal rate, int years) => Account(
        Bond(fees: new ArrangementFee("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)) with { Currency = currency, FixedRate = rate, MaturityDate = Start.AddYears(years) },
        new ArrangementFeeElection("upfront", ArrangementFeeTreatment.EffectiveInterest));

    [Theory]
    [InlineData("JPY", "40000", "99000", "99712", "40288")]
    [InlineData("USD", "40000.46", "99000.46", "99711.90", "40288.10")]
    [InlineData("KWD", "40000.456", "99000.456", "99711.903", "40288.097")]
    [InlineData("CLF", "40000.4564", "99000.4564", "99711.9029", "40288.0971")]
    [InlineData("UYW", "40000.4564", "99000.4564", "99711.9029", "40288.0971")]
    public void Rounding_does_not_compound_on_a_long_high_rate_loan_in_any_currency(string currency, string firstInterest, string firstClosing, string lastOpening, string lastInterest)
    {
        // 40% for 20 years with a 1% fee yields 40.4045013650%. Expected amounts come from an 80-digit calculation
        // outside this code. Rolling the rounded balance forward ended 0.93 out in USD, and the loan was refused.
        static decimal Exact(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        var result = LongLoan(currency, 40m, 20);

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.NominalAnnualYield.Should().Be(0.4040450137m);
        result.Schedule[0].EffectiveInterest.Should().Be(Exact(firstInterest));
        result.Schedule[0].ClosingCarryingAmount.Should().Be(Exact(firstClosing));
        result.Schedule[^1].OpeningCarryingAmount.Should().Be(Exact(lastOpening));
        result.Schedule[^1].EffectiveInterest.Should().Be(Exact(lastInterest));
        result.Schedule[^1].ClosingCarryingAmount.Should().Be(0m);
        result.TotalAmortization.Should().Be(1_000m);
        result.Entries.Should().OnlyContain(e => e.Balances);
    }

    [Fact]
    public void A_par_loan_without_deferred_fees_amortizes_nothing_in_any_period()
    {
        // JPY coupons of 986, 997, 1,007 and 1,007 are each rounded, so discounting them would close the second quarter at 394,235.
        var uneven = Account(Bond() with { Currency = "JPY", Principal = 394_236m, FixedRate = 1m, DayCount = DayCountConvention.Actual360, PaymentMonths = 3, MaturityDate = Y1 });
        var level = Account(Bond() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            FixedRate = 18m,
            PaymentMonths = 1,
            MaturityDate = Start.AddYears(30),
            Repayment = new(ArrangementRepaymentKind.LevelPayment)
        });

        uneven.Schedule.Select(r => r.EffectiveInterest).Should().Equal(986m, 997m, 1_007m, 1_007m);
        foreach (var result in new[] { uneven, level })
        {
            result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            result.Schedule.Should().OnlyContain(r => r.Amortization == 0m && r.UnamortizedDeferral == 0m);
            result.Schedule[^1].ClosingCarryingAmount.Should().Be(0m);
            result.Entries.SelectMany(e => e.Lines).Should().OnlyContain(l => l.HasRegisteredRole);
        }
    }

    [Fact]
    public void Exit_fees_and_stepped_coupons_are_levelled_into_one_yield()
    {
        // 100,000 = 6,000 / (1 + y) + 107,000 / (1 + y)²  gives  y = 6.4842983259%, so year one closes at 107,000 / (1 + y) = 100,484.30.
        var exit = Account(Bond(fees: new ArrangementFee("exit", ArrangementFeeKind.Exit, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)), new ArrangementFeeElection("exit", ArrangementFeeTreatment.EffectiveInterest));
        exit.Schedule.Select(r => (r.EffectiveInterest, r.ClosingCarryingAmount)).Should().Equal((6_484.30m, 100_484.30m), (6_515.70m, 0m));

        // 6% then 8%: 108,000 replaces 107,000, so y = 6.9663407070% and year one closes at 100,966.34.
        var stepped = Account(Bond() with { RateRevisions = [new(Y1, 8m, "Step-up")] });
        stepped.Schedule.Select(r => (r.EffectiveInterest, r.ClosingCarryingAmount)).Should().Equal((6_966.34m, 100_966.34m), (7_033.66m, 0m));
    }

    [Fact]
    public void A_small_fee_is_amortized_even_when_each_months_share_is_below_a_cent()
    {
        // USD 1,000 at 18%, monthly for 30 years, 10.00 fee. The first months amortize less than half a cent each. Rounding
        // every month's income on its own lost all of it and left the whole fee to the last month, as 25.00 of interest.
        var result = Account(
            Bond(fees: new ArrangementFee("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)) with { Principal = 1_000m, FixedRate = 18m, PaymentMonths = 1, MaturityDate = Start.AddYears(30) },
            new ArrangementFeeElection("upfront", ArrangementFeeTreatment.EffectiveInterest));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Schedule.Should().HaveCount(360);
        result.Schedule[0].EffectiveInterest.Should().Be(15.00m);
        result.Schedule[^1].OpeningCarryingAmount.Should().Be(999.85m);
        result.Schedule[^1].EffectiveInterest.Should().Be(15.15m);
        result.TotalAmortization.Should().Be(10m);
    }

    [Theory]
    [InlineData("USD", 2)]
    [InlineData("KWD", 3)]
    [InlineData("CLF", 4)]
    [InlineData("UYW", 4)]
    public void An_ordinary_long_loan_closes_within_rounding_in_every_currency(string currency, int decimals)
    {
        var result = LongLoan(currency, 12m, 30);

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Schedule[^1].ClosingCarryingAmount.Should().Be(0m);
        result.TotalAmortization.Should().Be(1_000m);
        result.Schedule.Should().OnlyContain(r => r.EffectiveInterest == decimal.Round(r.EffectiveInterest, decimals));
    }

    [Fact]
    public void Unmade_policy_choices_and_unmodeled_methods_are_refused()
    {
        var fee = new ArrangementFee("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 1_000m);
        string[] Codes(ArrangementAccountingPreview result)
        {
            result.IsCalculated.Should().BeFalse();
            result.Schedule.Should().BeEmpty();
            return result.Diagnostics.Select(d => d.Code).ToArray();
        }
        Codes(Account(Bond(fees: fee))).Should().Contain("FeeElectionRequired");
        Codes(Account(Bond(), new ArrangementFeeElection("other", ArrangementFeeTreatment.AsIncurred))).Should().Contain("FeeElectionInvalid");
        Codes(ArrangementAmortizedCostPreview.Build(new(Bond(), " "))).Should().Contain("PolicyReferenceRequired");
        Codes(Account(Bond(fees: fee with { FeeId = "agency", Kind = ArrangementFeeKind.PeriodicFixed }), new ArrangementFeeElection("agency", ArrangementFeeTreatment.EffectiveInterest))).Should().Contain("FeeDeferralUnsupported");
        Codes(Account(Bond() with { TemplateId = FinancialArrangementTemplates.FloatingRateLoan, FixedRate = null, Floating = new("X", 1m) })).Should().Contain("FloatingYieldUnsupported");
        Codes(Account(Bond() with { TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan, Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(new(2026, 7, 1), 1_000m)]) }))
            .Should().Contain("CashOutsidePeriodEnds");
        Account(Bond(ArrangementPerspective.Borrower)).Should().Match<ArrangementAccountingPreview>(r => r.IsCalculated && r.Entries.Count == 0);
    }
}
