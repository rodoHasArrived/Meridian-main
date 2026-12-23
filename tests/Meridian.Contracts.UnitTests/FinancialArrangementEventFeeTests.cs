using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Fees triggered by each draw or cancellation of a delayed-draw commitment. Expected amounts are
/// worked by hand: 1% of 400,000 is 4,000, 1% of 300,000 is 3,000 and 0.5% of 200,000 is 1,000.
/// </summary>
public sealed class FinancialArrangementEventFeeTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly SecondDraw = new(2026, 7, 1);
    private static readonly DateOnly Cancelled = new(2026, 10, 1);
    private static readonly DateOnly Maturity = new(2029, 1, 1);

    private static ArrangementFee PerDraw(decimal amount, ArrangementFeeBasis basis = ArrangementFeeBasis.PercentOfEventAmount) => new("draw-fee", ArrangementFeeKind.PerDraw, basis, amount);
    private static ArrangementFee PerCancellation(decimal amount, ArrangementFeeBasis basis = ArrangementFeeBasis.PercentOfEventAmount) => new("cancel-fee", ArrangementFeeKind.PerCancellation, basis, amount);

    private static FinancialArrangementDefinition Loan(params ArrangementFee[] fees) => new(
        FinancialArrangementTemplates.FixedRateDelayedDrawLoan, "Synthetic facility", "USD", Start, Maturity, 1_000_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m, Fees: fees)
    {
        DelayedDraw = new(new(2027, 7, 1), [new(Start, 400_000m), new(SecondDraw, 300_000m)])
        { Reductions = [new(Cancelled, 200_000m, "Cancellation notice")] }
    };

    private static (DateOnly, string, decimal)[] Fees(FinancialArrangementPreview preview)
        => preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Fee).Select(l => (l.Date, l.ComponentId, l.Amount)).ToArray();

    [Fact]
    public void Each_draw_and_cancellation_is_charged_on_its_own_date_apart_from_principal()
    {
        var preview = FinancialArrangementBuilder.Preview(new(Loan(PerDraw(1m), PerCancellation(0.5m))));

        preview.IsCalculated.Should().BeTrue();
        Fees(preview).Should().Equal((Start, "draw-fee", 4_000m), (SecondDraw, "draw-fee", 3_000m), (Cancelled, "cancel-fee", 1_000m));
        preview.Totals!.Fees.Should().Be(8_000m);
        // The fee is not netted from the advance or added to what is repaid.
        preview.Totals.Drawdowns.Should().Be(700_000m);
        preview.Totals.Principal.Should().Be(700_000m);
        preview.Assumptions.Should().ContainSingle(a => a.StartsWith("Event fees:", StringComparison.Ordinal));
        Fees(FinancialArrangementBuilder.Preview(new(Loan(PerDraw(1m)) with { Perspective = ArrangementPerspective.Borrower })))
            .Select(f => f.Item3).Should().Equal(-4_000m, -3_000m);
    }

    [Fact]
    public void A_fixed_charge_applies_once_per_event_and_past_events_leave_the_view()
    {
        var loan = Loan(PerDraw(250m, ArrangementFeeBasis.FixedAmount), PerCancellation(100m, ArrangementFeeBasis.FixedAmount));

        Fees(FinancialArrangementBuilder.Preview(new(loan))).Select(f => f.Item3).Should().Equal(250m, 250m, 100m);
        Fees(FinancialArrangementBuilder.Preview(new(loan, SecondDraw.AddDays(1)))).Should().Equal((Cancelled, "cancel-fee", 100m));
    }

    [Fact]
    public void Expiring_commitment_is_not_a_cancellation()
    {
        var loan = Loan(PerCancellation(0.5m));
        var preview = FinancialArrangementBuilder.Preview(new(loan with { DelayedDraw = loan.DelayedDraw! with { Reductions = null } }));

        preview.IsCalculated.Should().BeTrue();
        preview.Commitment!.ExpiredUndrawn.Should().Be(300_000m);
        Fees(preview).Should().BeEmpty();
        preview.Diagnostics.Should().ContainSingle(d => d.Code == "EventFeeNotTriggered" && d.Severity == ArrangementDiagnosticSeverity.Info);
    }

    [Fact]
    public void The_annual_cost_counts_a_draw_fee_against_the_money_received()
    {
        // 100,000 less 1,000 received, 106,000 repaid 365 days later: 106,000 / 99,000 − 1 = 7.07070707%.
        var end = new DateOnly(2027, 1, 1);
        var loan = Loan(PerDraw(1m)) with { MaturityDate = end, Principal = 100_000m, DelayedDraw = new(new(2026, 12, 1), [new(Start, 100_000m)]) };

        FinancialArrangementAnalysis.EffectiveAnnualCost(FinancialArrangementBuilder.Preview(new(loan))).Should().Be(0.07070707m);
    }

    [Fact]
    public void The_ladder_treats_a_fee_on_a_draw_that_may_not_happen_as_projected()
    {
        var ladder = FinancialArrangementObligations.Ladder(new([Loan(PerDraw(1m), PerCancellation(0.5m))], Start));

        ladder.Sources.Single().Included.Should().BeTrue();
        ladder.Lines.Where(l => l.Component == ArrangementObligationComponent.Fee).Should().HaveCount(3)
            .And.OnlyContain(l => l.Certainty == ArrangementObligationCertainty.ProjectedFromAssumedDraws);
    }

    [Theory]
    [InlineData(ArrangementFeeKind.PerDraw, ArrangementFeeBasis.PercentOfCommitment)]
    [InlineData(ArrangementFeeKind.PerCancellation, ArrangementFeeBasis.PercentOfOriginalPrincipal)]
    [InlineData(ArrangementFeeKind.PerDraw, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment)]
    [InlineData(ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfEventAmount)]
    public void A_fee_whose_base_does_not_match_its_trigger_is_refused(ArrangementFeeKind kind, ArrangementFeeBasis basis)
    {
        var preview = FinancialArrangementBuilder.Preview(new(Loan(new ArrangementFee("odd", kind, basis, 1m))));

        preview.Diagnostics.Should().Contain(d => d.Code == "EventFeeBasisInvalid");
        preview.CashFlows.Should().BeEmpty();
    }

    [Fact]
    public void Malformed_or_extreme_input_returns_a_reason_instead_of_failing()
    {
        var loan = Loan();
        FinancialArrangementBuilder.Preview(new(loan with { DelayedDraw = loan.DelayedDraw! with { Reductions = [new(Cancelled, 1m, null!)] } }))
            .Diagnostics.Should().Contain(d => d.Code == "CommitmentReductionReasonRequired");
        FinancialArrangementBuilder.Preview(new(Loan(PerDraw(5e28m, ArrangementFeeBasis.FixedAmount))))
            .Diagnostics.Should().Contain(d => d.Code == "FeeNumericRangeExceeded");
    }

    [Fact]
    public void A_loan_without_a_commitment_has_no_event_to_charge()
    {
        var bullet = Loan(PerDraw(1m)) with { TemplateId = FinancialArrangementTemplates.FixedRateBullet, DelayedDraw = null };

        FinancialArrangementBuilder.Validate(bullet).Select(d => d.Code).Should().Contain(["FeeNotSupportedByTemplate", "CommitmentBasisNotApplicable"]);
    }

    [Fact]
    public void Evidence_reproduces_event_fees_and_refuses_a_changed_rate()
    {
        var request = new FinancialArrangementPreviewRequest(Loan(PerDraw(1m), PerCancellation(0.5m)));
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

        var replay = FinancialArrangementEvidence.Replay(package);
        replay.Verified.Should().BeTrue();
        replay.Replay!.Totals!.Fees.Should().Be(8_000m);
        FinancialArrangementEvidence.Replay(package.Replace("\"0.5\"", "\"0.4\"", StringComparison.Ordinal)).Verified.Should().BeFalse();
        JsonSerializer.Serialize(request.Definition, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition).Should().Contain("\"PerDraw\"");
    }
}
