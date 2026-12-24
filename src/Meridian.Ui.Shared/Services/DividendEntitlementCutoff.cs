using System.Collections.Frozen;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The position window that decides who is owed a dividend. The holder at the end of the day before
/// the ex-date is entitled: selling on the ex-date keeps the dividend and buying on it does not earn it.
/// The day is the listing market's own day, so a US evening sync, which falls on the next UTC day,
/// still counts for the day it describes. When the listing market is unknown the UTC day is used and
/// <see cref="OpenUtc"/> marks how long afterwards a differing snapshot leaves the holding in doubt.
/// Freshness is counted back from the last weekday at or before that cutoff, so a Friday snapshot is
/// not aged by the weekend in front of a Monday ex-date.
/// </summary>
/// <param name="CutoffDate">The day before the ex-date.</param>
/// <param name="CutoffUtc">The end of <paramref name="CutoffDate"/> in the listing market.</param>
/// <param name="EarliestUtc">The oldest snapshot that is still fresh enough.</param>
/// <param name="LastCloseUtc">
/// The regular close on the last weekday before the ex-date. An earlier snapshot cannot show what was
/// bought later that day.
/// </param>
/// <param name="OpenUtc">
/// The market's open on the ex-date. A holding seen before it was not bought in the ex-date's session.
/// </param>
/// <param name="ListingMarket">The market whose day was used, or null when it is unknown.</param>
internal readonly record struct DividendEntitlementCutoff(
    DateOnly CutoffDate,
    DateTimeOffset CutoffUtc,
    DateTimeOffset EarliestUtc,
    DateTimeOffset LastCloseUtc,
    DateTimeOffset OpenUtc,
    string? ListingMarket)
{
    // The end of a UTC day is within half a day of the end of the same day in any market west of
    // Greenwich. East of it the local day has already ended.
    private static readonly TimeSpan UnknownMarketDoubt = TimeSpan.FromHours(12);

    /// <summary>How far a market's day can end before or after the same UTC day.</summary>
    public static readonly TimeSpan MarketDaySpread = TimeSpan.FromDays(1);

    /// <param name="exDate">The dividend's ex-date.</param>
    /// <param name="maximumPositionAgeDays">The freshness window in days.</param>
    /// <param name="listingMic">The security's primary listing market, or null when it is not recorded.</param>
    public static DividendEntitlementCutoff For(DateOnly exDate, int maximumPositionAgeDays, string? listingMic)
    {
        var cutoffDate = exDate.AddDays(-1);
        var lastWeekday = cutoffDate.DayOfWeek switch
        {
            DayOfWeek.Saturday => cutoffDate.AddDays(-1),
            DayOfWeek.Sunday => cutoffDate.AddDays(-2),
            _ => cutoffDate
        };
        if (ListingMarketHours.TryGet(listingMic, out var hours))
        {
            return new DividendEntitlementCutoff(
                cutoffDate,
                hours.ToUtc(cutoffDate, TimeOnly.MaxValue),
                hours.ToUtc(lastWeekday, TimeOnly.MaxValue).AddDays(-maximumPositionAgeDays),
                hours.ToUtc(lastWeekday, hours.Close),
                hours.ToUtc(exDate, hours.Open),
                listingMic);
        }

        var cutoffUtc = EndOfDayUtc(cutoffDate);
        return new DividendEntitlementCutoff(
            cutoffDate,
            cutoffUtc,
            EndOfDayUtc(lastWeekday).AddDays(-maximumPositionAgeDays),
            // New York is the last of the bundled markets to close, so all of them have closed by then.
            ListingMarketHours.LastToClose.ToUtc(lastWeekday, ListingMarketHours.LastToClose.Close),
            cutoffUtc + UnknownMarketDoubt,
            ListingMarket: null);
    }

    public bool Covers(DateTimeOffset asOf) => asOf >= EarliestUtc && asOf <= CutoffUtc;

    /// <summary>
    /// Why the chosen snapshot cannot settle what was held at the cutoff, given the next snapshot
    /// after it; null when it can. A purchase that may predate the ex-date is never read as "nothing
    /// was owed".
    /// </summary>
    public string? DoubtFrom(DateTimeOffset chosenAsOf, decimal chosenQuantity, DateTimeOffset nextAsOf, decimal nextQuantity)
    {
        if (ListingMarket is null && nextAsOf <= OpenUtc && nextQuantity != chosenQuantity)
            return "the security has no recorded listing market, so it is not known on which side of the market's day end the later snapshot falls";
        if (nextQuantity <= 0m || nextQuantity <= chosenQuantity)
            return null;
        if (nextAsOf < OpenUtc)
            return "the later snapshot shows a larger holding before the market opened on the ex-date";
        return chosenQuantity <= 0m && chosenAsOf < LastCloseUtc
            ? "the earlier snapshot was taken before the last close, so the shares may have been bought before the ex-date"
            : null;
    }

    private static DateTimeOffset EndOfDayUtc(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
}

/// <summary>Time zone and regular session hours of the markets in the bundled MIC list.</summary>
internal readonly record struct ListingMarketHours(string TimeZoneId, TimeOnly Open, TimeOnly Close)
{
    private static readonly ListingMarketHours UsEquities = new("America/New_York", new(9, 30), new(16, 0));
    private static readonly ListingMarketHours ChicagoFutures = new("America/Chicago", new(8, 30), new(15, 0));

    private static readonly FrozenDictionary<string, ListingMarketHours> ByMic = new Dictionary<string, ListingMarketHours>(StringComparer.Ordinal)
    {
        ["XNAS"] = UsEquities,
        ["XNYS"] = UsEquities,
        ["ARCX"] = UsEquities,
        ["XASE"] = UsEquities,
        ["XCHI"] = UsEquities,
        ["XBOS"] = UsEquities,
        ["XPHL"] = UsEquities,
        ["BATS"] = UsEquities,
        ["BATY"] = UsEquities,
        ["EDGA"] = UsEquities,
        ["EDGX"] = UsEquities,
        ["XCBO"] = UsEquities,
        ["IEXG"] = UsEquities,
        ["MEMX"] = UsEquities,
        ["MIHI"] = UsEquities,
        ["LTSE"] = UsEquities,
        ["FINN"] = UsEquities,
        ["OTCM"] = UsEquities,
        ["XNYM"] = UsEquities,
        ["IFUS"] = UsEquities,
        ["XCME"] = ChicagoFutures,
        ["XCBT"] = ChicagoFutures,
        ["XTSE"] = new("America/Toronto", new(9, 30), new(16, 0)),
        // Closes include the closing auction.
        ["XLON"] = new("Europe/London", new(8, 0), new(16, 35)),
        ["XETR"] = new("Europe/Berlin", new(9, 0), new(17, 35)),
        ["XPAR"] = new("Europe/Paris", new(9, 0), new(17, 35)),
        ["XAMS"] = new("Europe/Amsterdam", new(9, 0), new(17, 35)),
        ["XSWX"] = new("Europe/Zurich", new(9, 0), new(17, 30)),
        ["XTKS"] = new("Asia/Tokyo", new(9, 0), new(15, 30)),
        ["XHKG"] = new("Asia/Hong_Kong", new(9, 30), new(16, 10)),
        ["XASX"] = new("Australia/Sydney", new(10, 0), new(16, 12)),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The market whose regular close is the latest in UTC.</summary>
    public static ListingMarketHours LastToClose => UsEquities;

    public static bool TryGet(string? mic, out ListingMarketHours hours)
    {
        hours = default;
        return mic is not null && ByMic.TryGetValue(mic, out hours);
    }

    public DateTimeOffset ToUtc(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId).GetUtcOffset(local)).ToUniversalTime();
    }
}
