namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// One date where a security's declared factor schedule disagrees with another factor source
/// (a principal paydown, the dated current factor, or a recorded observation). Each source's factor
/// is null when that source states nothing for the date. <see cref="MaxDifference"/> is the largest
/// absolute gap between the schedule and any other source.
/// </summary>
public sealed record SecurityFactorDriftDate(
    DateOnly AsOfDate,
    decimal ScheduleFactor,
    decimal? PaydownFactor,
    Guid? PaydownCorpActId,
    decimal? CurrentFactor,
    decimal? ObservedFactor,
    decimal MaxDifference);

/// <summary>A security whose declared factor schedule disagrees with another source on one or more dates.</summary>
public sealed record SecurityFactorDriftRow(
    Guid SecurityId,
    string DisplayName,
    IReadOnlyList<SecurityFactorDriftDate> Dates);

/// <summary>
/// Read-only factor-drift report (Security Master review Priority 5, B1): it sizes how often the
/// factors declared in terms disagree with factors observed elsewhere, before an observation store
/// becomes the factor's authority. <see cref="Truncated"/> is true when the scan stopped at its limit.
/// </summary>
public sealed record SecurityFactorDriftReport(
    DateTimeOffset GeneratedAt,
    string AssetClass,
    int SecuritiesScanned,
    int SecuritiesWithDrift,
    int DatesWithDrift,
    bool Truncated,
    IReadOnlyList<SecurityFactorDriftRow> Rows);

/// <summary>Classifies a security's factor history for the drift report. Pure; no I/O.</summary>
public static class SecurityFactorDriftAnalyzer
{
    /// <summary>The asset class the report scans.</summary>
    public const string AssetClass = "StructuredCredit";

    /// <summary>
    /// The dates where the declared schedule states a factor and another source states a different
    /// one, or null when there are none. Disagreements that do not involve the schedule (for example a
    /// paydown against an observation) are not drift between terms and observations, so they are left out.
    /// </summary>
    public static SecurityFactorDriftRow? Analyze(SecurityFactorHistoryDto history, string displayName)
    {
        ArgumentNullException.ThrowIfNull(history);
        var dates = new List<SecurityFactorDriftDate>();
        foreach (var conflict in history.Conflicts)
        {
            var schedule = conflict.Points.FirstOrDefault(static point => point.Source == SecurityFactorSource.TermsSchedule);
            if (schedule is null)
            {
                continue;
            }

            var others = conflict.Points.Where(static point => point.Source != SecurityFactorSource.TermsSchedule).ToArray();
            var maxDifference = others.Length == 0 ? 0m : others.Max(point => Math.Abs(point.Factor - schedule.Factor));
            if (maxDifference == 0m)
            {
                continue;
            }

            var paydown = others.FirstOrDefault(static point => point.Source == SecurityFactorSource.PrincipalPaydown);
            dates.Add(new SecurityFactorDriftDate(
                conflict.AsOfDate,
                schedule.Factor,
                paydown?.Factor,
                paydown?.CorpActId,
                others.FirstOrDefault(static point => point.Source == SecurityFactorSource.CurrentFactor)?.Factor,
                others.FirstOrDefault(static point => point.Source == SecurityFactorSource.Observation)?.Factor,
                maxDifference));
        }

        return dates.Count == 0 ? null : new SecurityFactorDriftRow(history.SecurityId, displayName, dates);
    }
}
