using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.FillModels;

/// <summary>Run-local, per-symbol tick changes. Fills can arrive out of order.</summary>
internal sealed class ReplayTickHistory
{
    private readonly Dictionary<string, (DateTimeOffset At, decimal Tick)[]> _changes = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string symbol, Guid securityId, IReadOnlyList<TradingParametersDto> rows)
    {
        var changes = new (DateTimeOffset At, decimal Tick)[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.SecurityId != securityId || (i > 0 && row.AsOf <= changes[i - 1].At))
                throw new InvalidOperationException("Trading parameter history must be ordered and belong to the resolved security.");
            // Missing ticks explicitly end the previous grid.
            changes[i] = (row.AsOf, row.TickSize ?? 0m);
        }
        _changes[symbol] = changes;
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
            if (changes[mid].At <= at)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo == 0 ? 0m : changes[lo - 1].Tick;
    }
}
