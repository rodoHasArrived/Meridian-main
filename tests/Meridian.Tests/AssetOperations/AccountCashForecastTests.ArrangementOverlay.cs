using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.AssetOperations;

namespace Meridian.Tests.AssetOperations;

public sealed partial class AccountCashForecastTests
{
    /// <summary>50,000 borrowed for one year at 6%, all repaid on the given day: 53,000 out.</summary>
    private static FinancialArrangementDefinition OneYearLoan(DateOnly repaid, string currency = "USD", ArrangementPerspective perspective = ArrangementPerspective.Borrower) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic loan", currency, repaid.AddYears(-1), repaid, 50_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m, Perspective: perspective);

    [Fact]
    public void ArrangementOverlay_ShowsTheFundingGapAndLeavesTheForecastUnchanged()
    {
        // The retained forecast bottoms at 64,000 on 12 October against a 20,000 reserve. Paying 53,000 that
        // day leaves 11,000, which is 9,000 short.
        var snapshot = AccountCashForecastEngine.Build(StressCase());
        var before = JsonSerializer.Serialize(snapshot);
        var asOf = AccountCashForecastEngine.OverlayAsOf(snapshot);

        var overlay = AccountCashForecastEngine.OverlayArrangements(snapshot,
            FinancialArrangementObligations.Ladder(new([OneYearLoan(new(2026, 10, 12)), OneYearLoan(new(2026, 10, 12), "EUR")], asOf)));

        var usd = overlay.Currencies.Should().ContainSingle().Which;
        usd.Forecast.MinimumCash.Should().Be(64_000m);
        usd.WithArrangements.MinimumCash.Should().Be(11_000m);
        usd.WithArrangements.FirstBreachDate.Should().Be(new DateOnly(2026, 10, 12));
        usd.AdditionalFundingChange.Should().Be(9_000m);
        (usd.HypotheticalReceipts, usd.HypotheticalPayments).Should().Be((0m, 53_000m));
        overlay.Diagnostics.Should().ContainSingle(d => d.Code == "CurrencyNotForecast" && d.Message.Contains("EUR", StringComparison.Ordinal));
        (overlay.IsHypothetical, overlay.ChangesForecast, overlay.IsPaymentInstruction).Should().Be((true, false, false));
        JsonSerializer.Serialize(snapshot).Should().Be(before);
    }

    [Fact]
    public void ArrangementOverlay_AnEarlierShortageCannotHideANewOne()
    {
        // 5,000 opening against a 20,000 reserve, then 95,000 received: 100,000 in hand. Repaying 90,000
        // leaves 10,000, a new 10,000 shortage even though cash was lower on the first day.
        var input = StressCase();
        var snapshot = AccountCashForecastEngine.Build(input with
        {
            OpeningCash = input.OpeningCash! with { Amount = 5_000m },
            PaymentAllocations = [],
            Flows = [Flow("receipt", "bank", Meridian.Contracts.AssetOperations.AccountCashFlowStatus.Actual, 95_000m) with { FlowType = "Transfer" }]
        });
        var loan = OneYearLoan(new(2026, 10, 12)) with { Principal = 90_000m, FixedRate = 0m };

        var usd = AccountCashForecastEngine.OverlayArrangements(snapshot, FinancialArrangementObligations.Ladder(new([loan], AccountCashForecastEngine.OverlayAsOf(snapshot)))).Currencies.Single();
        usd.Forecast.AdditionalFundingRequired.Should().Be(0m);
        usd.WithArrangements.MinimumCash.Should().Be(10_000m);
        usd.WithArrangements.FirstBreachDate.Should().Be(new DateOnly(2026, 10, 12));
        usd.AdditionalFundingChange.Should().Be(10_000m);

        var lent = AccountCashForecastEngine.OverlayArrangements(snapshot, FinancialArrangementObligations.Ladder(new([loan with { Perspective = ArrangementPerspective.Lender }], AccountCashForecastEngine.OverlayAsOf(snapshot)))).Currencies.Single();
        lent.HypotheticalReceipts.Should().Be(90_000m);
    }

    [Fact]
    public void ArrangementOverlay_IgnoresCashAfterThePeriodAndRefusesATamperedOrMisdatedInput()
    {
        var snapshot = AccountCashForecastEngine.Build(StressCase());
        var asOf = AccountCashForecastEngine.OverlayAsOf(snapshot);
        var later = AccountCashForecastEngine.OverlayArrangements(snapshot, FinancialArrangementObligations.Ladder(new([OneYearLoan(snapshot.Inputs.PeriodEnd.AddDays(1))], asOf)));
        later.Currencies.Single().WithArrangements.Should().Be(later.Currencies.Single().Forecast);

        var ladder = FinancialArrangementObligations.Ladder(new([OneYearLoan(new(2026, 10, 12))], asOf));
        FluentActions.Invoking(() => AccountCashForecastEngine.OverlayArrangements(snapshot with { EvidenceHash = new string('0', 64) }, ladder)).Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => AccountCashForecastEngine.OverlayArrangements(snapshot, FinancialArrangementObligations.Ladder(new([OneYearLoan(new(2026, 10, 12))], asOf.AddDays(-1)))))
            .Should().Throw<ArgumentException>().WithMessage("*day the forecast was recorded*");
    }
}
