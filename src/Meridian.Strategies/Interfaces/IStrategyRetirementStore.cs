using Meridian.Strategies.Models;

namespace Meridian.Strategies.Interfaces;

/// <summary>Append-only store of retirement post-mortems. A post-mortem is never rewritten.</summary>
public interface IStrategyRetirementStore
{
    /// <summary>Every readable post-mortem in the order recorded, and how many lines could not be read.</summary>
    Task<StrategyRunPostMortemLoad> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Appends the post-mortem <paramref name="create"/> builds from those already retained for
    /// <paramref name="runId"/>. The read and the append happen under one lock, so two callers
    /// cannot both retire the same run. Returning null appends nothing.
    /// </summary>
    Task<StrategyRunPostMortem?> AppendAsync(
        string runId,
        Func<IReadOnlyList<StrategyRunPostMortem>, StrategyRunPostMortem?> create,
        CancellationToken ct = default);
}
