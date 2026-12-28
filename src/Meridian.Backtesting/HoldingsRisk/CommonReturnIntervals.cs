namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>Adjacent calendar steps for which every member has both closes and a nonzero base.</summary>
public static class CommonReturnIntervals
{
    /// <summary>Returns indices of interval ends. Never bridges an unavailable session.</summary>
    public static int[] EndIndices(
        IReadOnlyList<DateOnly> calendar,
        IReadOnlyList<IReadOnlyDictionary<DateOnly, double>> prices)
    {
        if (prices.Count == 0)
            return [];

        return Enumerable.Range(1, Math.Max(0, calendar.Count - 1))
            .Where(t => prices.All(p => p.TryGetValue(calendar[t - 1], out var start) && start != 0 &&
                p.ContainsKey(calendar[t])))
            .ToArray();
    }
}
