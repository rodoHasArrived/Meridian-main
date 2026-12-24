using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Amended fees, floors and caps, and maturity changes on amortizing loans. Expected amounts are worked
/// by hand from the stated terms. The loan lends USD 100,000 at 6%, annual 30/360, repaying 20,000 a year
/// for five years, so 60,000 is outstanding after the payment of 2028-01-01.
/// </summary>
public sealed class FinancialArrangementTermAmendmentTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Effective = new(2028, 1, 1);
    private static readonly Guid CurveId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0401");
    private static readonly Guid CurveVersionId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0402");
    private static readonly CashFlowCurvePin[] Pins = [new("SYNTH-SOFR", CurveId, CurveVersionId)];

    private static DateOnly Year(int year) => new(year, 1, 1);

    private static FinancialArrangementDefinition Loan(ArrangementRepaymentKind kind = ArrangementRepaymentKind.EqualPrincipal, int maturity = 2031, params ArrangementFee[] fees) => new(
        FinancialArrangementTemplates.FixedRateAmortizingLoan, "Synthetic loan", "USD", Start, Year(maturity), 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(kind), FixedRate: 6m, Fees: fees.Length > 0 ? fees : null);

    private static FinancialArrangementDefinition Floater() => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, new(2027, 1, 1), 360_000m, 3,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 2m, Fixings: [new(Start, 4m, "synthetic")]));

    private static ArrangementAmendment Mature(int year, ArrangementReamortizationElection election, params StructuredPrincipalScheduleEntry[] installments)
        => new(Effective, "Maturity amendment", NewMaturityDate: Year(year)) { Reamortization = new(election, installments.Length > 0 ? installments : null) };

    private static FinancialArrangementAmendmentPreview Amend(FinancialArrangementDefinition original, ArrangementAmendment amendment)
        => FinancialArrangementAnalysis.PreviewAmendment(new(original, amendment, CurvePins: original.Floating is null ? null : Pins), curves: [Curve(0.04m)]);

    private static (int, decimal)[] Lines(FinancialArrangementPreview preview, ArrangementCashFlowComponent component)
        => preview.CashFlows.Where(l => l.Component == component).Select(l => (l.Date.Year, l.Amount)).ToArray();

    [Fact]
    public void An_extension_that_recasts_spreads_what_is_outstanding_over_the_longer_term()
    {
        // 60,000 over 2029 to 2033 is 12,000 a year; interest runs on 60, 48, 36, 24 and 12 thousand.
        var result = Amend(Loan(), Mature(2033, ArrangementReamortizationElection.RecastInstallments));

        result.HistoryPreserved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Lines(result.Amended!, ArrangementCashFlowComponent.Principal).Should().Equal(
            (2027, 20_000m), (2028, 20_000m), (2029, 12_000m), (2030, 12_000m), (2031, 12_000m), (2032, 12_000m), (2033, 12_000m));
        Lines(result.Amended!, ArrangementCashFlowComponent.Interest).Should().Equal(
            (2027, 6_000m), (2028, 4_800m), (2029, 3_600m), (2030, 2_880m), (2031, 2_160m), (2032, 1_440m), (2033, 720m));
        result.Amended!.Totals!.FinalBalance.Should().Be(0m);
        result.Original.Definition.Repayment.Kind.Should().Be(ArrangementRepaymentKind.EqualPrincipal);
    }

    [Fact]
    public void A_shorter_term_can_keep_installments_and_leave_a_balloon_or_list_its_own()
    {
        // Preserved: 20,000 in 2029, then the 2030 installment and the remaining 20,000 together.
        var preserved = Amend(Loan(), Mature(2030, ArrangementReamortizationElection.PreserveInstallments));
        Lines(preserved.Amended!, ArrangementCashFlowComponent.Principal).Should().Equal((2027, 20_000m), (2028, 20_000m), (2029, 20_000m), (2030, 40_000m));
        Lines(preserved.Amended!, ArrangementCashFlowComponent.Interest)[^1].Should().Be((2030, 2_400m));

        var stated = Amend(Loan(), Mature(2030, ArrangementReamortizationElection.StateInstallments, new StructuredPrincipalScheduleEntry(Year(2029), 10_000m)));
        Lines(stated.Amended!, ArrangementCashFlowComponent.Principal).Should().Equal((2027, 20_000m), (2028, 20_000m), (2029, 10_000m), (2030, 50_000m));
    }

    [Fact]
    public void A_level_payment_loan_is_recast_to_one_new_level_payment_and_keeps_what_was_paid()
    {
        // 100,000 over three years at 6% pays 37,410.98 a year. After 2027, 68,589.02 is outstanding.
        // Three more years at 6% pay 68,589.02 × 0.06 / (1 − 1.06⁻³) = 25,659.82.
        var loan = Loan(ArrangementRepaymentKind.LevelPayment, 2029);
        var amendment = new ArrangementAmendment(Year(2027), "Extended", NewMaturityDate: Year(2030)) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) };
        var result = Amend(loan, amendment);

        result.HistoryPreserved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var payments = result.Amended!.CashFlows.GroupBy(l => l.Date.Year).Select(g => decimal.Round(g.Sum(l => l.Amount), 2)).ToArray();
        payments.Should().Equal(37_410.98m, 25_659.82m, 25_659.82m, 25_659.82m);
        result.Amended.Totals!.Principal.Should().Be(100_000m);

        // Repricing alone would move past level payments, so it needs the same election; then it is accepted.
        Amend(loan, new(Year(2027), "Repriced", NewRate: 12m)).HistoryPreserved.Should().BeFalse();
        // 68,589.02 at 12% over two years: 68,589.02 × 0.12 / (1 − 1.12⁻²) = 40,583.99.
        var repriced = Amend(loan, new(Year(2027), "Repriced", NewRate: 12m) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) });
        repriced.HistoryPreserved.Should().BeTrue();
        repriced.Amended!.CashFlows.GroupBy(l => l.Date.Year).Select(g => decimal.Round(g.Sum(l => l.Amount), 1)).Should().Equal(37_411.0m, 40_584.0m, 40_584.0m);
    }

    [Fact]
    public void Interest_only_periods_already_served_count_when_the_rest_is_recast()
    {
        // Three interest-only years, two served by 2028; extended to 2032 leaves 2029 interest only, then 100,000 / 3.
        var loan = Loan() with { TemplateId = FinancialArrangementTemplates.InterestOnlyThenAmortizingLoan, Repayment = new(ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal, 3) };
        var result = Amend(loan, Mature(2032, ArrangementReamortizationElection.RecastInstallments));

        result.HistoryPreserved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Lines(result.Amended!, ArrangementCashFlowComponent.Principal).Should().Equal((2030, 33_333.33m), (2031, 33_333.33m), (2032, 33_333.34m));
    }

    [Theory]
    [InlineData("USD", "8571.43", "8571.42")]
    [InlineData("JPY", "8571", "8574")]
    [InlineData("KWD", "8571.429", "8571.426")]
    [InlineData("CLF", "8571.4286", "8571.4284")]
    public void A_recast_repays_whole_minor_units_and_the_last_installment_absorbs_the_rest(string currency, string regular, string last)
    {
        // 60,000 is outstanding; over 2029 to 2035 that is 8,571.428571… a year for seven years.
        var result = Amend(Loan() with { Currency = currency }, Mature(2035, ArrangementReamortizationElection.RecastInstallments));

        result.HistoryPreserved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var recast = Lines(result.Amended!, ArrangementCashFlowComponent.Principal).Skip(2).Select(l => l.Item2).ToArray();
        recast[..^1].Should().HaveCount(6).And.OnlyContain(amount => amount == decimal.Parse(regular, CultureInfo.InvariantCulture));
        recast[^1].Should().Be(decimal.Parse(last, CultureInfo.InvariantCulture));
        recast.Sum().Should().Be(60_000m);
    }

    [Fact]
    public void A_floating_loan_can_be_extended_because_its_principal_does_not_depend_on_rates()
    {
        // 360,000 in four quarterly 90,000 installments; after two, 180,000 over four more quarters is 45,000.
        var loan = Floater() with { Repayment = new(ArrangementRepaymentKind.EqualPrincipal) };
        var result = Amend(loan, new(new(2026, 7, 1), "Extended", NewMaturityDate: new(2027, 7, 1)) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) });

        result.HistoryPreserved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Amended!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).Select(l => l.Amount)
            .Should().Equal(90_000m, 90_000m, 45_000m, 45_000m, 45_000m, 45_000m);
    }

    [Fact]
    public void A_recast_loan_can_be_recast_again_by_the_same_formula()
    {
        // 60,000 over five years to 2033 is 12,000 a year. After 2030, 36,000 is left; over five years to 2035 it is 7,200.
        var first = Amend(Loan(), Mature(2033, ArrangementReamortizationElection.RecastInstallments)).Amended!.Definition;
        var second = Amend(first, new(Year(2030), "Extended again", NewMaturityDate: Year(2035)) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) });
        second.HistoryPreserved.Should().BeTrue(string.Join("; ", second.Diagnostics.Select(d => d.Message)));
        Lines(second.Amended!, ArrangementCashFlowComponent.Principal).Select(l => l.Item2).Should().Equal(20_000m, 20_000m, 12_000m, 12_000m, 7_200m, 7_200m, 7_200m, 7_200m, 7_200m);

        var level = Amend(Loan(ArrangementRepaymentKind.LevelPayment), new(Effective, "Repriced", NewRate: 7m) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) }).Amended!.Definition;
        Amend(level, new(Year(2029), "Repriced again", NewRate: 8m)).Diagnostics.Should().Contain(d => d.Code == "LevelRepricingNeedsElection");
        var repriced = Amend(level, new(Year(2029), "Repriced again", NewRate: 8m) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) });
        repriced.Amended!.CashFlows.Where(l => l.Date > Year(2029)).GroupBy(l => l.Date).Select(g => decimal.Round(g.Sum(l => l.Amount), 2)).Distinct().Should().ContainSingle();
        Amend(level, new(Year(2029), "x", NewRate: 8m) { Reamortization = new(ArrangementReamortizationElection.PreserveInstallments) }).Diagnostics.Should().Contain(d => d.Code == "LevelRepricingAmbiguous");
    }

    [Fact]
    public void A_recast_works_when_the_last_payment_rolls_past_a_weekend_maturity()
    {
        // 2033-01-15 is a Saturday, so the last payment falls on Monday the 17th. 80,000 over six payments.
        var loan = Loan() with { StartDate = new(2026, 1, 15), MaturityDate = new(2031, 1, 15), Conventions = new("Following", false, ["WEEKENDS"], null, null, null, null, null, null, null, null, null) };
        var result = FinancialArrangementAnalysis.PreviewAmendment(new(loan, new(new(2027, 1, 15), "Extended", NewMaturityDate: new(2033, 1, 15)) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) }),
            new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]));

        result.HistoryPreserved.Should().BeTrue(string.Join("; ", result.Diagnostics.Concat(result.Amended?.Diagnostics ?? []).Select(d => d.Message)));
        var principal = result.Amended!.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Principal).ToArray();
        principal.Select(l => l.Amount).Should().Equal(20_000m, 13_333.33m, 13_333.33m, 13_333.33m, 13_333.33m, 13_333.33m, 13_333.35m);
        principal[^1].Date.Should().Be(new DateOnly(2033, 1, 17));
    }

    [Fact]
    public void Accrued_interest_is_withheld_when_a_lagged_repayment_moves_the_balance_inside_the_period()
    {
        var calendars = new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]);
        var loan = Loan() with { Conventions = new("Following", false, ["WEEKENDS"], 10, null, null, null, null, null, null, null, null) };
        decimal? Accrued(FinancialArrangementDefinition d, IBusinessDayCalendarSource? source) => FinancialArrangementAccruals.AccruedInterest(FinancialArrangementBuilder.Preview(new(d, new(2028, 7, 1)), source), new(2028, 7, 1), source);

        Accrued(loan, calendars).Should().BeNull();
        // Without a lag, 60,000 accrues for half a year.
        Accrued(Loan(), null).Should().Be(1_800m);
    }

    public static TheoryData<string, ArrangementAmendment> RefusedMaturities() => new()
    {
        { "MaturityAmendmentRequiresBullet", new(Effective, "x", NewMaturityDate: Year(2033)) },
        { "MaturityAmendmentHasNoEffect", Mature(2033, ArrangementReamortizationElection.PreserveInstallments) },
        { "InstallmentsMismatch", Mature(2033, ArrangementReamortizationElection.StateInstallments) },
        { "InstallmentsExceedOutstanding", Mature(2033, ArrangementReamortizationElection.StateInstallments, new StructuredPrincipalScheduleEntry(Year(2029), 60_000.01m)) },
        { "InstallmentsInvalid", Mature(2033, ArrangementReamortizationElection.StateInstallments, new StructuredPrincipalScheduleEntry(Effective, 1m)) },
        { "NumericRangeExceeded", Mature(2033, ArrangementReamortizationElection.StateInstallments, new(Year(2029), 5e28m), new(Year(2030), 5e28m)) },
        { "ReamortizationNotOnPaymentDate", new(new(2028, 6, 1), "x", NewMaturityDate: Year(2033)) { Reamortization = new(ArrangementReamortizationElection.RecastInstallments) } },
        { "ReamortizationWithoutChange", new(Effective, "x") { Reamortization = new(ArrangementReamortizationElection.RecastInstallments), NewFee = new("servicing", 1m) } }
    };

    [Theory]
    [MemberData(nameof(RefusedMaturities))]
    public void An_unstated_or_impossible_repayment_change_is_refused(string code, ArrangementAmendment amendment)
    {
        var result = Amend(Loan(fees: new ArrangementFee("servicing", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 1m)), amendment);

        result.Diagnostics.Should().Contain(d => d.Code == code);
        result.Amended.Should().BeNull();
    }

    [Fact]
    public void A_fee_change_applies_to_periods_that_start_on_its_effective_date()
    {
        // The 2028 payment covers 2027, so it keeps the old amounts: 100 fixed and 1% of 80,000.
        var loan = Loan(fees: [new("agency", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 100m),
            new("servicing", ArrangementFeeKind.AnnualOpeningBalance, ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m)]);
        decimal[] Fee(FinancialArrangementPreview p, string id) => p.CashFlows.Where(l => l.ComponentId == id).Select(l => l.Amount).ToArray();

        var agency = Amend(loan, new(Effective, "Agency fee raised") { NewFee = new("agency", 150m) });
        agency.HistoryPreserved.Should().BeTrue();
        Fee(agency.Amended!, "agency").Should().Equal(100m, 100m, 150m, 150m, 150m);
        Fee(agency.Amended!, "servicing").Should().Equal(1_000m, 800m, 600m, 400m, 200m);

        var servicing = Amend(loan, new(Effective, "Servicing halved") { NewFee = new("servicing", 0.5m) });
        Fee(servicing.Amended!, "servicing").Should().Equal(1_000m, 800m, 300m, 200m, 100m);

        Amend(loan, new(new(2028, 6, 1), "x") { NewFee = new("agency", 150m) }).Amended!.Diagnostics.Should().Contain(d => d.Code == "FeeStepNotOnAccrualStart");
        Amend(loan, new(Effective, "x") { NewFee = new("other", 1m) }).Diagnostics.Should().Contain(d => d.Code == "AmendedFeeUnknown");
        Amend(Loan(fees: [new("upfront", ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 1m)]), new(Effective, "x") { NewFee = new("upfront", 2m) })
            .Amended!.Diagnostics.Should().Contain(d => d.Code == "UpfrontFeeCannotChange");
    }

    [Fact]
    public void An_exit_fee_uses_the_amount_in_force_when_it_is_paid()
    {
        var loan = Loan(fees: [new("exit", ArrangementFeeKind.Exit, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)]);

        Lines(Amend(loan, new(new(2028, 6, 1), "Exit fee cut") { NewFee = new("exit", 0.25m) }).Amended!, ArrangementCashFlowComponent.Fee).Should().Equal((2031, 250m));
    }

    [Fact]
    public void A_new_floor_and_cap_replace_both_bounds_from_their_effective_date()
    {
        // 4% + 2% is 6%. A 7% floor from 1 July lifts the last two 92-day quarters to 1,000 × 92 × 7% = 6,440.
        var july = new DateOnly(2026, 7, 1);
        var floored = Amend(Floater(), new(july, "Floor added") { NewBounds = new(7m, null) });
        floored.HistoryPreserved.Should().BeTrue();
        Lines(floored.Amended!, ArrangementCashFlowComponent.Interest).Select(l => l.Item2).Should().Equal(5_400m, 5_460m, 6_440m, 6_440m);

        // A 5% cap that ends on 1 July: the first two quarters pay 5%, the last two are uncapped.
        var capped = Floater();
        capped = capped with { Floating = capped.Floating! with { Cap = 5m } };
        Lines(Amend(capped, new(july, "Cap removed") { NewBounds = new(null, null) }).Amended!, ArrangementCashFlowComponent.Interest)
            .Select(l => l.Item2).Should().Equal(4_500m, 4_550m, 5_520m, 5_520m);

        // On the reference basis a 5% floor bounds 4% before the spread: 7%.
        var reference = Floater();
        reference = reference with { Floating = reference.Floating! with { FloorCapBasis = ArrangementFloorCapBasis.ReferenceRate } };
        Lines(Amend(reference, new(july, "Benchmark floor") { NewBounds = new(5m, null) }).Amended!, ArrangementCashFlowComponent.Interest)[^1].Item2.Should().Be(6_440m);
    }

    [Fact]
    public void Bound_changes_reach_the_shift_grid_and_refuse_incoherent_terms()
    {
        var july = new DateOnly(2026, 7, 1);
        var amended = Amend(Floater(), new(july, "Floor added") { NewBounds = new(7m, null) }).Amended!.Definition;
        var grid = FinancialArrangementRateShifts.Grid(new(amended, CurvePins: Pins), curves: [Curve(0.04m)]);
        // The floor adds 1% to two 92-day quarters: 2 × 920.
        grid.Scenarios.Single(s => s.Scenario == StructuredCashFlowScenario.Base).BoundEffect.Should().Be(1_840m);

        Amend(Floater(), new(july, "x") { NewBounds = new(7m, 5m) }).Amended!.Diagnostics.Should().Contain(d => d.Code == "FloorAboveCap");
        Amend(Floater(), new(new(2026, 8, 1), "x") { NewBounds = new(7m, null) }).Amended!.Diagnostics.Should().Contain(d => d.Code == "BoundStepNotOnAccrualStart");
        Amend(Loan(), new(Effective, "x") { NewBounds = new(1m, null) }).Diagnostics.Should().Contain(d => d.Code == "BoundsAmendmentRequiresFloating");
        Amend(amended, new(july, "x") { NewBounds = new(1m, null) }).Diagnostics.Should().Contain(d => d.Code == "AmendmentPrecedesExistingBoundStep");
    }

    [Fact]
    public void A_recorded_history_combines_these_changes_and_ignores_an_identical_resubmission()
    {
        var loan = Loan(fees: [new("agency", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 100m)]);
        ArrangementRecordedAmendment Extension() => new("rev-1", new(2027, 12, 1), Mature(2030, ArrangementReamortizationElection.StateInstallments, new StructuredPrincipalScheduleEntry(Year(2029), 10_000m)));
        var fee = new ArrangementRecordedAmendment("rev-2", new(2028, 12, 1), new(Year(2029), "Agency fee raised") { NewFee = new("agency", 150m) });

        var history = FinancialArrangementRevisions.Reconstruct(new(loan, new(2025, 12, 15), [Extension(), Extension(), fee]));

        history.IsComplete.Should().BeTrue(string.Join("; ", history.Diagnostics.Select(d => d.Message)));
        history.Diagnostics.Should().ContainSingle(d => d.Code == "DuplicateRevisionIgnored");
        history.TermsInForce!.CashFlows.Where(l => l.ComponentId == "agency").Select(l => l.Amount).Should().Equal(100m, 100m, 100m, 150m);
        // 6,000 + 4,800 + 3,600 + 50,000 × 6%.
        history.TermsInForce.Totals!.Interest.Should().Be(17_400m);

        var request = new FinancialArrangementPreviewRequest(history.TermsInForce.Definition);
        FinancialArrangementEvidence.Replay(FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request))).Verified.Should().BeTrue();
    }

    [Fact]
    public void Evidence_written_with_the_earlier_support_statements_still_reproduces()
    {
        // The wording changed when valuation, risk, treasury and accounting became available. Amounts did not.
        var request = new FinancialArrangementPreviewRequest(Loan());
        var earlier = FinancialArrangementStatements.AsOriginallyWorded(FinancialArrangementBuilder.Preview(request));
        // The sentences exactly as earlier files hold them.
        earlier.Capabilities.Where(c => c.Capability is "FairValue" or "Risk" or "TreasuryForecast" or "Accounting").Select(c => (c.Level, c.Reason)).Should().Equal(
            (ArrangementSupportLevel.Unsupported, "No valuation methodology (curve, credit spread, optionality) is attached to builder arrangements."),
            (ArrangementSupportLevel.Unsupported, "Not included in exposure, duration or concentration analysis."),
            (ArrangementSupportLevel.Unsupported, "Hypothetical arrangements never become expected or settled cash in the cash ladder."),
            (ArrangementSupportLevel.Unsupported, "No accounting policy is attached; nothing is accrued, recognized or posted."));

        var replay = FinancialArrangementEvidence.Replay(FinancialArrangementEvidence.Export(request, earlier));
        replay.Verified.Should().BeTrue(replay.Diagnostics[0].Message);
        replay.Replay!.Capabilities.Should().BeEquivalentTo(earlier.Capabilities);
    }

    private static CashFlowCurveSnapshot Curve(decimal rate)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2028, 12, 31), rate)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(
            new(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded),
            new(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
    }
}
