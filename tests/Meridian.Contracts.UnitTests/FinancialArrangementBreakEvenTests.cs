using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Break-even terms between two hypothetical offers. Expected values are worked by hand from the
/// stated terms and the documented analytical present value (annual compounding, Act/365F years);
/// the 2026-01-01 to 2027-01-01 and 2028-01-01 dates are exactly 365 and 730 days, so they discount
/// over one and two whole years.
/// </summary>
public sealed class FinancialArrangementBreakEvenTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);

    private static FinancialArrangementDefinition Bullet(decimal ratePercent, decimal? upfrontFeePercent = null) => new(
        FinancialArrangementTemplates.FixedRateBullet, $"Bullet {ratePercent}%", "USD", Start, Y2, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: ratePercent,
        Fees: upfrontFeePercent is { } fee ? [new ArrangementFee("arrangement-fee", ArrangementFeeKind.Upfront, ArrangementFeeBasis.PercentOfOriginalPrincipal, fee)] : null);

    private static FinancialArrangementDefinition QuarterFixed(decimal ratePercent) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Quarter fixed", "USD", Start, new DateOnly(2026, 4, 1), 200_000m, 0,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: ratePercent);

    private static FinancialArrangementDefinition QuarterFloating(decimal spreadPercent, decimal? capPercent = null) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Quarter floater", "USD", Start, new DateOnly(2026, 4, 1), 200_000m, 0,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", spreadPercent, Cap: capPercent, Fixings: [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")]));

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static FinancialArrangementBreakEven Solve(FinancialArrangementDefinition baseline, FinancialArrangementDefinition alternative,
        ArrangementBreakEvenTerm term, decimal? discountPercent = 6m)
        => FinancialArrangementBreakEvenSolver.Solve(new(baseline, alternative, term, discountPercent, discountPercent is null ? null : ArrangementRateUnit.Percent));

    [Fact]
    public void Solves_the_coupon_that_absorbs_a_competing_upfront_fee()
    {
        // Baseline at a 6% discount rate: 1,000 fee today + 6,000/1.06 + 106,000/1.06² = 101,000.
        // Alternative c with no fee: 100,000·c·(1/1.06 + 1/1.06²) + 100,000/1.06² = 101,000
        //   → c = 6% + 1,000 / (100,000 × 1.833392666429) = 6.5454369%.
        var baseline = Bullet(6m, upfrontFeePercent: 1m);
        var alternative = Bullet(6m);

        var result = Solve(baseline, alternative, ArrangementBreakEvenTerm.FixedRate);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Unit.Should().Be("Percent");
        result.StatedValue.Should().Be(6m);
        result.SolvedValue!.Value.Should().BeApproximately(6.5454369m, 0.00001m);
        result.ChangeFromStated!.Value.Should().BeApproximately(0.5454369m, 0.00001m);
        result.BaselinePresentValue!.Value.Should().BeApproximately(101_000m, 0.0001m);
        result.AlternativePresentValue!.Value.Should().BeApproximately(100_000m, 0.0001m);
        Math.Abs(result.Residual!.Value).Should().BeLessThanOrEqualTo(result.Tolerance!.Value);
        result.Tolerance.Should().Be(0.02m, "two cash payment dates, a cent each");
        result.SolvedDefinition!.FixedRate.Should().Be(result.SolvedValue);
        result.SolvedDefinitionHash.Should().Be(FinancialArrangementBuilder.Hash(result.SolvedDefinition));
        alternative.FixedRate.Should().Be(6m, "the input definition is never changed");
        result.IsFairValue.Should().BeFalse();
        result.IsHypothetical.Should().BeTrue();
        result.DiscountRateFraction.Should().Be(0.06m);
    }

    [Fact]
    public void Solved_coupon_recalculates_to_the_hand_computed_cash()
    {
        // The exact break-even is 0.06 + 0.011236 / 2.06 = 0.0654543689320388…, reported to sixteen decimal
        // places of a fraction; 100,000 × 0.0654543689320388 = 6,545.43689320388 in both years.
        var result = Solve(Bullet(6m, upfrontFeePercent: 1m), Bullet(6m), ArrangementBreakEvenTerm.FixedRate);
        var preview = FinancialArrangementBuilder.Preview(new(result.SolvedDefinition!));

        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount)
            .Should().HaveCount(2).And.OnlyContain(amount => Math.Abs(amount - 6_545.43689320388m) <= 0.00000001m);
    }

    [Fact]
    public void A_billion_principal_solve_stays_within_the_cent_bound()
    {
        // The same 6%-with-1%-fee fixture scaled to 1,000,000,000. At ten decimals of a fraction the rounding
        // alone moved discounted payments by about 0.059, above the 0.02 bound; the solve must refine instead.
        var baseline = Bullet(6m, upfrontFeePercent: 1m) with { Principal = 1_000_000_000m };
        var alternative = Bullet(6m) with { Principal = 1_000_000_000m };

        var result = Solve(baseline, alternative, ArrangementBreakEvenTerm.FixedRate);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.SolvedValue!.Value.Should().BeApproximately(6.5454368932m, 0.0000000001m);
        Math.Abs(result.Residual!.Value).Should().BeLessThanOrEqualTo(result.Tolerance!.Value);
        result.Diagnostics.Should().NotContain(d => d.Code == "BreakEvenResidualAboveTolerance");
    }

    [Fact]
    public void Solves_the_upfront_fee_that_compensates_a_lower_coupon()
    {
        // 6% vs 5.5%: fee = 100,000 × 0.5% × (1/1.06 + 1/1.06²) = 916.6963 → 916.70 at the cent.
        var result = Solve(Bullet(6m), Bullet(5.5m), ArrangementBreakEvenTerm.UpfrontFee);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.Unit.Should().Be("USD");
        result.SolvedValue.Should().Be(916.70m);
        result.SolvedDefinition!.Fees.Should().ContainSingle(f => f.FeeId == FinancialArrangementBreakEvenSolver.UpfrontFeeId
            && f.Kind == ArrangementFeeKind.Upfront && f.Basis == ArrangementFeeBasis.FixedAmount && f.Amount == 916.70m);
        result.Residual!.Value.Should().BeApproximately(0.0037m, 0.0001m, "916.70 − 916.6963 of fee rounding");
    }

    [Theory]
    [InlineData("USD", "916.70", "0.0036667854", "0.03")]
    [InlineData("JPY", "917", "0.3036667854", "3")]
    [InlineData("BYR", "917", "0.3036667854", "3")]
    [InlineData("KWD", "916.696", "-0.0003332146", "0.003")]
    [InlineData("CLF", "916.6963", "-0.0000332146", "0.0003")]
    [InlineData("jpy", "917", "0.3036667854", "3")]
    public void The_solved_fee_is_a_whole_minor_unit_and_the_bound_is_one_unit_per_cash_date(string currency, string fee, string residual, string tolerance)
    {
        // The gap is 500 × (1/1.06 + 1/1.06²) = 916.6963332146. The solved terms pay on three dates: the fee, then two years.
        var result = Solve(Bullet(6m) with { Currency = currency }, Bullet(5.5m) with { Currency = currency }, ArrangementBreakEvenTerm.UpfrontFee);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.SolvedValue.Should().Be(Number(fee));
        result.SolvedDefinition!.Fees.Should().ContainSingle(f => f.Amount == Number(fee));
        result.Residual!.Value.Should().BeApproximately(Number(residual), 0.00000001m);
        result.Tolerance.Should().Be(Number(tolerance));
    }

    [Theory]
    [InlineData("USD", "0.02")]
    [InlineData("JPY", "2")]
    [InlineData("KWD", "0.002")]
    [InlineData("CLF", "0.0002")]
    public void A_solved_coupon_does_not_depend_on_the_currency_and_stays_within_its_bound(string currency, string tolerance)
    {
        // The billion-principal fixture above; only the bound follows the currency.
        var baseline = Bullet(6m, upfrontFeePercent: 1m) with { Principal = 1_000_000_000m, Currency = currency };
        var result = Solve(baseline, Bullet(6m) with { Principal = 1_000_000_000m, Currency = currency }, ArrangementBreakEvenTerm.FixedRate);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.SolvedValue!.Value.Should().BeApproximately(6.5454368932m, 0.0000000001m);
        result.Tolerance.Should().Be(Number(tolerance));
        Math.Abs(result.Residual!.Value).Should().BeLessThan(0.0001m);
    }

    [Theory]
    [InlineData("USD", "by 0.37;")]
    [InlineData("KWD", "by 0.367;")]
    [InlineData("JPY", null)]
    public void A_gap_too_small_to_pay_needs_no_fee(string currency, string? excess)
    {
        // 1,000 at 6.02% costs 0.2 × (1/1.06 + 1/1.06²) = 0.3667 more than at 6%: payable in cents or fils, not in yen.
        FinancialArrangementDefinition Small(decimal rate) => Bullet(rate) with { Principal = 1_000m, Currency = currency };
        var result = Solve(Small(6m), Small(6.02m), ArrangementBreakEvenTerm.UpfrontFee);

        if (excess is not null)
        {
            result.Diagnostics.Should().ContainSingle(d => d.Code == "BreakEvenNoNonnegativeFee").Which.Message.Should().Contain(excess);
            return;
        }
        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.SolvedValue!.Value.ToString(CultureInfo.InvariantCulture).Should().Be("0");
        result.SolvedDefinition.Should().BeEquivalentTo(Small(6.02m));
    }

    [Fact]
    public void Evidence_saved_with_a_fee_solved_to_two_decimals_still_verifies()
    {
        // 916.70 is what the solver gave a yen loan before it used the currency's minor unit. The saved loan states it as an amount.
        var loan = Bullet(5.5m) with
        {
            Currency = "JPY",
            Fees = [new ArrangementFee(FinancialArrangementBreakEvenSolver.UpfrontFeeId, ArrangementFeeKind.Upfront, ArrangementFeeBasis.FixedAmount, 916.70m)]
        };
        var request = new FinancialArrangementPreviewRequest(loan);
        var replay = FinancialArrangementEvidence.Replay(FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request), "en-US"));

        replay.Verified.Should().BeTrue(string.Join("; ", replay.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void Solves_the_floating_spread_that_matches_a_fixed_quarter()
    {
        // Fixed 6.5% × 200,000 × 90/360 = 3,250. Floating (4% + s) × 200,000 × 90/360 = 3,250 → s = 2.5%.
        var result = Solve(QuarterFixed(6.5m), QuarterFloating(2m), ArrangementBreakEvenTerm.FloatingSpread, discountPercent: 5m);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.SolvedValue!.Value.Should().BeApproximately(2.5m, 0.000001m);
        result.SolvedDefinition!.Floating!.Fixings.Should().ContainSingle(f => f.Rate == 4m && f.Source == "synthetic-fixing-feed");
        Math.Abs(result.Residual!.Value).Should().BeLessThanOrEqualTo(0.01m);
    }

    [Fact]
    public void Expresses_the_solved_rate_in_the_alternatives_own_unit()
    {
        var alternative = Bullet(6m) with { RateUnit = ArrangementRateUnit.BasisPoints, FixedRate = 600m };

        var result = Solve(Bullet(6m, upfrontFeePercent: 1m), alternative, ArrangementBreakEvenTerm.FixedRate);

        result.Unit.Should().Be("BasisPoints");
        result.SolvedValue!.Value.Should().BeApproximately(654.54369m, 0.001m);
    }

    [Fact]
    public void A_binding_cap_leaves_no_break_even_in_range()
    {
        // Baseline 8% fixed = 4,000; an all-in cap of 5% limits the floater to 2,500 at any spread.
        var result = Solve(QuarterFixed(8m), QuarterFloating(2m, capPercent: 5m), ArrangementBreakEvenTerm.FloatingSpread);

        result.IsSolved.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == "BreakEvenAboveSearchRange");
        result.SolvedDefinition.Should().BeNull();
    }

    [Fact]
    public void An_alternative_dearer_even_at_zero_coupon_has_no_break_even_rate()
    {
        // Alternative at 0% still costs 5,000 + 100,000/1.06² = 93,999.64 > baseline 1,000/1.06 + 101,000/1.06² = 90,834.82.
        var result = Solve(Bullet(1m), Bullet(1m, upfrontFeePercent: 5m), ArrangementBreakEvenTerm.FixedRate);

        result.Diagnostics.Should().Contain(d => d.Code == "BreakEvenBelowSearchRange");
        result.SolvedValue.Should().BeNull();
    }

    [Fact]
    public void A_dearer_alternative_has_no_nonnegative_fee()
    {
        var result = Solve(Bullet(6m), Bullet(7m), ArrangementBreakEvenTerm.UpfrontFee);

        result.Diagnostics.Should().Contain(d => d.Code == "BreakEvenNoNonnegativeFee");
        result.SolvedValue.Should().BeNull();
    }

    public static TheoryData<string, FinancialArrangementDefinition, FinancialArrangementDefinition, ArrangementBreakEvenTerm, decimal?, string> Refusals() => new()
    {
        { "different principal", Bullet(6m), Bullet(6m) with { Principal = 90_000m }, ArrangementBreakEvenTerm.FixedRate, 6m, "FundingMismatch" },
        { "different start", Bullet(6m), Bullet(6m) with { StartDate = new DateOnly(2026, 2, 1) }, ArrangementBreakEvenTerm.FixedRate, 6m, "FundingMismatch" },
        { "different currency", Bullet(6m), Bullet(6m) with { Currency = "EUR" }, ArrangementBreakEvenTerm.FixedRate, 6m, "CurrencyMismatch" },
        { "different perspective", Bullet(6m), Bullet(6m) with { Perspective = ArrangementPerspective.Borrower }, ArrangementBreakEvenTerm.FixedRate, 6m, "PerspectiveMismatch" },
        { "no discount rate", Bullet(6m), Bullet(6m), ArrangementBreakEvenTerm.FixedRate, null, "DiscountRateRequired" },
        { "spread on a fixed alternative", Bullet(6m), Bullet(6m), ArrangementBreakEvenTerm.FloatingSpread, 6m, "BreakEvenTermNotApplicable" },
        { "rate on a floating alternative", QuarterFixed(6m), QuarterFloating(2m), ArrangementBreakEvenTerm.FixedRate, 6m, "BreakEvenTermNotApplicable" },
        { "revised alternative", Bullet(6m), Bullet(6m) with { RateRevisions = [new ArrangementRateRevision(new DateOnly(2027, 1, 1), 7m, "synthetic")] },
            ArrangementBreakEvenTerm.FixedRate, 6m, "BreakEvenWithRateRevisionsUnsupported" },
        { "invalid baseline", Bullet(6m) with { DayCount = DayCountConvention.Unknown }, Bullet(6m), ArrangementBreakEvenTerm.FixedRate, 6m, "BaselineNotCalculated" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Incomparable_requests_are_refused(string _, FinancialArrangementDefinition baseline, FinancialArrangementDefinition alternative,
        ArrangementBreakEvenTerm term, decimal? discount, string code)
    {
        var result = Solve(baseline, alternative, term, discount);

        result.Diagnostics.Should().Contain(d => d.Code == code);
        result.IsSolved.Should().BeFalse();
        result.SolvedDefinition.Should().BeNull();
    }

    [Fact]
    public void Pik_alternatives_are_solved_on_cash_only()
    {
        // A full-PIK alternative pays 100,000·(1+c)² at year two. Equal to the plain 6% bullet's 100,000 PV at 6% when (1+c)² = 1.06² → c = 6%.
        var pik = Bullet(5m) with { CapitalizedInterest = new(100m) };

        var result = Solve(Bullet(6m), pik, ArrangementBreakEvenTerm.FixedRate);

        result.IsSolved.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        result.SolvedValue!.Value.Should().BeApproximately(6m, 0.00001m);
    }
}
