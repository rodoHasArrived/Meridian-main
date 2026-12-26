using Meridian.Strategies.Models;

namespace Meridian.Strategies.Interfaces;

/// <summary>
/// Append-only store of cross-engine reconciliations linked to strategy runs. A record is never
/// rewritten; a later reconciliation of the same run is a new record.
/// </summary>
public interface ICrossEngineReproductionStore
{
    /// <summary>Every readable record in the order recorded, and how many lines could not be read.</summary>
    Task<CrossEngineReproductionLoad> LoadAsync(CancellationToken ct = default);

    /// <summary>Appends <paramref name="record"/>.</summary>
    Task AppendAsync(StrategyRunCrossEngineReproduction record, CancellationToken ct = default);
}
