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
/// taken before it cannot show what was bought later that day. <see cref="OpenUtc"/> is the regular open on
/// the ex-date; a holding that first appears before it may have been bought the day before and booked overnight.
/// </para>
/// Freshness is counted back from the end of the last weekday before the ex-date in UTC, so a Friday
/// snapshot is not aged by the weekend in front of a Monday ex-date.
/// </summary>
internal readonly record struct DividendEntitlementCutoff(
    DateTimeOffset CutoffUtc, DateTimeOffset EarliestUtc, string? ListingMic, DateTimeOffset UncertainFromUtc, DateTimeOffset UncertainToUtc,
    DateTimeOffset LastCloseUtc, DateTimeOffset OpenUtc)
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
            ? new DividendEntitlementCutoff(start, earliest, listingMic, start, start, lastClose, ListingMarketDay.TryGetOpen(listingMic, exDate, out var open) ? open : start)
            : new DividendEntitlementCutoff(StartOfDayUtc(exDate), earliest, null,
                ListingMarketDay.EarliestStartAnywhere(exDate).ToUniversalTime(), ListingMarketDay.LatestStartAnywhere(exDate).ToUniversalTime(), lastClose, StartOfDayUtc(exDate));
    }

    /// <summary>
    /// Why the deciding snapshot cannot settle what was held when the ex-date began to trade, given the
    /// first snapshot after that; null when it can. A purchase, a sale or a short sale that may predate
    /// the ex-date is never read as if it had not happened.
    /// </summary>
    public string? DoubtFrom(DateTimeOffset decidedAsOf, decimal decided, DateTimeOffset nextAsOf, decimal next)
    {
        if (next == decided)
            return null;
        var beforeLastClose = decidedAsOf < LastCloseUtc;
        var larger = decided >= 0m ? next > decided || next < 0m : next < decided || next > 0m;
        // A holding that only shrinks after the last close was sold on the ex-date, before the regular open.
        if (nextAsOf < OpenUtc && (larger || beforeLastClose))
            return "that is before the market opened on the ex-date, so the change may have been traded the day before";
        var opened = (decided <= 0m && next > 0m) || (decided >= 0m && next < 0m);
        return beforeLastClose && opened
            ? "the earlier one was taken before the last close, so the change may have been traded before the ex-date"
            : null;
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
