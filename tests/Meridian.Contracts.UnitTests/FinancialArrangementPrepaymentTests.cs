using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Voluntary prepayment terms and hypothetical prepayment scenarios. Every expected amount is worked by
/// hand from the stated terms in each test, never by calling the builder or engine. 30/360 annual
/// periods make each interest amount exactly rate × opening balance.
/// </summary>
public sealed class FinancialArrangementPrepaymentTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly DateOnly Y4 = new(2030, 1, 1);
    private static readonly DateOnly Y5 = new(2031, 1, 1);

    /// <summary>USD 100,000 at 6% 30/360, five annual equal repayments of 20,000, prepayable with an optional fee.</summary>
    private static FinancialArrangementDefinition Amortizing(decimal? prepaymentFeePercent = 2m,
        ArrangementRepaymentKind repayment = ArrangementRepaymentKind.EqualPrincipal,
        IReadOnlyList<ArrangementFee>? fees = null,
        ArrangementPerspective perspective = ArrangementPerspective.Lender) => new(
        FinancialArrangementTemplates.FixedRateAmortizingLoan, "Synthetic amortizing", "USD", Start, Y5, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(repayment), FixedRate: 6m, Fees: fees, Perspective: perspective)
        {
            Prepayment = new ArrangementPrepaymentTerms(prepaymentFeePercent)
        };

    /// <summary>USD 100,000 interest-only at 5% 30/360 for three years, principal at maturity, prepayable without a fee.</summary>
    private static FinancialArrangementDefinition Bullet() => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic bullet", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 5m)
    {
        Prepayment = new ArrangementPrepaymentTerms()
    };

    private static ArrangementPrepaymentScenarioRequest Request(FinancialArrangementDefinition definition,
        ArrangementPrepaymentApplication? application, params ArrangementPrepaymentElection[] prepayments)
        => new(definition, prepayments, application);

    private static decimal Sum(IEnumerable<ArrangementCashFlowLine> lines, ArrangementCashFlowComponent component, DateOnly? date = null)
        => lines.Where(l => l.Component == component && (date is null || l.Date == date)).Sum(l => l.Amount);

    [Fact]
    public void Preserved_installments_shorten_the_term_and_charge_the_fee_on_prepaid_principal()
    {
        // Year 1: interest 6,000 on 100,000; scheduled 20,000; prepay 30,000 (fee 2% = 600); balance 50,000.
        // Year 2: 3,000 + 20,000 → 30,000. Year 3: 1,800 + 20,000 → 10,000. Year 4: 600 + 10,000 → 0.
        // Interest 11,400 versus 18,000 to schedule; total 112,000 versus 118,000; last payment year 4.
        var result = FinancialArrangementPrepayments.Scenario(Request(Amortizing(),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 30_000m)));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var lines = result.Prepaid!.CashFlows;
        lines.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => (l.Date, l.Amount))
            .Should().Equal((Y1, 6_000m), (Y2, 3_000m), (Y3, 1_800m), (Y4, 600m));
        lines.Should().ContainSingle(l => l.Date == Y1 && l.RateBasis == "HypotheticalVoluntaryPrepayment" && l.Amount == 30_000m);
        lines.Should().ContainSingle(l => l.Date == Y1 && l.Component == ArrangementCashFlowComponent.Principal && l.RateBasis == "ScheduledRepayment" && l.Amount == 20_000m);
        lines.Should().ContainSingle(l => l.Component == ArrangementCashFlowComponent.Fee).Which.Should().Match<ArrangementCashFlowLine>(l =>
            l.Date == Y1 && l.ComponentId == ArrangementPrepaymentTerms.DefaultFeeId && l.Amount == 600m && l.RateBasis == "PrepaymentFee:PercentOfPrepaidPrincipal");
        Sum(lines, ArrangementCashFlowComponent.Principal, Y4).Should().Be(10_000m);
        lines.Should().NotContain(l => l.Date == Y5);

        result.Prepaid.Totals.Interest.Should().Be(11_400m);
        result.Prepaid.Totals.Principal.Should().Be(100_000m);
        result.Prepaid.Totals.Fees.Should().Be(600m);
        result.Prepaid.Totals.TotalPayments.Should().Be(112_000m);
        result.Prepaid.Totals.FinalBalance.Should().Be(0m);
        result.Contractual!.Totals.TotalPayments.Should().Be(118_000m);
        result.InterestDelta.Should().Be(-6_600m);
        result.FeesDelta.Should().Be(600m);
        result.TotalPaymentsDelta.Should().Be(-6_000m);
        result.ContractualFinalPaymentDate.Should().Be(Y5);
        result.PrepaidFinalPaymentDate.Should().Be(Y4);
        // Act/365F principal-weighted life: contractual 20,000 × (365+730+1,096+1,461+1,826) days;
        // prepaid 50,000×365 + 20,000×730 + 20,000×1,096 + 10,000×1,461 days; both ÷ 365 ÷ 100,000.
        result.Contractual.Totals.WeightedAverageLifeYears.Should().Be(3.00164384m);
        result.Prepaid.Totals.WeightedAverageLifeYears.Should().Be(1.90082192m);
        result.WeightedAverageLifeDeltaYears.Should().Be(-1.10082192m);
        result.Applied.Should().ContainSingle().Which.Should().Be(new ArrangementPrepaymentApplied(Y1, 30_000m, 80_000m, 50_000m, 600m, false));
    }

    [Fact]
    public void Recast_installments_keep_maturity_and_spread_the_reduced_balance_over_remaining_dates()
    {
        // After year 1 the 50,000 balance is recast over four dates: 12,500 each.
        // Interest: 6,000; 3,000 on 50,000; 2,250 on 37,500; 1,500 on 25,000; 750 on 12,500 = 13,500.
        var result = FinancialArrangementPrepayments.Scenario(Request(Amortizing(),
            ArrangementPrepaymentApplication.RecastInstallments, new ArrangementPrepaymentElection(Y1, 30_000m)));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var lines = result.Prepaid!.CashFlows;
        lines.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount)
            .Should().Equal(6_000m, 3_000m, 2_250m, 1_500m, 750m);
        new[] { Y2, Y3, Y4, Y5 }.Select(date => Sum(lines, ArrangementCashFlowComponent.Principal, date))
            .Should().Equal(12_500m, 12_500m, 12_500m, 12_500m);
        result.Prepaid.Totals.Interest.Should().Be(13_500m);
        result.Prepaid.Totals.TotalPayments.Should().Be(114_100m);
        result.PrepaidFinalPaymentDate.Should().Be(Y5);
        result.InterestDelta.Should().Be(-4_500m);
    }

    [Fact]
    public void A_full_bullet_prepayment_repays_in_full_and_leaves_no_later_cash()
    {
        // 5,000 interest in years 1 and 2, then the whole 100,000 on year 2: 110,000 versus 115,000.
        var result = FinancialArrangementPrepayments.Scenario(Request(Bullet(),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y2, 100_000m)));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Prepaid!.CashFlows.Select(l => (l.Date, l.Component, l.Amount)).Should().Equal(
            (Y1, ArrangementCashFlowComponent.Interest, 5_000m),
            (Y2, ArrangementCashFlowComponent.Interest, 5_000m),
            (Y2, ArrangementCashFlowComponent.Principal, 100_000m));
        result.Prepaid.CashFlows[^1].RateBasis.Should().Be("HypotheticalVoluntaryPrepayment");
        result.Prepaid.Totals.TotalPayments.Should().Be(110_000m);
        result.TotalPaymentsDelta.Should().Be(-5_000m);
        result.Applied.Should().ContainSingle().Which.RepaysInFull.Should().BeTrue();
        result.Applied[0].Fee.Should().Be(0m);
        result.Deltas.Should().Contain(new ArrangementCashDelta(Y3, ArrangementCashFlowComponent.Principal, 100_000m, 0m));
    }

    [Fact]
    public void A_partial_bullet_prepayment_keeps_maturity_and_reduces_later_interest()
    {
        // Year 1: 5,000 + 40,000 prepaid. Years 2 and 3: 3,000 on 60,000; 60,000 repaid at maturity.
        var result = FinancialArrangementPrepayments.Scenario(Request(Bullet(),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 40_000m)));

        result.IsCalculated.Should().BeTrue();
        result.Prepaid!.Totals.Interest.Should().Be(11_000m);
        result.Prepaid.Totals.Principal.Should().Be(100_000m);
        Sum(result.Prepaid.CashFlows, ArrangementCashFlowComponent.Principal, Y3).Should().Be(60_000m);
        result.PrepaidFinalPaymentDate.Should().Be(Y3);
    }

    [Fact]
    public void Annual_opening_principal_fees_follow_the_reduced_balance()
    {
        // 1% on opening balances 100,000, 50,000, 30,000 and 10,000 = 1,900 (versus 3,000 to schedule),
        // plus the 600 early-repayment fee.
        var definition = Amortizing(fees: [new ArrangementFee("servicing", ArrangementFeeKind.AnnualOpeningBalance,
            ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m)]);
        var result = FinancialArrangementPrepayments.Scenario(Request(definition,
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 30_000m)));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Prepaid!.CashFlows.Where(l => l.ComponentId == "servicing").Select(l => l.Amount)
            .Should().Equal(1_000m, 500m, 300m, 100m);
        result.Contractual!.Totals.Fees.Should().Be(3_000m);
        result.Prepaid.Totals.Fees.Should().Be(2_500m);
    }

    [Fact]
    public void Borrower_perspective_signs_every_line_as_paid()
    {
        var result = FinancialArrangementPrepayments.Scenario(Request(Amortizing(perspective: ArrangementPerspective.Borrower),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 30_000m)));

        result.Prepaid!.CashFlows.Should().OnlyContain(l => l.Amount < 0);
        result.Prepaid.Totals.TotalPayments.Should().Be(112_000m);
        result.TotalPaymentsDelta.Should().Be(-6_000m);
    }

    [Fact]
    public void Floating_prepayment_uses_observed_fixings_and_actual_360()
    {
        // 100,000 quarterly Act/360 at reference 4% + 2% spread. As of 2026-04-01 both resets are observed.
        // Q1 (90 days): 100,000 × 6% × 90/360 = 1,500, then 50,000 prepaid (0.5% fee = 250).
        // Q2 (91 days): 50,000 × 6% × 91/360 = 758.33333333 (eight places), then 50,000 at maturity.
        var q1 = new DateOnly(2026, 4, 1);
        var maturity = new DateOnly(2026, 7, 1);
        var definition = new FinancialArrangementDefinition(
            FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, maturity, 100_000m, 3,
            DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
            Floating: new("SYNTH-SOFR", 2m, Fixings: [new(Start, 4m, "synthetic-observation"), new(q1, 4m, "synthetic-observation")]))
        {
            Prepayment = new ArrangementPrepaymentTerms(0.5m)
        };
        var result = FinancialArrangementPrepayments.Scenario(new(definition,
            [new ArrangementPrepaymentElection(q1, 50_000m)], ArrangementPrepaymentApplication.PreserveInstallments, AsOfDate: q1));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var lines = result.Prepaid!.CashFlows;
        Sum(lines, ArrangementCashFlowComponent.Interest, q1).Should().Be(1_500m);
        Sum(lines, ArrangementCashFlowComponent.Fee, q1).Should().Be(250m);
        Sum(lines, ArrangementCashFlowComponent.Interest, maturity).Should().Be(758.33333333m);
        Sum(lines, ArrangementCashFlowComponent.Principal, maturity).Should().Be(50_000m);
        lines.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Should().OnlyContain(l => l.RateBasis.StartsWith("Fixing:"));
    }

    [Fact]
    public void Level_payment_with_preserved_installments_conserves_principal_and_finishes_early()
    {
        var result = FinancialArrangementPrepayments.Scenario(Request(Amortizing(null, ArrangementRepaymentKind.LevelPayment),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y2, 25_000m)));

        result.IsCalculated.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Prepaid!.Totals.Principal.Should().Be(100_000m);
        result.Prepaid.Totals.FinalBalance.Should().Be(0m);
        result.PrepaidFinalPaymentDate.Should().BeBefore(Y5);
        result.InterestDelta.Should().BeNegative();
        result.Prepaid.CashFlows.Should().NotContain(l => l.Component == ArrangementCashFlowComponent.Fee);
    }

    [Fact]
    public void I_a_prepayment_above_the_remaining_balance_is_refused_not_clipped()
    {
        // After year 1's 20,000 the balance is 80,000; 90,000 cannot be prepaid.
        var result = FinancialArrangementPrepayments.Scenario(Request(Amortizing(),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 90_000m)));

        result.IsCalculated.Should().BeFalse();
        result.Prepaid.Should().BeNull();
        result.Contractual.Should().NotBeNull();
        result.Diagnostics.Should().ContainSingle(d => d.Code == "PrepaymentExceedsBalance").Which.Message.Should().Contain("80000");
    }

    [Fact]
    public void A_second_prepayment_after_full_repayment_is_refused()
    {
        var result = FinancialArrangementPrepayments.Scenario(Request(Bullet(), ArrangementPrepaymentApplication.PreserveInstallments,
            new ArrangementPrepaymentElection(Y1, 100_000m), new ArrangementPrepaymentElection(Y2, 1m)));

        result.IsCalculated.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == "PrepaymentExceedsBalance");
    }

    [Theory]
    [InlineData("2026-07-01", "PrepaymentDateNotScheduled")]
    [InlineData("2031-01-01", "PrepaymentOnFinalPayment")]
    public void Prepayment_dates_must_be_scheduled_and_before_the_final_payment(string date, string code)
    {
        var result = FinancialArrangementPrepayments.Scenario(Request(Amortizing(),
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(DateOnly.Parse(date), 1_000m)));

        result.IsCalculated.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == code);
    }

    [Fact]
    public void A_prepayment_before_the_as_of_date_is_refused()
    {
        var result = FinancialArrangementPrepayments.Scenario(new(Amortizing(), [new ArrangementPrepaymentElection(Y1, 1_000m)],
            ArrangementPrepaymentApplication.PreserveInstallments, AsOfDate: Y2));

        result.Diagnostics.Should().Contain(d => d.Code == "PrepaymentBeforeAsOf");
        result.Prepaid.Should().BeNull();
    }

    [Fact]
    public void The_application_election_is_required_and_recast_needs_a_formula()
    {
        FinancialArrangementPrepayments.Scenario(Request(Amortizing(), null, new ArrangementPrepaymentElection(Y1, 1_000m)))
            .Diagnostics.Should().Contain(d => d.Code == "PrepaymentApplicationRequired");
        FinancialArrangementPrepayments.Scenario(Request(Bullet(), ArrangementPrepaymentApplication.RecastInstallments, new ArrangementPrepaymentElection(Y1, 1_000m)))
            .Diagnostics.Should().Contain(d => d.Code == "RecastRequiresFormulaRepayment" && d.Severity == ArrangementDiagnosticSeverity.Unsupported);
    }

    [Fact]
    public void Without_a_stated_right_no_prepayment_is_projected()
    {
        var withoutRight = Amortizing() with { Prepayment = null };
        var result = FinancialArrangementPrepayments.Scenario(Request(withoutRight,
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 1_000m)));

        result.Diagnostics.Should().Contain(d => d.Code == "PrepaymentRightRequired");
        result.Contractual.Should().BeNull();
    }

    [Fact]
    public void Periodic_and_exit_fees_have_no_stated_early_repayment_treatment()
    {
        var definition = Amortizing(fees: [new ArrangementFee("agency", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 100m)]);
        var result = FinancialArrangementPrepayments.Scenario(Request(definition,
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 1_000m)));

        result.Diagnostics.Should().Contain(d => d.Code == "PrepaymentFeeTreatmentUndetermined");
        result.IsCalculated.Should().BeFalse();
    }

    [Fact]
    public void N_a_retained_right_never_changes_the_contractual_projection_or_existing_hashes()
    {
        var withRight = Amortizing();
        var withoutRight = withRight with { Prepayment = null };
        var a = FinancialArrangementBuilder.Preview(new(withRight));
        var b = FinancialArrangementBuilder.Preview(new(withoutRight));

        a.CashFlows.Should().Equal(b.CashFlows);
        a.Totals.Should().Be(b.Totals);
        a.Capabilities.Should().ContainSingle(c => c.Capability == "VoluntaryPrepayment" && c.Level == ArrangementSupportLevel.Partial);
        b.Capabilities.Should().NotContain(c => c.Capability == "VoluntaryPrepayment");
        // No right means no property in the portable JSON, so definitions authored before the term keep their hashes.
        JsonSerializer.Serialize(withoutRight, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition).Should().NotContain("prepayment");
        a.DefinitionHash.Should().NotBe(b.DefinitionHash);
    }

    [Fact]
    public void M_prepayment_terms_round_trip_through_the_portable_definition_and_evidence()
    {
        var definition = Amortizing();
        var json = JsonSerializer.Serialize(definition, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);
        var reopened = JsonSerializer.Deserialize(json, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition)!;

        reopened.Prepayment.Should().Be(new ArrangementPrepaymentTerms(2m));
        FinancialArrangementBuilder.Hash(reopened).Should().Be(FinancialArrangementBuilder.Hash(definition));

        var request = new FinancialArrangementPreviewRequest(reopened);
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));
        FinancialArrangementEvidence.Replay(package).Verified.Should().BeTrue();
    }

    [Fact]
    public void Prepayment_term_validation_rejects_ambiguous_or_conflicting_fees()
    {
        var noUnit = Amortizing() with { RateUnit = null, FixedRate = null, TemplateId = FinancialArrangementTemplates.FixedRateBullet, Repayment = new(ArrangementRepaymentKind.Bullet) };
        FinancialArrangementBuilder.Validate(noUnit).Should().Contain(d => d.Code == "RateUnitRequired");
        FinancialArrangementBuilder.Validate(Amortizing(-1m)).Should().Contain(d => d.Code == "RateNegative" && d.Field == "prepayment.feeRate");
        FinancialArrangementBuilder.Validate(Amortizing() with { Prepayment = new(null, "exit") })
            .Should().Contain(d => d.Code == "PrepaymentFeeRateRequired");
        var collision = Amortizing(fees: [new ArrangementFee(ArrangementPrepaymentTerms.DefaultFeeId, ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 10m)]);
        FinancialArrangementBuilder.Validate(collision).Should().Contain(d => d.Code == "FeeIdDuplicate" && d.Field == "prepayment.feeId");
        // Whether prepaying a delayed-draw loan also reduces its undrawn commitment is not stated, so only those templates refuse the right.
        FinancialArrangementTemplates.All.Should().OnlyContain(t => t.AllowsPrepayment != t.UsesDelayedDraw);
    }

    [Fact]
    public void A_prepayment_scenario_is_hypothetical_and_grants_no_authority()
    {
        var definition = Amortizing();
        var hash = FinancialArrangementBuilder.Hash(definition);
        var result = FinancialArrangementPrepayments.Scenario(Request(definition,
            ArrangementPrepaymentApplication.PreserveInstallments, new ArrangementPrepaymentElection(Y1, 30_000m)));

        result.IsHypothetical.Should().BeTrue();
        result.IsConfirmedPrepayment.Should().BeFalse();
        result.IsPostable.Should().BeFalse();
        result.IsFairValue.Should().BeFalse();
        result.GrantsTransactionAuthority.Should().BeFalse();
        result.DefinitionHash.Should().Be(hash);
        definition.Prepayment.Should().Be(new ArrangementPrepaymentTerms(2m));
        FinancialArrangementBuilder.Hash(definition).Should().Be(hash);
        result.Contractual!.EngineOutputHash.Should().NotBe(result.Prepaid!.EngineOutputHash);
    }
}
