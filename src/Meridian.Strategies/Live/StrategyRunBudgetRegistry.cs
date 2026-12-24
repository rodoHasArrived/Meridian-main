using System.Collections.Concurrent;
using Meridian.Execution.Sdk;

namespace Meridian.Strategies.Live;

/// <summary>The budgets of the runs the live trading engine is executing.</summary>
public sealed class StrategyRunBudgetRegistry : IStrategyRunBudgetSource
{
    private readonly ConcurrentDictionary<string, StrategyRunBudgetTracker> _runs = new(StringComparer.Ordinal);

    public StrategyRunBudgetUsage? Read(string runId) =>
        _runs.TryGetValue(runId, out var tracker) ? tracker.Read() : null;

    internal void Track(string runId, StrategyRunBudgetTracker tracker) => _runs[runId] = tracker;

    internal void Release(string runId, StrategyRunBudgetTracker tracker) =>
        _runs.TryRemove(new KeyValuePair<string, StrategyRunBudgetTracker>(runId, tracker));
}

/// <summary>
/// Adds up one run's fills for its budget. The run journal feeds it, so a restarted run continues
/// from what it already used. The risk gate reads it from another thread.
/// </summary>
internal sealed class StrategyRunBudgetTracker(StrategyRunBudget budget)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, StrategyRunHolding> _holdings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, decimal> _bookedByOrder = new(StringComparer.Ordinal);
    private string? _unavailable = "The run's earlier fills have not been read yet.";
    private bool _incomplete;
    private decimal _netCash;
    private decimal _tradedNotional;

    /// <summary>The run's retained fills have all been applied.</summary>
    public void MarkRead()
    {
        lock (_sync)
        {
            if (!_incomplete)
                _unavailable = null;
        }
    }

    /// <summary>Some of the run's fills cannot be counted. Permanent for this activation.</summary>
    public void MarkIncomplete(string reason)
    {
        lock (_sync)
        {
            _incomplete = true;
            _unavailable = reason;
        }
    }

    public void Apply(string orderId, string symbol, decimal signedQuantity, decimal valueFactor, decimal cashChange, decimal notional)
    {
        lock (_sync)
        {
            var held = _holdings.GetValueOrDefault(symbol)?.Quantity ?? 0m;
            if (held + signedQuantity == 0m)
                _holdings.Remove(symbol);
            else
                _holdings[symbol] = new StrategyRunHolding(held + signedQuantity, valueFactor);
            _bookedByOrder[orderId] = _bookedByOrder.GetValueOrDefault(orderId) + Math.Abs(signedQuantity);
            _netCash += cashChange;
            _tradedNotional += notional;
        }
    }

    public StrategyRunBudgetUsage Read()
    {
        lock (_sync)
        {
            return new StrategyRunBudgetUsage(budget, _netCash, _tradedNotional,
                new Dictionary<string, StrategyRunHolding>(_holdings, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, decimal>(_bookedByOrder, StringComparer.Ordinal), _unavailable);
        }
    }
}
