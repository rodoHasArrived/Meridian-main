namespace Meridian.Execution.Services;

/// <summary>Latest observation already available at each target time, with no future backfill.</summary>
internal sealed class ExecutionStudyQuotes
{
    private readonly Dictionary<(string Symbol, Guid? Security), List<ExecutionStudyPrice>> _index = [];
    internal ExecutionStudyWindow Window { get; }

    internal ExecutionStudyQuotes(ExecutionStudyWindow window, IEnumerable<ExecutionStudyQuote> quotes)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(quotes);
        ArgumentNullException.ThrowIfNull(window.Horizons);
        var horizons = window.Horizons.Order().ToArray();
        if (window.MaximumQuoteAge < TimeSpan.Zero || horizons.Any(t => t <= TimeSpan.Zero)
            || horizons.Distinct().Count() != horizons.Length)
            throw new ArgumentException("Specify a nonnegative quote age and distinct positive horizons.", nameof(window));
        Window = window with { Horizons = horizons };
        foreach (var stream in quotes.Where(q => q.AvailableAt <= window.AsOf)
            .GroupBy(q => (Symbol: q.Symbol?.ToUpperInvariant() ?? string.Empty, q.SecurityId)))
        {
            var prices = new List<ExecutionStudyPrice>();
            _index.Add(stream.Key, prices);
            (DateTimeOffset Available, DateTimeOffset Observed)? previous = null;
            foreach (var q in stream.OrderBy(q => q.AvailableAt).ThenBy(q => q.ObservedAt))
            {
                if (string.IsNullOrWhiteSpace(q.Symbol) || string.IsNullOrWhiteSpace(q.Source)
                    || q.SecurityId == Guid.Empty || q.Bid <= 0m || q.Ask <= q.Bid || q.ObservedAt > q.AvailableAt
                    || previous == (q.AvailableAt, q.ObservedAt))
                    throw new ArgumentException("Expected unambiguous, sourced, two-sided quotes with valid timestamps.", nameof(quotes));
                previous = (q.AvailableAt, q.ObservedAt);
                // A delayed older tick must never replace a newer observation. A revision
                // of the same observation supersedes it only once the revision was known.
                if (prices.Count == 0 || q.ObservedAt >= prices[^1].ObservedAt)
                    prices.Add(new(q.Bid + (q.Ask - q.Bid) / 2m, q.ObservedAt, q.AvailableAt, q.Source));
            }
        }
    }

    internal (ExecutionStudyPrice? Price, string Coverage) Find(string symbol, Guid? securityId,
        DateTimeOffset after, DateTimeOffset target)
    {
        if (!_index.TryGetValue((symbol.ToUpperInvariant(), securityId), out var prices))
            return (null, "no-matching-quote");
        var low = 0;
        var high = prices.Count;
        while (low < high)
        {
            var index = low + (high - low) / 2;
            if (prices[index].AvailableAt <= target)
                low = index + 1;
            else
                high = index;
        }
        if (low == 0 || prices[low - 1].ObservedAt <= after)
            return (null, "no-subsequent-quote");
        var price = prices[low - 1];
        return target - price.ObservedAt > Window.MaximumQuoteAge ? (null, "stale-quote") : (price, "measured");
    }
}
