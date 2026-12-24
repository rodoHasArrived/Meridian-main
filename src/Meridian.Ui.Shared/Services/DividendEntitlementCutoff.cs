namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The position window that decides who is owed a dividend. The holder at the end of the day before
/// the ex-date is entitled: selling on the ex-date keeps the dividend and buying on it does not earn it.
/// Freshness is counted back from the last weekday at or before that cutoff, so a Friday snapshot is
/// not aged by the weekend in front of a Monday ex-date.
/// </summary>
internal readonly record struct DividendEntitlementCutoff(DateTimeOffset CutoffUtc, DateTimeOffset EarliestUtc)
{
    public DateOnly CutoffDate => DateOnly.FromDateTime(CutoffUtc.UtcDateTime);

    public static DividendEntitlementCutoff For(DateOnly exDate, int maximumPositionAgeDays)
    {
        var cutoffDate = exDate.AddDays(-1);
        var lastWeekday = cutoffDate.DayOfWeek switch
        {
            DayOfWeek.Saturday => cutoffDate.AddDays(-1),
            DayOfWeek.Sunday => cutoffDate.AddDays(-2),
            _ => cutoffDate
        };
        return new DividendEntitlementCutoff(
            EndOfDayUtc(cutoffDate),
            EndOfDayUtc(lastWeekday).AddDays(-maximumPositionAgeDays));
    }

    public bool Covers(DateTimeOffset asOf) => asOf >= EarliestUtc && asOf <= CutoffUtc;

    private static DateTimeOffset EndOfDayUtc(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
}
