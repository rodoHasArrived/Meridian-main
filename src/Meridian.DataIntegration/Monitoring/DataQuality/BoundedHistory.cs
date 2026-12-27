using System.Collections;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// The last <c>capacity</c> items in arrival order. Adding to a full history overwrites the oldest item
/// instead of shifting every other one, which a list has to do. Not thread-safe.
/// </summary>
internal sealed class BoundedHistory<T>(int capacity) : IReadOnlyList<T>
{
    private T[] _items = new T[Math.Min(16, capacity)];
    private int _start;

    public int Count { get; private set; }

    /// <summary>Latest timestamp ever added; an item carrying it may already have been overwritten.</summary>
    public DateTimeOffset NewestTimestamp { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>The item at <paramref name="index"/>, oldest first.</summary>
    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return _items[(_start + index) % _items.Length];
        }
    }

    public void Add(T item, DateTimeOffset timestamp)
    {
        if (timestamp > NewestTimestamp)
            NewestTimestamp = timestamp;
        if (Count == _items.Length && Count < capacity)
            Resize(Math.Min(capacity, Count * 2));
        if (Count < _items.Length)
        {
            _items[(_start + Count) % _items.Length] = item;
            Count++;
            return;
        }

        _items[_start] = item;
        _start = (_start + 1) % _items.Length;
    }

    /// <summary>Removes matching items and keeps the order of the rest.</summary>
    public void RemoveAll(Predicate<T> match)
    {
        var kept = new List<T>(Count);
        foreach (var item in this)
        {
            if (!match(item))
                kept.Add(item);
        }

        if (kept.Count == Count)
            return;
        _items = new T[Math.Max(Math.Min(16, capacity), kept.Count)];
        kept.CopyTo(_items);
        _start = 0;
        Count = kept.Count;
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
            yield return _items[(_start + i) % _items.Length];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void Resize(int size)
    {
        var items = new T[size];
        for (var i = 0; i < Count; i++)
            items[i] = _items[(_start + i) % _items.Length];
        _items = items;
        _start = 0;
    }
}
