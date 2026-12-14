using System.Text;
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
/// single holder; callers copy rather than share them.
/// </remarks>
public sealed class MarketDataInputEvidenceHistory
{
    private readonly List<MarketDataInputEvidence> _items;
    private readonly HashSet<MarketDataInputEvidence> _seen;
    private readonly StringBuilder _serializedItems;

    /// <summary>Creates a history holding the frozen, distinct <paramref name="inputs"/>.</summary>
    public MarketDataInputEvidenceHistory(IEnumerable<MarketDataInputEvidence> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        _items = [];
        _seen = [];
        _serializedItems = new StringBuilder();
        Append(inputs);
    }

    private MarketDataInputEvidenceHistory(MarketDataInputEvidenceHistory source)
    {
        _items = new List<MarketDataInputEvidence>(source._items);
        _seen = new HashSet<MarketDataInputEvidence>(source._seen);
        _serializedItems = new StringBuilder(source._serializedItems.ToString());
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
            if (_serializedItems.Length > 0)
                _serializedItems.Append(',');
            _serializedItems.Append(JsonSerializer.Serialize(input, MarketDataInputEvidenceJsonContext.Default.MarketDataInputEvidence));
        }
    }

    /// <summary>Returns an independent copy that later appends to either instance do not affect.</summary>
    public MarketDataInputEvidenceHistory Copy() => new(this);

    /// <summary>
    /// Returns the tags <see cref="MarketDataInputEvidenceTags.Create"/> returns for <see cref="Items"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> ToTags()
    {
        var json = string.Create(_serializedItems.Length + 2, _serializedItems, static (span, builder) =>
        {
            span[0] = '[';
            builder.CopyTo(0, span[1..^1], builder.Length);
            span[^1] = ']';
        });

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [MarketDataInputEvidenceTags.VersionTag] = "1",
            [MarketDataInputEvidenceTags.InputsTag] = json
        };
    }
}
