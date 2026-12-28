using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.FillModels;

/// <summary>Run-local, per-symbol tick changes. Fills can arrive out of order.</summary>
internal sealed class ReplayTickHistory
{
    private readonly Dictionary<string, ReplayTickChange[]> _changes = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, ReplayTickLookup> _lookups = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string symbol, Guid securityId, IReadOnlyList<TradingParametersDto> rows, DateTimeOffset? pointAt = null)
    {
        var changes = new ReplayTickChange[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SecurityId != securityId || (i > 0 && row.AsOf <= changes[i - 1].EffectiveAt))
                throw new InvalidOperationException("Trading parameter history must be ordered and belong to the resolved security.");
            // Missing ticks explicitly end the previous grid.
            changes[i] = new(pointAt ?? row.AsOf, row.TickSize, row.AsOf);
        }
        _changes[symbol] = changes;
        _lookups[symbol] = pointAt.HasValue ? ReplayTickLookup.PointOnly : ReplayTickLookup.History;
    }

    /// <summary>
    /// Grids that applied from each period's start, though recorded only later. The earliest recorded grid,
    /// used for want of an older one, holds from <paramref name="replayFrom"/>.
    /// </summary>
    public void AddApplied(string symbol, IReadOnlyList<SecurityAppliedTerms> periods, AppliedOn replayFrom)
    {
        _changes[symbol] = [.. periods.Select(period => new ReplayTickChange(
            period.Basis == SecurityAppliedTermsBasis.EarliestRecorded ? replayFrom.Instant : period.AppliesFrom, period.TradingParameters?.TickSize, period.RecordedAt ?? period.AppliesFrom))];
        _lookups[symbol] = ReplayTickLookup.History;
    }

    public void Failed(string symbol) => _lookups[symbol] = ReplayTickLookup.Failed;

    public ReplayTickLookup Lookup(string symbol) => _lookups.GetValueOrDefault(symbol);

    public IReadOnlyList<ReplayTickChange> Window(string symbol, DateTimeOffset from, DateTimeOffset through)
    {
        if (!_changes.TryGetValue(symbol, out var changes))
            return [];

        // Keep the opening grid, including an explicit null ending a previous tick.
        // No overwritten history or observation beyond the replay window enters the digest.
        var first = 0;
        while (first + 1 < changes.Length && changes[first + 1].EffectiveAt <= from)
            first++;
        return changes.Skip(first).TakeWhile(row => row.EffectiveAt <= through).ToArray();
    }

    public decimal TickAt(string symbol, DateTimeOffset at)
    {
        if (!_changes.TryGetValue(symbol, out var changes))
            return 0m;
        var lo = 0;
        var hi = changes.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (changes[mid].EffectiveAt <= at)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo == 0 ? 0m : changes[lo - 1].TickSize ?? 0m;
    }
}
