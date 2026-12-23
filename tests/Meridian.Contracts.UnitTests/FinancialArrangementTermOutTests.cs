using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Loans that draw, stop drawing and then amortize: equal principal after a draw period, dated
/// commitment reductions, interest-only floating loans and a short first period. Every expected amount
/// is worked by hand from the stated terms, never by calling the code under test.
/// </summary>
/// <remarks>
/// The fixed fixture commits USD 1,000,000 for three years at 6%, annual 30/360, with a 1% commitment
/// fee. It draws 400,000 on 2026-01-01 and 300,000 on 2026-07-01, and terminates on 2027-07-01. One
/// interest-only period then leaves two equal repayments of 700,000 / 2 = 350,000.
/// Interest: 400,000 × 6% × ½ + 700,000 × 6% × ½ = 33,000; 700,000 × 6% = 42,000; 350,000 × 6% = 21,000.
/// Fee: 600,000 × 1% × ½ + 300,000 × 1% × ½ = 4,500; 300,000 × 1% × ½ = 1,500.
/// </remarks>
public sealed class FinancialArrangementTermOutTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly SecondDraw = new(2026, 7, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Termination = new(2027, 7, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly Guid CurveId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0201");
    private static readonly Guid CurveVersionId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0202");

    private static ArrangementRepaymentTerms InterestOnly(int periods) => new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, periods);

    private static FinancialArrangementDefinition Construction(params ArrangementCommitmentReduction[] reductions) => new(
        FinancialArrangementTemplates.FixedRateDelayedDrawLoan, "Synthetic construction loan", "USD", Start, Y3, 1_000_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, InterestOnly(1), FixedRate: 6m,
        Fees: [new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment, 1m)])
    {
        DelayedDraw = new(Termination, [new(Start, 400_000m), new(SecondDraw, 300_000m)])
        { Reductions = reductions.Length > 0 ? reductions : null }
    };

    private static ArrangementCommitmentReduction Cancel(DateOnly date, decimal amount) => new(date, amount, "Borrower cancellation notice");

    private static (DateOnly, decimal)[] Lines(FinancialArrangementPreview preview, ArrangementCashFlowComponent component)
        => preview.CashFlows.Where(l => l.Component == component).Select(l => (l.Date, l.Amount)).ToArray();

    [Fact]
    public void Equal_repayments_after_the_draw_period_divide_what_was_drawn_not_what_was_committed()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Construction()));

        preview.IsCalculated.Should().BeTrue();
        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((Y2, 350_000m), (Y3, 350_000m));
        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal((Y1, 33_000m), (Y2, 42_000m), (Y3, 21_000m));
        Lines(preview, ArrangementCashFlowComponent.Fee).Should().Equal((Y1, 4_500m), (Y2, 1_500m));
        preview.Totals!.TotalPayments.Should().Be(700_000m + 96_000m + 6_000m);
        preview.Totals.Drawdowns.Should().Be(700_000m);
        preview.Totals.FinalBalance.Should().Be(0m);
        preview.Assumptions.Should().Contain(a => a.Contains("divide the total drawn", StringComparison.Ordinal));
    }

    [Fact]
    public void The_final_repayment_absorbs_cent_rounding_so_every_unit_drawn_is_repaid()
    {
        // 700,000 over three repayments: 233,333.33 twice, then 233,333.34.
        var preview = FinancialArrangementBuilder.Preview(new(Construction() with { MaturityDate = new(2030, 1, 1) }));

        Lines(preview, ArrangementCashFlowComponent.Principal).Select(l => l.Item2).Should().Equal(233_333.33m, 233_333.33m, 233_333.34m);
        preview.Totals!.FinalBalance.Should().Be(0m);
    }

    [Fact]
    public void Repayment_cannot_start_until_the_drawn_total_is_settled_and_the_refusal_says_how_long_to_wait()
    {
        // Terminating on the first repayment date leaves the order of a same-day draw and repayment unstated.
        var terms = Construction();
        var sameDay = terms with { DelayedDraw = terms.DelayedDraw! with { CommitmentTerminationDate = Y2 } };

        var refused = FinancialArrangementBuilder.Preview(new(sameDay));
        refused.IsCalculated.Should().BeFalse();
        refused.CashFlows.Should().BeEmpty();
        refused.Diagnostics.Should().ContainSingle(d => d.Code == "AmortizationStartsBeforeCommitmentEnds")
            .Which.Message.Should().Contain("at least 2 interest-only periods");
        FinancialArrangementBuilder.Preview(new(sameDay with { Repayment = InterestOnly(2) })).IsCalculated.Should().BeTrue();

        var toMaturity = terms with { DelayedDraw = terms.DelayedDraw! with { CommitmentTerminationDate = Y3 } };
        FinancialArrangementBuilder.Preview(new(toMaturity)).Diagnostics.Should()
            .Contain(d => d.Code == "AmortizationStartsBeforeCommitmentEnds" && d.Message.Contains("bullet or explicit", StringComparison.Ordinal));
    }

    [Fact]
    public void A_reduction_lowers_the_fee_base_from_its_own_date_and_moves_no_cash()
    {
        // Cancel 200,000 on 2026-10-01. Year one: 600,000 × 1% × ½ + 300,000 × 1% × ¼ + 100,000 × 1% × ¼ = 4,000.
        // Year two: 100,000 × 1% × ½ = 500. Interest, draws and repayments do not change.
        var preview = FinancialArrangementBuilder.Preview(new(Construction(Cancel(new(2026, 10, 1), 200_000m))));

        Lines(preview, ArrangementCashFlowComponent.Fee).Should().Equal((Y1, 4_000m), (Y2, 500m));
        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal((Y1, 33_000m), (Y2, 42_000m), (Y3, 21_000m));
        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((Y2, 350_000m), (Y3, 350_000m));
        preview.CashFlows.Should().NotContain(l => l.Date == new DateOnly(2026, 10, 1));
        var commitment = preview.Commitment!;
        commitment.Reconciles.Should().BeTrue();
        (commitment.TotalDrawn, commitment.TotalCancelled, commitment.ExpiredUndrawn).Should().Be((700_000m, 200_000m, 100_000m));
        commitment.Periods.Select(p => (p.OpeningUndrawn, p.Drawn, p.Cancelled, p.Expired, p.ClosingUndrawn)).Should().Equal(
            (1_000_000m, 700_000m, 200_000m, 0m, 100_000m), (100_000m, 0m, 0m, 100_000m, 0m), (0m, 0m, 0m, 0m, 0m));
    }

    [Fact]
    public void A_draw_and_a_reduction_on_one_date_both_lower_the_undrawn_amount()
    {
        // From 2026-07-01 only 100,000 stays undrawn: 600,000 × 1% × ½ + 100,000 × 1% × ½ = 3,500, then 500.
        var preview = FinancialArrangementBuilder.Preview(new(Construction(Cancel(SecondDraw, 200_000m))));

        Lines(preview, ArrangementCashFlowComponent.Fee).Should().Equal((Y1, 3_500m), (Y2, 500m));
    }

    [Fact]
    public void A_percent_of_commitment_fee_stays_on_the_original_commitment()
    {
        var terms = Construction(Cancel(SecondDraw, 300_000m)) with
        { Fees = [new("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfCommitment, 1m), new("exit", ArrangementFeeKind.Exit, ArrangementFeeBasis.PercentOfCommitment, 1m)] };

        Lines(FinancialArrangementBuilder.Preview(new(terms)), ArrangementCashFlowComponent.Fee).Should().Equal((Start, 10_000m), (Y3, 10_000m));
    }

    public static TheoryData<string, ArrangementCommitmentReduction[]> RefusedReductions() => new()
    {
        { "CommitmentReductionsEmpty", [] },
        { "CommitmentReductionInvalid", [Cancel(SecondDraw, 0m)] },
        { "CommitmentReductionReasonRequired", [new(SecondDraw, 1m, " ")] },
        { "CommitmentReductionOutsideCommitmentPeriod", [Cancel(Start, 1m)] },
        { "CommitmentReductionOutsideCommitmentPeriod", [Cancel(Termination, 1m)] },
        { "CommitmentReductionDuplicate", [Cancel(SecondDraw, 1m), Cancel(SecondDraw, 2m)] },
        // Cancelling before the second draw would leave too little for it, so the total is what counts.
        { "CommitmentReductionsExceedUndrawn", [Cancel(new(2026, 4, 1), 300_000.01m)] },
        { "CommitmentReductionsExceedUndrawn", [Cancel(SecondDraw, decimal.MaxValue), Cancel(Y1, decimal.MaxValue)] }
    };

    [Theory]
    [MemberData(nameof(RefusedReductions))]
    public void Incoherent_reductions_are_refused_without_cash_flows(string code, ArrangementCommitmentReduction[] reductions)
    {
        var terms = Construction();
        var preview = FinancialArrangementBuilder.Preview(new(terms with { DelayedDraw = terms.DelayedDraw! with { Reductions = reductions } }));

        preview.Diagnostics.Should().Contain(d => d.Code == code && d.Severity == ArrangementDiagnosticSeverity.Error);
        preview.IsCalculated.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty();
        preview.Commitment.Should().BeNull();
    }

    [Fact]
    public void A_reduction_that_splits_a_30_360_period_unevenly_says_interest_is_not_split_there()
    {
        // 30/360 counts 240 days from 1 January to 31 August and 121 from it to 1 January: 361 in total, not 360.
        var warning = FinancialArrangementBuilder.Preview(new(Construction(Cancel(new(2026, 8, 31), 1m)))).Diagnostics
            .Should().ContainSingle(d => d.Code == "SplitAccrualNotAdditive").Subject;

        warning.Severity.Should().Be(ArrangementDiagnosticSeverity.Warning);
        warning.Message.Should().Contain("interest splits only where the outstanding balance or rate changes");
    }

    [Fact]
    public void Comparing_a_cancellation_isolates_the_commitment_fee_it_saves()
    {
        // Cancelling the unused 300,000 on 2027-01-01 saves only year two's 1,500.
        var comparison = FinancialArrangementAnalysis.Compare(new([Construction(), Construction(Cancel(Y1, 300_000m)) with { Name = "Cancel early" }]));

        comparison.Rows[1].FeesDelta.Should().Be(-1_500m);
        comparison.Rows[1].TotalPaymentsDelta.Should().Be(-1_500m);
        comparison.Rows[1].InterestDelta.Should().Be(0m);
        comparison.Diagnostics.Should().NotContain(d => d.Code == "AdvanceScheduleDiffers");
    }

    [Fact]
    public void The_ladder_treats_repayments_as_draw_dependent_until_nothing_more_can_be_drawn()
    {
        var pending = FinancialArrangementObligations.Ladder(new([Construction(Cancel(new(2026, 10, 1), 200_000m))], SecondDraw));
        pending.IsComplete.Should().BeTrue();
        pending.Lines.Where(l => l.Component == ArrangementObligationComponent.Principal).Should().HaveCount(2)
            .And.OnlyContain(l => l.Certainty == ArrangementObligationCertainty.ProjectedFromAssumedDraws);
        pending.Sources[0].ExcludedContingencies.Should().ContainSingle(c => c.Contains("Undrawn commitment of 100000,", StringComparison.Ordinal));

        // Once the rest is cancelled the borrower can draw nothing more, although the commitment has not terminated.
        var closed = FinancialArrangementObligations.Ladder(new([Construction(Cancel(Y1, 300_000m))], Y1.AddDays(1)));
        closed.Lines.Should().OnlyContain(l => l.Certainty == ArrangementObligationCertainty.Contractual);
        closed.Sources[0].ExcludedContingencies.Should().BeEmpty();
        closed.CurrencyTotals.Single().ContractualNet.Should().Be(700_000m + 42_000m + 21_000m);
    }

    [Fact]
    public void A_floating_loan_can_be_interest_only_before_it_amortizes()
    {
        // 120,000 at a 4% flat curve + 2%, quarterly 30/360: 1.5% per quarter. Two interest-only quarters,
        // then 60,000 twice: interest 1,800, 1,800, 1,800, 900.
        var terms = new FinancialArrangementDefinition(FinancialArrangementTemplates.FloatingRateLoan, "Synthetic term loan", "USD", Start, Y1, 120_000m, 3,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, InterestOnly(2), Floating: new("SYNTH-SOFR", 2m));

        var preview = FinancialArrangementBuilder.Preview(Pinned(terms), curves: [Curve(0.04m)]);

        DateOnly[] dates = [new(2026, 4, 1), SecondDraw, new(2026, 10, 1), Y1];
        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal(dates.Zip([1_800m, 1_800m, 1_800m, 900m]));
        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((dates[2], 60_000m), (dates[3], 60_000m));

        FinancialArrangementBuilder.Preview(new(terms)).Diagnostics.Should().Contain(d => d.Code == "ForwardCurveMissing");
    }

    [Fact]
    public void A_floating_draw_period_amortizes_the_same_way_and_rate_shifts_leave_principal_alone()
    {
        // 100,000 drawn on 2026-01-01 and on 2026-04-01, terminating 2026-06-30; interest-only for two quarters at 1.5%.
        // Interest: 1,500; 3,000; 3,000; 1,500. +100 bp adds a quarter percent of 100,000 + 200,000 + 200,000 + 100,000 = 1,500.
        var terms = new FinancialArrangementDefinition(FinancialArrangementTemplates.FloatingRateDelayedDrawLoan, "Synthetic floating construction", "USD",
            Start, Y1, 200_000m, 3, DayCountConvention.Thirty360, ArrangementRateUnit.Percent, InterestOnly(2), Floating: new("SYNTH-SOFR", 2m))
        { DelayedDraw = new(new(2026, 6, 30), [new(Start, 100_000m), new(new(2026, 4, 1), 100_000m)]) };

        var preview = FinancialArrangementBuilder.Preview(Pinned(terms), curves: [Curve(0.04m)]);
        Lines(preview, ArrangementCashFlowComponent.Interest).Select(l => l.Item2).Should().Equal(1_500m, 3_000m, 3_000m, 1_500m);
        Lines(preview, ArrangementCashFlowComponent.Principal).Select(l => l.Item2).Should().Equal(100_000m, 100_000m);

        var grid = FinancialArrangementRateShifts.Grid(new(terms, CurvePins: Pinned(terms).CurvePins), curves: [Curve(0.04m)]);
        grid.Scenarios.Single(s => s.ShiftBasisPoints == 100).TotalPaymentsDeltaVsBase.Should().Be(1_500m);
    }

    [Fact]
    public void A_short_first_period_accrues_only_its_own_days_and_counts_as_an_interest_only_period()
    {
        // 15 February to 1 April is 46 days under 30/360: 120,000 × 6% × 46/360 = 920. Then 1,800 for one full
        // quarter on 120,000 and 1,200, 600 as 40,000 is repaid from 2026-07-01.
        var terms = new FinancialArrangementDefinition(FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan, "Synthetic stub", "USD",
            new(2026, 2, 15), Y1, 120_000m, 3, DayCountConvention.Thirty360, ArrangementRateUnit.Percent, InterestOnly(1), FixedRate: 6m,
            Conventions: ScheduleConventionTerms.Empty with { FirstRegularDate = new(2026, 4, 1) });

        var preview = FinancialArrangementBuilder.Preview(new(terms));

        Lines(preview, ArrangementCashFlowComponent.Interest).Should().Equal(
            (new(2026, 4, 1), 920m), (SecondDraw, 1_800m), (new(2026, 10, 1), 1_200m), (Y1, 600m));
        Lines(preview, ArrangementCashFlowComponent.Principal).Should().Equal((SecondDraw, 40_000m), (new(2026, 10, 1), 40_000m), (Y1, 40_000m));

        var outside = terms with { Conventions = terms.Conventions! with { FirstRegularDate = terms.StartDate.AddDays(-1) } };
        FinancialArrangementBuilder.Preview(new(outside)).Diagnostics.Should().Contain(d => d.Code == "ScheduleRejected");
    }

    [Fact]
    public void Evidence_reproduces_a_reduction_and_refuses_a_changed_one()
    {
        var request = new FinancialArrangementPreviewRequest(Construction(Cancel(new(2026, 10, 1), 200_000m)));
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

        var replay = FinancialArrangementEvidence.Replay(package);
        replay.Verified.Should().BeTrue();
        replay.Replay!.Commitment!.TotalCancelled.Should().Be(200_000m);
        replay.Replay.Totals!.Fees.Should().Be(4_500m);
        FinancialArrangementEvidence.Replay(package.Replace("\"200000\"", "\"100000\"", StringComparison.Ordinal)).Verified.Should().BeFalse();
    }

    [Fact]
    public void Reductions_round_trip_and_leave_existing_delayed_draw_definitions_unchanged()
    {
        var context = FinancialArrangementJsonContext.Default.FinancialArrangementDefinition;
        var terms = Construction(Cancel(new(2026, 10, 1), 200_000m));
        var reopened = JsonSerializer.Deserialize(JsonSerializer.Serialize(terms, context), context)!;
        FinancialArrangementBuilder.Hash(reopened).Should().Be(FinancialArrangementBuilder.Hash(terms));

        var before = FinancialArrangementBuilder.Preview(new(Construction()));
        var json = JsonSerializer.Serialize(before, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().NotContain("reductions\":").And.NotContain("cancelled\":").And.NotContain("totalCancelled");
    }

    [Fact]
    public void Amortizing_an_uncommitted_loan_is_unchanged_by_the_shared_component()
    {
        // 90,000 at 6% annual 30/360 with one interest-only year: 5,400, 5,400, 2,700.
        var terms = new FinancialArrangementDefinition(FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan, "Synthetic", "USD", Start, Y3, 90_000m, 12,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, InterestOnly(1), FixedRate: 6m);

        var preview = FinancialArrangementBuilder.Preview(new(terms));

        Lines(preview, ArrangementCashFlowComponent.Interest).Select(l => l.Item2).Should().Equal(5_400m, 5_400m, 2_700m);
        Lines(preview, ArrangementCashFlowComponent.Principal).Select(l => l.Item2).Should().Equal(45_000m, 45_000m);
    }

    private static FinancialArrangementPreviewRequest Pinned(FinancialArrangementDefinition terms)
        => new(terms, CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);

    private static CashFlowCurveSnapshot Curve(decimal rate)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), rate)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(
            new(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded),
            new(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
    }
}
