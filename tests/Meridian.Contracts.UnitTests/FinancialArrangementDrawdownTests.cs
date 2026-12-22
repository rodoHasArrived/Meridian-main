using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Delayed draws and the commitment fee on undrawn amounts. Every expected amount is worked by hand
/// from the stated terms, never by calling the builder or engine under test. Unless stated otherwise the
/// loan is 6% annual 30/360 from 2026-01-01, so half a year is exactly 0.5.
/// </summary>
public sealed class FinancialArrangementDrawdownTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly MidY1 = new(2026, 7, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly MidY2 = new(2027, 7, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly DateOnly Y4 = new(2030, 1, 1);

    private static readonly ArrangementFee CommitmentFee =
        new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m);

    /// <summary>
    /// 100,000 at the start, 60,000 on 2026-07-01 and 20,000 on 2027-01-01 of a 200,000 commitment
    /// available to 2027-07-01, with a 1% fee on what is undrawn.
    /// </summary>
    private static FinancialArrangementDefinition DelayedDraw() => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic delayed draw", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
        Fees: [CommitmentFee])
    {
        Drawdowns = new(200_000m, MidY2, [new(MidY1, 60_000m), new(Y1, 20_000m)])
    };

    private static decimal[] Amounts(FinancialArrangementPreview preview, ArrangementCashFlowComponent component)
        => preview.CashFlows.Where(l => l.Component == component).Select(l => l.Amount).ToArray();

    [Fact]
    public void Draws_accrue_from_their_date_and_the_commitment_fee_follows_the_undrawn_amount_until_it_lapses()
    {
        var preview = FinancialArrangementBuilder.Preview(new(DelayedDraw()));

        preview.IsCalculated.Should().BeTrue();
        // Year 1: 100,000 × 6% × ½ + 160,000 × 6% × ½ = 7,800. Years 2 and 3: 180,000 × 6% = 10,800.
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().Equal(7_800m, 10_800m, 10_800m);
        Amounts(preview, ArrangementCashFlowComponent.Drawdown).Should().Equal(-60_000m, -20_000m);
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(180_000m);
        // 100,000, then 40,000, then 20,000 undrawn at 1% for half a year each; nothing after 2027-07-01.
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee)
            .Select(l => (l.Date, l.AccrualStart, l.AccrualEnd, l.FeeAccrual!.UndrawnCommitment, l.Amount)).Should().Equal(
                (Y1, (DateOnly?)Start, (DateOnly?)MidY1, (decimal?)100_000m, 500m),
                (Y1, (DateOnly?)MidY1, (DateOnly?)Y1, (decimal?)40_000m, 200m),
                (Y2, (DateOnly?)Y1, (DateOnly?)MidY2, (decimal?)20_000m, 100m));
        var totals = preview.Totals!;
        totals.Interest.Should().Be(29_400m);
        totals.Fees.Should().Be(800m);
        totals.Drawdowns.Should().Be(80_000m);
        totals.TotalPayments.Should().Be(210_200m, "draws are advances, not payments");
        totals.FinalBalance.Should().Be(0m);
        preview.Capabilities.Single(c => c.Capability == FinancialArrangementDrawdowns.CapabilityName).Level.Should().Be(ArrangementSupportLevel.Partial);
        preview.GrantsTransactionAuthority.Should().BeFalse();
    }

    [Fact]
    public void Borrower_signs_mirror_the_lender_and_engine_net_cash_nets_the_draw()
    {
        var preview = FinancialArrangementBuilder.Preview(new(DelayedDraw() with { Perspective = ArrangementPerspective.Borrower }));

        Amounts(preview, ArrangementCashFlowComponent.Drawdown).Should().Equal(60_000m, 20_000m);
        preview.Totals!.TotalPayments.Should().Be(210_200m);
        preview.Totals.Drawdowns.Should().Be(80_000m);
        // On 2027-01-01 the borrower receives 20,000 and pays 7,800 interest.
        preview.EngineResult!.Events.Single(e => e.Date == Y1).NetCash.Should().Be(12_200m);
    }

    [Fact]
    public void Without_planned_draws_the_whole_undrawn_commitment_is_charged_and_the_loan_is_unchanged()
    {
        var undrawn = DelayedDraw() with { Drawdowns = new(200_000m, MidY2) };

        var preview = FinancialArrangementBuilder.Preview(new(undrawn));

        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().Equal(6_000m, 6_000m, 6_000m);
        // 100,000 × 1% for a year, then for half a year.
        Amounts(preview, ArrangementCashFlowComponent.Fee).Should().Equal(1_000m, 500m);
        preview.Totals!.Drawdowns.Should().Be(0m);
    }

    [Fact]
    public void A_floating_draw_accrues_at_the_observed_rate_of_its_period_and_a_missing_fixing_blocks_every_amount()
    {
        var end = new DateOnly(2026, 4, 1);
        var floater = new FinancialArrangementDefinition(FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floating delayed draw", "USD",
            Start, end, 200_000m, 0, DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
            Floating: new("SYNTH-SOFR", 2m, Fixings: [new(Start, 4m, "synthetic-fixing-feed")]),
            Fees: [CommitmentFee with { Amount = 0.5m }])
        {
            // 30 days after the start, leaving 60 of the 90 days.
            Drawdowns = new(400_000m, end, [new(new DateOnly(2026, 1, 31), 100_000m)])
        };

        var preview = FinancialArrangementBuilder.Preview(new(floater));

        // 200,000 × 6% × 30/360 + 300,000 × 6% × 60/360 = 1,000 + 3,000.
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().Equal(4_000m);
        // 200,000 × 0.5% × 30/360 and 100,000 × 0.5% × 60/360 are both 83.333…
        Amounts(preview, ArrangementCashFlowComponent.Fee).Should().Equal(83.33333333m, 83.33333333m);

        var missing = FinancialArrangementBuilder.Preview(new(floater with { Floating = floater.Floating! with { Fixings = null } }));
        missing.IsCalculated.Should().BeFalse();
        missing.CashFlows.Should().BeEmpty();
        missing.Totals.Should().BeNull();
    }

    [Fact]
    public void Interest_only_then_amortizing_repays_everything_drawn_in_equal_installments()
    {
        var loan = new FinancialArrangementDefinition(FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan, "Synthetic build loan", "USD",
            Start, Y4, 60_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, 1), FixedRate: 6m)
        { Drawdowns = new(120_000m, Y2, [new(MidY1, 60_000m)]) };

        var preview = FinancialArrangementBuilder.Preview(new(loan));

        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(40_000m, 40_000m, 40_000m);
        // 1,800 + 3,600 in year one, then 120,000, 80,000 and 40,000 at 6%.
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().Equal(5_400m, 7_200m, 4_800m, 2_400m);
        preview.Totals!.FinalBalance.Should().Be(0m);

        FinancialArrangementBuilder.Preview(new(loan with { Drawdowns = new(120_000m, Y2, [new(Y2, 60_000m)]) }))
            .Diagnostics.Should().ContainSingle(d => d.Code == "DrawAfterAmortizationBegins");
    }

    [Fact]
    public void An_explicit_repayment_on_a_draw_date_follows_the_draw_and_the_residual_is_a_balloon()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Explicit([new(Y1, 70_000m)], new ArrangementPlannedDraw(Y1, 50_000m))));

        preview.IsCalculated.Should().BeTrue();
        // 50,000 + 50,000 drawn − 70,000 repaid leaves 30,000: interest 3,000 then 1,800.
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().Equal(3_000m, 1_800m);
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(70_000m, 30_000m);
    }

    [Fact]
    public void Repaying_principal_before_it_is_drawn_or_redrawing_a_repaid_loan_is_refused()
    {
        // Both schedules total no more than the 100,000 eventually drawn, so a totals check alone would accept them.
        FinancialArrangementBuilder.Validate(Explicit([new(MidY1, 60_000m)], new ArrangementPlannedDraw(Y1, 50_000m)))
            .Should().ContainSingle(d => d.Code == "RepaymentExceedsDrawnBalance");
        FinancialArrangementBuilder.Validate(Explicit([new(MidY1, 50_000m)], new ArrangementPlannedDraw(Y1, 50_000m)))
            .Should().ContainSingle(d => d.Code == "DrawAfterFullRepayment");
        FinancialArrangementBuilder.Validate(Explicit([new(Y2, 110_000m)], new ArrangementPlannedDraw(Y1, 50_000m)))
            .Should().ContainSingle(d => d.Code == "PrincipalScheduleExceedsPrincipal");
    }

    private static FinancialArrangementDefinition Explicit(IReadOnlyList<StructuredPrincipalScheduleEntry> repayments, params ArrangementPlannedDraw[] draws)
        => new(FinancialArrangementTemplates.FixedRateAmortizingLoan, "Synthetic explicit", "USD", Start, Y2, 50_000m, 12,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: repayments), FixedRate: 6m)
        { Drawdowns = new(100_000m, Y1, draws) };

    public static TheoryData<string, FinancialArrangementDefinition> InvalidTerms()
    {
        var d = DelayedDraw();
        FinancialArrangementDefinition With(decimal commitment, DateOnly end, params ArrangementPlannedDraw[] draws)
            => d with { Drawdowns = new(commitment, end, draws) };
        return new()
        {
            { "CommitmentInvalid", With(90_000m, MidY2) },
            { "AvailabilityOutsideTerm", With(200_000m, Y4) },
            { "AvailabilityOutsideTerm", With(200_000m, Start) },
            { "DrawInvalid", With(200_000m, MidY2, new ArrangementPlannedDraw(MidY1, 0m)) },
            { "DrawOutsideAvailability", With(200_000m, MidY1, new ArrangementPlannedDraw(Y1, 1m)) },
            { "DrawOutsideAvailability", With(200_000m, MidY2, new ArrangementPlannedDraw(Start, 1m)) },
            { "DrawOutsideAvailability", With(200_000m, Y3, new ArrangementPlannedDraw(Y3, 1m)) },
            { "DrawDuplicate", With(200_000m, MidY2, new ArrangementPlannedDraw(MidY1, 1m), new ArrangementPlannedDraw(MidY1, 2m)) },
            { "DrawsExceedCommitment", With(200_000m, MidY2, new ArrangementPlannedDraw(MidY1, 60_000m), new ArrangementPlannedDraw(Y1, 40_000.01m)) },
            { "DrawsExceedCommitment", With(200_000m, MidY2, new ArrangementPlannedDraw(MidY1, decimal.MaxValue)) },
            { "DrawdownsWithExerciseRightsUnsupported", d with { Calls = [new(Y1, 100m)] } },
            { "DrawdownsWithExerciseRightsUnsupported", d with { Puts = [new(Y1, 100m)] } },
            { "DrawdownsWithPrepaymentUnsupported", d with { Prepayment = new() } },
            { "DrawdownsWithCapitalizedInterestUnsupported", d with { CapitalizedInterest = new(50m) } },
            { "DrawdownsRepaymentUnsupported", d with { TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan, Repayment = new(ArrangementRepaymentKind.EqualPrincipal) } },
            { "DrawdownsWithOpeningBalanceFeeUnsupported", d with
                {
                    TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
                    Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(Y3, 1m)]),
                    Fees = [new("servicing", ArrangementFeeKind.AnnualOpeningBalance, ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m)]
                } },
            { "FeeAccrualBasisInvalid", d with { Fees = [CommitmentFee with { Basis = ArrangementFeeBasis.FixedAmount }] } },
            { "CommitmentFeeUnsupported", d with { Drawdowns = null } }
        };
    }

    [Theory]
    [MemberData(nameof(InvalidTerms))]
    public void Unsupported_or_inconsistent_terms_are_refused_without_cash(string code, FinancialArrangementDefinition definition)
    {
        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.Diagnostics.Should().ContainSingle(d => d.Code == code);
        preview.IsCalculated.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty();
    }

    [Fact]
    public void A_commitment_fee_paid_before_its_accrual_ends_is_refused()
    {
        // 2028-01-01 is a Saturday, so Preceding pays on 2027-12-31 while accrual runs to 2028-01-01.
        var definition = DelayedDraw() with
        {
            Drawdowns = new(200_000m, Y2),
            Conventions = ScheduleConventionTerms.Empty with { PaymentCalendars = ["WEEKENDS"], BusinessDayConvention = "Preceding", AccrualAdjusted = false }
        };

        var preview = FinancialArrangementBuilder.Preview(new(definition), new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]));

        preview.Diagnostics.Should().Contain(d => d.Code == "FeePaidBeforeAccrualEnd");
        preview.CashFlows.Should().BeEmpty();
    }

    [Fact]
    public void Comparison_excludes_draws_from_payments_and_nets_them_in_discounted_value_and_annual_cost()
    {
        // Two whole 365-day years: 100,000 then 50,000 more at 6% and no fee costs exactly 6%.
        var delayed = DelayedDraw() with { MaturityDate = Y2, Fees = null, Drawdowns = new(150_000m, Y1, [new(Y1, 50_000m)]) };
        var funded = delayed with { Name = "Fully funded", Principal = 150_000m, Drawdowns = null };

        var comparison = FinancialArrangementAnalysis.Compare(new([funded, delayed], DiscountRate: 6m, DiscountRateUnit: ArrangementRateUnit.Percent));

        var row = comparison.Rows[1];
        row.Totals!.TotalPayments.Should().Be(165_000m);
        row.InterestDelta.Should().Be(-3_000m);
        // (6,000 − 50,000) / 1.06 + 159,000 / 1.06² = 100,000.
        row.PresentValue.Should().BeApproximately(100_000m, 0.000001m);
        row.EffectiveAnnualCost.Should().Be(0.06m);
    }

    [Fact]
    public void Annual_cost_is_withheld_when_draws_let_the_compounded_balance_turn_negative()
    {
        // An 80% start fee leaves 20,000 of proceeds; 96,000 is paid at year one before 90,000 is redrawn at year two.
        var distorted = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateAmortizingLoan, "Synthetic distorted", "USD",
            Start, Y3, 100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent,
            new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [new(Y1, 90_000m)]), FixedRate: 6m,
            Fees: [new("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 80m)])
        { Drawdowns = new(200_000m, Y2, [new(Y2, 90_000m)]) };

        var preview = FinancialArrangementBuilder.Preview(new(distorted));

        preview.IsCalculated.Should().BeTrue();
        FinancialArrangementAnalysis.EffectiveAnnualCost(preview).Should().BeNull();
    }

    [Fact]
    public void Break_even_prices_the_commitment_fee_into_the_rate_only_for_identical_draws()
    {
        var baseline = DelayedDraw();
        var feeFree = baseline with { Fees = null };

        var solved = FinancialArrangementBreakEvenSolver.Solve(new(baseline, feeFree, ArrangementBreakEvenTerm.FixedRate, 0m, ArrangementRateUnit.Percent));

        // Undiscounted, 800 of fees equals 800 / 4,900 of a percent, because 1% of interest on these draws is 29,400 / 6.
        solved.IsSolved.Should().BeTrue();
        solved.SolvedValue.Should().BeApproximately(6m + 800m / 4_900m, 0.0000000001m);

        FinancialArrangementBreakEvenSolver.Solve(new(baseline, feeFree with { Drawdowns = new(200_000m, MidY2, [new(MidY1, 60_000m)]) },
                ArrangementBreakEvenTerm.FixedRate, 0m, ArrangementRateUnit.Percent))
            .Diagnostics.Should().ContainSingle(d => d.Code == "FundingMismatch");
    }

    [Fact]
    public void The_ladder_separates_contractual_cash_from_cash_that_depends_on_a_planned_draw()
    {
        var before = FinancialArrangementObligations.Ladder(new([DelayedDraw()], Start, Bucket: ArrangementLadderBucket.Year));

        before.IsComplete.Should().BeTrue();
        // Contractual: the 100,000 start advance and the 500 fee accrued before the first draw.
        before.CurrencyTotals.Single().ContractualNet.Should().Be(-99_500m);
        // −80,000 draws + 180,000 principal + 29,400 interest + 300 later fees.
        before.CurrencyTotals.Single().ProjectedNet.Should().Be(129_700m);
        before.Lines.Where(l => l.Component == ArrangementObligationComponent.Advance).Select(l => l.CashAmount).Should().Equal(-100_000m, -60_000m, -20_000m);
        before.Sources.Single().ExcludedContingencies.Should().ContainSingle(c => c.Contains("Undrawn commitment of 20000", StringComparison.Ordinal));

        var after = FinancialArrangementObligations.Ladder(new([DelayedDraw()], new DateOnly(2027, 6, 1), Bucket: ArrangementLadderBucket.Year));
        after.Lines.Should().OnlyContain(l => l.Certainty == ArrangementObligationCertainty.Contractual);
        after.Sources.Single().Diagnostics.Should().ContainSingle(d => d.Code == "PastDrawsAssumedFunded");
    }

    [Fact]
    public void A_later_rate_amendment_keeps_draws_and_earlier_cash_and_only_reprices_the_remaining_period()
    {
        var amended = FinancialArrangementAnalysis.PreviewAmendment(new(DelayedDraw(), new(Y2, "Synthetic repricing", NewRate: 8m)));

        amended.HistoryPreserved.Should().BeTrue();
        // 180,000 × 2% more in the last year.
        amended.Deltas.Select(d => (d.Date, d.Component, d.Delta)).Should().Equal((Y3, ArrangementCashFlowComponent.Interest, 3_600m));
    }

    [Fact]
    public void Evidence_reopens_the_draws_and_undrawn_fee_from_the_file_alone()
    {
        var request = new FinancialArrangementPreviewRequest(DelayedDraw());

        var replay = FinancialArrangementEvidence.Replay(FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request)));

        replay.Verified.Should().BeTrue();
        replay.Replay!.Definition.Drawdowns.Should().BeEquivalentTo(request.Definition.Drawdowns);
        replay.Replay.Totals!.TotalPayments.Should().Be(210_200m);
        replay.Replay.CashFlows.Where(l => l.FeeAccrual is not null).Select(l => l.FeeAccrual!.UndrawnCommitment)
            .Should().Equal(100_000m, 40_000m, 20_000m);
    }

    [Fact]
    public void Definitions_contracts_and_events_without_draws_serialize_without_any_new_member()
    {
        var preview = FinancialArrangementBuilder.Preview(new(DelayedDraw() with { Name = "Plain", Drawdowns = null, Fees = null }));

        JsonSerializer.Serialize(preview.Definition, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition)
            .Should().NotContainEquivalentOf("draw");
        JsonSerializer.Serialize(preview.Contract!, ContractualCashFlowJsonContext.Default.ContractualCashFlowContract)
            .Should().NotContainEquivalentOf("draws");
        JsonSerializer.Serialize(preview.EngineResult!.Events[0]).Should().NotContain("AdvancedPrincipal");
        JsonSerializer.Serialize(preview.Totals).Should().NotContain("Drawdowns");
    }

    [Fact]
    public void The_engine_refuses_draws_it_cannot_combine()
    {
        var stream = new ContractualCashFlowStream("main", 100m, 12, DayCountConvention.Thirty360, .06m, Draws: [new(MidY1, 50m)]);
        void Calculate(ContractualCashFlowStream s, IReadOnlyList<ContractualExerciseEntry>? exercises = null)
            => ContractualCashFlowEngine.Calculate(new(Start, Y2, "USD", [s], exercises), new(Start, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        FluentActions.Invoking(() => Calculate(stream)).Should().NotThrow();
        FluentActions.Invoking(() => Calculate(stream with { Amortization = CashFlowAmortization.LevelPayment })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Calculate(stream with { ExchangesPrincipal = false })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Calculate(stream with { Draws = [new(Y2, 50m)] })).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Calculate(stream, [new(CashFlowExerciseSide.Call, Y1, null, CashFlowExerciseStyle.Bermudan, 100m, "main")])).Should().Throw<ArgumentException>();
        // The loan is repaid in full on the draw date's eve, so the draw would revive it.
        FluentActions.Invoking(() => Calculate(stream with { Amortization = CashFlowAmortization.ExplicitPrincipal, PrincipalSchedule = [new(new DateOnly(2026, 6, 30), 100m)] }))
            .Should().Throw<ArgumentException>();
    }
}
