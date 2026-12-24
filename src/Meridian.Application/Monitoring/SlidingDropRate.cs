namespace Meridian.Application.Monitoring;

/// <summary>
/// The share of events dropped over a recent window, from cumulative totals sampled on each scrape.
/// </summary>
/// <remarks>
/// A share of process-lifetime totals goes numb on a long-running host and stays raised after an
/// early burst. Not thread-safe: callers serialize <see cref="Observe"/>.
/// </remarks>
internal sealed class SlidingDropRate(TimeSpan window, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Queue<(long Timestamp, long Published, long Dropped)> _samples = new();

    /// <summary>Adds the current totals and returns the percentage (0–100) dropped in the window.</summary>
    public double Observe(long published, long dropped)
    {
        var now = _timeProvider.GetTimestamp();

        // Keep the newest sample at or beyond the window's start: it is the baseline.
        while (_samples.Count > 1 && _timeProvider.GetElapsedTime(_samples.ElementAt(1).Timestamp, now) >= window)
            _samples.Dequeue();

        // Before the first scrape everything since start counts, so an early burst is not missed.
        var baseline = _samples.Count > 0 ? _samples.Peek() : (now, 0L, 0L);
        if (_samples.Count == 0)
            _samples.Enqueue((now, 0, 0));
        _samples.Enqueue((now, published, dropped));

        var newlyDropped = dropped - baseline.Item3;
        var total = published - baseline.Item2 + newlyDropped;
        return total > 0 ? (double)newlyDropped / total * 100 : 0;
    }
}
