using System.Collections.ObjectModel;

namespace Meridian.Ui.Services.Collections;

/// <summary>
/// Brings a displayed list up to date with a new snapshot without rebuilding it, so an unchanged
/// row keeps its object (with its selection and visual container) and raises no notification.
/// </summary>
public static class KeyedCollectionSync
{
    /// <summary>
    /// Matches <paramref name="incoming"/> to <paramref name="existing"/> by key. A matched item
    /// keeps its existing object and <paramref name="update"/> copies the new values into it; an
    /// unmatched incoming item is used as it is. The result follows the incoming order. When a key
    /// repeats, only its first incoming item is matched.
    /// </summary>
    public static KeyedMergeResult<T> Merge<T, TKey>(
        IReadOnlyCollection<T> existing,
        IReadOnlyCollection<T> incoming,
        Func<T, TKey> keySelector,
        Action<T, T> update,
        IEqualityComparer<TKey>? comparer = null)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(update);

        var removed = new List<T>();
        var unmatched = new Dictionary<TKey, T>(existing.Count, comparer);
        foreach (var item in existing)
        {
            if (!unmatched.TryAdd(keySelector(item), item))
            {
                removed.Add(item);
            }
        }

        var items = new List<T>(incoming.Count);
        var added = new List<T>();
        foreach (var next in incoming)
        {
            if (unmatched.Remove(keySelector(next), out var current))
            {
                update(current, next);
                items.Add(current);
            }
            else
            {
                items.Add(next);
                added.Add(next);
            }
        }

        removed.AddRange(unmatched.Values);
        return new KeyedMergeResult<T>(items, added, removed);
    }

    /// <summary>
    /// Makes <paramref name="target"/> hold exactly the objects of <paramref name="desired"/>, in
    /// that order, by removing, inserting and moving single items. It never resets the collection,
    /// moves as few items as the new order allows, and raises nothing when the two already match.
    /// Items are compared by reference and <paramref name="desired"/> must not hold the same object
    /// twice.
    /// </summary>
    /// <returns><see langword="true"/> when the collection changed.</returns>
    public static bool SyncTo<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(desired);

        if (target.SequenceEqual(desired, ReferenceEqualityComparer.Instance))
        {
            return false;
        }

        var wantedIndex = new Dictionary<T, int>(desired.Count, ReferenceEqualityComparer.Instance);
        foreach (var item in desired)
        {
            if (!wantedIndex.TryAdd(item, wantedIndex.Count))
            {
                throw new ArgumentException("The desired order holds the same item twice.", nameof(desired));
            }
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wantedIndex.ContainsKey(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        var present = new HashSet<T>(target, ReferenceEqualityComparer.Instance);
        var staysInPlace = LongestIncreasingRun(target.Select(item => wantedIndex[item]).ToArray());

        // Works backwards. The item placed last sits at `next`; the one before it in the wanted order
        // goes directly in front of it. Items that stay are only looked up, never moved.
        var next = target.Count;
        for (var i = desired.Count - 1; i >= 0; i--)
        {
            var item = desired[i];
            if (staysInPlace.Contains(i))
            {
                next = IndexBefore(target, item, next);
            }
            else if (!present.Contains(item))
            {
                target.Insert(next, item);
            }
            else
            {
                var from = IndexOfReference(target, item);
                if (from < next)
                {
                    next--;
                }

                if (from != next)
                {
                    target.Move(from, next);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Returns the values of one longest increasing subsequence of <paramref name="values"/>, which
    /// must be distinct. These are the items that can stay while the others move around them.
    /// </summary>
    private static HashSet<int> LongestIncreasingRun(int[] values)
    {
        // tails[n] is the position of the smallest value that ends an increasing run of length n + 1.
        var tails = new List<int>();
        var previous = new int[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            int low = 0, high = tails.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (values[tails[middle]] < values[i])
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            previous[i] = low == 0 ? -1 : tails[low - 1];
            if (low == tails.Count)
            {
                tails.Add(i);
            }
            else
            {
                tails[low] = i;
            }
        }

        var run = new HashSet<int>(tails.Count);
        for (var i = tails.Count == 0 ? -1 : tails[^1]; i >= 0; i = previous[i])
        {
            run.Add(values[i]);
        }

        return run;
    }

    private static int IndexBefore<T>(ObservableCollection<T> target, T item, int end)
        where T : class
    {
        var i = end - 1;
        while (!ReferenceEquals(target[i], item))
        {
            i--;
        }

        return i;
    }

    private static int IndexOfReference<T>(ObservableCollection<T> target, T item)
        where T : class
    {
        var i = 0;
        while (!ReferenceEquals(target[i], item))
        {
            i++;
        }

        return i;
    }
}

/// <summary>The outcome of <see cref="KeyedCollectionSync.Merge{T, TKey}"/>.</summary>
/// <param name="Items">The merged items, in the incoming order.</param>
/// <param name="Added">The incoming items that matched nothing.</param>
/// <param name="Removed">The existing items that the snapshot no longer holds.</param>
public sealed record KeyedMergeResult<T>(
    IReadOnlyList<T> Items,
    IReadOnlyList<T> Added,
    IReadOnlyList<T> Removed);
