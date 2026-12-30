using System.Runtime.CompilerServices;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Storage.Backfill;

/// <summary>Why a stored version of a bar was not used.</summary>
public enum BarVersionSetAside
{
    /// <summary>The source later reported other values, and those are used.</summary>
    Superseded,
    /// <summary>An adjusted price was reported again, but not as part of a whole series.</summary>
    PartialRestatement,
    /// <summary>The whole adjusted series was downloaded again, and that download's values are used.</summary>
    SeriesReplaced,
    /// <summary>The whole adjusted series was downloaded again, and that download did not return this session.</summary>
    NotInSeries,
    /// <summary>This observation was made before the daily window ended.</summary>
    OpenSession
}

/// <summary>
/// Chooses between versions of one historical bar. A source can report a session again with other
/// values; storage keeps every version with the time it was received, and nothing is overwritten.
/// </summary>
/// <remarks>
/// <para>
/// As-traded (<see cref="HistoricalPriceBasis.Raw"/>) bars use the version received last, so a
/// vendor's correction takes effect. Every other basis keeps the original until one download has
/// fetched the whole series again (<see cref="SeriesDownloads"/>): a source restates a whole
/// adjusted series after a split or dividend, and taking only the sessions that were downloaded
/// again would put two price scales in one series and show a jump that never happened.
/// </para>
/// <para>
/// A bar stored without a receipt time predates versioning and counts as the oldest. When the choice
/// is between several such bars, nothing records which came first, so all of them are returned and
/// the caller decides, as before. Bars from different sources are never versions of each other.
/// </para>
/// </remarks>
public static partial class HistoricalBarVersions
{
    /// <summary>Adjusted and undeclared daily observations require a consistent price scale across sessions.</summary>
    public static bool RequiresSeriesEvidence(MarketEvent item) =>
        item.Payload is HistoricalBar { PriceBasis: not HistoricalPriceBasis.Raw, AggregateWindow: null or { Session: "daily", IsPartial: false } };

    /// <summary>
    /// A reader with one daily value per provider cannot silently merge IEX with SIP
    /// or assign an unknown legacy feed to either. Run after version selection and
    /// source filtering. This leaves raw records available for cross-feed research.
    /// </summary>
    public static string? ProjectionProblem(IEnumerable<HistoricalBar> sourceBars)
    {
        foreach (var session in sourceBars.GroupBy(static bar => bar.SessionDate))
        {
            var first = session.First();
            foreach (var other in session.Skip(1))
            {
                if (first.AggregateWindow?.Feed != other.AggregateWindow?.Feed)
                    return $"Different or unknown feeds supply bars for {session.Key:yyyy-MM-dd}. Select one feed for this session.";
                if ((first.MeasurementIdentitySuffix().Length > 0 || other.MeasurementIdentitySuffix().Length > 0)
                    && BackfillBatchRevision.HashHistoricalRow(first) != BackfillBatchRevision.HashHistoricalRow(other))
                    return $"Conflicting measurements remain for {session.Key:yyyy-MM-dd}. Review the stored versions.";
            }
        }
        return null;
    }

    /// <summary>
    /// The bars a reader should use from everything it read, in their given order. Other events are
    /// kept. A download replaces an adjusted series when it covers the series from its first bar here.
    /// </summary>
    public static async Task<IReadOnlyList<MarketEvent>> SelectAsync(
        IReadOnlyList<MarketEvent> events, SeriesDownloads downloads, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(downloads);
        await downloads.LoadAsync(events, ct).ConfigureAwait(false);
        var first = new Dictionary<HistoricalSeriesKey, DateOnly>();
        foreach (var item in events)
        {
            if (HistoricalSeriesKey.Of(item) is { } key && item.Payload is HistoricalBar bar
                && (!first.TryGetValue(key, out var earliest) || bar.SessionDate < earliest))
                first[key] = bar.SessionDate;
        }

        return Select(events, null, series => downloads.Find(series, first[series]), downloads);
    }

    /// <summary>
    /// <see cref="Select(IReadOnlyList{MarketEvent}, Action{MarketEvent, BarVersionSetAside}?)"/> for one part
    /// of a longer replay that starts on <paramref name="from"/>.
    /// </summary>
    public static async Task<IReadOnlyList<MarketEvent>> SelectAsync(
        IReadOnlyList<MarketEvent> events, SeriesDownloads downloads, DateOnly from,
        Action<MarketEvent, BarVersionSetAside>? onSetAside, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(downloads);
        await downloads.LoadAsync(events, ct).ConfigureAwait(false);
        return Select(events, onSetAside, series => downloads.Find(series, from), downloads, downloads.PendingRestatements(from));
    }

