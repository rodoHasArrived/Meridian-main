using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.FillModels;

/// <summary>
/// Result of attempting to execute a working order against a single market event.
/// Captures any generated fills plus the updated order state to carry forward.
/// </summary>
internal sealed record OrderFillResult(
    Order UpdatedOrder,
    IReadOnlyList<FillEvent> Fills,
    bool RemoveOrder,
    bool WasTriggered = false)
{
    /// <summary>
    /// Slippage in basis points charged to these fills, before tick rounding and market impact.
    /// Null when the fills were charged none by rule: limit executions and order-book fills.
    /// </summary>
    public decimal? SlippageBasisPoints { get; init; }
}
