using System.Diagnostics;
using Meridian.Benchmarks;
using Xunit;

namespace Meridian.Tests.Performance;

public sealed class WorkflowInteractionsTests
{
    private readonly WorkflowInteractions _samples = new();
    private readonly List<string> _failures = [];
    private long _start;

    private void Add(int ms, bool crosses = false)
    {
        var step = ms * Stopwatch.Frequency / 4000;
        var end = _start + 4 * step;
        _samples.Record(0, _start, _start + step, _start + 2 * step, _start + 3 * step, end,
            crosses ? end - 1 : long.MaxValue);
        _start = end;
    }

    [Fact]
    public void CrossingCanExposeHiddenLatency()
    {
        for (var i = 0; i < 10; i++)
            Add(100);
        Add(2400, true);
        var (complete, started) = _samples.Summarize(_failures);
        Assert.Equal(100, complete.P95Ms);
        Assert.Equal(2400, started.P95Ms);
        Assert.Equal(1000, _samples.Receipts[^1].StartMs);
        Assert.Equal("started-under-load response latency", Assert.Single(_failures));
    }

    [Fact]
    public void CrossingDoesNotMeetMinimum()
    {
        for (var i = 0; i < 4; i++)
            Add(100);
        Add(100, true);
        Assert.Equal(4, _samples.Summarize(_failures).Complete.Count);
        Assert.Contains("fewer than five", Assert.Single(_failures));
    }

    [Fact]
    public void FirstCanCross()
    {
        Add(3200, true);
        var (complete, started) = _samples.Summarize(_failures);
        Assert.Equal(0, complete.FirstMs);
        Assert.Equal(3200, started.FirstMs);
        Assert.Contains("started-under-load response latency", _failures);
    }

    [Fact]
    public void StartAtOrAfterCompletionIsExcluded()
    {
        _samples.Record(0, 1, 2, 3, 4, 5, 1);
        Assert.Equal(0, _samples.Summarize(_failures).Started.Count);
        Assert.Single(_failures);
    }

    [Fact]
    public void OriginalGateSurvivesRankChange()
    {
        for (var i = 0; i < 18; i++)
            Add(100);
        Add(1200);
        Add(100, true);
        _samples.Summarize(_failures);
        Assert.Equal("response latency", Assert.Single(_failures));
    }

    [Fact]
    public void MaximumAloneDoesNotFail()
    {
        for (var i = 0; i < 19; i++)
            Add(100);
        Add(4500, true);
        var started = _samples.Summarize(_failures).Started;
        Assert.Equal(4500, started.MaxMs);
        Assert.Equal(100, started.P95Ms);
        Assert.Empty(_failures);
    }

    [Fact]
    public void PhasesPartitionTotalAndEndAtBoundaryIsComplete()
    {
        var tick = Stopwatch.Frequency / 1000;
        _samples.Record(0, 0, tick, 3 * tick, 6 * tick, 10 * tick, 10 * tick);
        Assert.Equal(new WorkflowInteractions.Receipt(0, 1, 2, 3, 4, 10, false), Assert.Single(_samples.Receipts));
    }

    [Fact]
    public void ExactLimitsPass()
    {
        Add(3000);
        for (var i = 0; i < 19; i++)
            Add(1000);
        _samples.Summarize(_failures);
        Assert.Empty(_failures);
        Assert.True(new WorkflowInteractions.Distribution(20, 3001, 1000, 3001).ExceedsBudget);
    }
}
