using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Amendments to a floating spread and to an undrawn commitment, previewed once and as a recorded
/// history. Every expected amount is worked by hand from the stated terms, never by calling the code
/// under test.
/// </summary>
/// <remarks>
/// The floater lends USD 360,000 for 2026 at a reference rate plus 2%, quarterly Actual/360, so each
/// quarter pays 1,000 × days × rate. The quarters have 90, 91, 92 and 92 days. At a 4% reference the
/// all-in rate is 6%: 5,400, 5,460, 5,520 and 5,520, or 21,900. At 1% spread from 1 July the last two
/// quarters pay 5%: 4,600 each, or 20,060 in total.
/// </remarks>
public sealed class FinancialArrangementFloatingAmendmentTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Q1 = new(2026, 4, 1);
    private static readonly DateOnly Q2 = new(2026, 7, 1);
    private static readonly DateOnly Q3 = new(2026, 10, 1);
    private static readonly DateOnly Q4 = new(2027, 1, 1);
    private static readonly DateOnly OriginalRecorded = new(2025, 12, 15);
    private static readonly Guid CurveId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0301");
    private static readonly Guid CurveVersionId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0302");
    private static readonly CashFlowCurvePin[] Pins = [new("SYNTH-SOFR", CurveId, CurveVersionId)];

    private static FinancialArrangementDefinition Floater(params ArrangementRateFixing[] fixings) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, Q4, 360_000m, 3,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 2m, Fixings: fixings.Length > 0 ? fixings : [new(Start, 4m, "synthetic")]));

    private static readonly ArrangementAmendment Repricing = new(Q2, "Synthetic repricing", NewSpread: 1m);

    private static (DateOnly, decimal)[] Lines(FinancialArrangementPreview preview, ArrangementCashFlowComponent component)
        => preview.CashFlows.Where(l => l.Component == component).Select(l => (l.Date, l.Amount)).ToArray();

    private static FinancialArrangementRevisionHistory Reconstruct(FinancialArrangementDefinition original, DateOnly? asRecordedOn, params ArrangementRecordedAmendment[] amendments)
        => FinancialArrangementRevisions.Reconstruct(new(original, OriginalRecorded, amendments, asRecordedOn, CurvePins: Pins), curves: [Curve(0.04m)]);

    [Fact]
    public void A_spread_repricing_changes_only_quarters_that_accrue_from_its_effective_date()
    {
        var original = Floater();
        var result = FinancialArrangementAnalysis.PreviewAmendment(new(original, Repricing, CurvePins: Pins), curves: [Curve(0.04m)]);

        result.HistoryPreserved.Should().BeTrue();
        result.Original.Totals!.Interest.Should().Be(21_900m);
        Lines(result.Amended!, ArrangementCashFlowComponent.Interest).Should().Equal((Q1, 5_400m), (Q2, 5_460m), (Q3, 4_600m), (Q4, 4_600m));
        result.Deltas.Select(d => (d.Date, d.Component, d.Delta)).Should().Equal(
            (Q3, ArrangementCashFlowComponent.Interest, -920m), (Q4, ArrangementCashFlowComponent.Interest, -920m));
        result.Amended!.Definition.Floating!.SpreadSteps.Should().Equal(new ArrangementSpreadStep(Q2, 1m, "Synthetic repricing"));
        original.Floating!.SpreadSteps.Should().BeNull();
        (result.IsApplied, result.IsHypothetical).Should().Be((false, true));
        result.AccountingImpact.Should().StartWith("NotDetermined");
    }

    [Fact]
    public void A_later_as_of_date_uses_observed_fixings_and_shows_only_cash_from_that_date()
    {
        // April fixes at 5% and July at 3%; the October reset still comes from the 4% curve.
        // Original: 91 × 7% = 6,370; 92 × 5% = 4,600; 92 × 6% = 5,520. Repriced: 6,370; 92 × 4% = 3,680; 92 × 5% = 4,600.
        var observed = Floater(new(Start, 4m, "synthetic"), new(Q1, 5m, "synthetic"), new(Q2, 3m, "synthetic"));
        FinancialArrangementAmendmentPreview At(DateOnly asOf) => FinancialArrangementAnalysis.PreviewAmendment(
            new(observed, Repricing, AsOfDate: asOf, CurvePins: Pins), curves: [Curve(0.04m)]);

        var result = At(Q2);
        result.HistoryPreserved.Should().BeTrue();
        Lines(result.Original, ArrangementCashFlowComponent.Interest).Should().Equal((Q2, 6_370m), (Q3, 4_600m), (Q4, 5_520m));
        Lines(result.Amended!, ArrangementCashFlowComponent.Interest).Should().Equal((Q2, 6_370m), (Q3, 3_680m), (Q4, 4_600m));

        // One day later the amendment would change cash that this view cannot show.
        At(Q2.AddDays(1)).Diagnostics.Should().Contain(d => d.Code == "AsOfAfterEffectiveDate");
    }

    [Theory]
    [InlineData("2026-01-01")]
    [InlineData("2028-01-01")]
    public void A_later_as_of_date_cannot_hide_a_level_payment_that_changes_what_was_already_paid(string asOf)
    {
        // One level payment is set from all three years' rates, so 12% in year three would also raise the first two payments.
        var loan = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateAmortizingLoan, "Level loan", "USD", Start, new(2029, 1, 1), 100_000m, 12,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.LevelPayment), FixedRate: 6m);
        FinancialArrangementAmendmentPreview At(FinancialArrangementDefinition terms) => FinancialArrangementAnalysis.PreviewAmendment(
            new(terms, new(new(2028, 1, 1), "Repriced", NewRate: 12m), AsOfDate: DateOnly.Parse(asOf, System.Globalization.CultureInfo.InvariantCulture)));

        At(loan).HistoryPreserved.Should().BeFalse();
        At(loan).Diagnostics.Should().Contain(d => d.Code == "AmendmentRewritesHistory");
        // Equal principal repays the same amounts at any rate, so its past is untouched.
        At(loan with { Repayment = new(ArrangementRepaymentKind.EqualPrincipal) }).HistoryPreserved.Should().BeTrue();
    }

    [Fact]
    public void Missing_rates_block_the_amendment_instead_of_reading_as_zero()
    {
        var noCurve = FinancialArrangementAnalysis.PreviewAmendment(new(Floater(), Repricing));
        noCurve.Amended.Should().BeNull();
        noCurve.Original.Diagnostics.Should().Contain(d => d.Code == "ForwardCurveMissing");

        // The April fixing is in the past at 1 July, so no curve can stand in for it.
        var noFixing = FinancialArrangementAnalysis.PreviewAmendment(new(Floater(new(Start, 4m, "synthetic"), new(Q2, 3m, "synthetic")), Repricing, AsOfDate: Q2, CurvePins: Pins),
            curves: [Curve(0.04m)]);
        noFixing.Amended.Should().BeNull();
        noFixing.Original.Diagnostics.Should().Contain(d => d.Code == "HistoricalFixingMissing");
    }

    [Fact]
    public void A_recorded_repricing_is_invisible_before_it_is_recorded_and_owns_the_cash_it_changed()
    {
        var recorded = new ArrangementRecordedAmendment("rev-1", new(2026, 6, 15), Repricing);
        var history = Reconstruct(Floater(), null, recorded, recorded);

        history.IsComplete.Should().BeTrue();
        history.Revisions.Select(r => r.Totals.Interest).Should().Equal(21_900m, 20_060m);
        history.Diagnostics.Should().ContainSingle(d => d.Code == "DuplicateRevisionIgnored");
        history.GoverningRevisions.Where(g => g.Component == ArrangementCashFlowComponent.Interest).Select(g => (g.Date, g.RevisionId))
            .Should().Equal((Q1, "original"), (Q2, "original"), (Q3, "rev-1"), (Q4, "rev-1"));

        var before = Reconstruct(Floater(), new(2026, 6, 14), recorded);
        before.RevisionInForce.Should().Be(0);
        before.TermsInForce!.Totals!.Interest.Should().Be(21_900m);

        // Recorded after the October payment fell due, the same change would restate it.
        Reconstruct(Floater(), null, recorded with { RecordedOn = new(2026, 10, 2) }).Diagnostics.Should().Contain(d => d.Code == "AmendmentRestatesRecordedCash");
    }

    [Fact]
    public void A_refused_revision_names_the_term_to_correct()
    {
        // 1 August is inside a quarter, and no split-accrual method is stated.
        var history = Reconstruct(Floater(), null, new ArrangementRecordedAmendment("rev-1", new(2026, 6, 15), Repricing with { EffectiveDate = new(2026, 8, 1) }));

        history.TermsInForce.Should().BeNull();
        history.Diagnostics.Should().Contain(d => d.Code == "RevisionRefused");
        history.Diagnostics.Should().Contain(d => d.Code == "SpreadStepNotOnAccrualStart" && d.Field.StartsWith("amendments[0].", StringComparison.Ordinal));
    }

    [Fact]
    public void Amendments_that_do_not_fit_the_terms_are_refused()
    {
        string[] Codes(FinancialArrangementDefinition original, ArrangementAmendment amendment)
            => FinancialArrangementAnalysis.PreviewAmendment(new(original, amendment, CurvePins: Pins), curves: [Curve(0.04m)]).Diagnostics.Select(d => d.Code).ToArray();
        var fixedRate = Floater() with { TemplateId = FinancialArrangementTemplates.FixedRateBullet, Floating = null, FixedRate = 6m };
        var stepped = Floater();
        stepped = stepped with { Floating = stepped.Floating! with { SpreadSteps = [new(Q3, 3m, "Margin step-up")] } };

        Codes(fixedRate, Repricing).Should().Contain("SpreadAmendmentRequiresFloating");
        Codes(Floater(), new(Q2, "x", NewRate: 5m)).Should().Contain("RateAmendmentUnsupportedForFloating");
        Codes(Floater(), new(Q2, "x", CancelCommitment: 1m)).Should().Contain("CancellationRequiresDelayedDraw");
        Codes(Floater(), new(Q2, "x")).Should().Contain("AmendmentEmpty");
        // Whether the October step-up survives a July repricing is not stated, so it is not guessed.
        Codes(stepped, Repricing).Should().Contain("AmendmentPrecedesExistingSpreadStep");
    }

    [Fact]
    public void A_recorded_cancellation_lowers_later_commitment_fees_and_charges_its_own_fee()
    {
        // 1,000,000 committed at 6% 30/360 annual, 400,000 drawn at the start and 300,000 on 1 July 2026, ending 1 July 2027.
        // Commitment fee 1%: 600,000 × ½ + 300,000 × ½ = 4,500, then 300,000 × ½ = 1,500.
        // Cancelling 200,000 on 1 October 2026 leaves 100,000: 600,000 × ½ + 300,000 × ¼ + 100,000 × ¼ = 4,000, then 500.
        // The 0.5% cancellation fee is 1,000, so the borrower saves 500 net.
        DateOnly y1 = new(2027, 1, 1), y2 = new(2028, 1, 1), y3 = new(2029, 1, 1), cancelledOn = new(2026, 10, 1);
        var loan = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateDelayedDrawLoan, "Synthetic construction loan", "USD", Start, y3,
            1_000_000m, 12, DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
            Fees: [new("undrawn", ArrangementFeeKind.Commitment, ArrangementFeeBasis.AnnualRateOnUndrawnCommitment, 1m),
                new("break", ArrangementFeeKind.PerCancellation, ArrangementFeeBasis.PercentOfEventAmount, 0.5m),
                new("agency", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, 100m)])
        { DelayedDraw = new(new(2027, 7, 1), [new(Start, 400_000m), new(Q2, 300_000m)]) };
        var recorded = new ArrangementRecordedAmendment("rev-1", new(2026, 9, 20), new(cancelledOn, "Cancellation notice", CancelCommitment: 200_000m));

        var history = FinancialArrangementRevisions.Reconstruct(new(loan, OriginalRecorded, [recorded]));

        history.IsComplete.Should().BeTrue(string.Join("; ", history.Diagnostics.Select(d => d.Message)));
        history.Revisions[0].Totals.Fees.Should().Be(6_300m);
        history.Revisions[1].ChangesFromPrior.Select(d => (d.Date, d.Component, d.Original, d.Amended)).Should().Equal(
            (cancelledOn, ArrangementCashFlowComponent.Fee, 0m, 1_000m),
            (y1, ArrangementCashFlowComponent.Fee, 4_600m, 4_100m),
            (y2, ArrangementCashFlowComponent.Fee, 1_600m, 600m));
        // The agency fee is paid the same day but did not change, so the cancellation does not claim it.
        history.GoverningRevisions.Where(g => g.Date == y1 && g.Component == ArrangementCashFlowComponent.Fee).Select(g => (g.ComponentId, g.RevisionId))
            .Should().BeEquivalentTo([("agency", "original"), ("undrawn", "rev-1")]);
        history.TermsInForce!.Commitment!.TotalCancelled.Should().Be(200_000m);
        loan.DelayedDraw!.Reductions.Should().BeNull();

        // Only 300,000 is not used by a draw; cancelling more is refused with the reason.
        FinancialArrangementRevisions.Reconstruct(new(loan, OriginalRecorded, [recorded with { Amendment = recorded.Amendment with { CancelCommitment = 300_000.01m } }]))
            .Diagnostics.Should().Contain(d => d.Code == "CommitmentReductionsExceedUndrawn");
    }

    private static CashFlowCurveSnapshot Curve(decimal rate)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2027, 12, 31), rate)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(
            new(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR", null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded),
            new(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
    }
}
