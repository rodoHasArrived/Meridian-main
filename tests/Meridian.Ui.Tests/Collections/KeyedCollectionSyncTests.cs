using System.Collections.ObjectModel;
using System.Collections.Specialized;
using FluentAssertions;
using Meridian.Ui.Services.Collections;

namespace Meridian.Ui.Tests.Collections;

/// <summary>
/// Tests for <see cref="KeyedCollectionSync"/>.
/// </summary>
public sealed class KeyedCollectionSyncTests
{
    [Fact]
    public void Merge_MatchedRow_KeepsItsObjectAndTakesTheNewValue()
    {
        Row a = new("A", 1), b = new("B", 2);

        var result = Merge([a, b], [new Row("B", 20), new Row("A", 1)]);

        result.Items.Should().HaveCount(2);
        result.Items[0].Should().BeSameAs(b);
        result.Items[1].Should().BeSameAs(a);
        b.Value.Should().Be(20);
        result.Added.Should().BeEmpty();
        result.Removed.Should().BeEmpty();
    }

    [Fact]
    public void Merge_ReportsAddedAndRemovedRows()
    {
        Row a = new("A", 1), b = new("B", 2), c = new("C", 3);

        var result = Merge([a, b], [b, c]);

        result.Items.Should().Equal(b, c);
        result.Added.Should().ContainSingle().Which.Should().BeSameAs(c);
        result.Removed.Should().ContainSingle().Which.Should().BeSameAs(a);
    }

    [Fact]
    public void Merge_RepeatedKeys_LosesNoRow()
    {
        Row first = new("A", 1), second = new("A", 2);

        var result = Merge([first, second], [new Row("A", 10), new Row("A", 20)]);

        result.Items.Select(row => row.Value).Should().Equal(10, 20);
        result.Items[0].Should().BeSameAs(first);
        result.Added.Should().ContainSingle().Which.Value.Should().Be(20);
        result.Removed.Should().ContainSingle().Which.Should().BeSameAs(second);
    }

    [Fact]
    public void SyncTo_SameContents_RaisesNothing()
    {
        Row a = new("A", 1), b = new("B", 2);
        var target = new ObservableCollection<Row> { a, b };
        var events = Record(target);

        KeyedCollectionSync.SyncTo(target, [a, b]).Should().BeFalse();

        events.Should().BeEmpty();
    }

    [Fact]
    public void SyncTo_OneRowInserted_RaisesOnlyThatInsert()
    {
        Row a = new("A", 1), b = new("B", 2), c = new("C", 3);
        var target = new ObservableCollection<Row> { a, c };
        var events = Record(target);

        KeyedCollectionSync.SyncTo(target, [a, b, c]).Should().BeTrue();

        target.Should().Equal(a, b, c);
        events.Should().Equal(NotifyCollectionChangedAction.Add);
    }

    [Fact]
    public void SyncTo_ReorderedRow_IsMovedAndNotRecreated()
    {
        Row a = new("A", 1), b = new("B", 2), c = new("C", 3);
        var target = new ObservableCollection<Row> { a, b, c };
        var events = Record(target);

        KeyedCollectionSync.SyncTo(target, [c, a, b]).Should().BeTrue();

        target.Should().Equal(c, a, b);
        events.Should().Equal(NotifyCollectionChangedAction.Move);
    }

    /// <summary>
    /// Each move makes the list recreate that row's visuals, so only the rows that changed place
    /// relative to the others may move.
    /// </summary>
    [Theory]
    [InlineData("ABCDEFGH", "BCDEFGHA", 1)]
    [InlineData("ABCDEFGH", "HABCDEFG", 1)]
    [InlineData("ABCDEFGH", "ABFCDEGH", 1)]
    [InlineData("ABCDEFGH", "HBCDEFGA", 2)]
    [InlineData("ABCDEFGH", "EFGHABCD", 4)]
    [InlineData("ABCDEFGH", "HGFEDCBA", 7)]
    [InlineData("ABCDEFGH", "CXDEHYA", 1)]
    public void SyncTo_Reorder_MovesAsFewRowsAsPossible(string before, string after, int expectedMoves)
    {
        var rows = before.Union(after).ToDictionary(key => key, key => new Row(key.ToString(), 1));
        var target = new ObservableCollection<Row>(before.Select(key => rows[key]));
        var events = Record(target);

        KeyedCollectionSync.SyncTo(target, after.Select(key => rows[key]).ToList()).Should().BeTrue();

        string.Concat(target.Select(row => row.Key)).Should().Be(after);
        events.Count(action => action == NotifyCollectionChangedAction.Move).Should().Be(expectedMoves);
        events.Count(action => action == NotifyCollectionChangedAction.Add).Should().Be(after.Except(before).Count());
        events.Count(action => action == NotifyCollectionChangedAction.Remove).Should().Be(before.Except(after).Count());
    }

    [Fact]
    public void SyncTo_SameItemTwiceInDesired_IsRefused()
    {
        var a = new Row("A", 1);

        var act = () => KeyedCollectionSync.SyncTo(new ObservableCollection<Row> { a }, [a, a]);

        act.Should().Throw<ArgumentException>();
    }

    /// <summary>
    /// Random snapshots, applied one after another, must always leave the list equal to a full
    /// rebuild, must never reset it, and must keep the object of every row that survives.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void MergeThenSync_RandomSnapshots_MatchAFullRebuild(int seed)
    {
        var random = new Random(seed);
        var target = new ObservableCollection<Row>();
        var events = Record(target);

        for (var step = 0; step < 200; step++)
        {
            var snapshot = Enumerable.Range(0, 30)
                .Where(_ => random.Next(3) > 0)
                .Select(id => new Row($"K{id}", random.Next(4)))
                .ToArray();
            if (random.Next(2) == 0)
            {
                random.Shuffle(snapshot);
            }

            var before = target.ToDictionary(row => row.Key);
            var merge = Merge(target.ToList(), snapshot);
            KeyedCollectionSync.SyncTo(target, merge.Items);

            target.Select(row => (row.Key, row.Value)).Should().Equal(snapshot.Select(row => (row.Key, row.Value)));
            target.Sum(row => row.Value).Should().Be(snapshot.Sum(row => row.Value));
            foreach (var row in target)
            {
                if (before.TryGetValue(row.Key, out var survivor))
                {
                    row.Should().BeSameAs(survivor);
                }
            }
        }

        events.Should().NotContain(NotifyCollectionChangedAction.Reset);
    }

    private static KeyedMergeResult<Row> Merge(IReadOnlyCollection<Row> existing, IReadOnlyCollection<Row> incoming) =>
        KeyedCollectionSync.Merge(existing, incoming, row => row.Key, (row, next) => row.Value = next.Value);

    private static List<NotifyCollectionChangedAction> Record(ObservableCollection<Row> target)
    {
        var events = new List<NotifyCollectionChangedAction>();
        target.CollectionChanged += (_, e) => events.Add(e.Action);
        return events;
    }

    private sealed class Row(string key, int value)
    {
        public string Key { get; } = key;

        public int Value { get; set; } = value;
    }
}
