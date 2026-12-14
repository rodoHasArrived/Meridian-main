using System.Collections;

namespace Meridian.Backtesting.Portfolio;

/// <summary>
/// An append-only record history whose point-in-time views share storage instead of copying it.
/// </summary>
/// <remarks>
/// Every day-end snapshot carries the account's closed lots up to that day. Copying the history
/// into each snapshot made the copies, and the memory a finished result retains, grow with the
/// square of the run length. Items here are only ever appended at the end, never replaced or
/// removed, so a view of the first <c>n</c> items stays valid however much is appended later:
/// growth writes to a new array and leaves the one a view holds untouched. A view is therefore as
/// immutable as a copy, and consecutive snapshots with no new items share the same view.
/// </remarks>
internal sealed class AppendOnlyHistory<T> : IEnumerable<T>
{
    private T[] _items = [];
    private int _count;
    private IReadOnlyList<T>? _view;

    public int Count => _count;

    public void Add(T item)
    {
        if (_count == _items.Length)
            Array.Resize(ref _items, Math.Max(4, _items.Length * 2));

        _items[_count++] = item;
        _view = null;
    }

    /// <summary>Returns an immutable view of the items appended so far.</summary>
    public IReadOnlyList<T> View() => _view ??= new HistoryView(_items, _count);

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < _count; i++)
            yield return _items[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class HistoryView(T[] items, int count) : IReadOnlyList<T>
    {
        public int Count => count;

        public T this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);
                return items[index];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (var i = 0; i < count; i++)
                yield return items[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
