using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.Domain.Events;

/// <summary>
/// A derived view of an immutable publication. The receipt clock orders publications,
/// never identifies redeliveries. A provider revision token, when present, can distinguish
/// a real return to an earlier price and volume from a reconnect replay.
/// </summary>
public sealed record AggregateRevision(
    string WindowId, string ContentHash, string RevisionId, string RetainedEventId,
    DateTimeOffset ObservedAt, long ReceiveOrder)
{
    public static bool IsStreaming(MarketEvent item) =>
        item.Type == MarketEventType.AggregateBar && item.BackfillRevisionId is null && item.Payload is AggregateBarPayload;

    public static AggregateRevision From(MarketEvent item)
    {
        if (!IsStreaming(item) || item.Payload is not AggregateBarPayload bar)
            throw new ArgumentException("A streaming aggregate is required.", nameof(item));

        var window = Sha256Digest.ComputeUtf8(FormattableString.Invariant(
            $"window:v1|{item.Source.Length}:{item.Source}|{item.EffectiveSymbol.Length}:{item.EffectiveSymbol}|{bar.Feed?.Length}:{bar.Feed}|{(byte)bar.Timeframe}|{bar.StartTime.UtcTicks}"));
        var content = bar.ContentHash();
        var revision = Sha256Digest.ComputeUtf8($"revision:v1|{window}|{content}|{bar.ProviderRevision}");
        var retained = Sha256Digest.ComputeUtf8(FormattableString.Invariant(
            $"publication:v1|{revision}|{item.ReceivedAtUtc.UtcTicks}|{item.ReceivedAtMonotonic}|{bar.EndTime.UtcTicks}"));
        return new(window, content, revision, retained, item.ReceivedAtUtc, item.ReceivedAtMonotonic);
    }

    /// <summary>One immutable observation per window, independent of file enumeration order.
    /// At a knowledge cutoff, undated legacy arrivals cannot prove they were known.</summary>
    public static IReadOnlyList<MarketEvent> Current(IEnumerable<MarketEvent> observations, DateTimeOffset? knownBy = null)
    {
        var candidates = observations.Select(item => (Item: item, Revision: From(item)))
            .Where(x => knownBy is null || (x.Revision.ObservedAt != default && x.Revision.ObservedAt <= knownBy))
            .GroupBy(x => x.Revision.WindowId, StringComparer.Ordinal);
        return candidates.Select(group => group
                // Replaying an older revision must not promote it over a newer one.
                .GroupBy(x => x.Revision.RevisionId, StringComparer.Ordinal)
                .Select(copies => copies.OrderBy(x => x.Revision.ObservedAt)
                    .ThenBy(x => x.Revision.ReceiveOrder)
                    .ThenBy(x => x.Revision.RetainedEventId, StringComparer.Ordinal).First())
                .OrderByDescending(x => x.Revision.ObservedAt)
                .ThenByDescending(x => x.Revision.ReceiveOrder)
                .ThenBy(x => x.Revision.RetainedEventId, StringComparer.Ordinal).First())
            .OrderBy(x => x.Item.Timestamp).ThenBy(x => x.Revision.WindowId, StringComparer.Ordinal)
            .Select(x => x.Item).ToArray();
    }
}
