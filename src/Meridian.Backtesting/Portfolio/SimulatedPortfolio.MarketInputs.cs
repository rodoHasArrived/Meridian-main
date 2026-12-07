using Meridian.Contracts.Operations;

namespace Meridian.Backtesting.Portfolio;

/// <summary>
/// Retained market-input evidence for each open position: the inputs of every fill since the
/// position opened, written in full to each closing journal as conservative position history.
/// </summary>
internal sealed partial class SimulatedPortfolio
{
    // Every history is owned by one key and appended in place, so a fill costs only its own
    // inputs rather than the position's whole history.
    private readonly Dictionary<(string Account, string Symbol), MarketDataInputEvidenceHistory?> _positionInputs = new();

    /// <summary>
    /// Returns the inputs a fill's closing journal retains: the current fill's alone when the
    /// position was flat, otherwise the position's history extended with them.
    /// </summary>
    private MarketDataInputEvidenceHistory RetainPositionInputs(
        (string Account, string Symbol) key,
        long existingQty,
        IReadOnlyList<MarketDataInputEvidence> currentInputs)
    {
        if (existingQty == 0)
            return new(currentInputs);

        // The prior history is exclusively this position's, so it is extended in place. A failure
        // after this point already ends the run with the portfolio partly updated.
        if (!_positionInputs.TryGetValue(key, out var priorInputs) || priorInputs is null)
            priorInputs = new([new(EvidenceIssue: "The opening position has no retained market-input coverage.")]);
        priorInputs.Append(currentInputs);
        return priorInputs;
    }

    /// <summary>
    /// Keeps the history for the position after the fill: none once flat, the current fill's
    /// inputs alone when the fill opened or reversed it, otherwise the extended history.
    /// </summary>
    private void StorePositionInputs(
        (string Account, string Symbol) key,
        long existingQty,
        long remainingQty,
        IReadOnlyList<MarketDataInputEvidence> currentInputs,
        MarketDataInputEvidenceHistory retainedInputs)
    {
        if (remainingQty == 0)
            _positionInputs.Remove(key);
        else
            _positionInputs[key] = existingQty == 0 ? retainedInputs
                : Math.Sign(existingQty) != Math.Sign(remainingQty) ? new(currentInputs)
                : retainedInputs;
    }

    /// <summary>Moves a position's history to its successor symbol, merging with any it already has.</summary>
    private void MovePositionInputs((string Account, string Symbol) from, (string Account, string Symbol) to)
    {
        if (!_positionInputs.Remove(from, out var prior))
            return;

        // prior has been removed from the map, so extending it in place shares nothing.
        _positionInputs[to] = !_positionInputs.TryGetValue(to, out var target) ? prior
            : prior is null || target is null ? null : Merge(prior, target);

        static MarketDataInputEvidenceHistory Merge(MarketDataInputEvidenceHistory prior, MarketDataInputEvidenceHistory target)
        {
            prior.Append(target.Items);
            return prior;
        }
    }
}
