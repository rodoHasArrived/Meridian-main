namespace Meridian.Contracts.Domain.Models;

/// <summary>
/// Per-symbol intraday session statistics derived from observed trades.
/// Captures the conventional "today" reference points a watchlist or quote display needs:
/// open, high, low, last, total volume, and a volume-weighted average price.
/// </summary>
/// <remarks>
/// Uses the provider trading date when supplied, falling back to the UTC date.
/// Volume and VWAP describe observed trades, not the vendor's official daily aggregate.
/// </remarks>
public sealed record SessionStats(
    string Symbol,
    DateOnly SessionDate,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Last,
    decimal Volume,
    decimal Vwap,
    long TradeCount,
    DateTimeOffset FirstTradeAt,
    DateTimeOffset LastTradeAt)
{
    /// <summary>
    /// Absolute change in price from the session open to the most recent trade.
    /// </summary>
    public decimal Change => Last - Open;

    /// <summary>
    /// Percentage change from the session open to the most recent trade. Returns
    /// <c>null</c> when the open price is zero (cannot compute a percentage).
    /// </summary>
    public decimal? ChangePercent => ComputeChangePercent(Open, Last);

    private static decimal? ComputeChangePercent(decimal open, decimal last)
    {
        if (open == 0m)
            return null;

        try
        {
            return (last - open) / open * 100m;
        }
        catch (OverflowException)
        {
            return null;
        }
    }
}
