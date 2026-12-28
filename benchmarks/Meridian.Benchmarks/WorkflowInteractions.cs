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
        static Distribution Measure(IEnumerable<Receipt> receipts)
        {
            var times = receipts.Select(r => r.TotalMs).ToArray();
            if (times.Length == 0)
                return default;
            var first = times[0];
            Array.Sort(times);
            return new(times.Length, first, times[(int)Math.Ceiling(times.Length * 0.95) - 1], times[^1]);
        }

        var complete = Measure(_receipts.Where(r => !r.CrossedBoundary));
        var started = Measure(_receipts);
        if (complete.Count < 5)
            failures.Add("fewer than five complete interactions under simultaneous load");
        if (complete.ExceedsBudget)
            failures.Add("response latency");
        if (started.ExceedsBudget)
            failures.Add("started-under-load response latency");
        return (complete, started);
    }
}
