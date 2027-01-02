using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Xunit;

namespace Meridian.Contracts.UnitTests;

public sealed class FinancialArrangementSculptingTests
{
    private static readonly DateOnly First = new(2027, 1, 1);
    private static readonly DateOnly Last = new(2028, 1, 1);

    private static ArrangementSculptingRequest Solar => new("fixed-30-360-v1", "Solar", "Synthetic plan A", "USD",
        new(2026, 1, 1), Last, 12, 100000, 6, 100, 1.25m,
        [new(First, 32625, 30000), new(Last, 106125, 84899)]);

    [Fact]
    public void Solar_ramp_up_sizes_principal_and_stresses_the_same_obligations()
    {
        // 32625 / 1.25 - 6000 - 100 = 20000. Final interest is 6% of 80000.
        var result = FinancialArrangementSculpting.Calculate(Solar);
        result.Diagnostics.Should().BeEmpty();
        result.Periods.Select(p => p.Interest).Should().Equal(6000m, 4800m);
        result.Periods.Select(p => p.Principal).Should().Equal(20000m, 80000m);
        result.Periods.Select(p => p.ClosingBalance).Should().Equal(80000m, 0m);
        result.Periods.Select(p => p.DebtService).Should().Equal(26100m, 84900m);
        result.Periods.Select(p => p.Base.Multiple).Should().Equal(1.25m, 1.25m);
        result.Periods[0].Downside.TargetHeadroom.Should().Be(-2625m);
        result.Periods[0].Downside.CashShortfall.Should().Be(0);
        result.Periods[1].Downside.CashShortfall.Should().Be(1);
        result.Proposal!.Totals!.Fees.Should().Be(200);
        result.Proposal.Totals.TotalPayments.Should().Be(111000);
        result.Proposal.IsPostable.Should().BeFalse();
        result.Proposal.GrantsTransactionAuthority.Should().BeFalse();
        // Equal principal would cost 6000 + 3000 in interest.
        result.VersusEqualPrincipal!.Summary.Rows[1].InterestDelta.Should().Be(1800);
        result.VersusEqualPrincipal.IsComplete.Should().BeTrue();
    }

    [Fact]
    public void Reopened_definition_feeds_native_obligation_ladder_and_forecast_changes_leave_original_intact()
    {
        var result = FinancialArrangementSculpting.Calculate(Solar);
        var type = FinancialArrangementJsonContext.Default.FinancialArrangementDefinition;
        var saved = JsonSerializer.Serialize(result.Proposal!.Definition, type);
        var changed = FinancialArrangementSculpting.Calculate(Solar with
        {
            Forecast = [new(First, 45125, 30000), new(Last, 106125, 84899)]
        });
        changed.Periods[1].Interest.Should().Be(4200);
        var original = JsonSerializer.Deserialize(saved, type)!;
        FinancialArrangementBuilder.Hash(original).Should().Be(result.Proposal.DefinitionHash);
        var ladder = FinancialArrangementObligations.Ladder(new([original], original.StartDate));
        ladder.IsComplete.Should().BeTrue();
        ladder.Lines.Where(l => l.Date == Last).Sum(l => l.CashAmount).Should().Be(-84900);
        ladder.IsSettledCash.Should().BeFalse();
    }

    [Fact]
    public void Quarterly_capacity_floors_principal_to_cents_without_rounding_interest_or_shifting_cash()
    {
        // 1% quarterly interest, 12.52 / 1.25 = 10.016 capacity, leaving 9.016 for principal.
        var result = FinancialArrangementSculpting.Calculate(Solar with
        {
            Currency = "EUR",
            StartDate = new(2027, 7, 1),
            PaymentMonths = 3,
            Principal = 100,
            AnnualRatePercent = 4,
            FeePerPayment = 0,
            Forecast = [new(new(2027, 10, 1), 12.52m, 0), new(Last, 120, 120)]
        });
        result.Periods[0].Principal.Should().Be(9.01m);
        result.Periods[0].Base.TargetHeadroom.Should().Be(.0075m);
        result.Periods[1].DebtService.Should().Be(91.8999m);
    }

