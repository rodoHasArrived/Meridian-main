using System.Diagnostics;

namespace Meridian.Benchmarks;

internal sealed class WorkflowInteractions
{
    internal readonly record struct Receipt(double StartMs, double ListingMs, double NavMs,
        double CurveMs, double SerializationMs, double TotalMs, bool CrossedBoundary);

    internal readonly record struct Distribution(int Count, double FirstMs, double P95Ms, double MaxMs)
    {
        public bool ExceedsBudget => FirstMs > 3000 || P95Ms > 1000;
    }

    // Fixed offered-arrival population: even a request dispatched after background load ends
    // remains in the population. Queue delay is measured from its intended arrival, not dispatch.
    internal readonly record struct OfferedReceipt(int Sequence, double DueMs, double StartMs,
        double QueueMs, double ServiceMs, double ResponseMs, bool OfferedUnderLoad, bool StartedUnderLoad,
        bool CompletedUnderLoad);

    private readonly List<OfferedReceipt> _offered = [];
    public IReadOnlyList<OfferedReceipt> Offered => _offered;

    public static long Due(long origin, int sequence, int intervalMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(intervalMs);
        return checked(origin + (long)((decimal)sequence * intervalMs * Stopwatch.Frequency / 1000));
    }

    public void RecordOffered(long origin, int sequence, long due, long start, long end, long boundary)
    {
        if (sequence != _offered.Count || due < origin || start < due || end < start)
            throw new InvalidDataException("Invalid or missing scheduled interaction.");
        static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
        _offered.Add(new(sequence, Ms(origin, due), Ms(origin, start), Ms(due, start),
            Ms(start, end), Ms(due, end), due < boundary, start < boundary, end <= boundary));
    }

    public Distribution SummarizeOffered(int expectedCount, List<string> failures)
    {
        if (_offered.Count != expectedCount)
            failures.Add("incomplete offered-arrival population");
        var distribution = Measure(_offered.Select(r => r.ResponseMs));
        if (distribution.ExceedsBudget)
            failures.Add("offered-arrival response latency");
        return distribution;
    }

    private static Distribution Measure(IEnumerable<double> values)
    {
        var times = values.ToArray();
        if (times.Length == 0)
            return default;
        var first = times[0];
        Array.Sort(times);
        return new(times.Length, first, times[(int)Math.Ceiling(times.Length * 0.95) - 1], times[^1]);
    }

    private readonly List<Receipt> _receipts = [];
    public IReadOnlyList<Receipt> Receipts => _receipts;

    public void Record(long origin, long start, long listed, long valued, long discounted, long end, long boundary)
    {
        static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

        // A worker can finish between the loop condition and the first timestamp.
        if (start >= boundary)
            return;

        _receipts.Add(new(Ms(origin, start), Ms(start, listed), Ms(listed, valued),
            Ms(valued, discounted), Ms(discounted, end), Ms(start, end), end > boundary));
    }

    public (Distribution Complete, Distribution Started) Summarize(List<string> failures)
    {
        var complete = Measure(_receipts.Where(r => !r.CrossedBoundary).Select(r => r.TotalMs));
        var started = Measure(_receipts.Select(r => r.TotalMs));
        if (complete.Count < 5)
            failures.Add("fewer than five complete interactions under simultaneous load");
        if (complete.ExceedsBudget)
            failures.Add("response latency");
        if (started.ExceedsBudget)
            failures.Add("started-under-load response latency");
        return (complete, started);
    }
}
