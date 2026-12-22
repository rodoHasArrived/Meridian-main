using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Delayed-draw loans: a commitment advanced on stated dates, with a fee on the undrawn amount. Every
/// expected amount is worked by hand from the stated terms, never by calling the code under test.
/// </summary>
/// <remarks>
/// The fixed fixture commits USD 1,000,000 for three years at 6%, annual 30/360, drawing 400,000 on
/// 2026-01-01 and 300,000 on 2026-07-01. The commitment terminates on 2027-07-01, so 300,000 expires.
/// Interest: 400,000 × 6% × ½ + 700,000 × 6% × ½ = 33,000, then 700,000 × 6% = 42,000 twice.
/// Commitment fee at 1%: 600,000 × 1% × ½ + 300,000 × 1% × ½ = 4,500, then 300,000 × 1% × ½ = 1,500.
/// Upfront fee: 1% of the 1,000,000 commitment = 10,000.
/// </remarks>
public sealed class FinancialArrangementDelayedDrawTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly SecondDraw = new(2026, 7, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Termination = new(2027, 7, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly Guid CurveId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0101");
    private static readonly Guid CurveVersionId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0102");

    private static FinancialArrangementDefinition Fixed(ArrangementPerspective perspective = ArrangementPerspective.Lender) => new(
        FinancialArrangementTemplates.FixedRateDelayedDrawLoan, "Synthetic delayed draw", "USD", Start, Y3, 1_000_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
        Fees:
        [
            new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment, 1m),
            new("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfCommitment, 1m)
        ],
        Perspective: perspective)
    { DelayedDraw = new(Termination, [new(Start, 400_000m), new(SecondDraw, 300_000m)]) };

    /// <summary>USD 200,000 at reference + 2%, quarterly 30/360 to 2026-10-01; nothing is drawn in the first quarter.</summary>
    private static FinancialArrangementDefinition Floating(params ArrangementRateFixing[] fixings) => new(
        FinancialArrangementTemplates.FloatingRateDelayedDrawLoan, "Synthetic floating delayed draw", "USD", Start, new(2026, 10, 1), 200_000m, 3,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 2m, Fixings: fixings),
        Fees: [new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment, 0.5m)])
    { DelayedDraw = new(SecondDraw, [new(new(2026, 4, 1), 100_000m), new(new(2026, 5, 16), 100_000m)]) };

    private static (DateOnly, decimal)[] Lines(FinancialArrangementPreview preview, ArrangementCashFlowComponent component, string? id = null)
        => preview.CashFlows.Where(l => l.Component == component && (id is null || l.ComponentId == id)).Select(l => (l.Date, l.Amount)).ToArray();

    [Fact]
    public void Each_draw_accrues_from_its_own_date_and_the_fee_accrues_on_what_remains_undrawn()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Fixed()));

        preview.IsCalculated.Should().BeTrue();
        Lines(preview, ArrangementCashFlowComponent.Drawdown).Should().Equal((Start, -400_000m), (SecondDraw, -300_000m));
        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal((Y1, 33_000m), (Y2, 42_000m), (Y3, 42_000m));
        Lines(preview, ArrangementCashFlowComponent.Fee, "undrawn").Should().Equal((Y1, 4_500m), (Y2, 1_500m));
        Lines(preview, ArrangementCashFlowComponent.Fee, "upfront").Should().Equal((Start, 10_000m));
        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((Y3, 700_000m));
        var totals = preview.Totals!;
        totals.Interest.Should().Be(117_000m);
        totals.Fees.Should().Be(16_000m);
        totals.Principal.Should().Be(700_000m);
        totals.TotalPayments.Should().Be(833_000m, "an advance is proceeds, never a payment");
        totals.Drawdowns.Should().Be(700_000m);
        totals.FinalBalance.Should().Be(0m);
        totals.FirstPaymentDate.Should().Be(Start, "the upfront fee is the first payment");
    }

    [Fact]
    public void The_commitment_reconciles_period_by_period_to_draws_and_expiry()
    {
        var commitment = FinancialArrangementBuilder.Preview(new(Fixed())).Commitment!;

        commitment.Reconciles.Should().BeTrue();
        (commitment.Commitment, commitment.TotalDrawn, commitment.ExpiredUndrawn).Should().Be((1_000_000m, 700_000m, 300_000m));
        commitment.Periods.Select(p => (p.OpeningUndrawn, p.Drawn, p.Expired, p.ClosingUndrawn)).Should().Equal(
            (1_000_000m, 700_000m, 0m, 300_000m), (300_000m, 0m, 300_000m, 0m), (0m, 0m, 0m, 0m));
        commitment.Periods[0].Segments.Select(s => (s.Start, s.End, s.Undrawn, s.YearFraction)).Should().Equal(
            (Start, SecondDraw, 600_000m, 0.5m), (SecondDraw, Y1, 300_000m, 0.5m));
    }

    [Fact]
    public void A_commitment_fee_line_states_the_average_undrawn_amount_and_the_time_it_covers()
    {
        var fees = FinancialArrangementBuilder.Preview(new(Fixed())).CashFlows.Where(l => l.ComponentId == "undrawn").ToArray();

        fees.Select(l => (l.FeeAccrual!.AverageUndrawn, l.FeeAccrual.YearFraction)).Should().Equal((450_000m, 1m), (300_000m, 0.5m));
        fees[1].AccrualEnd.Should().Be(Termination, "the fee stops when the commitment terminates");
        fees.Should().OnlyContain(l => l.RateBasis == "AnnualRateOnUndrawnCommitment");
    }

    [Fact]
    public void Borrower_signs_mirror_lender_signs()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Fixed(ArrangementPerspective.Borrower)));

        Lines(preview, ArrangementCashFlowComponent.Drawdown).Should().Equal((Start, 400_000m), (SecondDraw, 300_000m));
        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal((Y1, -33_000m), (Y2, -42_000m), (Y3, -42_000m));
        preview.Totals!.TotalPayments.Should().Be(833_000m);
        preview.Totals.Drawdowns.Should().Be(700_000m);
    }

    [Fact]
    public void A_later_as_of_date_keeps_earlier_draws_in_the_balance_but_not_in_view()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Fixed(), Y1.AddDays(1)));

        Lines(preview, ArrangementCashFlowComponent.Drawdown).Should().BeEmpty();
        preview.Totals!.Drawdowns.Should().Be(0m);
        preview.Totals.TotalPayments.Should().Be(700_000m + 84_000m + 1_500m);
    }

    [Fact]
    public void A_floating_draw_accrues_at_its_periods_rate_and_an_unfunded_period_needs_no_fixing()
    {
        // Q2 at 4% + 2%: 100,000 × 6% × 45/360 + 200,000 × 6% × 45/360 = 750 + 1,500. Q3 at 5% + 2%: 200,000 × 7% × ¼.
        // Fee at 0.5%: Q1 200,000 × ¼ = 250; Q2 100,000 × 45/360 = 62.50.
        var q2 = new DateOnly(2026, 4, 1);
        var q3 = SecondDraw;
        var terms = Floating(new(q2, 4m, "synthetic-feed"), new(q3, 5m, "synthetic-feed"));

        var full = FinancialArrangementBuilder.Preview(new(terms, q3));
        Lines(full, ArrangementCashFlowComponent.Interest).Should().Equal((q3, 2_250m), (new(2026, 10, 1), 3_500m));
        Lines(full, ArrangementCashFlowComponent.Fee).Should().Equal((q3, 62.5m));
        var shorter = Floating(new ArrangementRateFixing(q2, 4m, "synthetic-feed")) with { MaturityDate = q3 };
        Lines(FinancialArrangementBuilder.Preview(new(shorter, q2)), ArrangementCashFlowComponent.Fee)
            .Should().Equal((q2, 250m), (q3, 62.5m));

        var inventory = FinancialArrangementScenarios.FixingRequirements(new(terms, q3));
        inventory.Requirements.Select(r => r.ResetDate).Should().Equal(q2, q3);
        inventory.Complete.Should().BeTrue();
    }

    [Fact]
    public void A_missing_fixing_on_a_funded_period_blocks_everything_including_the_commitment_fee()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Floating(new ArrangementRateFixing(SecondDraw, 5m, "synthetic-feed")), SecondDraw));

        preview.IsCalculated.Should().BeFalse();
        preview.Diagnostics.Should().Contain(d => d.Code == "HistoricalFixingMissing");
        preview.CashFlows.Should().BeEmpty();
        preview.Totals.Should().BeNull();
        preview.Commitment.Should().BeNull();
    }

    [Fact]
    public void A_rate_shift_moves_only_curve_projected_interest_and_never_the_commitment_fee()
    {
        // As of 2026-04-01 with Q2 observed at 4% and Q3 on a 5% curve: +100bp adds 200,000 × 1% × ¼ = 500.
        var asOf = new DateOnly(2026, 4, 1);
        var grid = FinancialArrangementRateShifts.Grid(new(Floating(new ArrangementRateFixing(asOf, 4m, "synthetic-feed")), asOf,
            CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]), curves: [Curve(0.05m)]);

        var up = grid.Scenarios.Single(s => s.ShiftBasisPoints == 100);
        up.Calculated.Should().BeTrue();
        up.InterestDeltaVsBase.Should().Be(500m);
        up.TotalPaymentsDeltaVsBase.Should().Be(500m);
    }

    [Fact]
    public void Repayments_may_begin_before_drawing_ends_but_repaid_principal_does_not_restore_the_commitment()
    {
        // Repay 100,000 on 2027-01-01: year two accrues on 600,000 (36,000). The undrawn base stays 300,000.
        var terms = Fixed() with { Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(Y1, 100_000m)]) };

        var preview = FinancialArrangementBuilder.Preview(new(terms));

        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((Y1, 100_000m), (Y3, 600_000m));
        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal((Y1, 33_000m), (Y2, 36_000m), (Y3, 36_000m));
        Lines(preview, ArrangementCashFlowComponent.Fee, "undrawn").Should().Equal((Y1, 4_500m), (Y2, 1_500m));
    }

    [Fact]
    public void A_loan_repaid_to_zero_before_its_next_draw_is_unfunded_not_finished()
    {
        // Draw 400,000, repay it on 2026-04-01, draw 300,000 on 2026-07-01: 400,000 × 6% × ¼ + 300,000 × 6% × ½ = 15,000.
        var terms = Fixed() with { Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(new(2026, 4, 1), 400_000m)]) };

        var preview = FinancialArrangementBuilder.Preview(new(terms));

        Lines(preview, ArrangementCashFlowComponent.Interest)[0].Should().Be((Y1, 15_000m));
        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((new(2026, 4, 1), 400_000m), (Y3, 300_000m));
    }

    [Fact]
    public void A_day_count_that_changes_when_a_period_is_split_is_disclosed()
    {
        // 30/360 counts 30 days to 31 January and 331 from it to 1 January: 361 in total, not 360.
        var terms = Fixed() with { DelayedDraw = new(Termination, [new(Start, 400_000m), new(new(2026, 1, 31), 300_000m)]) };

        FinancialArrangementBuilder.Preview(new(terms)).Diagnostics.Should().ContainSingle(d => d.Code == "SplitAccrualNotAdditive")
            .Which.Severity.Should().Be(ArrangementDiagnosticSeverity.Warning);
        FinancialArrangementBuilder.Preview(new(Fixed())).Diagnostics.Should().NotContain(d => d.Code == "SplitAccrualNotAdditive");
    }

    public static TheoryData<string, FinancialArrangementDefinition> Refused()
    {
        var terms = Fixed();
        FinancialArrangementDefinition Draws(params ArrangementDraw[] draws) => terms with { DelayedDraw = new(Termination, draws) };
        FinancialArrangementDefinition Repay(DateOnly date, decimal amount)
            => terms with { Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(date, amount)]) };
        FinancialArrangementDefinition Fee(ArrangementFeeKind kind, ArrangementFeeBasis basis) => terms with { Fees = [new("fee", kind, basis, 1m)] };
        return new()
        {
            { "DelayedDrawTermsRequired", terms with { DelayedDraw = null, Fees = null } },
            { "DrawsRequired", Draws() },
            { "DrawInvalid", Draws(new ArrangementDraw(Start, 0m)) },
            { "DrawDuplicate", Draws(new(Start, 1m), new(Start, 2m)) },
            { "DrawsExceedCommitment", Draws(new(Start, 600_000m), new(SecondDraw, 400_000.01m)) },
            { "DrawsExceedCommitment", Draws(new(Start, decimal.MaxValue), new(SecondDraw, decimal.MaxValue)) },
            { "DrawOutsideCommitmentPeriod", Draws(new ArrangementDraw(Termination.AddDays(1), 1m)) },
            { "DrawOutsideCommitmentPeriod", Draws(new ArrangementDraw(Start.AddDays(-1), 1m)) },
            { "CommitmentTerminationOutsideTerm", terms with { DelayedDraw = terms.DelayedDraw! with { CommitmentTerminationDate = Y3.AddDays(1) } } },
            { "PrincipalScheduleExceedsDrawn", Repay(new(2026, 4, 1), 400_000.01m) },
            { "DrawAndRepaymentSameDate", Repay(SecondDraw, 100m) },
            { "RepaymentNotSupportedByTemplate", terms with { Repayment = new(ArrangementRepaymentKind.EqualPrincipal) } },
            { "PrepaymentNotSupportedByTemplate", terms with { Prepayment = new() } },
            { "CapitalizedInterestNotSupportedByTemplate", terms with { CapitalizedInterest = new(50m) } },
            { "CallsNotSupportedByTemplate", terms with { Calls = [new(Y1, 100m)] } },
            { "PutsNotSupportedByTemplate", terms with { Puts = [new(Y1, 100m)] } },
            { "FeeBasisAmbiguousForDelayedDraw", Fee(ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal) },
            { "CommitmentFeeBasisInvalid", Fee(ArrangementFeeKind.Commitment, ArrangementFeeBasis.PercentOfCommitment) },
            { "CommitmentFeeBasisInvalid", Fee(ArrangementFeeKind.Upfront, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment) },
            { "RateUnitRequired", terms with { RateUnit = null } },
            { "DelayedDrawNotSupportedByTemplate", terms with { TemplateId = FinancialArrangementTemplates.FixedRateBullet, Fees = null } },
            { "CommitmentFeeUnsupported", terms with { TemplateId = FinancialArrangementTemplates.FixedRateBullet } },
            { "CommitmentBasisNotApplicable", terms with { TemplateId = FinancialArrangementTemplates.FixedRateBullet, DelayedDraw = null } }
        };
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Unsupported_or_incoherent_terms_are_refused_without_cash_flows(string code, FinancialArrangementDefinition terms)
    {
        var preview = FinancialArrangementBuilder.Preview(new(terms));

        preview.Diagnostics.Should().Contain(d => d.Code == code
            && (d.Severity == ArrangementDiagnosticSeverity.Error || d.Severity == ArrangementDiagnosticSeverity.Unsupported));
        preview.IsCalculated.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty();
        preview.Commitment.Should().BeNull();
    }

    [Fact]
    public void A_draw_after_a_calendar_moves_the_final_payment_forward_is_refused()
    {
        // Maturity and the day before are holidays, so Preceding pays on 2028-12-30; a 2028-12-31 draw would never be repaid.
        var calendars = new StaticBusinessDayCalendarSource([new HolidayBusinessDayCalendar("SYN", 1, [Y3, Y3.AddDays(-1), Y3.AddDays(-2)])]);
        var terms = Fixed() with
        {
            Fees = null,
            DelayedDraw = new(Y3, [new(Start, 400_000m), new(Y3.AddDays(-1), 1m)]),
            Conventions = ScheduleConventionTerms.Empty with { BusinessDayConvention = "Preceding", PaymentCalendars = ["SYN"] }
        };

        var preview = FinancialArrangementBuilder.Preview(new(terms), calendars);

        preview.IsCalculated.Should().BeFalse();
        preview.Diagnostics.Should().Contain(d => d.Code == "AdvanceAfterFinalPayment");
    }

    [Fact]
    public void Effective_cost_counts_every_draw_on_its_own_date()
    {
        // Two 365-day years at 10%, 100,000 drawn at each year start: with no fees the cost is the 10% coupon.
        var maturity = new DateOnly(2028, 1, 1);
        var terms = Fixed() with
        {
            MaturityDate = maturity,
            Principal = 200_000m,
            FixedRate = 10m,
            Fees = null,
            DelayedDraw = new(Y1, [new(Start, 100_000m), new(Y1, 100_000m)])
        };
        FinancialArrangementAnalysis.EffectiveAnnualCost(FinancialArrangementBuilder.Preview(new(terms))).Should().Be(0.10m);

        // A 2,000 upfront fee: 98,000x² + 90,000x − 220,000 = 0 for x = 1 + cost.
        var withFee = terms with { Fees = [new("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfCommitment, 1m)] };
        var expected = (-90d + Math.Sqrt(90d * 90d + 4d * 98d * 220d)) / (2d * 98d) - 1d;
        ((double)FinancialArrangementAnalysis.EffectiveAnnualCost(FinancialArrangementBuilder.Preview(new(withFee)))!.Value)
            .Should().BeApproximately(expected, 1e-7);
        FinancialArrangementAnalysis.EffectiveAnnualCost(FinancialArrangementBuilder.Preview(new(withFee with { Perspective = ArrangementPerspective.Borrower })))
            .Should().Be(FinancialArrangementAnalysis.EffectiveAnnualCost(FinancialArrangementBuilder.Preview(new(withFee))));
    }

    [Fact]
    public void Effective_cost_is_withheld_when_fees_come_before_the_first_draw()
    {
        var terms = Fixed() with { DelayedDraw = new(Termination, [new(SecondDraw, 300_000m)]) };

        var comparison = FinancialArrangementAnalysis.Compare(new([terms, terms with { Name = "Same", FixedRate = 7m }]));

        comparison.Rows.Should().OnlyContain(r => r.Calculated && r.EffectiveAnnualCost == null);
        comparison.Diagnostics.Should().Contain(d => d.Code == "EffectiveAnnualCostNotUnique");
        comparison.Diagnostics.Should().NotContain(d => d.Code == "AdvanceScheduleDiffers");
    }

    [Fact]
    public void Comparing_with_a_day_one_loan_warns_that_payment_totals_ignore_draw_timing()
    {
        var term = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateBullet, "Day-one loan", "USD", Start, Y3, 700_000m, 12,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m);

        var comparison = FinancialArrangementObligations.ComparePeriods(new([term, Fixed()], DiscountRate: 0m, DiscountRateUnit: ArrangementRateUnit.Percent));

        // 833,000 against 700,000 + 3 × 42,000 = 826,000. At 0% the discounted value is the payments, never net of draws.
        comparison.Summary.Rows[1].TotalPaymentsDelta.Should().Be(7_000m);
        comparison.Summary.Rows[1].PresentValue.Should().Be(833_000m);
        comparison.Summary.Diagnostics.Should().Contain(d => d.Code == "AdvanceScheduleDiffers");
        comparison.IsComplete.Should().BeTrue();
        comparison.Periods.Select(p => p.Date).Should().NotContain(SecondDraw, "a draw is not a payment date");
    }

    [Fact]
    public void Break_even_requires_the_same_draws_and_then_solves_the_rate()
    {
        var baseline = Fixed();
        FinancialArrangementBreakEven Solve(FinancialArrangementDefinition alternative) => FinancialArrangementBreakEvenSolver.Solve(
            new(baseline, alternative, ArrangementBreakEvenTerm.FixedRate, 6m, ArrangementRateUnit.Percent));

        Solve(baseline with { FixedRate = 5m }).SolvedValue!.Value.Should().BeApproximately(6m, 0.0000001m);
        Solve(baseline with { DelayedDraw = new(Termination, [new(Start, 700_000m)]) }).Diagnostics
            .Should().Contain(d => d.Code == "FundingMismatch");
    }

    [Fact]
    public void The_ladder_labels_draw_dependent_cash_until_the_commitment_terminates()
    {
        var pending = FinancialArrangementObligations.Ladder(new([Fixed()], SecondDraw, Bucket: ArrangementLadderBucket.Year));

        pending.IsComplete.Should().BeTrue();
        pending.Sources[0].AdvanceAmount.Should().Be(-300_000m, "the start-date draw was before the as-of date");
        pending.Lines.Should().OnlyContain(l => l.Certainty == ArrangementObligationCertainty.ProjectedFromAssumedDraws);
        pending.Sources[0].ExcludedContingencies.Should().ContainSingle(c => c.Contains("300000", StringComparison.Ordinal) && c.Contains("2027-07-01", StringComparison.Ordinal));
        // −300,000 + 33,000 + 4,500 + 42,000 + 1,500 + 42,000 + 700,000.
        pending.CurrencyTotals.Single().ProjectedNet.Should().Be(523_000m);
        pending.CurrencyTotals.Single().ContractualNet.Should().Be(0m);

        var settled = FinancialArrangementObligations.Ladder(new([Fixed()], Termination.AddDays(1)));
        settled.Lines.Should().OnlyContain(l => l.Certainty == ArrangementObligationCertainty.Contractual);
        settled.Sources[0].AdvanceAmount.Should().BeNull();
        settled.Sources[0].ExcludedContingencies.Should().BeEmpty();
    }

    [Fact]
    public void The_ladder_counts_the_start_date_draw_once()
    {
        var ladder = FinancialArrangementObligations.Ladder(new([Fixed(ArrangementPerspective.Borrower)], Start));

        ladder.Lines.Where(l => l.Component == ArrangementObligationComponent.Advance).Select(l => (l.Date, l.CashAmount))
            .Should().Equal((Start, 400_000m), (SecondDraw, 300_000m));
        ladder.Sources[0].NetCash.Should().Be(700_000m - 833_000m);
    }

    [Fact]
    public void Repricing_keeps_draws_fees_and_earlier_interest_unchanged()
    {
        var amendment = FinancialArrangementAnalysis.PreviewAmendment(new(Fixed(), new(Y2, "Repriced", NewRate: 7m)));

        amendment.HistoryPreserved.Should().BeTrue();
        amendment.Deltas.Select(d => (d.Date, d.Component, d.Delta)).Should().Equal((Y3, ArrangementCashFlowComponent.Interest, 7_000m));
    }

    [Fact]
    public void Evidence_reproduces_draws_and_commitment_fees_and_refuses_a_changed_draw()
    {
        var request = new FinancialArrangementPreviewRequest(Fixed());
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

        var replay = FinancialArrangementEvidence.Replay(package);
        replay.Verified.Should().BeTrue();
        replay.Replay!.Totals!.TotalPayments.Should().Be(833_000m);
        replay.Replay.EngineResult!.Evidence.SourceVersion.Should().Be(FinancialArrangementVersions.DelayedDraw);

        package.Should().Contain("\"300000\"");
        FinancialArrangementEvidence.Replay(package.Replace("\"300000\"", "\"200000\"", StringComparison.Ordinal)).Verified.Should().BeFalse();
    }

    [Fact]
    public void The_definition_round_trips_and_other_arrangements_serialize_without_any_new_member()
    {
        var context = FinancialArrangementJsonContext.Default.FinancialArrangementDefinition;
        var reopened = JsonSerializer.Deserialize(JsonSerializer.Serialize(Fixed(), context), context)!;
        FinancialArrangementBuilder.Preview(new(reopened)).EngineResult!.Evidence.OutputHash
            .Should().Be(FinancialArrangementBuilder.Preview(new(Fixed())).EngineResult!.Evidence.OutputHash);

        var bullet = FinancialArrangementBuilder.Preview(new(new(FinancialArrangementTemplates.FixedRateBullet, "Bullet", "USD", Start, Y3, 100_000m, 12,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m)));
        var json = JsonSerializer.Serialize(bullet, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var member in new[] { "delayedDraw", "advances", "advancedPrincipal", "drawdowns", "\"commitment\"", "averageUndrawn" })
            json.Should().NotContain(member);
        bullet.EngineResult!.Evidence.SourceVersion.Should().Be(FinancialArrangementVersions.Builder);
    }

    [Fact]
    public void An_engine_advance_is_a_cash_outflow_for_the_lender_and_cannot_join_unsupported_terms()
    {
        var stream = new ContractualCashFlowStream("s", 400_000m, 12, DayCountConvention.Thirty360, 0.06m) { Advances = [new(SecondDraw, 300_000m)] };
        ContractualCashFlowResult Run(ContractualCashFlowStream s) => ContractualCashFlowEngine.Calculate(
            new(Start, Y3, "USD", [s]), new(Start, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        var advance = Run(stream).Events.Single(e => e.Date == SecondDraw);
        (advance.AdvancedPrincipal, advance.NetCash, advance.OpeningBalance, advance.ClosingBalance).Should().Be((300_000m, -300_000m, 400_000m, 700_000m));

        ContractualCashFlowStream[] unsupported =
        [
            stream with { Amortization = CashFlowAmortization.EqualPrincipal },
            stream with { PikFraction = 0.5m },
            stream with { PrepaymentAllowed = true },
            stream with { ExchangesPrincipal = false },
            stream with { Advances = [] },
            stream with { Advances = [new(Start, 1m)] },
            stream with { PrincipalSchedule = [new(SecondDraw, 1m)], Amortization = CashFlowAmortization.ExplicitPrincipal }
        ];
        foreach (var bad in unsupported)
            FluentActions.Invoking(() => Run(bad)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Calculation_never_claims_authority_or_full_support()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Fixed()));

        (preview.IsHypothetical, preview.IsPostable, preview.GrantsTransactionAuthority).Should().Be((true, false, false));
        ArrangementSupportLevel Level(string capability) => preview.Capabilities.Single(c => c.Capability == capability).Level;
        Level("DelayedDraw").Should().Be(ArrangementSupportLevel.Partial);
        Level("HypotheticalOverride").Should().Be(ArrangementSupportLevel.Partial);
        Level("FairValue").Should().Be(ArrangementSupportLevel.Unsupported);
        Level("Accounting").Should().Be(ArrangementSupportLevel.Unsupported);
    }

    private static CashFlowCurveSnapshot Curve(decimal rate)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), rate)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(
            new(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded),
            new(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
    }
}
