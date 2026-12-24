using System.Collections.Frozen;

namespace Meridian.Contracts.Domain;

/// <summary>
/// When a trading date can begin on a listing market and when its regular session opens and closes, as instants. The local time is earlier than
/// any venue of that market opens (04:00 New York, where pre-market trading starts, and 07:00
/// elsewhere), so a record taken before it cannot hold a trade of that date. It is not a session
/// calendar: it does not know holidays, and derivatives exchanges are left out because their trading
/// date starts the evening before.
/// </summary>
public static class ListingMarketDay
{
    private static readonly TimeOnly UsPreMarket = new(4, 0);
    private static readonly TimeOnly BeforeAnyVenue = new(7, 0);

    private static readonly FrozenDictionary<string, (TimeZoneInfo Zone, TimeOnly Start, TimeOnly Open, TimeOnly Close)> Markets = Build();

    /// <summary>
    /// The first instant a regular session of <paramref name="date"/> opens anywhere: 10:00 in New Zealand
    /// summer time. A record taken before it precedes that trading date whatever the market is.
    /// </summary>
    public static DateTimeOffset EarliestStartAnywhere(DateOnly date) => new(date.ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(13));

    /// <summary>The latest instant <paramref name="date"/> can begin to trade: 07:00 eight hours behind UTC.</summary>
    public static DateTimeOffset LatestStartAnywhere(DateOnly date) => new(date.ToDateTime(BeforeAnyVenue), TimeSpan.FromHours(-8));

    /// <summary>
    /// When every market named here has closed for <paramref name="date"/>: 16:00 in New York, the last of them.
    /// </summary>
    public static DateTimeOffset LatestClose(DateOnly date)
        => TryGetClose("XNYS", date, out var close) ? close : new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero);

    /// <summary>
    /// When the regular session of <paramref name="mic"/> opens on <paramref name="date"/>. False for a market whose
    /// hours are not known here. Between <see cref="TryGetStart"/> and this, a new holding may be an early trade of
    /// that date or a trade of the day before that was only booked overnight.
    /// </summary>
    public static bool TryGetOpen(string? mic, DateOnly date, out DateTimeOffset openUtc)
    {
        openUtc = default;
        if (!TryGetMarket(mic, out var market))
            return false;

        openUtc = ToUtc(market.Zone, date, market.Open);
        return true;
    }

    /// <summary>
    /// The regular close of <paramref name="mic"/> on <paramref name="date"/>, closing auction included. False for a
    /// market whose hours are not known here. A record taken before it cannot show what was bought later that day.
    /// </summary>
    public static bool TryGetClose(string? mic, DateOnly date, out DateTimeOffset closeUtc)
    {
        closeUtc = default;
        if (!TryGetMarket(mic, out var market))
            return false;

        closeUtc = ToUtc(market.Zone, date, market.Close);
        return true;
    }

    /// <summary>
    /// When <paramref name="date"/> can begin to trade on <paramref name="mic"/>. False for a market whose
    /// hours are not known here, so callers do not guess one.
    /// </summary>
    public static bool TryGetStart(string? mic, DateOnly date, out DateTimeOffset startUtc)
    {
        startUtc = default;
        if (!TryGetMarket(mic, out var market))
            return false;

        startUtc = ToUtc(market.Zone, date, market.Start);
        return true;
    }

    private static bool TryGetMarket(string? mic, out (TimeZoneInfo Zone, TimeOnly Start, TimeOnly Open, TimeOnly Close) market)
    {
        market = default;
        return mic is not null && Markets.TryGetValue(mic.Trim().ToUpperInvariant(), out market);
    }

    private static DateTimeOffset ToUtc(TimeZoneInfo zone, DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static FrozenDictionary<string, (TimeZoneInfo, TimeOnly, TimeOnly, TimeOnly)> Build()
    {
        var markets = new Dictionary<string, (TimeZoneInfo, TimeOnly, TimeOnly, TimeOnly)>(StringComparer.Ordinal);
        Add("America/New_York", "Eastern Standard Time", UsPreMarket, new(9, 30), new(16, 0),
            "XNAS", "XNYS", "ARCX", "XASE", "XCHI", "XBOS", "XPHL", "BATS", "BATY", "EDGA", "EDGX", "IEXG", "MEMX", "MIHI", "LTSE", "FINN", "OTCM");
        Add("America/Toronto", "Eastern Standard Time", BeforeAnyVenue, new(9, 30), new(16, 0), "XTSE");
        Add("Europe/London", "GMT Standard Time", BeforeAnyVenue, new(8, 0), new(16, 35), "XLON");
        Add("Europe/Berlin", "W. Europe Standard Time", BeforeAnyVenue, new(9, 0), new(17, 35), "XETR");
        Add("Europe/Paris", "Romance Standard Time", BeforeAnyVenue, new(9, 0), new(17, 35), "XPAR");
        Add("Europe/Amsterdam", "W. Europe Standard Time", BeforeAnyVenue, new(9, 0), new(17, 35), "XAMS");
        Add("Europe/Zurich", "W. Europe Standard Time", BeforeAnyVenue, new(9, 0), new(17, 30), "XSWX");
        Add("Asia/Tokyo", "Tokyo Standard Time", BeforeAnyVenue, new(9, 0), new(15, 30), "XTKS");
        Add("Asia/Hong_Kong", "China Standard Time", BeforeAnyVenue, new(9, 30), new(16, 10), "XHKG");
        Add("Australia/Sydney", "AUS Eastern Standard Time", BeforeAnyVenue, new(10, 0), new(16, 12), "XASX");
        return markets.ToFrozenDictionary(StringComparer.Ordinal);

        void Add(string iana, string windows, TimeOnly start, TimeOnly open, TimeOnly close, params string[] mics)
        {
            // Hosts with invariant globalization on Windows know only the Windows names. A host that
            // knows neither leaves the market unknown rather than failing at startup.
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(iana, out var zone) && !TimeZoneInfo.TryFindSystemTimeZoneById(windows, out zone))
                return;
            foreach (var mic in mics)
                markets.Add(mic, (zone, start, open, close));
        }
    }
}
