using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>Period cash available for debt service, before interest, fees and principal. No carry between dates.</summary>
public sealed record ArrangementServiceForecast(DateOnly PaymentDate, decimal Available, decimal DownsideAvailable);

/// <summary>All amounts, including both cash paths, are in the loan currency. Coverage is a multiple.</summary>
public sealed record ArrangementSculptingRequest(
    string Profile, string Name, string ForecastSource, string Currency, DateOnly StartDate, DateOnly MaturityDate,
    int PaymentMonths, decimal Principal, decimal AnnualRatePercent, decimal FeePerPayment,
    decimal TargetCoverage, IReadOnlyList<ArrangementServiceForecast> Forecast);

public sealed record ArrangementDebtServiceCoverage(decimal? Multiple, decimal TargetHeadroom, decimal CashShortfall)
{
    public bool MeetsTarget => TargetHeadroom >= 0;
}

public sealed record ArrangementServicePeriod(
    DateOnly PaymentDate, decimal OpeningBalance, decimal Interest, decimal Fee, decimal Principal,
    decimal ClosingBalance, ArrangementDebtServiceCoverage Base, ArrangementDebtServiceCoverage Downside)
{
    public decimal DebtService => Interest + Fee + Principal;
}

public sealed record ArrangementSculptingResult(
    ArrangementSculptingRequest Request, FinancialArrangementPreview? Proposal,
    IReadOnlyList<ArrangementServicePeriod> Periods, FinancialArrangementPeriodComparison? VersusEqualPrincipal,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsPostable => false;
    public bool GrantsTransactionAuthority => false;
    public bool IsCalculated => Proposal is { IsCalculated: true };
}

/// <summary>
/// Sizes scheduled principal against independent period budgets. Reprice the remaining balance through
/// the builder after each installment so this solver never has a second interest or fee formula.
/// </summary>
public static class FinancialArrangementSculpting
{
    public const string Profile = "fixed-30-360-v1";

    public static ArrangementSculptingResult Calculate(ArrangementSculptingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var r = request with { Forecast = request.Forecast?.ToArray() ?? [] };
        ArrangementSculptingResult Fail(string code, string field, string message)
            => new(r, null, [], null, [new(code, ArrangementDiagnosticSeverity.Error, field, message)]);

        if (r.Profile != Profile || r.Currency is not ("USD" or "EUR" or "GBP"))
            return Fail("ProfileUnsupported", "profile", $"Use {Profile} with USD, EUR or GBP.");
        if (string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.ForecastSource))
            return Fail("SourceRequired", "forecastSource", "Name the loan and identify the forecast source or scenario.");
        if (!Money(r.Principal) || r.Principal == 0 || !Money(r.FeePerPayment))
            return Fail("AmountInvalid", "principal", "Use positive principal and nonnegative fee, each at most 1 trillion with at most two decimal places.");
        if (r.AnnualRatePercent is < 0 or > 100 || decimal.Round(r.AnnualRatePercent, 6) != r.AnnualRatePercent)
            return Fail("RateInvalid", "annualRatePercent", "Use 0 to 100 percent with at most six decimal places.");
        if (r.TargetCoverage is < 1 or > 100 || decimal.Round(r.TargetCoverage, 6) != r.TargetCoverage)
            return Fail("TargetInvalid", "targetCoverage", "Use a coverage multiple from 1 to 100 with at most six decimal places.");

        var months = (r.MaturityDate.Year - r.StartDate.Year) * 12 + r.MaturityDate.Month - r.StartDate.Month;
        if (r.StartDate == default || r.StartDate.Day != 1 || r.MaturityDate.Day != 1
            || r.PaymentMonths is not (1 or 3 or 6 or 12) || months % r.PaymentMonths != 0
            || months / r.PaymentMonths is < 2 or > 60)
            return Fail("TermInvalid", "maturityDate", "Use 2–60 whole monthly, quarterly, semiannual or annual periods starting and ending on the first.");
        if (r.Forecast.Count != months / r.PaymentMonths)
            return Fail("ForecastIncomplete", "forecast", "Supply exactly one forecast per period in payment order.");