    /// <summary>The bars to use when no download is known to have replaced an adjusted series.</summary>
    public static IReadOnlyList<MarketEvent> Select(
        IReadOnlyList<MarketEvent> events, Action<MarketEvent, BarVersionSetAside>? onSetAside = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        return Select(events, onSetAside, static _ => null);
    }

    private static IReadOnlyList<MarketEvent> Select(
        IReadOnlyList<MarketEvent> events, Action<MarketEvent, BarVersionSetAside>? onSetAside, Func<HistoricalSeriesKey, SeriesDownload?> downloadOf,
        SeriesDownloads? downloads = null, SeriesDownloads.RejectedRestatements? pending = null)
    {
        Dictionary<BarKey, List<MarketEvent>>? groups = null;
        HashSet<MarketEvent>? setAside = null;
        foreach (var item in events)
        {
            // A later wall clock cannot turn an open observation into a close.
            // Exclude it before choosing even the first version of an adjusted series.
            if (item.Payload is HistoricalBar { AggregateWindow.IsPartial: true })
            {
                (setAside ??= new(ReferenceEqualityComparer.Instance)).Add(item);
                onSetAside?.Invoke(item, BarVersionSetAside.OpenSession);
                continue;
            }
            if (KeyOf(item) is not { } key)
                continue;
            groups ??= [];
            if (!groups.TryGetValue(key, out var versions))
                groups.Add(key, versions = []);
            versions.Add(item);
        }

        foreach (var (key, versions) in groups ?? [])
        {
            var download = key.Series.Basis == HistoricalPriceBasis.Raw || key.Series.Intraday is not null ? null : downloadOf(key.Series);
            List<MarketEvent>? unconfirmed = null;
            if (downloads is not null && key.Series is { Basis: not HistoricalPriceBasis.Raw, Intraday: null })
            {
                for (var i = versions.Count - 1; i >= 0; i--)
                {
                    var row = versions[i];
                    if (!downloads.OnlyInIncompleteRefresh(key.Series, key.Session, row, download))
                        continue;
                    (setAside ??= new(ReferenceEqualityComparer.Instance)).Add(row);
                    onSetAside?.Invoke(row, BarVersionSetAside.PartialRestatement);
                    (unconfirmed ??= []).Add(row);
                    versions.RemoveAt(i);
                }
                if (versions.Count == 0)
                    continue;
            }
            var (chosen, reason) = Choose(key, versions, download);
            MarketEvent? basis = null;
            // A withheld row can be the only stored copy of a price reported
            // again in a later refresh. Its hash still identifies that job.
            if (unconfirmed is not null)
                foreach (var item in unconfirmed)
                    CheckRepricing(item);
            if (chosen is null)
                continue;
            foreach (var item in versions.Where(item => !chosen.Contains(ContentOf(item))))
            {
                (setAside ??= new(ReferenceEqualityComparer.Instance)).Add(item);
                onSetAside?.Invoke(item, reason);
                CheckRepricing(item);
            }

            void CheckRepricing(MarketEvent item)
            {
                if (chosen is { Count: 0 } || key.Series.Basis == HistoricalPriceBasis.Raw || key.Series.Intraday is not null)
                    return;
                basis ??= versions.Where(row => chosen is null || chosen.Contains(ContentOf(row))).MinBy(static row => row.ReceivedAtUtc);
                if (basis is null || !PricesDiffer(basis, item))
                    return;
                var baseline = download is not null && download.ReceivedAtUtc > basis.ReceivedAtUtc
                    ? download.ReceivedAtUtc : basis.ReceivedAtUtc;
                (pending ??= new(downloads)).Record(key.Series, key.Session, item, baseline);
            }
        }

        // Taking a new Wednesday from a partial post-split refresh while
        // keeping pre-split Monday and Tuesday creates a fictitious return.
        // Bind the first appearance to the affected receipt or download.
        // Independent sessions can arrive before the next full replacement.
        if (pending is { IsEmpty: false })
        {
            foreach (var (key, versions) in groups ?? [])
            {
                if (versions.MinBy(static row => row.ReceivedAtUtc) is not { } first ||
                    !pending.Contains(key.Series, key.Session, first))
                    continue;
                // A slower partial job can finish after an independent whole
                // download confirmed this session. Choose has already restricted
                // the surviving versions to that download's row hash.
                if (downloadOf(key.Series) is { } confirmed && key.Session <= confirmed.Through &&
                    confirmed.Rows.ContainsKey(SeriesDownloads.Day(key.Session)))
                    continue;
                foreach (var item in versions)
                {
                    if ((setAside ??= new(ReferenceEqualityComparer.Instance)).Add(item))
                        onSetAside?.Invoke(item, BarVersionSetAside.PartialRestatement);
                }
            }
        }

        return setAside is null ? events : events.Where(item => !setAside.Contains(item)).ToArray();
    }

