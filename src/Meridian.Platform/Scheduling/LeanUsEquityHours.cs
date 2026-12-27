using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;

namespace Meridian.Platform.Scheduling;

/// <summary>
/// US equity closures, early closes and session hours as QuantConnect LEAN publishes them
/// (Apache-2.0). A second opinion on <see cref="TradingCalendar"/>, never a replacement for it:
/// <see cref="ExchangeHoursCheck"/> compares the two and nothing schedules, prices or posts from this.
/// </summary>
/// <remarks>
/// Reads version 2 of LEAN's <c>market-hours.json</c>. Only the features the US equity entry uses are
/// read; anything else in that entry is refused, because skipping it could hide a closure.
/// </remarks>
public sealed class LeanUsEquityHours
{
    public const string UpstreamRepository = "https://github.com/QuantConnect/Lean";
    public const string UpstreamPath = "Data/market-hours/market-hours.json";
    public const string UpstreamCommit = "3b9b8e2c5f1e832f69b6e2c4f804ab95ad291268";

    /// <summary>SHA-256 of the whole upstream file the embedded entry was selected from.</summary>
    public const string UpstreamSha256 = "736c1a73c7c442fd37ff64ed5469cd63fd917e884c2ea8870711313cec9192f9";

    public const string License = "Apache-2.0";

    private const string FormatVersion = "2";
    private const string ResourceName = "Meridian.Platform.lean-us-equity-market-hours.json";
    private const string Closed = "closed";
    private const string EarlyClose = "earlyclose";
    private const string Weekdays = "monday-friday";

    private static readonly Lazy<LeanUsEquityHours> PinnedReference = new(LoadPinned);

    private readonly HashSet<DateOnly> _closures;
    private readonly HashSet<DateOnly> _earlyCloses;
    private readonly IReadOnlyList<HoursPeriod> _periods;

    private LeanUsEquityHours(
        string version, HashSet<DateOnly> closures, HashSet<DateOnly> earlyCloses, IReadOnlyList<HoursPeriod> periods)
    {
        Version = version;
        _closures = closures;
        _earlyCloses = earlyCloses;
        _periods = periods;
        From = new DateOnly(closures.Min().Year, 1, 1);
        EarlyClosesFrom = new DateOnly(earlyCloses.Min().Year, 1, 1);
        Through = closures.Union(earlyCloses).Max();
    }

    /// <summary>The entry shipped with Meridian, selected from <see cref="UpstreamCommit"/>.</summary>
    public static LeanUsEquityHours Pinned => PinnedReference.Value;

    /// <summary>The upstream commit, or the digest of an operator-supplied file.</summary>
    public string Version { get; }

    /// <summary>Start of the first year that lists a closure. Earlier dates are unknown, not open.</summary>
    public DateOnly From { get; }

    /// <summary>
    /// Start of the first year that lists an early close. LEAN lists closures from 1998 but none of
    /// that year's early closes, so 1998 says nothing about them.
    /// </summary>
    public DateOnly EarlyClosesFrom { get; }

    /// <summary>The last date listed. LEAN's format defines everything after it as unknown.</summary>
    public DateOnly Through { get; }

    public bool Covers(DateOnly date) => date >= From && date <= Through;

    /// <summary>True when the reference has no session on a covered date.</summary>
    public bool IsClosed(DateOnly date)
    {
        RequireCovered(date);
        return date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || _closures.Contains(date);
    }

    /// <summary>True when the reference closes early on a covered date.</summary>
    public bool IsEarlyClose(DateOnly date)
    {
        RequireCovered(date);
        return !IsClosed(date) && _earlyCloses.Contains(date);
    }

    /// <summary>
    /// The session segments of a covered date, empty when closed. Times are offsets from that date's
    /// Eastern midnight, so an overnight segment starts below zero.
    /// </summary>
    public IReadOnlyList<ExchangeHoursSegment> SegmentsOn(DateOnly date)
    {
        if (IsClosed(date))
            return [];
        var period = _periods.Last(period => period.From <= date);
        return _earlyCloses.Contains(date) ? period.EarlyClose : period.Regular;
    }

    /// <summary>Reads a complete LEAN <c>market-hours.json</c> the operator downloaded.</summary>
    /// <exception cref="FormatException">The content is not a supported market-hours file.</exception>
    public static LeanUsEquityHours Parse(ReadOnlySpan<byte> content) =>
        Parse(content, $"sha256:{Sha256Digest.Compute(content)}");

    private static LeanUsEquityHours LoadPinned()
    {
        using var stream = typeof(LeanUsEquityHours).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Parse(buffer.ToArray(), UpstreamCommit);
    }

    private static LeanUsEquityHours Parse(ReadOnlySpan<byte> content, string version)
    {
        try
        {
            var reader = new Utf8JsonReader(content);
            using var document = JsonDocument.ParseValue(ref reader);
            return Read(document.RootElement, version);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException($"Not a readable LEAN market-hours file: {ex.Message}", ex);
        }
    }