    [Fact]
    public void Zero_service_has_no_ratio_and_final_balance_is_still_due()
    {
        var result = FinancialArrangementSculpting.Calculate(Solar with
        {
            AnnualRatePercent = 0,
            FeePerPayment = 0,
            Forecast = [new(First, 0, 0), new(Last, 125000, 0)]
        });
        result.Periods[0].Base.Multiple.Should().BeNull();
        result.Periods[1].Principal.Should().Be(100000);
    }

    [Fact]
    public void Five_year_monthly_term_keeps_every_installment_and_preserves_principal()
    {
        // At zero interest and 1.25x, monthly cash of 1250 supports exactly 1000.
        var start = new DateOnly(2026, 1, 1);
        var result = FinancialArrangementSculpting.Calculate(Solar with
        {
            Principal = 60000,
            AnnualRatePercent = 0,
            FeePerPayment = 0,
            PaymentMonths = 1,
            MaturityDate = start.AddYears(5),
            Forecast = Enumerable.Range(1, 60).Select(i => new ArrangementServiceForecast(start.AddMonths(i), 1250, 999)).ToArray()
        });
        result.Periods.Should().HaveCount(60);
        result.Periods.Should().OnlyContain(p => p.Principal == 1000 && p.Downside.CashShortfall == 1);
        result.Proposal!.Totals!.FinalBalance.Should().Be(0);
    }

    [Fact]
    public void Monthly_interest_uses_the_engine_decimal_year_fraction_at_a_rounding_boundary()
    {
        // 94,082.91 × 6.139% × 0.0833333333333333333333333333 is just below
        // 481.312487075. Dividing the annual amount by 12 instead would round up.
        var result = FinancialArrangementSculpting.Calculate(Solar with
        {
            Principal = 94082.91m,
            AnnualRatePercent = 6.139m,
            PaymentMonths = 1,
            StartDate = new(2027, 11, 1),
            Forecast = [new(new(2027, 12, 1), 1000, 0), new(Last, 150000, 0)]
        });
        result.Periods[0].Interest.Should().Be(481.31248707m);
        result.Periods[0].Principal.Should().Be(218.68m);
    }

    [Theory]
    [InlineData(7624, 150000, "ChargesUnfunded")]
    [InlineData(32625, 106124, "MaturityUnfunded")]
    [InlineData(132625, 150000, "EarlyPayoff")]
    public void Infeasible_budget_releases_no_partial_contract(int first, int last, string code)
    {
        var result = FinancialArrangementSculpting.Calculate(Solar with
        {
            Forecast = [new(First, first, 0), new(Last, last, 0)]
        });
        result.Diagnostics.Single().Code.Should().Be(code);
        result.Proposal.Should().BeNull();
        result.Periods.Should().BeEmpty();
    }

    [Fact]
    public void Unsupported_terms_and_ambiguous_forecasts_fail_closed()
    {
        foreach (var invalid in new[]
        {
            Solar with { Currency = "JPY" }, Solar with { Profile = "fixed-v2" },
            Solar with { StartDate = First.AddDays(1) }, Solar with { AnnualRatePercent = -1 },
            Solar with { Principal = 100000.001m }, Solar with { ForecastSource = "" },
            Solar with { TargetCoverage = 0 }, Solar with { Forecast = [] },
            Solar with { Forecast = [Solar.Forecast[0], Solar.Forecast[0]] },
            Solar with { Forecast = [new(First, 32625, 32626), Solar.Forecast[1]] }
        })
        {
            var result = FinancialArrangementSculpting.Calculate(invalid);
            result.Diagnostics.Should().NotBeEmpty();
            result.IsCalculated.Should().BeFalse();
        }
        var run = () => FinancialArrangementSculpting.Calculate(Solar, new CancellationToken(true));
        run.Should().Throw<OperationCanceledException>();
    }
}