        var baseline = new FinancialArrangementDefinition(FinancialArrangementTemplates.FixedRateAmortizingLoan,
            r.Name + " (equal principal)", r.Currency, r.StartDate, r.MaturityDate, r.Principal, r.PaymentMonths,
            DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.EqualPrincipal),
            FixedRate: r.AnnualRatePercent, Perspective: ArrangementPerspective.Borrower,
            Fees: r.FeePerPayment == 0 ? null : [new("service", ArrangementFeeKind.PeriodicFixed, ArrangementFeeBasis.FixedAmount, r.FeePerPayment)]);
        var schedule = new List<StructuredPrincipalScheduleEntry>();
        var balance = r.Principal;
        FinancialArrangementPreview Price()
            => FinancialArrangementBuilder.Preview(new(baseline with
            {
                Name = r.Name,
                Repayment = new(ArrangementRepaymentKind.ExplicitSchedule, Schedule: [.. schedule, new(r.MaturityDate, balance)])
            }));

        var preview = Price();
        if (!preview.IsCalculated || preview.Contract is not { } contract)
            return new(r, null, [], null, preview.Diagnostics);
        var dates = ContractualCashFlowEngine.PaymentDates(contract, contract.Streams[0]);
        if (dates.Count != r.Forecast.Count)
            return Fail("ScheduleMismatch", "forecast", "The engine payment dates do not match the forecast horizon.");

        var periods = new List<ArrangementServicePeriod>();
        for (var i = 0; i < dates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var date = dates[i];
            var cash = r.Forecast[i];
            if (cash is null || cash.PaymentDate != date || !Money(cash.Available) || !Money(cash.DownsideAvailable)
                || cash.DownsideAvailable > cash.Available)
                return Fail("ForecastInvalid", $"forecast[{i}]",
                    $"Expected {date:yyyy-MM-dd} with 0 ≤ downside ≤ base ≤ 1 trillion, in currency minor units.");

            decimal Due(ArrangementCashFlowComponent component)
                => -preview.CashFlows.Where(l => l.Date == date && l.Component == component).Sum(l => l.Amount);
            var interest = Due(ArrangementCashFlowComponent.Interest);
            var fee = Due(ArrangementCashFlowComponent.Fee);
            var final = date == r.MaturityDate;
            // Test the constraint by multiplication, independent of displayed ratio rounding.
            var required = (interest + fee + (final ? balance : 0)) * r.TargetCoverage;
            if (required > cash.Available)
                return Fail(final ? "MaturityUnfunded" : "ChargesUnfunded", $"forecast[{i}]",
                    $"{date:yyyy-MM-dd} needs {required} {r.Currency} to cover {(final ? "final service" : "interest and fees")} at target.");
            var principal = final ? balance : decimal.Floor((cash.Available / r.TargetCoverage - interest - fee) * 100m) / 100m;
            if (!final && principal >= balance)
                return Fail("EarlyPayoff", $"forecast[{i}]", $"Capacity retires the loan on {date:yyyy-MM-dd}. Shorten the term or revise the target.");

            var service = interest + fee + principal;
            ArrangementDebtServiceCoverage Coverage(decimal available) => new(service == 0 ? null : available / service,
                available - r.TargetCoverage * service, Math.Max(0, service - available));
            periods.Add(new(date, balance, interest, fee, principal, balance - principal,
                Coverage(cash.Available), Coverage(cash.DownsideAvailable)));
            balance -= principal;
            if (!final && principal > 0)
            {
                schedule.Add(new(date, principal));
                preview = Price();
                if (!preview.IsCalculated)
                    return new(r, null, [], null, preview.Diagnostics);
            }
        }

        ct.ThrowIfCancellationRequested();
        var comparison = FinancialArrangementObligations.ComparePeriods(new([baseline, preview.Definition]));
        if (!comparison.IsComplete || preview.Totals is not { FinalBalance: 0 } totals || totals.Principal != r.Principal
            || totals.TotalPayments != periods.Sum(p => p.DebtService)
            || periods.Any(p => !p.Base.MeetsTarget || !Reconciles(p, preview)))
            return Fail("ServiceMismatch", "forecast", "The proposed obligations could not be reconciled. No schedule was released.");
        return new(r, preview, periods, comparison, []);
    }

    private static bool Money(decimal value) => value is >= 0 and <= 1_000_000_000_000m && decimal.Round(value, 2) == value;

    private static bool Reconciles(ArrangementServicePeriod period, FinancialArrangementPreview preview)
    {
        decimal Due(ArrangementCashFlowComponent component) => -preview.CashFlows
            .Where(l => l.Date == period.PaymentDate && l.Component == component).Sum(l => l.Amount);
        return Due(ArrangementCashFlowComponent.Interest) == period.Interest
            && Due(ArrangementCashFlowComponent.Fee) == period.Fee
            && Due(ArrangementCashFlowComponent.Principal) == period.Principal;
    }
}