    private static LeanUsEquityHours Read(JsonElement root, string version)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(FormatVersion, out var database))
        {
            throw new FormatException(
                $"The file does not hold version {FormatVersion} of LEAN's market-hours format. "
                + "Use Data/market-hours/market-hours.json, not the older market-hours-database.json.");
        }

        var entry = database.GetProperty("entries").GetProperty("equity").EnumerateArray()
            .Where(static item => item.GetProperty("market").GetString() == "usa"
                && item.GetProperty("tickers").EnumerateArray().Any(static ticker => ticker.GetString() is "*" or "[*]"))
            .ToArray() is [var only]
                ? only
                : throw new FormatException("The file must hold exactly one US equity entry for every ticker.");
        RefuseUnknown(entry, "the US equity entry",
            "market", "tickers", "dataTimeZone", "exchangeTimeZone", "calendars", "schedule");
        if (entry.GetProperty("exchangeTimeZone").GetString() != "America/New_York")
            throw new FormatException("The US equity entry is not in America/New_York time.");
        if (entry.GetProperty("calendars").EnumerateArray().Select(static item => item.GetString()).ToArray() is not [{ } calendarName])
            throw new FormatException("The US equity entry must use exactly one calendar.");

        var calendar = database.GetProperty("calendars").GetProperty(calendarName);
        RefuseUnknown(calendar, $"calendar '{calendarName}'", "days", "noticeDays", "overrideLevel");
        var days = calendar.GetProperty("days");
        RefuseUnknown(days, $"the days of calendar '{calendarName}'", Closed, EarlyClose);
        var closures = ReadDates(days, Closed);
        var earlyCloses = ReadDates(days, EarlyClose);

        var schedule = database.GetProperty("schedules").GetProperty(entry.GetProperty("schedule").GetString()!);
        var periods = schedule.EnumerateArray().Select(ReadPeriod).OrderBy(static period => period.From).ToArray();
        if (periods.Length == 0 || periods[0].From != DateOnly.MinValue)
            throw new FormatException("The US equity schedule does not cover its earliest dates.");

        return new LeanUsEquityHours(version, closures, earlyCloses, periods);
    }

    private static HoursPeriod ReadPeriod(JsonElement period)
    {
        RefuseUnknown(period, "the US equity schedule", "from", Weekdays, EarlyClose);
        return new HoursPeriod(
            period.TryGetProperty("from", out var from) ? ReadDate(from) : DateOnly.MinValue,
            ReadSegments(period.GetProperty(Weekdays)),
            ReadSegments(period.GetProperty(EarlyClose)));
    }

    private static HashSet<DateOnly> ReadDates(JsonElement days, string kind)
    {
        var dates = days.GetProperty(kind).EnumerateArray().Select(ReadDate).ToHashSet();
        return dates.Count > 0 ? dates : throw new FormatException($"The US equity calendar lists no '{kind}' dates.");
    }

    private static DateOnly ReadDate(JsonElement value) =>
        DateOnly.TryParseExact(value.GetString(), ["yyyyMMdd", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : throw new FormatException($"'{value}' is not a market-hours date.");

    private static ExchangeHoursSegment[] ReadSegments(JsonElement segments) =>
        segments.EnumerateArray().Select(static segment =>
        {
            RefuseUnknown(segment, "a session segment", "start", "end", "state");
            return new ExchangeHoursSegment(
                segment.GetProperty("state").GetString() switch
                {
                    "overnight" => "overnight",
                    "premarket" => "pre-market",
                    "market" => "regular",
                    "postmarket" => "after-hours",
                    var state => throw new FormatException($"Session state '{state}' is not supported.")
                },
                ReadTime(segment.GetProperty("start")),
                ReadTime(segment.GetProperty("end")));
        }).ToArray();

    private static TimeSpan ReadTime(JsonElement value) =>
        TimeSpan.TryParseExact(value.GetString(), "c", CultureInfo.InvariantCulture, out var time)
            ? time
            : throw new FormatException($"'{value}' is not a session time.");

    private static void RefuseUnknown(JsonElement element, string owner, params ReadOnlySpan<string> known)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!known.Contains(property.Name))
                throw new FormatException($"Unsupported property '{property.Name}' in {owner}.");
        }
    }

    private void RequireCovered(DateOnly date)
    {
        if (!Covers(date))
            throw new ArgumentOutOfRangeException(nameof(date), date, $"The reference covers {From:yyyy-MM-dd} to {Through:yyyy-MM-dd}.");
    }

    private sealed record HoursPeriod(
        DateOnly From, IReadOnlyList<ExchangeHoursSegment> Regular, IReadOnlyList<ExchangeHoursSegment> EarlyClose);
}

/// <summary>One part of a trading date, as offsets from that date's Eastern midnight.</summary>
/// <param name="SessionType">overnight, pre-market, regular or after-hours.</param>
/// <param name="Start">Start offset; negative when the segment begins the evening before.</param>
/// <param name="End">End offset.</param>
public sealed record ExchangeHoursSegment(string SessionType, TimeSpan Start, TimeSpan End);
