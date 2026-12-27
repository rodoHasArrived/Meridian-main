namespace Meridian.DataIntegration.Historical;

/// <summary>Identifies the content a file had when it was read.</summary>
internal readonly record struct StoredFileVersion(long Length, DateTime LastWriteUtc, string? Digest = null)
{
    public static StoredFileVersion? TryRead(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new StoredFileVersion(info.Length, info.LastWriteTimeUtc) : null;
    }
}

/// <summary>
/// Keeps the minutes read from stored files whose day is over, so that a chart does not parse the same
/// history again. A file that changed in length or write time is read again. The least recently used
/// files are dropped beyond <paramref name="capacity"/> minutes; nothing is written to disk.
/// </summary>
internal sealed class TradeMinuteCache(int capacity = TradeMinuteCache.DefaultCapacity)
{
    // About 1,000 regular sessions of one symbol, at roughly 200 bytes a minute.
    public const int DefaultCapacity = 400_000;

    private readonly Lock _lock = new();
    private readonly Dictionary<(string Path, string Symbol), LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _byUse = new();
    private int _minutes;

    private sealed record Entry((string Path, string Symbol) Key, StoredFileVersion Version, IReadOnlyList<TradeMinute> Minutes)
    {
        // A file without trades still takes a place.
        public int Weight => Minutes.Count + 1;
    }

    public IReadOnlyList<TradeMinute>? Find(string path, string symbol, StoredFileVersion version)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue((path, symbol), out var node))
                return null;
            if (node.Value.Version != version)
            {
                Remove(node);
                return null;
            }

            _byUse.Remove(node);
            _byUse.AddFirst(node);
            return node.Value.Minutes;
        }
    }

    public void Add(string path, string symbol, StoredFileVersion version, IReadOnlyList<TradeMinute> minutes)
    {
        var entry = new Entry((path, symbol), version, minutes);
        if (entry.Weight > capacity)
            return;

        lock (_lock)
        {
            if (_entries.TryGetValue(entry.Key, out var previous))
                Remove(previous);
            _entries[entry.Key] = _byUse.AddFirst(entry);
            _minutes += entry.Weight;
            while (_minutes > capacity)
                Remove(_byUse.Last!);
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _byUse.Remove(node);
        _entries.Remove(node.Value.Key);
        _minutes -= node.Value.Weight;
    }
}
