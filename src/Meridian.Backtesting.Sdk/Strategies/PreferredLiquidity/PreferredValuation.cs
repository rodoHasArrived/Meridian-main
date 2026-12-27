namespace Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

/// <summary>
/// One session's valuation of the traded preferred, with the inputs that produced it so the
/// ladder's anchor can be reproduced. <see cref="Price"/> is null when the method could not be
/// applied; <see cref="UnavailableReason"/> then says why.
/// </summary>
/// <param name="Date">Session the valuation was made at, from that session's closes.</param>
/// <param name="Method">Method used.</param>
/// <param name="Price">Valuation price, before any cap at the market price.</param>
/// <param name="UnavailableReason">Why no price was produced, or <c>null</c>.</param>
/// <param name="TradedYield">Current yield of the traded security from the assumed dividend.</param>
/// <param name="ReferenceYield">Current yield of the reference security, when used.</param>
/// <param name="SpreadEstimate">Historical mean of traded minus reference yield, when used.</param>
/// <param name="Observations">Synchronized spread observations in the window.</param>
public sealed record PreferredValuation(
    DateOnly Date,
    LadderReferencePrice Method,
    decimal? Price,
    string? UnavailableReason,
    decimal? TradedYield,
    decimal? ReferenceYield,
    decimal? SpreadEstimate,
    int Observations)
{
    /// <summary>True when <see cref="Price"/> is usable.</summary>
    public bool IsAvailable => Price is not null;
}

/// <summary>
/// Transparent perpetual-preferred valuation formulas. They assume a constant forward dividend;
/// during a suspension or a change in expected distributions they do not value the security.
/// </summary>
public static class PreferredValuationFormulas
{
    /// <summary>Current yield <c>D / P</c>; null when the price or dividend is not positive.</summary>
    public static decimal? Yield(decimal annualDividend, decimal price) =>
        price <= 0m || annualDividend <= 0m ? null : annualDividend / price;

    /// <summary>Price at which the security yields <paramref name="requiredYield"/>: <c>D / y</c>.</summary>
    public static decimal? RequiredYieldPrice(decimal annualDividend, decimal requiredYield) =>
        requiredYield <= 0m || annualDividend <= 0m ? null : annualDividend / requiredYield;

    /// <summary>
    /// Relative-value price <c>D_A / (y_B + Δŷ)</c> from the reference yield and the historical
    /// spread; null when the denominator is not positive.
    /// </summary>
    public static decimal? RelativeValuePrice(decimal annualDividend, decimal referenceYield, decimal spread)
    {
        var denominator = referenceYield + spread;
        return denominator <= 0m || annualDividend <= 0m ? null : annualDividend / denominator;
    }
}
