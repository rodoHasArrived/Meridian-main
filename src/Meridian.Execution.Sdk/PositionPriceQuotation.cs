namespace Meridian.Execution.Sdk;

/// <summary>
/// How market quotes for a position's symbol are expressed relative to one unit of the
/// position's quantity. A position's own <see cref="IPosition.AverageCostBasis"/> is always
/// held as money per unit of quantity; a quote from a market-data feed may not be.
/// </summary>
/// <remarks>
/// Without this, a consumer that multiplies a live quote by quantity cannot tell a bond quoted
/// at 98.60 (percent of par) from a share quoted at $98.60: 100,000 face at 98.60 is $98,600,
/// not $9,860,000.
/// </remarks>
public enum PositionPriceQuotation
{
    /// <summary>A quote is money per unit of quantity (shares, contracts before multiplier).</summary>
    PerUnit = 0,

    /// <summary>
    /// Quantity is face (par) amount and a quote is a percentage of par: one unit of face at a
    /// quote of 98.60 is worth 0.986 in money.
    /// </summary>
    PercentOfPar = 1
}

/// <summary>
/// Conversions between a market quote and money per unit of quantity. These are the only
/// conversions allowed between the two representations; callers must not divide or multiply by
/// 100 themselves.
/// </summary>
public static class PositionPriceQuotations
{
    private const decimal PercentOfParScale = 100m;

    /// <summary>
    /// Converts a market quote into money per unit of quantity, before any contract multiplier.
    /// </summary>
    public static decimal ToUnitPrice(decimal quote, PositionPriceQuotation quotation) => quotation switch
    {
        PositionPriceQuotation.PerUnit => quote,
        PositionPriceQuotation.PercentOfPar => quote / PercentOfParScale,
        _ => throw new ArgumentOutOfRangeException(nameof(quotation), quotation, "Unsupported price quotation.")
    };

    /// <summary>
    /// Converts money per unit of quantity back into the quotation the market uses for the symbol.
    /// </summary>
    public static decimal ToQuote(decimal unitPrice, PositionPriceQuotation quotation) => quotation switch
    {
        PositionPriceQuotation.PerUnit => unitPrice,
        PositionPriceQuotation.PercentOfPar => unitPrice * PercentOfParScale,
        _ => throw new ArgumentOutOfRangeException(nameof(quotation), quotation, "Unsupported price quotation.")
    };
}
