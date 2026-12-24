using System.Collections.Frozen;

namespace Meridian.Contracts.Domain;

/// <summary>
/// When a trading date can begin on a listing market, as an instant. The local time is earlier than
/// any venue of that market opens (04:00 New York, where pre-market trading starts, and 07:00
/// elsewhere), so a record taken before it cannot hold a trade of that date. It is not a session
/// calendar: it does not know holidays, and derivatives exchanges are left out because their trading
/// date starts the evening before.
/// </summary>
public static class ListingMarketDay
{
    private static readonly TimeOnly UsPreMarket = new(4, 0);
    private static readonly TimeOnly BeforeAnyVenue = new(7, 0);

    private static readonly FrozenDictionary<string, (TimeZoneInfo Zone, TimeOnly Start)> Markets = Build();

    /// <summary>
    /// The first instant a regular session of <paramref name="date"/> opens anywhere: 10:00 in New Zealand
    /// summer time. A record taken before it precedes that trading date whatever the market is.
    /// </summary>
    public static DateTimeOffset EarliestStartAnywhere(DateOnly date) => new(date.ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(13));

    /// <summary>The latest instant <paramref name="date"/> can begin to trade: 07:00 eight hours behind UTC.</summary>
    public static DateTimeOffset LatestStartAnywhere(DateOnly date) => new(date.ToDateTime(BeforeAnyVenue), TimeSpan.FromHours(-8));

    /// <summary>
    /// When <paramref name="date"/> can begin to trade on <paramref name="mic"/>. False for a market whose
    /// hours are not known here, so callers do not guess one.
    /// </summary>
    public static bool TryGetStart(string? mic, DateOnly date, out DateTimeOffset startUtc)
    {
        startUtc = default;
        if (mic is null || !Markets.TryGetValue(mic.Trim().ToUpperInvariant(), out var market))
            return false;

        var local = date.ToDateTime(market.Start);
        startUtc = new DateTimeOffset(local, market.Zone.GetUtcOffset(local)).ToUniversalTime();
        return true;
    }

    private static FrozenDictionary<string, (TimeZoneInfo, TimeOnly)> Build()
    {
        var markets = new Dictionary<string, (TimeZoneInfo, TimeOnly)>(StringComparer.Ordinal);
        Add("America/New_York", "Eastern Standard Time", UsPreMarket,
            "XNAS", "XNYS", "ARCX", "XASE", "XCHI", "XBOS", "XPHL", "BATS", "BATY", "EDGA", "EDGX", "IEXG", "MEMX", "MIHI", "LTSE", "FINN", "OTCM");
        Add("America/Toronto", "Eastern Standard Time", BeforeAnyVenue, "XTSE");
        Add("Europe/London", "GMT Standard Time", BeforeAnyVenue, "XLON");
        Add("Europe/Berlin", "W. Europe Standard Time", BeforeAnyVenue, "XETR");
        Add("Europe/Paris", "Romance Standard Time", BeforeAnyVenue, "XPAR");
        Add("Europe/Amsterdam", "W. Europe Standard Time", BeforeAnyVenue, "XAMS");
        Add("Europe/Zurich", "W. Europe Standard Time", BeforeAnyVenue, "XSWX");
        Add("Asia/Tokyo", "Tokyo Standard Time", BeforeAnyVenue, "XTKS");
        Add("Asia/Hong_Kong", "China Standard Time", BeforeAnyVenue, "XHKG");
        Add("Australia/Sydney", "AUS Eastern Standard Time", BeforeAnyVenue, "XASX");
        return markets.ToFrozenDictionary(StringComparer.Ordinal);

        void Add(string iana, string windows, TimeOnly start, params string[] mics)
        {
            // Hosts with invariant globalization on Windows know only the Windows names. A host that
            // knows neither leaves the market unknown rather than failing at startup.
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(iana, out var zone) && !TimeZoneInfo.TryFindSystemTimeZoneById(windows, out zone))
                return;
            foreach (var mic in mics)
                markets.Add(mic, (zone, start));
        }
    }
}
