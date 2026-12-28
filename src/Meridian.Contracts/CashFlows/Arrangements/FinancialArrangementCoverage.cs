using System.Globalization;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>Opening cash on the as-of date, or incremental cash available before service on a later date.</summary>
public sealed record ArrangementFunding(string Currency, DateOnly Date, string Amount);

public sealed record ArrangementCoverageRequest(
    FinancialArrangementObligationLadderRequest Ladder,
    IReadOnlyList<ArrangementFunding> Funding);

public sealed record ArrangementCoverageDay(
    DateOnly Date, decimal Funding, decimal Interest, decimal Principal, decimal Fees,
    decimal Contractual, decimal ProjectedFromCurve, decimal ProjectedFromAssumedDraws,
    decimal Headroom, decimal? ExtraCashIfFundingMissed = null);

public sealed record ArrangementCurrencyCoverage(
    string Currency, DateOnly? FirstShortfall, decimal AdditionalOpeningCash,
    DateOnly? PeakShortfallDate, IReadOnlyList<ArrangementCoverageDay> Days);

public sealed record ArrangementCoverage(
    FinancialArrangementObligationLadder Ladder,
    IReadOnlyList<ArrangementCurrencyCoverage> Currencies,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public string Methodology => "Borrower gross debt service v1. Funding arrives before payments on its date. "
        + "Carry signed headroom without interest. Exclude receipts and advances. Additional opening cash "
        + "is the peak deficit without assumed cures. Each missed contribution shows the increase over that deficit in isolation. Amounts use model precision.";
    public bool IsComplete => Currencies.Count > 0 && Diagnostics.Count == 0;
    public bool IsHypothetical => true;
    public bool GrantsTransactionAuthority => false;
}

/// <summary>Consumes a server-calculated ladder. Calendar display buckets never change the path.</summary>
public static class FinancialArrangementCoverage
{
    public const string MethodVersion = "borrower-gross-service-v1";

    public static ArrangementCoverage Analyze(FinancialArrangementObligationLadder ladder,
        IReadOnlyList<ArrangementFunding>? funding, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ladder);
        ct.ThrowIfCancellationRequested();
        ArrangementCoverage Refuse(string code, string field, string message) =>
            new(ladder, [], [new(code, ArrangementDiagnosticSeverity.Error, field, message)]);

        if (!ladder.IsComplete || ladder.AsOfDate is not { } start)
            return Refuse("IncompleteLadder", "ladder", "Resolve all ladder and source diagnostics before testing coverage.");
        if (ladder.Sources.Any(s => s.Diagnostics.Any(d => d.Code == "CalendarCoverageExceeded")))
            return Refuse("CalendarCoverageExceeded", "ladder", "Provide calendars covering all payment schedules before checking funding.");
        if (ladder.Sources.Any(s => s.Perspective != ArrangementPerspective.Borrower))
            return Refuse("BorrowersOnly", "ladder", "Select only borrower arrangements for this funding plan.");
        if (funding is null || funding.Count is 0 or > 1000)
            return Refuse("FundingRequired", "funding", "Supply opening cash for every currency and at most 1000 entries in total.");

        var payments = ladder.Lines.Where(l => l.Component != ArrangementObligationComponent.Advance && l.CashAmount < 0)
            .ToLookup(l => l.Currency, StringComparer.Ordinal);
        var lastDates = payments.ToDictionary(g => g.Key, g => g.Max(l => l.Date), StringComparer.Ordinal);
        var plans = new Dictionary<string, SortedDictionary<DateOnly, decimal>>(StringComparer.Ordinal);
        foreach (var currency in ladder.Sources.Select(s => s.Currency).Distinct(StringComparer.Ordinal))
        {
            if (!payments.Contains(currency))
                return Refuse("NoService", "ladder", $"No remaining gross payments for {currency}.");
            plans.Add(currency, []);
        }

