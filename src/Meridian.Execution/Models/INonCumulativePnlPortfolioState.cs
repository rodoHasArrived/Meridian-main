namespace Meridian.Execution.Models;

/// <summary>
/// Marks a portfolio whose <see cref="IPortfolioState.RealisedPnl"/> and
/// <see cref="IPortfolioState.UnrealisedPnl"/> are not cumulative since a fixed capital baseline,
/// for example a broker observation that reports only open-position unrealised P&amp;L. Closing a
/// profitable position on such a portfolio lowers its reported P&amp;L without lowering its equity,
/// so anything measuring performance over time (such as a drawdown high-water mark) must measure
/// equity, not P&amp;L.
/// </summary>
public interface INonCumulativePnlPortfolioState : IPortfolioState
{
}
