namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Applies recorded factor observations over a security's contractual factor schedule (review
/// Priority 5, B1). Owner decision 2026-12-01: terms keep their contractual
/// <c>factorScheduleEntries</c>; published factors are observations, and an observation for a date
/// replaces the schedule's factor for that date (the same ranking as
/// <see cref="SecurityFactorHistoryProjector"/>). Pure; no I/O.
/// </summary>
public static class StructuredCashFlowTermsFactorObservations
{
    public static StructuredCashFlowTerms Apply(
        StructuredCashFlowTerms terms, IReadOnlyList<StructuredFactorScheduleEntry>? observations)
    {
        ArgumentNullException.ThrowIfNull(terms);
        if (observations is null || observations.Count == 0)
        {
            return terms;
        }

        var byDate = new SortedDictionary<DateOnly, decimal>();
        foreach (var entry in terms.FactorSchedule)
        {
            byDate[entry.AsOfDate] = entry.Factor;
        }

        foreach (var observation in observations)
        {
            byDate[observation.AsOfDate] = observation.Factor;
        }

        return terms with
        {
            FactorSchedule = byDate.Select(static point => new StructuredFactorScheduleEntry(point.Key, point.Value)).ToArray()
        };
    }
}
