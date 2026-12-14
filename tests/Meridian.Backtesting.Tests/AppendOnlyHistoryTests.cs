using FluentAssertions;
using Meridian.Backtesting.Portfolio;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A view of <see cref="AppendOnlyHistory{T}"/> is retained in day-end snapshots as evidence, so it
/// must behave exactly like a copy taken at that moment, however much is appended afterwards.
/// </summary>
public sealed class AppendOnlyHistoryTests
{
    [Fact]
    public void View_IsFixedAtItsCount_AcrossLaterAppendsAndGrowth()
    {
        var history = new AppendOnlyHistory<int>();
        var views = new List<(IReadOnlyList<int> View, int[] Copy)>();
        for (var i = 0; i < 1_000; i++)
        {
            history.Add(i * 7);
            if (i % 13 == 0)
                views.Add((history.View(), history.ToArray()));
        }

        foreach (var (view, copy) in views)
        {
            view.Should().Equal(copy);
            view.Count.Should().Be(copy.Length);
            view[^1].Should().Be(copy[^1]);
        }

        history.Should().HaveCount(1_000);
        history.View().Should().Equal(Enumerable.Range(0, 1_000).Select(i => i * 7));
    }

    [Fact]
    public void View_IsReusedUntilTheNextAppend()
    {
        var history = new AppendOnlyHistory<string>();
        var empty = history.View();
        empty.Should().BeEmpty();
        history.View().Should().BeSameAs(empty);

        history.Add("a");
        var one = history.View();
        one.Should().NotBeSameAs(empty).And.Equal("a");
        history.View().Should().BeSameAs(one);
        empty.Should().BeEmpty();
    }

    [Fact]
    public void View_RejectsIndexesOutsideItsOwnCount()
    {
        var history = new AppendOnlyHistory<int>();
        history.Add(1);
        history.Add(2);
        history.Add(3);
        var view = history.View();
        history.Add(4);

        view.Invoking(v => v[3]).Should().Throw<ArgumentOutOfRangeException>("the fourth item was appended after the view");
        view.Invoking(v => v[-1]).Should().Throw<ArgumentOutOfRangeException>();
        view.Should().Equal(1, 2, 3);
    }
}