    internal static bool PricesDiffer(MarketEvent left, MarketEvent right) =>
        left.Payload is HistoricalBar a && right.Payload is HistoricalBar b &&
        (a.Open != b.Open || a.High != b.High || a.Low != b.Low || a.Close != b.Close);

    /// <summary>The values to use, or null when every version stays.</summary>
    private static (HashSet<string>? Chosen, BarVersionSetAside Reason) Choose(BarKey key, List<MarketEvent> versions, SeriesDownload? download)
    {
        if (download is not null && key.Session <= download.Through)
        {
            if (download.Rows.TryGetValue(SeriesDownloads.Day(key.Session), out var hash))
            {
                var downloaded = versions.Select(ContentOf).Where(content => content.StartsWith(hash, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
                return (downloaded, downloaded.Count > 0 ? BarVersionSetAside.SeriesReplaced : BarVersionSetAside.NotInSeries);
            }

            // Stored before the download ran, so it is on the old scale and the source dropped it.
            if (versions.Min(static item => item.ReceivedAtUtc) <= download.ReceivedAtUtc)
                return ([], BarVersionSetAside.NotInSeries);
        }

        if (versions.Count < 2 || versions.Select(ContentOf).Distinct(StringComparer.Ordinal).Count() < 2)
            return default;

        var latest = key.Series.Basis == HistoricalPriceBasis.Raw;
        var received = latest
            ? versions.Max(static item => item.ReceivedAtUtc)
            : versions.Min(static item => item.ReceivedAtUtc);
        // Every copy of the chosen values stays: a copy can carry its own ingestion evidence.
        return (versions.Where(item => item.ReceivedAtUtc == received).Select(ContentOf).ToHashSet(StringComparer.Ordinal),
            latest ? BarVersionSetAside.Superseded : BarVersionSetAside.PartialRestatement);
    }

    /// <summary><see cref="Select(IReadOnlyList{MarketEvent}, Action{MarketEvent, BarVersionSetAside}?)"/> over a replay, whose equal-timestamp events are adjacent. Use it only where every bar is as traded.</summary>
    public static async IAsyncEnumerable<MarketEvent> SelectAsync(
        IAsyncEnumerable<MarketEvent> events, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        var window = new List<MarketEvent>();
        await foreach (var item in events.WithCancellation(ct).ConfigureAwait(false))
        {
            if (window.Count > 0 && window[0].Timestamp != item.Timestamp)
            {
                foreach (var chosen in Select(window))
                    yield return chosen;
                window.Clear();
            }

            window.Add(item);
        }

        foreach (var chosen in Select(window))
            yield return chosen;
    }

    /// <summary>
    /// Whether <paramref name="incoming"/> repeats the values this source reported last. Returning to
    /// an older value is a new version, because the latest one differs.
    /// </summary>
    internal static bool RepeatsLatest(IReadOnlyList<MarketEvent> stored, MarketEvent incoming)
    {
        var key = KeyOf(incoming);
        MarketEvent? latest = null;
        foreach (var item in stored)
        {
            // Later lines win a tie: the file is append-only.
            if (KeyOf(item) == key && (latest is null || item.ReceivedAtUtc >= latest.ReceivedAtUtc))
                latest = item;
        }

        return key is not null && latest is not null && ContentOf(latest) == ContentOf(incoming);
    }

    private static string ContentOf(MarketEvent item) => BackfillBatchRevision.HashRow(item);

    private static BarKey? KeyOf(MarketEvent item) => HistoricalSeriesKey.Of(item) is { } series
        ? new BarKey(series, ((HistoricalBar)item.Payload).SessionDate)
        : null;

    private readonly record struct BarKey(HistoricalSeriesKey Series, DateOnly Session);
}