        for (var i = 0; i < funding.Count; i++)
        {
            var entry = funding[i];
            var field = $"funding[{i}]";
            if (entry?.Currency is null || !plans.TryGetValue(entry.Currency, out var plan))
                return Refuse("FundingCurrency", field, "Use a currency exactly as listed on the ladder.");
            if (entry.Date < start || entry.Date > lastDates[entry.Currency])
                return Refuse("FundingDate", field, "Fund from the as-of date through the last payment in this currency.");
            // Bound digits before parsing so decimal conversion cannot round an assumption.
            var text = entry.Amount;
            if (string.IsNullOrEmpty(text) || text.Length > 25 || text.Any(c => c != '.' && !char.IsAsciiDigit(c))
                || (text.Contains('.') && text.Length - text.IndexOf('.') - 1 > 8)
                || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                || amount >= 10_000_000_000_000_000m || (entry.Date != start && amount == 0))
                return Refuse("FundingAmount", field, "Use positive decimal text below 10^16 with up to eight fractional digits. Opening cash may be zero.");
            if (!plan.TryAdd(entry.Date, amount))
                return Refuse("DuplicateFunding", field, "Combine contributions for the same currency and date.");
        }

        var results = new List<ArrangementCurrencyCoverage>();
        foreach (var (currency, plan) in plans.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!plan.ContainsKey(start))
                return Refuse("MissingOpeningCash", "funding", $"State opening {currency} cash on {start:yyyy-MM-dd}, even if zero.");
            // The sum of all funding is below 10^19. Bound service too, preserving all eight
            // fractional digits even when a very small shortfall follows a large contribution.
            decimal total = 0;
            foreach (var line in payments[currency])
            {
                if (decimal.Round(line.CashAmount, 8) != line.CashAmount || -line.CashAmount > 10_000_000_000_000_000_000m - total)
                    return Refuse("ServicePrecision", "ladder", $"Limit {currency} gross service to 10^19 and eight fractional digits per payment.");
                total -= line.CashAmount;
            }
            var due = payments[currency].ToLookup(l => l.Date);
            var days = new List<ArrangementCoverageDay>();
            decimal balance = 0, peak = 0;
            DateOnly? first = null, worst = null;
            foreach (var date in plan.Keys.Union(due.Select(g => g.Key)).Order())
            {
                ct.ThrowIfCancellationRequested();
                var lines = due[date];
                decimal Component(ArrangementObligationComponent kind) => -lines.Where(l => l.Component == kind).Sum(l => l.CashAmount);
                decimal Basis(ArrangementObligationCertainty kind) => -lines.Where(l => l.Certainty == kind).Sum(l => l.CashAmount);
                var added = plan.GetValueOrDefault(date);
                balance += added;
                balance += lines.Sum(l => l.CashAmount);
                if (-balance > peak)
                {
                    first ??= date;
                    worst = date;
                    peak = -balance;
                }
                days.Add(new(date, added, Component(ArrangementObligationComponent.Interest),
                    Component(ArrangementObligationComponent.Principal), Component(ArrangementObligationComponent.Fee),
                    Basis(ArrangementObligationCertainty.Contractual), Basis(ArrangementObligationCertainty.ProjectedFromCurve),
                    Basis(ArrangementObligationCertainty.ProjectedFromAssumedDraws), balance));
            }
            // Omitting one later contribution lowers every subsequent balance by that amount.
            // A suffix minimum finds its incremental funding need without re-running the ladder.
            var minimum = decimal.MaxValue;
            for (var i = days.Count - 1; i > 0; i--)
            {
                var day = days[i];
                minimum = Math.Min(minimum, day.Headroom);
                if (day.Funding > 0)
                    days[i] = day with { ExtraCashIfFundingMissed = Math.Max(0, day.Funding - minimum - peak) };
            }
            results.Add(new(currency, first, peak, worst, days));
        }
        return new(ladder, results, []);
    }
}
