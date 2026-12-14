using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Hypothetical call scenarios and floating-rate observation requirements. Every expected amount is
/// worked by hand from the stated terms in the test, never by calling the builder or engine. 30/360
/// annual periods make each coupon exactly rate × principal.
/// </summary>
public sealed class FinancialArrangementScenarioTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly DateOnly Q2 = new(2026, 4, 1);
    private static readonly Guid CurveId = Guid.Parse("4d1c5f0e-7a35-4c1b-9b0e-2f1f61b8c001");
    private static readonly Guid CurveVersionId = Guid.Parse("4d1c5f0e-7a35-4c1b-9b0e-2f1f61b8c002");

    /// <summary>USD 100,000, 6% annual 30/360, three years, callable from year one at 102% of par.</summary>
    private static FinancialArrangementDefinition Callable(ArrangementPerspective perspective = ArrangementPerspective.Lender,
        IReadOnlyList<ArrangementFee>? fees = null) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic callable", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
        Fees: fees, Calls: [new ArrangementCallProvision(Y1, 102m)], Perspective: perspective);

    /// <summary>USD 100,000 quarterly Act/360 floater over six months at reference + 1%.</summary>
    private static FinancialArrangementDefinition Floater(params ArrangementRateFixing[] fixings) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, new DateOnly(2026, 7, 1), 100_000m, 3,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 1m, Fixings: fixings.Length == 0 ? null : fixings));

    private static decimal Sum(ArrangementCallScenario s, ArrangementCashFlowComponent c) => s.CashFlows.Where(l => l.Component == c).Sum(l => l.Amount);

    [Fact]
    public void H_call_provision_is_retained_and_the_ordinary_projection_runs_to_maturity()
    {
        // Three 6,000 coupons and 100,000 at maturity: 118,000. No premium, no early redemption.
        var preview = FinancialArrangementBuilder.Preview(new(Callable()));

        preview.IsCalculated.Should().BeTrue();
        preview.Definition.Calls.Should().ContainSingle(c => c.FirstCallDate == Y1 && c.CleanPricePercentOfPar == 102m);
        preview.CashFlows.Should().NotContain(l => l.Component == ArrangementCashFlowComponent.RedemptionPremium);
        preview.CashFlows.Should().ContainSingle(l => l.Component == ArrangementCashFlowComponent.Principal && l.Date == Y3 && l.Amount == 100_000m);
        preview.Totals!.TotalPayments.Should().Be(118_000m);
        preview.Totals.RedemptionPremium.Should().Be(0m);
        preview.Capabilities.Should().ContainSingle(c => c.Capability == "CallOptionality" && c.Level == ArrangementSupportLevel.Partial);
        // A zero premium is omitted, so existing totals JSON and digests are unchanged.
        JsonSerializer.Serialize(preview.Totals, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Should().NotContain("redemptionPremium");
    }

    [Fact]
    public void Each_eligible_call_date_is_a_separate_hypothetical_redemption_beside_the_base_case()
    {
        var result = FinancialArrangementScenarios.CallScenarios(new(Callable(), DiscountRate: 0m, DiscountRateUnit: ArrangementRateUnit.Percent));

        result.Diagnostics.Should().NotContain(d => d.Severity == ArrangementDiagnosticSeverity.Error || d.Severity == ArrangementDiagnosticSeverity.Unsupported);
        result.IsOptionValue.Should().BeFalse();
        result.IsFairValue.Should().BeFalse();
        result.GrantsTransactionAuthority.Should().BeFalse();

        // Base: 18,000 interest + 100,000 principal = 118,000.
        result.ToMaturity!.Totals.TotalPayments.Should().Be(118_000m);
        result.ToMaturity.ExerciseDate.Should().BeNull();

        // Eligible Bermudan coupon dates from 2027-01-01, excluding the final payment (a call there is maturity).
        result.Calls.Select(c => c.ExerciseDate).Should().Equal(Y1, Y2);
        result.Calls.Should().OnlyContain(c => c.IsHypothetical && !c.IsConfirmedRedemption && c.CallPricePercentOfPar == 102m);

        // Called at year one: 6,000 coupon + 100,000 principal + 2% × 100,000 = 2,000 premium = 108,000.
        var first = result.Calls[0];
        Sum(first, ArrangementCashFlowComponent.Interest).Should().Be(6_000m);
        Sum(first, ArrangementCashFlowComponent.Principal).Should().Be(100_000m);
        Sum(first, ArrangementCashFlowComponent.RedemptionPremium).Should().Be(2_000m);
        first.CashFlows.Should().OnlyContain(l => l.Date <= Y1, "no cash follows a whole redemption");
        first.CashFlows.Single(l => l.Component == ArrangementCashFlowComponent.Principal).RateBasis.Should().Be("HypotheticalCallRedemption");
        first.Totals.RedemptionPremium.Should().Be(2_000m);
        first.Totals.TotalPayments.Should().Be(108_000m);
        first.Totals.FinalBalance.Should().Be(0m);
        first.InterestDeltaVsMaturity.Should().Be(-12_000m);
        first.TotalPaymentsDeltaVsMaturity.Should().Be(-10_000m);
        first.PresentValue.Should().Be(108_000m, "a zero analytical discount rate leaves every payment undiscounted");
        // 108,000 one year (365 days) after a 100,000 advance: exactly 8%.
        first.EffectiveAnnualRate.Should().Be(0.08m);

        // Called at year two: 12,000 interest + 100,000 + 2,000 = 114,000.
        var second = result.Calls[1];
        second.Totals.Interest.Should().Be(12_000m);
        second.Totals.TotalPayments.Should().Be(114_000m);
        second.InterestDeltaVsMaturity.Should().Be(-6_000m);
        second.TotalPaymentsDeltaVsMaturity.Should().Be(-4_000m);
        // 100,000 = 6,000/x + 108,000/x² over 365 and 730 days → x = (6,000 + √(6,000² + 4·100,000·108,000)) / 200,000.
        second.EffectiveAnnualRate!.Value.Should().BeApproximately(0.0696634070698m, 0.00000001m, "the reported rate is rounded to eight decimal places");

        // To maturity spans 1,096 days (2028 is a leap year), so its Act/365F rate is just under the 6% coupon
        // and is the lowest of the three: an above-par call only raises the holder's return.
        result.ToMaturity.EffectiveAnnualRate!.Value.Should().BeInRange(0.0595m, 0.06m);
        result.LowestEffectiveRateScenarioId.Should().Be("to-maturity");
    }

    [Fact]
    public void A_borrower_scenario_pays_the_premium_and_reports_its_cost()
    {
        var result = FinancialArrangementScenarios.CallScenarios(new(Callable(ArrangementPerspective.Borrower), ExerciseDates: [Y1]));

        var call = result.Calls.Should().ContainSingle().Subject;
        call.CashFlows.Should().OnlyContain(l => l.Amount < 0, "borrower payments are negative");
        Sum(call, ArrangementCashFlowComponent.RedemptionPremium).Should().Be(-2_000m);
        call.Totals.TotalPayments.Should().Be(108_000m, "totals use the borrower's payment convention");
        call.EffectiveAnnualRate.Should().Be(0.08m);
    }

    [Fact]
    public void An_upfront_fee_stays_at_inception_in_every_scenario()
    {
        // 1% of 100,000 at the start date; the call at year one adds 6,000 + 100,000 + 2,000.
        var result = FinancialArrangementScenarios.CallScenarios(new(
            Callable(fees: [new("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)]), ExerciseDates: [Y1]));

        var call = result.Calls.Should().ContainSingle().Subject;
        call.CashFlows.Should().ContainSingle(l => l.Component == ArrangementCashFlowComponent.Fee && l.Date == Start && l.Amount == 1_000m);
        call.Totals.TotalPayments.Should().Be(109_000m);
        // Lender advances 100,000 and receives 1,000 at once: net 99,000 against 108,000 a year later.
        call.EffectiveAnnualRate!.Value.Should().BeApproximately(108_000m / 99_000m - 1m, 0.0000001m);
    }

    [Theory]
    [InlineData(ArrangementFeeKind.PeriodicFixed)]
    [InlineData(ArrangementFeeKind.Exit)]
    public void Fees_without_a_stated_early_redemption_treatment_are_refused(ArrangementFeeKind kind)
    {
        var result = FinancialArrangementScenarios.CallScenarios(new(
            Callable(fees: [new("servicing", kind, ArrangementFeeBasis.FixedAmount, 100m)])));

        result.Diagnostics.Should().ContainSingle(d => d.Code == "CallScenarioFeeTreatmentUndetermined" && d.Severity == ArrangementDiagnosticSeverity.Unsupported);
        result.ToMaturity.Should().BeNull();
        result.Calls.Should().BeEmpty();
    }

    [Fact]
    public void Call_scenarios_refuse_missing_provisions_ineligible_dates_and_unit_less_discount_rates()
    {
        var noCall = Callable() with { Calls = null };
        FinancialArrangementScenarios.CallScenarios(new(noCall)).Diagnostics.Should().Contain(d => d.Code == "CallProvisionRequired");

        var ineligible = FinancialArrangementScenarios.CallScenarios(new(Callable(), ExerciseDates: [new DateOnly(2027, 6, 1)]));
        ineligible.Diagnostics.Should().Contain(d => d.Code == "ExerciseDateNotEligible");
        ineligible.Calls.Should().BeEmpty();

        FinancialArrangementScenarios.CallScenarios(new(Callable(), ExerciseDates: [Y3])).Diagnostics
            .Should().Contain(d => d.Code == "ExerciseDateNotEligible", "a call on the final payment date is the maturity case");

        FinancialArrangementScenarios.CallScenarios(new(Callable(), DiscountRate: 5m)).Diagnostics
            .Should().Contain(d => d.Code == "RateUnitRequired");
    }

    [Fact]
    public void A_later_as_of_date_shows_only_remaining_calls_and_no_full_life_rate()
    {
        var result = FinancialArrangementScenarios.CallScenarios(new(Callable(), AsOfDate: new DateOnly(2027, 6, 1)));

        result.Calls.Select(c => c.ExerciseDate).Should().Equal(Y2);
        // Remaining cash from mid-2027: 6,000 at Y2 + 100,000 + 2,000.
        result.Calls[0].Totals.TotalPayments.Should().Be(108_000m);
        result.Calls[0].EffectiveAnnualRate.Should().BeNull();
        result.LowestEffectiveRateScenarioId.Should().BeNull();
    }

    [Fact]
    public void Scenario_calculation_leaves_the_definition_unchanged_and_creates_no_authority()
    {
        var definition = Callable();
        var before = FinancialArrangementBuilder.Hash(definition);

        var result = FinancialArrangementScenarios.CallScenarios(new(definition));

        FinancialArrangementBuilder.Hash(definition).Should().Be(before);
        result.DefinitionHash.Should().Be(before);
        definition.Calls.Should().ContainSingle();
        FinancialArrangementBuilder.Preview(new(definition)).Totals!.TotalPayments.Should().Be(118_000m, "the base case never inherits a scenario's exercise");
    }

    [Fact]
    public void D_a_past_reset_without_an_observation_is_reported_missing_and_blocks_the_preview()
    {
        // As of 2026-04-01 the 2026-01-01 reset is history and has no fixing.
        var request = new FinancialArrangementPreviewRequest(Floater(), Q2);

        var inventory = FinancialArrangementScenarios.FixingRequirements(request);

        inventory.Requirements.Select(r => (r.ResetDate, r.Status)).Should().Equal(
            (Start, ArrangementFixingStatus.MissingObservation),
            (Q2, ArrangementFixingStatus.ForwardCurveRequired));
        inventory.Requirements[0].PaymentInView.Should().BeTrue("the first period pays on the as-of date");
        inventory.Requirements[0].ObservedRate.Should().BeNull("zero is never substituted");
        inventory.Complete.Should().BeFalse();
        inventory.MissingObservationCount.Should().Be(1);
        FinancialArrangementBuilder.Preview(request).Diagnostics.Should().Contain(d => d.Code == "HistoricalFixingMissing");
    }

    [Fact]
    public void An_observed_fixing_carries_provenance_and_the_all_in_rate()
    {
        // 4% observed + 1% spread = 5% all in.
        var request = new FinancialArrangementPreviewRequest(Floater(new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")), Q2);

        var inventory = FinancialArrangementScenarios.FixingRequirements(request);

        var first = inventory.Requirements[0];
        first.Status.Should().Be(ArrangementFixingStatus.Observed);
        first.ObservedRate.Should().Be(4m);
        first.Source.Should().Be("synthetic-fixing-feed");
        first.AllInRateFraction.Should().Be(0.05m);
        first.BoundApplied.Should().BeNull();
        first.PeriodId.Should().Be("main:2026-01-01/2026-04-01");
        inventory.Requirements[1].Status.Should().Be(ArrangementFixingStatus.ForwardCurveRequired);
        // Engine agreement: the unresolved 2026-04-01 reset is exactly what blocks the projection.
        FinancialArrangementBuilder.Preview(request).Diagnostics.Should().Contain(d => d.Code == "ForwardCurveMissing");
    }

    [Fact]
    public void A_pinned_curve_covering_future_resets_completes_the_inventory_and_the_projection()
    {
        var request = new FinancialArrangementPreviewRequest(Floater(new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")), Q2,
            CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);
        CashFlowCurveSnapshot[] curves = [Curve()];

        var inventory = FinancialArrangementScenarios.FixingRequirements(request, curves: curves);

        inventory.Requirements.Select(r => r.Status).Should().Equal(ArrangementFixingStatus.Observed, ArrangementFixingStatus.ForwardCurveAvailable);
        inventory.Complete.Should().BeTrue();
        var preview = FinancialArrangementBuilder.Preview(request, curves: curves);
        preview.IsCalculated.Should().BeTrue();
        // 2026-01-01 → 04-01 is 90 days at 5%: 100,000 × 0.05 × 90/360 = 1,250, paid on the as-of date.
        preview.CashFlows.Single(l => l.Date == Q2 && l.Component == ArrangementCashFlowComponent.Interest).Amount.Should().Be(1_250m);
    }

    [Theory]
    [InlineData(2, 0.04, "AllInFloor")]
    [InlineData(8, 0.07, "AllInCap")]
    [InlineData(4, 0.05, null)]
    public void E_all_in_floor_and_cap_bound_reference_plus_spread(decimal referencePercent, decimal expected, string? bound)
    {
        // Reference + 1% spread, all-in floor 4%, cap 7%.
        var definition = Floater(new ArrangementRateFixing(Start, referencePercent, "synthetic-fixing-feed")) with
        {
            MaturityDate = Q2,
            PaymentMonths = 0,
            Floating = new("SYNTH-SOFR", 1m, 4m, 7m, ArrangementFloorCapBasis.AllInRate, [new ArrangementRateFixing(Start, referencePercent, "synthetic-fixing-feed")])
        };

        var requirement = FinancialArrangementScenarios.FixingRequirements(new(definition)).Requirements.Should().ContainSingle().Subject;

        requirement.Status.Should().Be(ArrangementFixingStatus.Observed);
        requirement.AllInRateFraction.Should().Be(expected);
        requirement.BoundApplied.Should().Be(bound);
    }

    [Fact]
    public void A_fixing_dated_after_the_as_of_date_is_not_an_observation()
    {
        // Full-life view from the start: the 2026-04-01 "fixing" is in the future and is not used.
        var inventory = FinancialArrangementScenarios.FixingRequirements(new(Floater(
            new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed"),
            new ArrangementRateFixing(Q2, 4.5m, "synthetic-fixing-feed"))));

        inventory.Requirements.Select(r => r.Status).Should().Equal(ArrangementFixingStatus.Observed, ArrangementFixingStatus.ForwardCurveRequired);
        inventory.UnusedFixings.Should().ContainSingle(x => x.ResetDate == Q2);
        inventory.Diagnostics.Should().Contain(d => d.Code == "FixingAfterAsOfNotObserved");
    }

    [Fact]
    public void A_fixed_rate_arrangement_needs_no_observation()
    {
        var inventory = FinancialArrangementScenarios.FixingRequirements(new(Callable()));

        inventory.Requirements.Should().BeEmpty();
        inventory.Complete.Should().BeFalse();
        inventory.Diagnostics.Should().ContainSingle(d => d.Code == "FixingsNotApplicable");
    }

    private static CashFlowCurveSnapshot Curve()
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), .04m)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var definition = new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR",
            null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded);
        var version = new SecurityCurveVersionDto(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points));
        return new(definition, version);
    }
}
