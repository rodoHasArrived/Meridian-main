using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Period comparison and obligation ladder. Every expected amount is worked by hand from the
/// stated terms in the comment beside it; nothing is derived by calling the builder or engine.
/// 30/360 annual periods have an accrual fraction of exactly one.
/// </summary>
public sealed class FinancialArrangementObligationTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 1, 23, 59, 59, TimeSpan.Zero);
    private static readonly Guid CurveId = Guid.Parse("0d0b5f39-7f43-4ac9-9a1c-0f4c3b1f8e21");
    private static readonly Guid CurveVersionId = Guid.Parse("9b2d7d1e-55a4-4d1b-8a35-3cf1b6f4e0a7");

    private static FinancialArrangementDefinition Bullet(string name = "Bullet", string currency = "USD", decimal principal = 100_000m,
        decimal ratePercent = 6m, DateOnly? maturity = null) => new(
        FinancialArrangementTemplates.FixedRateBullet, name, currency, Start, maturity ?? Y2, principal, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: ratePercent);

    private static FinancialArrangementDefinition Amortizing(string name = "Amortizing") => Bullet(name) with
    {
        TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
        Repayment = new(ArrangementRepaymentKind.EqualPrincipal)
    };

    private static FinancialArrangementDefinition Floater(decimal? observedFixingPercent) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Floater", "USD", Start, new DateOnly(2026, 7, 1), 100_000m, 3,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 1m, Fixings: observedFixingPercent is { } f ? [new ArrangementRateFixing(Start, f, "synthetic-fixing-feed")] : null));

    [Fact]
    public void Coverage_ReopenedAmortizingLoan_UsesOpeningBalancesAndKeepsFullDeficit()
    {
        var contract = Amortizing() with { Perspective = ArrangementPerspective.Borrower, MaturityDate = Start.AddYears(5) };
        var request = new FinancialArrangementPreviewRequest(contract, Start, Cutoff);
        var packet = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));
        var replay = FinancialArrangementEvidence.Replay(packet);
        replay.Verified.Should().BeTrue();
        var ladder = FinancialArrangementObligations.Ladder(new([replay.Packet!.Request.Definition], Start));
        var result = FinancialArrangementCoverage.Analyze(ladder, [new("USD", Start, "0")]);

        result.IsComplete.Should().BeTrue();
        result.GrantsTransactionAuthority.Should().BeFalse();
        var usd = result.Currencies.Single();
        usd.Days.Skip(1).Select(d => d.Interest).Should().Equal(6000m, 4800m, 3600m, 2400m, 1200m);
        usd.Days.Sum(d => d.Principal).Should().Be(100000m);
        usd.FirstShortfall.Should().Be(Y1);
        usd.AdditionalOpeningCash.Should().Be(118000m);
        usd.PeakShortfallDate.Should().Be(Start.AddYears(5));
    }

    [Fact]
    public void Coverage_NativeCashCannotCrossCurrenciesOrUseReverseInterest()
    {
        var usd = Bullet(ratePercent: -1m) with { Perspective = ArrangementPerspective.Borrower };
        var eur = Bullet(currency: "EUR") with { Perspective = ArrangementPerspective.Borrower };
        var ladder = FinancialArrangementObligations.Ladder(new([usd, eur], Start));
        var result = FinancialArrangementCoverage.Analyze(ladder, [new("USD", Start, "99999.99999999"), new("EUR", Start, "120000")]);
        result.Currencies[0].Currency.Should().Be("EUR");
        result.Currencies[0].Days.Last().Headroom.Should().Be(8000m);
        result.Currencies[0].FirstShortfall.Should().BeNull();
        result.Currencies[1].AdditionalOpeningCash.Should().Be(0.00000001m);
        result.Currencies[1].FirstShortfall.Should().Be(Y2);
        FinancialArrangementCoverage.Analyze(ladder, [new("USD", Start, "0")]).Currencies.Should().BeEmpty();
    }

    [Fact]
    public void Coverage_FloaterSeparatesObservedAndProjectedServiceAndRefusesMissingCurve()
    {
        var request = new FinancialArrangementObligationLadderRequest([Floater(4m) with { Perspective = ArrangementPerspective.Borrower }],
            Start, Cutoff, ArrangementLadderBucket.Year, CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);
        ArrangementFunding[] cash = [new("USD", Start, "1250")];
        FinancialArrangementCoverage.Analyze(FinancialArrangementObligations.Ladder(request), cash).IsComplete.Should().BeFalse();
        var ladder = FinancialArrangementObligations.Ladder(request, curves: [Curve("USD")]);
        var usd = FinancialArrangementCoverage.Analyze(ladder, cash).Currencies.Single();
        usd.Days[1].Contractual.Should().Be(1250m);
        usd.Days[1].Headroom.Should().Be(0m);
        usd.Days[2].ProjectedFromCurve.Should().Be(1263.88888889m);
        usd.Days[2].Contractual.Should().Be(100000m);
        usd.AdditionalOpeningCash.Should().Be(101263.88888889m);
    }

    [Theory]
    [InlineData("USD", 0, "1", "DuplicateFunding")]
    [InlineData("USD", 1, "0", "FundingAmount")]
    [InlineData("USD", 1, "-1", "FundingAmount")]
    [InlineData("USD", 1, "0.000000001", "FundingAmount")]
    [InlineData("USD", 1, "1e3", "FundingAmount")]
    [InlineData("GBP", 1, "1", "FundingCurrency")]
    [InlineData("USD", -1, "1", "FundingDate")]
    [InlineData("USD", 3, "1", "FundingDate")]
    public void Coverage_InvalidFundingNeverProducesPartialResults(string currency, int year, string amount, string code)
    {
        var ladder = FinancialArrangementObligations.Ladder(new([Bullet() with { Perspective = ArrangementPerspective.Borrower }], Start));
        var result = FinancialArrangementCoverage.Analyze(ladder, [new("USD", Start, "0"), new(currency, Start.AddYears(year), amount)]);
        result.Diagnostics.Single().Code.Should().Be(code);
        result.Currencies.Should().BeEmpty();
    }

    [Fact]
    public void Coverage_StressesOneContributionAtATimeAndDoesNotHideAnInterimBreach()
    {
        var ladder = FinancialArrangementObligations.Ladder(new([Bullet() with { Perspective = ArrangementPerspective.Borrower }],
            Start, Bucket: ArrangementLadderBucket.Year));
        var result = FinancialArrangementCoverage.Analyze(ladder,
            [new("USD", Y1.AddDays(1), "110000"), new("USD", Start, "0"), new("USD", Y1, "6000")]);
        var usd = result.Currencies.Single();
        usd.AdditionalOpeningCash.Should().Be(0);
        usd.Days.Select(d => d.Headroom).Should().Equal(0m, 0m, 110000m, 4000m);
        // Without the early 6,000, the gap is 6,000 before the later contribution, only 2,000 at maturity.
        usd.Days.Select(d => d.ExtraCashIfFundingMissed).Should().Equal((decimal?)null, 6000m, 106000m, null);
    }

    [Fact]
    public void Coverage_RejectsLendersAndHonorsCancellation()
    {
        var ladder = FinancialArrangementObligations.Ladder(new([Bullet()], Start));
        FinancialArrangementCoverage.Analyze(ladder, []).Diagnostics.Single().Code.Should().Be("BorrowersOnly");
        Assert.Throws<OperationCanceledException>(() => FinancialArrangementCoverage.Analyze(ladder, [], new CancellationToken(true)));
    }

    [Fact]
    public void Period_comparison_shows_when_amortization_pays_more_early_and_less_in_total()
    {
        // Bullet: 2027 interest 6,000; 2028 interest 6,000 + principal 100,000.
        // Equal principal over two years: 2027 interest 6,000 + principal 50,000; 2028 interest 3,000 (6% of 50,000) + principal 50,000.
        // Deltas (amortizing − bullet): 2027 principal +50,000; 2028 interest −3,000 and principal −50,000.
        // Cumulative: +50,000 after 2027, −3,000 after 2028, so the sign changes in 2028 and the total saving is 3,000 of interest.
        var result = FinancialArrangementObligations.ComparePeriods(new([Bullet(), Amortizing()]));

        result.IsComplete.Should().BeTrue();
        result.IsHypothetical.Should().BeTrue();
        result.IsFairValue.Should().BeFalse();
        result.Periods.Select(p => p.Date).Should().Equal(Y1, Y2);
        result.Periods[0].Amounts[0].Should().Be(new ArrangementPeriodAmounts(6_000m, 0m, 0m));
        result.Periods[0].Amounts[1].Should().Be(new ArrangementPeriodAmounts(6_000m, 50_000m, 0m));
        result.Periods[0].Deltas[0].Should().BeNull("the first alternative is the baseline");
        result.Periods[0].Deltas[1].Should().Be(new ArrangementPeriodAmounts(0m, 50_000m, 0m));
        result.Periods[1].Deltas[1].Should().Be(new ArrangementPeriodAmounts(-3_000m, -50_000m, 0m));
        result.Periods.Select(p => p.CumulativeNetDelta[1]).Should().Equal(50_000m, -3_000m);

        var reconciliation = result.Reconciliations.Should().ContainSingle().Subject;
        reconciliation.Reconciles.Should().BeTrue();
        reconciliation.InterestDelta.Should().Be(-3_000m);
        reconciliation.PrincipalDelta.Should().Be(0m);
        reconciliation.NetDelta.Should().Be(-3_000m);
        reconciliation.TotalsPaymentsDelta.Should().Be(-3_000m, "the two-year amortizing total is 109,000 against the bullet's 112,000");
        reconciliation.FirstDivergenceDate.Should().Be(Y1);
        reconciliation.CumulativeSignChanges.Should().Equal(Y2);
        reconciliation.LargestCumulativeExcess.Should().Be(50_000m);
        reconciliation.LargestCumulativeExcessDate.Should().Be(Y1);
        reconciliation.LargestCumulativeShortfall.Should().Be(-3_000m);
        reconciliation.LargestCumulativeShortfallDate.Should().Be(Y2);
    }

    [Fact]
    public void Period_comparison_places_an_upfront_fee_on_the_start_date_and_keeps_it_out_of_principal()
    {
        // 1% of 100,000 = 1,000 on the start date; interest and principal are identical to the baseline bullet.
        var withFee = Bullet("Bullet with fee") with { Fees = [new("origination", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, 1m)] };

        var result = FinancialArrangementObligations.ComparePeriods(new([Bullet(), withFee]));

        result.IsComplete.Should().BeTrue();
        result.Periods.Select(p => p.Date).Should().Equal(Start, Y1, Y2);
        result.Periods[0].Amounts[0].Should().Be(new ArrangementPeriodAmounts(0m, 0m, 0m), "the baseline owes nothing on the start date");
        result.Periods[0].Deltas[1].Should().Be(new ArrangementPeriodAmounts(0m, 0m, 1_000m));
        result.Periods.Skip(1).Should().OnlyContain(p => p.Deltas[1]!.Net == 0m);
        var reconciliation = result.Reconciliations.Single();
        reconciliation.FeesDelta.Should().Be(1_000m);
        reconciliation.PrincipalDelta.Should().Be(0m);
        reconciliation.CumulativeSignChanges.Should().BeEmpty();
        reconciliation.FirstDivergenceDate.Should().Be(Start);
    }

    [Fact]
    public void Borrower_period_comparison_reports_payments_as_positive_like_the_summary_totals()
    {
        var result = FinancialArrangementObligations.ComparePeriods(new([
            Bullet() with { Perspective = ArrangementPerspective.Borrower },
            Amortizing() with { Perspective = ArrangementPerspective.Borrower }]));

        result.IsComplete.Should().BeTrue();
        result.Periods[1].Amounts[0].Should().Be(new ArrangementPeriodAmounts(6_000m, 100_000m, 0m));
        result.Reconciliations.Single().NetDelta.Should().Be(-3_000m);
    }

    [Fact]
    public void Period_comparison_refuses_currency_mixing_and_withholds_partial_explanations()
    {
        var mixed = FinancialArrangementObligations.ComparePeriods(new([Bullet(), Bullet("EUR bullet", "EUR")]));
        mixed.Periods.Should().BeEmpty();
        mixed.Summary.Diagnostics.Should().Contain(d => d.Code == "CurrencyMismatch");
        mixed.IsComplete.Should().BeFalse();

        // No fixing and no curve: the floater cannot be calculated, so no period is explained for anyone.
        var partial = FinancialArrangementObligations.ComparePeriods(new([Bullet(), Floater(null) with { MaturityDate = Y2 }]));
        partial.Periods.Should().BeEmpty();
        partial.Reconciliations.Should().BeEmpty();
        partial.Diagnostics.Should().Contain(d => d.Code == "PeriodComparisonIncomplete" && d.Severity == ArrangementDiagnosticSeverity.Error);
    }

    [Fact]
    public void Ladder_keeps_native_currencies_and_directions_and_adds_advances_for_forward_starts()
    {
        // As of the common start date (Month buckets):
        //  [0] Lender USD bullet 100,000 at 6%: advance −100,000 (Jan 2026); +6,000 (Jan 2027); +6,000 +100,000 (Jan 2028). Net +12,000.
        //  [1] Borrower USD floater 200,000, 4% observed + 2% spread, Act/360, 90 days: proceeds +200,000 (Jan 2026);
        //      interest 200,000 × 6% × 90/360 = 3,000 and principal 200,000 paid (Apr 2026). Net −3,000.
        //  [2] Lender EUR bullet 50,000 at 4% for one year: advance −50,000; +2,000 +50,000 (Jan 2027). Net +2,000.
        // USD Jan 2026 nets −100,000 + 200,000 = +100,000; USD contractual net 12,000 − 3,000 = 9,000. EUR net 2,000.
        var floater = new FinancialArrangementDefinition(FinancialArrangementTemplates.FloatingRateLoan, "Borrowed floater", "USD", Start,
            new DateOnly(2026, 4, 1), 200_000m, 0, DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
            Floating: new("SYNTH-SOFR", 2m, Fixings: [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")]),
            Perspective: ArrangementPerspective.Borrower);
        var request = new FinancialArrangementObligationLadderRequest(
            [Bullet(), floater, Bullet("EUR note", "EUR", 50_000m, 4m, Y1)], Start, Cutoff);

        var ladder = FinancialArrangementObligations.Ladder(request);

        ladder.IsComplete.Should().BeTrue();
        ladder.IsSettledCash.Should().BeFalse();
        ladder.GrantsTransactionAuthority.Should().BeFalse();
        ladder.Diagnostics.Should().Contain(d => d.Code == "MultipleCurrenciesNotCombined");
        ladder.Sources.Select(s => s.NetCash).Should().Equal(12_000m, -3_000m, 2_000m);
        ladder.Sources.Select(s => s.AdvanceAmount).Should().Equal(-100_000m, 200_000m, -50_000m);
        ladder.Rows.Should().OnlyContain(r => r.Certainty == ArrangementObligationCertainty.Contractual);

        var usdJan = ladder.Rows.Single(r => r.Currency == "USD" && r.BucketStart == Start);
        usdJan.Advances.Should().Be(100_000m);
        usdJan.Receipts.Should().Be(200_000m);
        usdJan.Payments.Should().Be(100_000m);
        usdJan.BucketEnd.Should().Be(new DateOnly(2026, 1, 31));
        var usdApr = ladder.Rows.Single(r => r.Currency == "USD" && r.BucketStart == new DateOnly(2026, 4, 1));
        usdApr.Interest.Should().Be(-3_000m);
        usdApr.Principal.Should().Be(-200_000m);
        usdApr.Net.Should().Be(-203_000m);
        ladder.Rows.Single(r => r.Currency == "EUR" && r.BucketStart == Y1).Net.Should().Be(52_000m);

        ladder.CurrencyTotals.Select(t => (t.Currency, t.Net, t.ProjectedNet)).Should().Equal(("EUR", 2_000m, 0m), ("USD", 9_000m, 0m));
        ladder.Lines.Where(l => l.ArrangementIndex == 1 && l.Component == ArrangementObligationComponent.Interest)
            .Should().ContainSingle(l => l.Basis == "Fixing:2026-01-01:synthetic-fixing-feed");
    }

    [Fact]
    public void Ladder_labels_curve_dependent_interest_as_projected_and_observed_fixings_as_contractual()
    {
        // 100,000 lender floater, 1% spread, quarterly; 4% observed for the first reset, 4% pinned curve afterwards.
        // Jan–Apr 2026: 100,000 × 5% × 90/360 = 1,250 (contractual, observed).
        // Apr–Jul 2026: 100,000 × 5% × 91/360 = 1,263.888… → 1,263.88888889 (projected from the curve).
        var request = new FinancialArrangementObligationLadderRequest([Floater(4m)], Start, Cutoff, ArrangementLadderBucket.Quarter,
            CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);

        var ladder = FinancialArrangementObligations.Ladder(request, curves: [Curve("USD")]);

        ladder.IsComplete.Should().BeTrue();
        ladder.Rows.Select(r => (r.BucketStart, r.Certainty, r.Net)).Should().Equal(
            (new DateOnly(2026, 1, 1), ArrangementObligationCertainty.Contractual, -100_000m),
            (new DateOnly(2026, 4, 1), ArrangementObligationCertainty.Contractual, 1_250m),
            (new DateOnly(2026, 7, 1), ArrangementObligationCertainty.Contractual, 100_000m),
            (new DateOnly(2026, 7, 1), ArrangementObligationCertainty.ProjectedFromCurve, 1_263.88888889m));
        ladder.Rows[1].BucketEnd.Should().Be(new DateOnly(2026, 6, 30));
        var total = ladder.CurrencyTotals.Single();
        total.ContractualNet.Should().Be(1_250m);
        total.ProjectedNet.Should().Be(1_263.88888889m);
    }

    [Fact]
    public void Ladder_labels_principal_projected_when_it_repays_curve_dependent_capitalized_interest()
    {
        // Full-PIK 100,000 lender floater, 1% spread, all-in floor 0%, quarterly; 4% observed for the first reset, 4% pinned curve afterwards.
        // Jan–Apr 2026: 100,000 × 5% × 90/360 = 1,250 capitalized (observed) → balance 101,250.
        // Apr–Jul 2026: 101,250 × 5% × 91/360 = 1,279.6875 capitalized (projected from the curve).
        // 1 July repays 102,529.6875, which depends on the curve through the second capitalization.
        var definition = Floater(4m) with { Floating = Floater(4m).Floating! with { Floor = 0m }, CapitalizedInterest = new(100m) };
        var request = new FinancialArrangementObligationLadderRequest([definition], Start, Cutoff, ArrangementLadderBucket.Quarter,
            CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);

        var ladder = FinancialArrangementObligations.Ladder(request, curves: [Curve("USD")]);

        ladder.IsComplete.Should().BeTrue();
        var principal = ladder.Lines.Single(l => l.Component == ArrangementObligationComponent.Principal);
        principal.CashAmount.Should().Be(102_529.6875m);
        principal.Certainty.Should().Be(ArrangementObligationCertainty.ProjectedFromCurve);
        var total = ladder.CurrencyTotals.Single();
        total.ContractualNet.Should().Be(-100_000m);
        total.ProjectedNet.Should().Be(102_529.6875m);
    }

    [Fact]
    public void Ladder_labels_a_coupon_projected_when_a_later_reset_in_the_same_period_uses_the_curve()
    {
        // One January–April period (single-period loan) with an observed 4% fixing on 1 January and a
        // reset on 1 February that is after the 15 January as-of date. The engine prices
        // 1 Feb–1 Apr from the pinned 4% curve, so the coupon depends on the curve even though the
        // builder's rate basis names only the January fixing. 100,000 × 5% × 90/360 = 1,250 in total.
        var definition = Floater(4m) with
        {
            MaturityDate = new DateOnly(2026, 4, 1),
            PaymentMonths = 0,
            Floating = new("SYNTH-SOFR", 1m, Fixings: [
                new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed"),
                new ArrangementRateFixing(new DateOnly(2026, 2, 1), 9m, "synthetic-fixing-feed")])
        };
        var request = new FinancialArrangementObligationLadderRequest([definition], new DateOnly(2026, 1, 15), Cutoff,
            CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);

        var ladder = FinancialArrangementObligations.Ladder(request, curves: [Curve("USD")]);

        ladder.IsComplete.Should().BeTrue();
        var interest = ladder.Lines.Single(l => l.Component == ArrangementObligationComponent.Interest);
        interest.CashAmount.Should().Be(1_250m, "the 9% value dated after the as-of date is not an observation and is not used");
        interest.Basis.Should().StartWith("Fixing:2026-01-01", "the builder's basis text names only the observed fixing");
        interest.Certainty.Should().Be(ArrangementObligationCertainty.ProjectedFromCurve);
        ladder.CurrencyTotals.Single().ProjectedNet.Should().Be(1_250m);
    }

    [Fact]
    public void Ladder_uses_only_pinned_curves_in_each_arrangements_own_currency()
    {
        // The only pinned curve is EUR, so the USD floater's April reset has no curve and the floater is excluded.
        var request = new FinancialArrangementObligationLadderRequest([Floater(4m)], Start, Cutoff,
            CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);

        var ladder = FinancialArrangementObligations.Ladder(request, curves: [Curve("EUR")]);

        ladder.Sources.Single().Included.Should().BeFalse();
        ladder.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Ladder_excludes_an_uncalculable_arrangement_instead_of_substituting_a_zero_rate()
    {
        var request = new FinancialArrangementObligationLadderRequest([Bullet(), Floater(null)], Start, Cutoff);

        var ladder = FinancialArrangementObligations.Ladder(request);

        ladder.IsComplete.Should().BeFalse();
        ladder.Diagnostics.Should().Contain(d => d.Code == "ArrangementExcluded");
        var excluded = ladder.Sources[1];
        excluded.Included.Should().BeFalse();
        excluded.NetCash.Should().BeNull();
        excluded.Diagnostics.Should().Contain(d => d.Severity == ArrangementDiagnosticSeverity.Error);
        ladder.Lines.Should().NotContain(l => l.ArrangementIndex == 1);
        ladder.CurrencyTotals.Single().Net.Should().Be(12_000m, "only the bullet is included: −100,000 + 112,000");
    }

    [Fact]
    public void Ladder_after_the_start_excludes_the_past_advance_and_lists_an_unexercised_call()
    {
        // As of mid-2026 the advance has happened: only 6,000 (2027) and 106,000 (2028) remain, annual buckets.
        var callable = Bullet() with { Calls = [new ArrangementCallProvision(Y1, 102m)] };
        var request = new FinancialArrangementObligationLadderRequest([callable], new DateOnly(2026, 6, 1), Bucket: ArrangementLadderBucket.Year);

        var ladder = FinancialArrangementObligations.Ladder(request);

        ladder.IsComplete.Should().BeTrue();
        var source = ladder.Sources.Single();
        source.AdvanceAmount.Should().BeNull();
        source.NetCash.Should().Be(112_000m);
        source.ExcludedContingencies.Should().ContainSingle().Which.Should().Contain("2027-01-01").And.Contain("not exercised");
        ladder.Rows.Select(r => (r.BucketStart, r.BucketEnd, r.Net)).Should().Equal(
            (Y1, new DateOnly(2027, 12, 31), 6_000m), (Y2, new DateOnly(2028, 12, 31), 106_000m));
        ladder.Lines.Should().NotContain(l => l.Component == ArrangementObligationComponent.Advance);
    }

    [Fact]
    public void Ladder_requires_an_explicit_as_of_date_and_a_bounded_population()
    {
        FinancialArrangementObligations.Ladder(new([Bullet()])).Diagnostics.Should().Contain(d => d.Code == "AsOfDateRequired");
        FinancialArrangementObligations.Ladder(new([], Start)).Diagnostics.Should().Contain(d => d.Code == "ArrangementsCount");
        FinancialArrangementObligations.Ladder(new(Enumerable.Repeat(Bullet(), 26).ToArray(), Start))
            .Diagnostics.Should().Contain(d => d.Code == "ArrangementsCount");
        FinancialArrangementObligations.Ladder(new([Bullet()], Start, Bucket: (ArrangementLadderBucket)9))
            .Rows.Should().BeEmpty();
    }

    private static CashFlowCurveSnapshot Curve(string currency)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), .04m)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var definition = new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, currency, "SYNTH-SOFR",
            null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded);
        var version = new SecurityCurveVersionDto(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points));
        return new(definition, version);
    }
}
