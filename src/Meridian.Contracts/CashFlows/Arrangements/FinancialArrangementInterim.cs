using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

public sealed record ArrangementInterimRequest(FinancialArrangementPreviewRequest Request, DateOnly Date);

/// <summary>Signed contractual interest accrued before a date, distinct from cash due on it.</summary>
public sealed record ArrangementInterimResult(
    string DefinitionHash, DateOnly Date, string Currency, ArrangementPerspective Perspective,
    decimal? AccruedCashInterest, decimal? CashInterestDue, decimal? PrincipalDue, decimal? FeesDue,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsCalculated => AccruedCashInterest.HasValue;
    public bool IsHypothetical => true;
    public bool IsSettledCash => false;
    public bool IsPostable => false;
    public bool GrantsTransactionAuthority => false;
    public string Methodology => "Interim cash interest v1. Apportion the fixed cash coupon by contractual day count up to but excluding the selected date. "
        + "Exclude payments due by that date from accrual. Show cash due on the date separately. No fee amortization, recognition or settlement is assumed.";
}

/// <summary>Reads the base preview and uses the same coupon apportionment as arrangement valuation.</summary>
public static class FinancialArrangementInterim
{
    public static ArrangementInterimResult Calculate(FinancialArrangementPreview preview, DateOnly date,
        IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var d = preview.Definition;
        ArrangementInterimResult Refuse(string code, string field, string message) =>
            new(preview.DefinitionHash, date, d.Currency, d.Perspective, null, null, null, null,
                [.. preview.Diagnostics, new(code, ArrangementDiagnosticSeverity.Unsupported, field, message)]);

        if (!preview.IsCalculated)
            return Refuse("PreviewIncomplete", "request", "Resolve the arrangement diagnostics before measuring interest.");
        if (date < d.StartDate || date < preview.AsOfDate || date > d.MaturityDate)
            return Refuse("InterimDate", "date", "Choose a date within the term and on or after the preview date.");
        if (d.Floating is not null || d.CapitalizedInterest is not null || d.DelayedDraw is not null)
            return Refuse("InterimTerms", "definition", "Use a fixed cash-pay arrangement without delayed draws or capitalization.");
        if (preview.EngineResult!.Evidence.Warnings.Any(w => w.StartsWith("CalendarCoverageExceeded:", StringComparison.Ordinal)))
            return Refuse("InterimCalendar", "conventions", "Provide a calendar covering the full schedule.");

        var periods = FinancialArrangementAccruals.Periods(d, calendars);
        if (periods.Count == 0 || periods.Any(p => p.PaymentDate < p.End || p.YearFraction <= 0)
            || periods.Select(p => p.PaymentDate).Distinct().Count() != periods.Count)
            return Refuse("InterimSchedule", "conventions", "Use positive accrual periods with distinct payment dates on or after each accrual end.");

        try
        {
            var accrued = FinancialArrangementAccruals.AccruedInterest(preview, date, calendars);
            if (!accrued.HasValue)
                return Refuse("InterimApportionment", "date", "Interest cannot be apportioned across a balance or rate change within an open period.");
            decimal Due(ArrangementCashFlowComponent component) =>
                preview.CashFlows.Where(l => l.Date == date && l.Component == component).Sum(l => l.Amount);
            return new(preview.DefinitionHash, date, d.Currency, d.Perspective, accrued,
                Due(ArrangementCashFlowComponent.Interest), Due(ArrangementCashFlowComponent.Principal),
                Due(ArrangementCashFlowComponent.Fee), preview.Diagnostics);
        }
        catch (OverflowException)
        {
            return Refuse("InterimRange", "definition", "The interim amounts exceed the supported decimal range.");
        }
    }
}
