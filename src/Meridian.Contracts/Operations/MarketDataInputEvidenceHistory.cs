using System.Text.Json;

namespace Meridian.Contracts.Operations;

/// <summary>
/// An append-only, first-occurrence-ordered set of frozen market-input evidence that can produce
/// the same journal tags as <see cref="MarketDataInputEvidenceTags.Create"/> over its items
/// without freezing, deduplicating and serializing the whole history again.
/// </summary>
/// <remarks>
/// A position that stays open keeps every fill's inputs, so rebuilding its tags from the full
/// list on each fill costs time in proportion to the fills it has held. Each item here is frozen
/// and serialized once, when it is first appended. Instances are mutable and must be owned by a
/// single holder; callers copy rather than share them, or take a <see cref="Snapshot"/>, which is
/// immutable and safe to read from another thread while the history keeps growing.
/// </remarks>
public sealed class MarketDataInputEvidenceHistory
{
    private readonly List<MarketDataInputEvidence> _items;
    private readonly HashSet<MarketDataInputEvidence> _seen;
    private MarketDataInputEvidenceSnapshot _snapshot = MarketDataInputEvidenceSnapshot.Empty;

    /// <summary>Creates a history holding the frozen, distinct <paramref name="inputs"/>.</summary>
    public MarketDataInputEvidenceHistory(IEnumerable<MarketDataInputEvidence> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        _items = [];
        _seen = [];
        Append(inputs);
    }

    private MarketDataInputEvidenceHistory(MarketDataInputEvidenceHistory source)
    {
        _items = new List<MarketDataInputEvidence>(source._items);
        _seen = new HashSet<MarketDataInputEvidence>(source._seen);
        _snapshot = source._snapshot;
    }

    /// <summary>The retained inputs, in the order each was first appended.</summary>
    public IReadOnlyList<MarketDataInputEvidence> Items => _items.AsReadOnly();

    /// <summary>The number of distinct retained inputs.</summary>
    public int Count => _items.Count;

    /// <summary>
    /// Freezes <paramref name="inputs"/> and appends those not already retained, preserving the
    /// first-occurrence order that <c>Concat(...).Distinct()</c> would give.
    /// </summary>
    public void Append(IEnumerable<MarketDataInputEvidence> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var frozen = MarketDataInputEvidenceTags.Freeze(inputs.ToArray()) ?? [];
        foreach (var input in frozen)
        {
            if (!_seen.Add(input))
                continue;

            _items.Add(input);
            _snapshot = _snapshot.With(JsonSerializer.Serialize(input, MarketDataInputEvidenceJsonContext.Default.MarketDataInputEvidence));
        }
    }

    /// <summary>Returns an independent copy that later appends to either instance do not affect.</summary>
    public MarketDataInputEvidenceHistory Copy() => new(this);

    /// <summary>
    /// Returns the history as it stands now. Later appends do not change it, and it shares the
    /// serialized items with the history, so keeping one per fill costs a fixed amount each
    /// instead of another copy of everything the position has retained.
    /// </summary>
    public MarketDataInputEvidenceSnapshot Snapshot() => _snapshot;

    /// <summary>
    /// Returns the tags <see cref="MarketDataInputEvidenceTags.Create"/> returns for <see cref="Items"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> ToTags()
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [MarketDataInputEvidenceTags.VersionTag] = "1",
            [MarketDataInputEvidenceTags.InputsTag] = _snapshot.ToJson()
        };
}

/// <summary>
/// An immutable point in a <see cref="MarketDataInputEvidenceHistory"/>: the last serialized item
/// and a link to the snapshot before it. Successive snapshots of one history share every earlier
/// item.
/// </summary>
public sealed class MarketDataInputEvidenceSnapshot
{
    internal static readonly MarketDataInputEvidenceSnapshot Empty = new(string.Empty, null, 0);

    private readonly string _item;
    private readonly MarketDataInputEvidenceSnapshot? _previous;
    private readonly long _itemsLength; // every item up to this one, with the commas between them

    private MarketDataInputEvidenceSnapshot(string item, MarketDataInputEvidenceSnapshot? previous, long itemsLength)
    {
        _item = item;
        _previous = previous;
        _itemsLength = itemsLength;
    }

    internal MarketDataInputEvidenceSnapshot With(string item)
        => new(item, this, _itemsLength + item.Length + (_previous is null ? 0 : 1));

    /// <summary>
    /// Builds the <see cref="MarketDataInputEvidenceTags.InputsTag"/> value for this point. The
    /// text is built on every call and is not kept, so callers that need it twice should hold it.
    /// </summary>
    public string ToJson()
        => string.Create(checked((int)(_itemsLength + 2)), this, static (span, last) =>
        {
            span[0] = '[';
            span[^1] = ']';
            var end = span.Length - 1;
            for (var node = last; node._previous is { } previous; node = previous)
            {
                end -= node._item.Length;
                node._item.CopyTo(span[end..]);
                if (previous._previous is not null)
                    span[--end] = ',';
            }
        });
}
