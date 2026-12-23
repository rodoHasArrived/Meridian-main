using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Meridian.Contracts.Operations;

namespace Meridian.Ledger;

/// <summary>
/// Copies and freezes journal tag dictionaries. Every step that adds tags to a journal copies the
/// ones already there, and those copies must not expand a position's market-input history, so they
/// all go through here.
/// </summary>
internal static class JournalTags
{
    /// <summary>
    /// Copies <paramref name="source"/> in its enumeration order, compared ignoring case. Pass
    /// <paramref name="inputHistory"/> on to <see cref="Freeze"/>; while it is set, the copy holds
    /// only a placeholder for that one tag.
    /// </summary>
    public static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string>? source, int additional,
        out MarketDataInputEvidenceSnapshot? inputHistory)
    {
        var history = source as InputHistoryTags;
        inputHistory = history?.History;
        var copy = new Dictionary<string, string>((source?.Count ?? 0) + additional, StringComparer.OrdinalIgnoreCase);
        if (source is not null)
        {
            foreach (var tag in history?.Stored ?? source)
                copy.Add(tag.Key, tag.Value);
        }

        return copy;
    }

    /// <summary>Returns a frozen copy with every key and value trimmed.</summary>
    public static IReadOnlyDictionary<string, string> Normalize(IReadOnlyDictionary<string, string> source)
    {
        var history = source as InputHistoryTags;
        var copy = new Dictionary<string, string>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var tag in history?.Stored ?? source)
            copy.Add(tag.Key.Trim(), tag.Value.Trim());
        return Freeze(copy, history?.History);
    }

    /// <summary>Wraps <paramref name="tags"/>, which the caller must not change afterwards.</summary>
    public static IReadOnlyDictionary<string, string> Freeze(Dictionary<string, string> tags,
        MarketDataInputEvidenceSnapshot? inputHistory)
        => inputHistory is null ? tags.AsReadOnly() : new InputHistoryTags(tags, inputHistory);

    /// <summary>
    /// Read-only tags whose market-input value is built from a shared history when it is read.
    /// A position's every close retains all inputs the position has used, so holding that text per
    /// journal grows with the square of the number of fills. Reads return the same text either way.
    /// </summary>
    private sealed class InputHistoryTags : IReadOnlyDictionary<string, string>
    {
        private const string HistoryKey = MarketDataInputEvidenceTags.InputsTag;

        public InputHistoryTags(Dictionary<string, string> stored, MarketDataInputEvidenceSnapshot history)
        {
            stored[HistoryKey] = string.Empty;
            Stored = stored;
            History = history;
        }

        public Dictionary<string, string> Stored { get; }
        public MarketDataInputEvidenceSnapshot History { get; }

        public int Count => Stored.Count;
        public IEnumerable<string> Keys => Stored.Keys;
        public IEnumerable<string> Values => this.Select(static tag => tag.Value);
        public string this[string key] => Resolve(key, Stored[key]);
        public bool ContainsKey(string key) => Stored.ContainsKey(key);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value)
        {
            if (!Stored.TryGetValue(key, out value))
                return false;
            value = Resolve(key, value);
            return true;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            foreach (var tag in Stored)
                yield return new(tag.Key, Resolve(tag.Key, tag.Value));
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private string Resolve(string key, string stored)
            => string.Equals(key, HistoryKey, StringComparison.OrdinalIgnoreCase) ? History.ToJson() : stored;
    }
}
