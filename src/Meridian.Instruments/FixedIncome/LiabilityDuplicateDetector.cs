using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// One recorded obligation. <paramref name="Amount"/> is positive, or null when the record states no amount;
/// then <paramref name="PaymentDates"/> are its declared payment dates.
/// </summary>
public sealed record RecordedFinancing(AlmFinancingRecordKind Kind, string RecordId, string Name, string Currency,
    IReadOnlyList<DateOnly> PaymentDates, decimal? Amount);

/// <summary>Compares supplied liabilities with recorded obligations. It only reports; no liability is removed or changed.</summary>
public static class LiabilityDuplicateDetector
{
    public const string MethodologyVersion = "alm-financing-check-v1";
    public const int NearDays = 5;
    public const int MaxMatches = 200;

    /// <summary>Shortest agreement code searched for in a liability's text; shorter codes match ordinary words.</summary>
    private const int MinimumCodeLength = 4;

    public static (IReadOnlyList<AlmFinancingMatchDto> Matches, int Omitted) Find(AlmLiabilityProfileDto profile, IReadOnlyList<RecordedFinancing> records)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(records);
        var matches = new List<AlmFinancingMatchDto>();
        foreach (var currency in profile.Flows.GroupBy(f => f.Currency, StringComparer.Ordinal))
        {
            var candidates = records.Where(r => string.Equals(r.Currency, currency.Key, StringComparison.Ordinal)).ToArray();
            if (candidates.Length == 0)
                continue;
            // A loan payment is often entered as separate principal and interest rows but recorded as one total.
            var totals = currency.GroupBy(f => f.PaymentDate).Where(g => g.Count() > 1 && g.All(f => f.Amount is not null))
                .ToDictionary(g => g.Key, g => Money(g.Sum(f => f.Amount!.Value), currency.Key));
            foreach (var flow in currency)
                foreach (var record in candidates)
                    if (Compare(flow, record, totals) is { } match)
                        matches.Add(match);
        }
        var ordered = matches.OrderBy(m => m.Strength).ThenBy(m => m.PaymentDate).ThenBy(m => m.FlowId, StringComparer.Ordinal)
            .ThenBy(m => m.RecordId, StringComparer.Ordinal).ToArray();
        return (ordered.Take(MaxMatches).ToArray(), Math.Max(0, ordered.Length - MaxMatches));
    }

    private static AlmFinancingMatchDto? Compare(AlmLiabilityCashFlowDto flow, RecordedFinancing record, Dictionary<DateOnly, decimal> totals)
    {
        AlmFinancingMatchDto Match(AlmFinancingMatchStrength strength, DateOnly? date, string reason) => new(flow.FlowId, flow.PaymentDate,
            flow.Currency, flow.Amount, strength, record.Kind, record.RecordId, record.Name, date, record.Amount, reason);
        var sameDate = record.PaymentDates.Contains(flow.PaymentDate);
        if (record.Amount is not { } recorded)
        {
            if (sameDate)
                return Match(AlmFinancingMatchStrength.Possible, flow.PaymentDate, "Same currency and payment date. The agreement records no payment amount, so amounts were not compared.");
            return record.Name.Length >= MinimumCodeLength && Mentions(flow, record.Name)
                ? Match(AlmFinancingMatchStrength.Possible, null, "The liability names this agreement. Dates and amounts did not establish a match.")
                : null;
        }
        if (flow.Amount is not { } amount)
            return sameDate ? Match(AlmFinancingMatchStrength.Possible, flow.PaymentDate, "Same currency and date. The liability has no amount to compare.") : null;
        var expected = Money(recorded, flow.Currency);
        if (Money(amount, flow.Currency) == expected)
        {
            if (sameDate)
                return Match(AlmFinancingMatchStrength.Likely, flow.PaymentDate, "Same currency, date and amount.");
            var near = record.PaymentDates.Where(d => Math.Abs(d.DayNumber - flow.PaymentDate.DayNumber) <= NearDays)
                .OrderBy(d => Math.Abs(d.DayNumber - flow.PaymentDate.DayNumber)).Cast<DateOnly?>().FirstOrDefault();
            return near is { } date ? Match(AlmFinancingMatchStrength.Possible, date, $"Same currency and amount, {Math.Abs(date.DayNumber - flow.PaymentDate.DayNumber)} day(s) apart.") : null;
        }
        return sameDate && totals.TryGetValue(flow.PaymentDate, out var total) && total == expected
            ? Match(AlmFinancingMatchStrength.Possible, flow.PaymentDate, "The liabilities on this date add up to the recorded payment.")
            : null;
    }

    private static bool Mentions(AlmLiabilityCashFlowDto flow, string code)
        => new[] { flow.FlowId, flow.Category, flow.Note }.Any(text => ContainsWord(text, code));

    private static bool ContainsWord(string? text, string word)
    {
        for (var at = text?.IndexOf(word, StringComparison.OrdinalIgnoreCase) ?? -1; at >= 0; at = text!.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase))
            if ((at == 0 || !char.IsLetterOrDigit(text![at - 1])) && (at + word.Length == text!.Length || !char.IsLetterOrDigit(text[at + word.Length])))
                return true;
        return false;
    }

    private static decimal Money(decimal value, string currency) => LedgerCurrencyRounding.RoundCurrency(value, currency);
}
