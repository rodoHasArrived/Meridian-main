namespace Meridian.Backtesting.Engine;

/// <summary>
/// Adds up the slippage a run charged to its accepted fills, so its reports can state the average
/// in basis points beside the figure the request stated (backtesting-012). The two differ when
/// slippage is scaled by each bar's range.
/// </summary>
internal sealed class SlippageTally
{
    private int _fills;
    private decimal _value;
    private decimal _weightedBasisPoints;

    /// <summary>Records one accepted fill; a null rate (limit or order-book fill) is not counted.</summary>
    public void Record(FillEvent fill, decimal? slippageBasisPoints)
    {
        ArgumentNullException.ThrowIfNull(fill);
        if (slippageBasisPoints is not { } rate || fill.FilledQuantity == 0)
            return;

        var value = Math.Abs(fill.FilledQuantity) * fill.FillPrice;
        _fills++;
        _value += value;
        _weightedBasisPoints += value * rate;
    }

    public TcaEffectiveSlippage Summarize(BacktestRequest request, int totalFills) => new(
        request.SlippageBasisPoints,
        request.SlippageVolatilityMultiplier,
        _value > 0m ? Math.Round(_weightedBasisPoints / _value, 2) : null,
        _fills,
        totalFills - _fills);
}
