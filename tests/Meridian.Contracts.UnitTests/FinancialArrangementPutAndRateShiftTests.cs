using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Holder put rights with hypothetical put scenarios, and the floating-rate shift grid with its
/// floor and cap attribution. Every expected amount is worked by hand from the stated terms, never by
/// calling the builder or engine. 30/360 annual periods make each fixed coupon exactly rate × principal;
/// the floater uses principal 360,000 under Actual/360 so each period's interest is 1,000 × days × rate.
/// </summary>
public sealed class FinancialArrangementPutAndRateShiftTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly DateOnly Q2 = new(2026, 4, 1);
    private static readonly DateOnly Q3 = new(2026, 7, 1);
    private static readonly Guid CurveId = Guid.Parse("6a7e2f10-3b9d-4e6a-8c21-5d4f0b7a9001");
    private static readonly Guid CurveVersionId = Guid.Parse("6a7e2f10-3b9d-4e6a-8c21-5d4f0b7a9002");

    /// <summary>USD 100,000, 6% annual 30/360, three-year bullet, holder put from year one at <paramref name="putPrice"/>% of par.</summary>
    private static FinancialArrangementDefinition Puttable(decimal putPrice = 100m, ArrangementPerspective perspective = ArrangementPerspective.Lender,
        IReadOnlyList<ArrangementFee>? fees = null) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic puttable", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
        Fees: fees, Perspective: perspective)
        { Puts = [new ArrangementPutProvision(Y1, putPrice)] };

    /// <summary>USD 360,000 quarterly Actual/360 floater over six months at reference + 1%; first reset observed at 4%.</summary>
    private static FinancialArrangementDefinition Floater(decimal? floor = null, decimal? cap = null,
        ArrangementPerspective perspective = ArrangementPerspective.Lender, params ArrangementRateFixing[] extra) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, Q3, 360_000m, 3,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 1m, floor, cap, ArrangementFloorCapBasis.AllInRate,
            [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed"), .. extra]),
        Perspective: perspective);

    private static decimal Sum(IEnumerable<ArrangementCashFlowLine> lines, ArrangementCashFlowComponent c) => lines.Where(l => l.Component == c).Sum(l => l.Amount);

    [Fact]
    public void H_put_right_is_retained_and_the_ordinary_projection_runs_to_maturity()
    {
        // Three 6,000 coupons and 100,000 at maturity: 118,000. The put is never assumed.
        var preview = FinancialArrangementBuilder.Preview(new(Puttable()));

        preview.IsCalculated.Should().BeTrue();
        preview.Totals!.TotalPayments.Should().Be(118_000m);
        preview.CashFlows.Should().ContainSingle(l => l.Component == ArrangementCashFlowComponent.Principal && l.Date == Y3 && l.Amount == 100_000m);
        preview.CashFlows.Should().NotContain(l => l.Component == ArrangementCashFlowComponent.RedemptionPremium);
        preview.Capabilities.Should().ContainSingle(c => c.Capability == "PutOptionality" && c.Level == ArrangementSupportLevel.Partial);
        preview.Assumptions.Should().Contain(a => a.Contains("2027-01-01 at 100% of par", StringComparison.Ordinal) && a.Contains("no put is assumed", StringComparison.Ordinal));
        preview.EngineResult!.ExerciseEligibility.Should().ContainSingle(e => e.Side == CashFlowExerciseSide.Put)
            .Which.Dates.Should().Equal(Y1, Y2, Y3);
    }

    [Fact]
    public void A_definition_without_puts_keeps_its_json_and_capabilities()
    {
        var plain = Puttable() with { Puts = null };

        JsonSerializer.Serialize(plain, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition).Should().NotContain("puts");
        FinancialArrangementBuilder.Preview(new(plain)).Capabilities.Should().NotContain(c => c.Capability == "PutOptionality");
        JsonSerializer.Serialize(Puttable(), FinancialArrangementJsonContext.Default.FinancialArrangementDefinition)
            .Should().Contain("\"puts\":[{\"firstPutDate\":\"2027-01-01\",\"cleanPricePercentOfPar\":100}]");
    }

    [Fact]
    public void Each_eligible_put_date_is_a_separate_hypothetical_redemption_beside_the_base_case()
    {
        var definition = Puttable();
        var before = FinancialArrangementBuilder.Hash(definition);

        var result = FinancialArrangementScenarios.PutScenarios(new(definition, DiscountRate: 0m, DiscountRateUnit: ArrangementRateUnit.Percent));

        result.Diagnostics.Should().NotContain(d => d.Severity == ArrangementDiagnosticSeverity.Error || d.Severity == ArrangementDiagnosticSeverity.Unsupported);
        result.IsOptionValue.Should().BeFalse();
        result.IsFairValue.Should().BeFalse();
        result.GrantsTransactionAuthority.Should().BeFalse();
        result.ToMaturity!.Totals.TotalPayments.Should().Be(118_000m);
        // Eligible coupon dates from 2027-01-01, excluding the final payment (a put there is maturity).
        result.Puts.Select(p => p.ExerciseDate).Should().Equal(Y1, Y2);
        result.Puts.Should().OnlyContain(p => p.IsHypothetical && !p.IsConfirmedRedemption && p.PutPricePercentOfPar == 100m);

        // Put at year one: 6,000 coupon + 100,000 principal at par = 106,000; 12,000 less than to maturity.
        var first = result.Puts[0];
        Sum(first.CashFlows, ArrangementCashFlowComponent.Interest).Should().Be(6_000m);
        Sum(first.CashFlows, ArrangementCashFlowComponent.Principal).Should().Be(100_000m);
        first.CashFlows.Should().ContainSingle(l => l.Component == ArrangementCashFlowComponent.Principal && l.RateBasis == "HypotheticalPutRedemption" && l.Date == Y1);
        first.Totals.RedemptionPremium.Should().Be(0m);
        first.Totals.TotalPayments.Should().Be(106_000m);
        first.TotalPaymentsDeltaVsMaturity.Should().Be(-12_000m);
        first.InterestDeltaVsMaturity.Should().Be(-12_000m);
        first.PresentValue.Should().Be(106_000m, "a zero discount rate leaves every payment undiscounted");
        // 100,000 lent on 2026-01-01, 106,000 received on 2027-01-01 (365 days, Act/365F = 1 year): 6%.
        first.EffectiveAnnualRate!.Value.Should().BeApproximately(0.06m, 0.000001m);

        // Put at year two: 12,000 + 100,000 = 112,000.
        result.Puts[1].Totals.TotalPayments.Should().Be(112_000m);
        FinancialArrangementBuilder.Hash(definition).Should().Be(before, "a scenario never edits the definition");
    }

    [Fact]
    public void A_put_below_par_is_a_negative_redemption_premium_kept_apart_from_principal()
    {
        // At 98% of par: 6,000 + 100,000 principal − 2,000 redemption discount = 104,000.
        var put = FinancialArrangementScenarios.PutScenarios(new(Puttable(98m), ExerciseDates: [Y1])).Puts.Should().ContainSingle().Subject;

        Sum(put.CashFlows, ArrangementCashFlowComponent.Principal).Should().Be(100_000m);
        put.CashFlows.Should().ContainSingle(l => l.Component == ArrangementCashFlowComponent.RedemptionPremium && l.Amount == -2_000m && l.RateBasis == "HypotheticalPutPremium");
        put.Totals.RedemptionPremium.Should().Be(-2_000m);
        put.Totals.TotalPayments.Should().Be(104_000m);
    }

    [Fact]
    public void Borrower_perspective_signs_put_cash_as_paid()
    {
        var put = FinancialArrangementScenarios.PutScenarios(new(Puttable(perspective: ArrangementPerspective.Borrower), ExerciseDates: [Y1])).Puts.Single();

        put.CashFlows.Should().OnlyContain(l => l.Amount < 0);
        put.Totals.TotalPayments.Should().Be(106_000m, "totals are net payments for the stated perspective");
    }

    [Fact]
    public void Calls_and_puts_on_one_bond_are_projected_on_their_own_sides()
    {
        // Callable from year one at 102, puttable from year two at 100.
        var definition = Puttable() with { Calls = [new ArrangementCallProvision(Y1, 102m)], Puts = [new ArrangementPutProvision(Y2, 100m)] };

        FinancialArrangementScenarios.CallScenarios(new(definition)).Calls.Select(c => c.ExerciseDate).Should().Equal(Y1, Y2);
        var puts = FinancialArrangementScenarios.PutScenarios(new(definition));
        puts.Puts.Select(p => p.ExerciseDate).Should().Equal(Y2);
        // Put at year two: 12,000 + 100,000, with no call premium.
        puts.Puts[0].Totals.TotalPayments.Should().Be(112_000m);
        puts.Puts[0].CashFlows.Should().NotContain(l => l.RateBasis.Contains("Call", StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_or_unsupported_puts_are_refused_with_explicit_diagnostics()
    {
        var amortizing = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateAmortizingLoan, "Synthetic loan", "USD",
            Start, Y3, 100_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.EqualPrincipal), FixedRate: 6m)
        { Puts = [new ArrangementPutProvision(Y1, 100m)] };
        FinancialArrangementBuilder.Validate(amortizing).Should().Contain(d => d.Code == "PutsNotSupportedByTemplate" && d.Severity == ArrangementDiagnosticSeverity.Unsupported);

        FinancialArrangementBuilder.Validate(Puttable() with { Puts = [new ArrangementPutProvision(Y3, 100m)] }).Should().Contain(d => d.Code == "PutOutsideTerm");
        FinancialArrangementBuilder.Validate(Puttable(0m)).Should().Contain(d => d.Code == "PutPriceInvalid");
        FinancialArrangementBuilder.Validate(Puttable() with { Puts = [new(Y1, 100m), new(Y1, 101m)] }).Should().Contain(d => d.Code == "PutDuplicate");

        FinancialArrangementScenarios.PutScenarios(new(Puttable() with { Puts = null })).Diagnostics.Should().Contain(d => d.Code == "PutProvisionRequired");
        var periodicFee = FinancialArrangementScenarios.PutScenarios(new(Puttable(fees: [new("servicing", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 100m)])));
        periodicFee.Diagnostics.Should().Contain(d => d.Code == "PutScenarioFeeTreatmentUndetermined");
        periodicFee.Puts.Should().BeEmpty();
        var ineligible = FinancialArrangementScenarios.PutScenarios(new(Puttable(), ExerciseDates: [new DateOnly(2027, 6, 1)]));
        ineligible.Diagnostics.Should().Contain(d => d.Code == "ExerciseDateNotEligible" && d.Message.Contains("eligible put date", StringComparison.Ordinal));
        ineligible.Puts.Should().BeEmpty();
    }

    [Fact]
    public void The_obligation_ladder_lists_an_unexercised_put_as_a_contingency()
    {
        var ladder = FinancialArrangementObligations.Ladder(new([Puttable()], Start));

        ladder.Sources.Should().ContainSingle().Which.ExcludedContingencies.Should()
            .ContainSingle(c => c.Contains("Holder put from 2027-01-01 at 100% of par: retained, not exercised", StringComparison.Ordinal));
    }

    [Fact]
    public void M_a_puttable_definition_round_trips_through_portable_evidence_with_its_put_intact()
    {
        var request = new FinancialArrangementPreviewRequest(Puttable(98m));
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue();
        replay.Replay!.Definition.Puts.Should().ContainSingle(p => p.FirstPutDate == Y1 && p.CleanPricePercentOfPar == 98m);
        replay.Replay.Totals!.TotalPayments.Should().Be(118_000m, "the retained put is never assumed on replay");
    }

    [Fact]
    public void Shift_grid_moves_projected_resets_only_and_reports_every_engine_shift()
    {
        // P1 (01-01→04-01, 90 days) is observed at 4% + 1% = 5%: 360,000 × 5% × 90/360 = 4,500 in every shift.
        // P2 (04-01→07-01, 91 days) is projected at curve 4% + shift + 1%: 1,000 × 91 × rate.
        var grid = FinancialArrangementRateShifts.Grid(new(Floater(), CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]), curves: [Curve()]);

        grid.Diagnostics.Should().NotContain(d => d.Severity == ArrangementDiagnosticSeverity.Error || d.Severity == ArrangementDiagnosticSeverity.Unsupported);
        grid.IsRiskMeasure.Should().BeFalse();
        grid.IsFairValue.Should().BeFalse();
        grid.CurveProjectedPeriods.Should().Be(1);
        grid.ObservedFixingPeriods.Should().Be(1);
        grid.Scenarios.Select(s => s.ShiftBasisPoints).Should().Equal(-300, -200, -100, 0, 100, 200, 300);
        grid.Scenarios.Should().OnlyContain(s => s.Calculated);
        // P2 at 2%..8%: 1,820 / 2,730 / 3,640 / 4,550 / 5,460 / 6,370 / 7,280.
        grid.Scenarios.Select(s => s.Periods.Single(p => p.PaymentDate == Q3).Interest)
            .Should().Equal(1_820m, 2_730m, 3_640m, 4_550m, 5_460m, 6_370m, 7_280m);
        grid.Scenarios.Should().OnlyContain(s => s.Periods.Single(p => p.PaymentDate == Q2).Interest == 4_500m);
        grid.Scenarios.Select(s => s.InterestDeltaVsBase).Should().Equal(-2_730m, -1_820m, -910m, 0m, 910m, 1_820m, 2_730m);
        grid.Scenarios.Single(s => s.ShiftBasisPoints == 100).Totals!.TotalPayments.Should().Be(4_500m + 5_460m + 360_000m);
        grid.Scenarios.Should().OnlyContain(s => s.BoundEffect == 0m && s.FloorBindingPeriods == 0 && s.CapBindingPeriods == 0);
    }

    [Fact]
    public void E_floor_and_cap_effects_are_separated_period_by_period_under_each_shift()
    {
        // All-in floor 4% and cap 7%. Unbounded P2 rates 2%..8%; bounded 4,4,4,5,6,7,7.
        var grid = FinancialArrangementRateShifts.Grid(new(Floater(4m, 7m), CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]), curves: [Curve()]);

        var p2 = grid.Scenarios.Select(s => s.Periods.Single(p => p.PaymentDate == Q3)).ToArray();
        p2.Select(p => p.Interest).Should().Equal(3_640m, 3_640m, 3_640m, 4_550m, 5_460m, 6_370m, 6_370m);
        p2.Select(p => p.UnboundedInterest).Should().Equal(1_820m, 2_730m, 3_640m, 4_550m, 5_460m, 6_370m, 7_280m);
        // −300: floor adds 3,640 − 1,820 = 1,820; −200: 910; −100 sits exactly on the floor (no effect); +300: cap removes 910.
        p2.Select(p => p.BoundEffect).Should().Equal(1_820m, 910m, 0m, 0m, 0m, 0m, -910m);
        p2.Select(p => p.Bound).Should().Equal(ArrangementRateBound.Floor, ArrangementRateBound.Floor, ArrangementRateBound.None,
            ArrangementRateBound.None, ArrangementRateBound.None, ArrangementRateBound.None, ArrangementRateBound.Cap);
        grid.Scenarios.Select(s => s.FloorBindingPeriods).Should().Equal(1, 1, 0, 0, 0, 0, 0);
        grid.Scenarios.Select(s => s.CapBindingPeriods).Should().Equal(0, 0, 0, 0, 0, 0, 1);
        grid.Scenarios.Select(s => s.InterestDeltaVsBase).Should().Equal(-910m, -910m, -910m, 0m, 910m, 1_820m, 1_820m);
        // The observed 5% period sits inside both bounds in every shift.
        grid.Scenarios.Should().OnlyContain(s => s.Periods.Single(p => p.PaymentDate == Q2).Bound == ArrangementRateBound.None);
    }

    [Fact]
    public void Borrower_grid_reports_positive_payments_like_the_lender()
    {
        var pins = new[] { new CashFlowCurvePin("SYNTH-SOFR", CurveId, CurveVersionId) };
        var lender = FinancialArrangementRateShifts.Grid(new(Floater(4m, 7m), CurvePins: pins), curves: [Curve()]);
        var borrower = FinancialArrangementRateShifts.Grid(new(Floater(4m, 7m, ArrangementPerspective.Borrower), CurvePins: pins), curves: [Curve()]);

        borrower.Scenarios.Select(s => s.Periods.Sum(p => p.Interest)).Should().Equal(lender.Scenarios.Select(s => s.Periods.Sum(p => p.Interest)));
        borrower.Scenarios.Select(s => s.BoundEffect).Should().Equal(lender.Scenarios.Select(s => s.BoundEffect));
    }

    [Fact]
    public void D_a_missing_curve_refuses_the_grid_instead_of_substituting_zero()
    {
        var grid = FinancialArrangementRateShifts.Grid(new(Floater()));

        grid.Scenarios.Should().BeEmpty();
        grid.Diagnostics.Should().Contain(d => d.Code == "ForwardCurveMissing");
        grid.Diagnostics.Should().Contain(d => d.Code == "BaseCaseNotCalculated");
    }

    [Fact]
    public void Fully_observed_periods_do_not_move_and_fixed_arrangements_are_not_shifted()
    {
        // As of 2026-04-01 with both resets observed (4% each): nothing is projected, so no shift changes interest.
        var observed = FinancialArrangementRateShifts.Grid(new(Floater(extra: new ArrangementRateFixing(Q2, 4m, "synthetic-fixing-feed")), Q2));

        observed.CurveProjectedPeriods.Should().Be(0);
        observed.Diagnostics.Should().Contain(d => d.Code == "NoProjectedResets");
        observed.Scenarios.Should().OnlyContain(s => s.Calculated && s.InterestDeltaVsBase == 0m);

        var fixedRate = FinancialArrangementRateShifts.Grid(new(Puttable()));
        fixedRate.Scenarios.Should().BeEmpty();
        fixedRate.Diagnostics.Should().ContainSingle(d => d.Code == "RateShiftsNotApplicable");
    }

    [Fact]
    public void A_zero_percent_floor_that_pins_the_rate_at_zero_is_counted_in_the_bound_effect()
    {
        // Curve 1%: under Down300 P2 is 1% − 3% + 1% = −1% all-in. The 0% floor pins it at exactly 0%, so the bounded
        // run has no P2 interest line while the unbounded run pays −1%: 1,000 × 91 × −1 = −910. The floor adds 910.
        var grid = FinancialArrangementRateShifts.Grid(new(Floater(0m), CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]), curves: [Curve(.01m)]);

        var down300 = grid.Scenarios.Single(s => s.Scenario == StructuredCashFlowScenario.Down300);
        down300.Calculated.Should().BeTrue();
        down300.Diagnostics.Should().NotContain(d => d.Code == "RateShiftPeriodsMisaligned");
        var p2 = down300.Periods.Single(p => p.PaymentDate == Q3);
        p2.Interest.Should().Be(0m);
        p2.UnboundedInterest.Should().Be(-910m);
        p2.BoundEffect.Should().Be(910m);
        p2.Bound.Should().Be(ArrangementRateBound.Floor);
        down300.BoundEffect.Should().Be(910m);
        down300.FloorBindingPeriods.Should().Be(1);
        down300.CapBindingPeriods.Should().Be(0);
    }

    [Fact]
    public void An_unbounded_rate_of_exactly_zero_under_a_floor_is_calculated_not_misaligned()
    {
        // Curve 2%: under Down300 P2 is 2% − 3% + 1% = 0% all-in, so the unbounded run has no P2 interest line.
        // The 1% floor pays 1,000 × 91 × 1 = 910, all of it the floor's effect.
        var grid = FinancialArrangementRateShifts.Grid(new(Floater(1m), CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]), curves: [Curve(.02m)]);

        var down300 = grid.Scenarios.Single(s => s.Scenario == StructuredCashFlowScenario.Down300);
        down300.Calculated.Should().BeTrue();
        down300.Diagnostics.Should().NotContain(d => d.Code == "RateShiftPeriodsMisaligned");
        var p2 = down300.Periods.Single(p => p.PaymentDate == Q3);
        p2.Interest.Should().Be(910m);
        p2.UnboundedInterest.Should().Be(0m);
        p2.BoundEffect.Should().Be(910m);
        p2.Bound.Should().Be(ArrangementRateBound.Floor);
        down300.BoundEffect.Should().Be(910m);
        down300.FloorBindingPeriods.Should().Be(1);
    }

    private static CashFlowCurveSnapshot Curve(decimal rate = .04m)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), rate)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var definition = new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR",
            null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded);
        var version = new SecurityCurveVersionDto(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points));
        return new(definition, version);
    }
}
