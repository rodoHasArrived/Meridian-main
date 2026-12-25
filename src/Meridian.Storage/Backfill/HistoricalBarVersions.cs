using System.Runtime.CompilerServices;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Storage.Backfill;

/// <summary>
/// Chooses between versions of one historical bar. A source can report a session again with other
/// values; storage keeps every version with the time it was received, and nothing is overwritten.
/// </summary>
/// <remarks>
/// <para>
/// As-traded (<see cref="HistoricalPriceBasis.Raw"/>) bars use the version received last, so a
/// vendor's correction takes effect. Every other basis keeps the original: a source restates a whole
/// adjusted series after a split or dividend, and taking only the sessions that were downloaded
/// again would put two price scales in one series and show a jump that never happened.
/// </para>
/// <para>
/// A bar stored without a receipt time predates versioning and counts as the oldest. When the choice
/// is between several such bars, nothing records which came first, so all of them are returned and
/// the caller decides, as before. Bars from different sources are never versions of each other.
/// </para>
/// </remarks>
public static class HistoricalBarVersions
{
    /// <summary>The bars a reader should use from <paramref name="events"/>, in their given order. Other events are kept.</summary>
    public static IReadOnlyList<MarketEvent> Select(IReadOnlyList<MarketEvent> events, Action<MarketEvent>? onSetAside = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count < 2)
            return events;

        Dictionary<BarKey, List<MarketEvent>>? groups = null;
        foreach (var item in events)
        {
            if (KeyOf(item) is not { } key)
                continue;
            groups ??= [];
            if (!groups.TryGetValue(key, out var versions))
                groups.Add(key, versions = []);
            versions.Add(item);
        }

        HashSet<MarketEvent>? setAside = null;
        foreach (var (key, versions) in groups ?? [])
        {
            if (versions.Count < 2 || versions.Select(ContentOf).Distinct(StringComparer.Ordinal).Count() < 2)
                continue;

            var received = key.Basis == HistoricalPriceBasis.Raw
                ? versions.Max(static item => item.ReceivedAtUtc)
                : versions.Min(static item => item.ReceivedAtUtc);
            // Every copy of the chosen values stays: a copy can carry its own ingestion evidence.
            var chosen = versions.Where(item => item.ReceivedAtUtc == received).Select(ContentOf).ToHashSet(StringComparer.Ordinal);
            foreach (var item in versions.Where(item => !chosen.Contains(ContentOf(item))))
            {
                (setAside ??= new(ReferenceEqualityComparer.Instance)).Add(item);
                onSetAside?.Invoke(item);
            }
        }

        return setAside is null ? events : events.Where(item => !setAside.Contains(item)).ToArray();
    }

    /// <summary><see cref="Select"/> over a replay, whose equal-timestamp events are adjacent.</summary>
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

    private static BarKey? KeyOf(MarketEvent item) => item.Payload is HistoricalBar bar
        ? new BarKey(
            item.EffectiveSymbol.ToUpperInvariant(),
            MarketDataSources.IsMissing(item.Source) ? MarketDataSources.Unknown : item.Source.Trim().ToUpperInvariant(),
            bar.SessionDate, bar.PriceBasis, bar.IsAdjusted, bar.AggregateWindow?.MeasurementIdentitySuffix() ?? string.Empty)
        : null;

    private readonly record struct BarKey(
        string Symbol, string Source, DateOnly Session, HistoricalPriceBasis Basis, bool? IsAdjusted, string Window);
}
