namespace Meridian.Execution.Services;

public sealed partial class PaperTradingPortfolio
{
    /// <summary>
    /// Applies a stock split (or reverse split) to one open position: quantity is multiplied by
    /// <paramref name="ratio"/> and each lot's per-unit cost and the retained market mark divided by
    /// it, so total cost, market value, cash and realized P&amp;L are unchanged and no journal is needed. Returns false when the account holds
    /// no open position in the symbol.
    /// </summary>
    public bool ApplyStockSplit(string accountId, string symbol, decimal ratio)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (ratio <= 0m || ratio == 1m)
            throw new ArgumentOutOfRangeException(nameof(ratio), "A split ratio must be positive and not 1.");

        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var account)
                || !account.Positions.TryGetValue(symbol.Trim(), out var pos)
                || pos.Quantity == 0m)
                return false;
            if (pos.UsesVariationMargin || pos.UsesFaceValuePricing)
                throw new InvalidOperationException($"'{symbol}' is not an equity-style position; a stock split does not apply to it.");

            var totalBasis = pos.OpenCostBasis;
            var adjustedQuantity = pos.Quantity * ratio;
            pos.RescaleLots(ratio, 1m / ratio, adjustedQuantity, totalBasis);
            pos.Quantity = adjustedQuantity;
            pos.CostBasis = pos.Quantity == 0m ? 0m : pos.OpenCostBasis / (Math.Abs(pos.Quantity) * pos.EconomicMultiplier);
            pos.RescaleOwnerQuantities(ratio);
            // The retained mark is per pre-split share; rebase it so market value is unchanged
            // until the next price update.
            pos.MarketPrice /= ratio;
            return true;
        }
    }

    /// <summary>
    /// Open equity-style positions a stock split could apply to: not futures (variation margin)
    /// and not face-value instruments.
    /// </summary>
    public IReadOnlyList<SplitEligiblePositionSnapshot> GetOpenSplitEligiblePositions()
    {
        lock (_lock)
        {
            return _accounts.Values
                .SelectMany(static account => account.Positions.Values
                    .Where(static pos => pos.Quantity != 0m && !pos.UsesVariationMargin && !pos.UsesFaceValuePricing)
                    .Select(pos => new SplitEligiblePositionSnapshot(
                        account.AccountId, pos.Symbol, pos.SecurityId, pos.EarliestLotOpenedAt)))
                .ToArray();
        }
    }
}

/// <summary>An open position a stock split could apply to.</summary>
public sealed record SplitEligiblePositionSnapshot(
    string AccountId,
    string Symbol,
    Guid? SecurityId,
    DateTimeOffset? OpenedAt);
