using Meridian.Contracts.Domain;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The position window that decides who is owed a dividend. The holder when the ex-date begins to
/// trade on the listing market is entitled: selling on the ex-date keeps the dividend and buying on it
/// does not earn it. That instant depends on the market. An evening sync in New York already falls on
/// the ex-date in UTC, and a Tokyo ex-date opens on the UTC day before.
/// <para>
/// When the listing market is not recorded the cutoff is the end of the UTC day before the ex-date.
/// Snapshots between <see cref="UncertainFromUtc"/> and <see cref="UncertainToUtc"/> may then fall on
/// either side of the real opening, so the caller must not decide on one that another contradicts.
/// </para>
/// <para>
/// <see cref="LastCloseUtc"/> is the regular close on the last weekday before the ex-date. A snapshot
/// taken before it cannot show what was bought later that day.
/// </para>
/// Freshness is counted back from the end of the last weekday before the ex-date in UTC, so a Friday
/// snapshot is not aged by the weekend in front of a Monday ex-date.
/// </summary>
internal readonly record struct DividendEntitlementCutoff(
    DateTimeOffset CutoffUtc, DateTimeOffset EarliestUtc, string? ListingMic, DateTimeOffset UncertainFromUtc, DateTimeOffset UncertainToUtc,
    DateTimeOffset LastCloseUtc)
{
    /// <summary>How far a market's trading day can begin or end before or after the same UTC day.</summary>
    public static readonly TimeSpan MarketDaySpread = TimeSpan.FromDays(1);

    public static DividendEntitlementCutoff For(DateOnly exDate, int maximumPositionAgeDays, string? listingMic = null)
    {
        var dayBefore = exDate.AddDays(-1);
        var lastWeekday = dayBefore.DayOfWeek switch
        {
            DayOfWeek.Saturday => dayBefore.AddDays(-1),
            DayOfWeek.Sunday => dayBefore.AddDays(-2),
            _ => dayBefore
        };
        var earliest = StartOfDayUtc(lastWeekday.AddDays(1)).AddDays(-maximumPositionAgeDays).AddTicks(-1);
        var lastClose = ListingMarketDay.TryGetClose(listingMic, lastWeekday, out var close) ? close : ListingMarketDay.LatestClose(lastWeekday);
        return ListingMarketDay.TryGetStart(listingMic, exDate, out var start)
            ? new DividendEntitlementCutoff(start, earliest, listingMic, start, start, lastClose)
            : new DividendEntitlementCutoff(StartOfDayUtc(exDate), earliest, null,
                ListingMarketDay.EarliestStartAnywhere(exDate).ToUniversalTime(), ListingMarketDay.LatestStartAnywhere(exDate).ToUniversalTime(), lastClose);
    }

    /// <summary>
    /// The market a security is listed on when <paramref name="exDate"/> trades: its primary listing
    /// market, otherwise the one market its listing identifiers name. Null when the record does not say.
    /// </summary>
    public static string? ListingMarketOf(SecurityDetailDto security, DateOnly exDate)
    {
        if (SecurityListingIdentity.ResolvePrimaryListingMic(security.CommonTerms) is { } primary)
            return primary;

        var at = StartOfDayUtc(exDate);
        var listed = security.Identifiers
            .Where(identifier => identifier.Kind == SecurityIdentifierKind.ListingId
                && identifier.ValidFrom <= at && (identifier.ValidTo is null || identifier.ValidTo > at))
            .Select(static identifier => ListingId.TryParse(identifier.Value, out var listing) ? listing.Mic.Value : null)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return listed.Length == 1 ? listed[0] : null;
    }

    public bool Covers(DateTimeOffset asOf) => asOf >= EarliestUtc && asOf < CutoffUtc;

    /// <summary>Whether a snapshot may be from before or from after the ex-date began to trade.</summary>
    public bool IsUncertain(DateTimeOffset asOf) => asOf >= UncertainFromUtc && asOf < UncertainToUtc;

    private static DateTimeOffset StartOfDayUtc(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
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
