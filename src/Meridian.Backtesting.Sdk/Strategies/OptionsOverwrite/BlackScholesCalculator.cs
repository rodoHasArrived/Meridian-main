using Meridian.FSharp.Pricing;

namespace Meridian.Backtesting.Sdk.Strategies.OptionsOverwrite;

/// <summary>
/// Black-Scholes-Merton option pricing model for European calls.
/// Used to mark-to-market short call positions and compute greeks.
/// American equity options are approximated as European for simplicity;
/// use BinomialTree.American for explicit early-exercise valuation.
/// </summary>
public static class BlackScholesCalculator
{
    // ------------------------------------------------------------------ //
    //  Standard Normal Distribution helpers                               //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Cumulative standard normal distribution N(x) via rational approximation
    /// (Abramowitz and Stegun 26.2.17, maximum error ≤ 7.5e-8). This compatibility
    /// helper retains its original values. Pricing and calibration use the more
    /// accurate shared normal distribution, including in the tails.
    /// </summary>
    public static double Ncdf(double x)
        => Normal.ApproximateCdf(x);

    /// <summary>Standard normal probability density function N'(x).</summary>
    public static double Npdf(double x)
        => Normal.Density(x);

    /// <summary>
    /// Black-Scholes price for a European call option.
    /// </summary>
    /// <param name="underlyingPrice">Current underlying price S.</param>
    /// <param name="strike">Strike price K.</param>
    /// <param name="riskFreeRate">Continuously compounded risk-free rate r.</param>
    /// <param name="impliedVolatility">Annualised IV σ.</param>
    /// <param name="timeToExpiryYears">Time to expiration in years T.</param>
    /// <returns>BSM call price, or intrinsic value when inputs are degenerate.</returns>
    public static double CallPrice(
        double underlyingPrice,
        double strike,
        double riskFreeRate,
        double impliedVolatility,
        double timeToExpiryYears)
        => BlackScholes.CallPrice(underlyingPrice, strike, riskFreeRate, impliedVolatility, timeToExpiryYears);

    /// <summary>
    /// Black-Scholes delta of a European call option (∂C/∂S = N(d1)).
    /// </summary>
    public static double CallDelta(
        double underlyingPrice,
        double strike,
        double riskFreeRate,
        double impliedVolatility,
        double timeToExpiryYears)
        => BlackScholes.CallDelta(underlyingPrice, strike, riskFreeRate, impliedVolatility, timeToExpiryYears);

    /// <summary>
    /// Black-Scholes vega of a European call option (∂C/∂σ = S·N'(d1)·√T).
    /// Returns the price sensitivity to a 1-unit (100 %) change in σ.
    /// </summary>
    public static double CallVega(
        double underlyingPrice,
        double strike,
        double riskFreeRate,
        double impliedVolatility,
        double timeToExpiryYears)
        => BlackScholes.CallVega(underlyingPrice, strike, riskFreeRate, impliedVolatility, timeToExpiryYears);

    // ------------------------------------------------------------------ //
    //  Implied Volatility (Newton-Raphson)                               //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Solves for the implied volatility of a European call given a market price.
    /// Uses Newton-Raphson iteration seeded with the Brenner-Subrahmanyam approximation, safeguarded
    /// by a bisection bracket on [<see cref="MinImpliedVolatility"/>, <see cref="MaxImpliedVolatility"/>]:
    /// the call price is strictly increasing in volatility, so any Newton step that leaves the bracket
    /// (or meets a vanishing vega, as for out-of-the-money calls seeded near the floor) is replaced by
    /// a bisection step. A price outside the bracket's attainable prices returns <c>null</c>; the
    /// solver never reports a clamp bound as an implied volatility it did not solve.
    /// </summary>
    /// <param name="marketPrice">Observed market price (use mid for fair value).</param>
    /// <param name="underlyingPrice">Current underlying price S.</param>
    /// <param name="strike">Strike price K.</param>
    /// <param name="riskFreeRate">Continuously compounded risk-free rate r.</param>
    /// <param name="timeToExpiryYears">Time to expiration in years T.</param>
    /// <param name="tolerance">Convergence tolerance on price (default 1e-6).</param>
    /// <param name="maxIterations">Maximum safeguarded Newton iterations (default 100).</param>
    /// <returns>Implied volatility, or <c>null</c> when no volatility in range reproduces the price.</returns>
    /// <remarks>
    /// Differentially verified against QLNet 1.13.2 <c>BlackCalculator</c> in
    /// <c>tests/Meridian.Backtesting.Tests/IndependentVerification</c>; the previous unbracketed
    /// Newton solve returned <c>null</c> for ordinary out-of-the-money calls and could report the
    /// 0.001 clamp floor as a solved volatility.
    /// </remarks>
    public static double? ImpliedVolatility(
        double marketPrice,
        double underlyingPrice,
        double strike,
        double riskFreeRate,
        double timeToExpiryYears,
        double tolerance = 1e-6,
        int maxIterations = 100)
        => BlackScholes.ImpliedVolatility(OptionKind.Call, marketPrice, underlyingPrice, strike,
            riskFreeRate, 0.0, timeToExpiryYears, tolerance, maxIterations).Volatility;

    /// <summary>Lowest volatility the implied-volatility solve searches (0.1 %).</summary>
    public const double MinImpliedVolatility = BlackScholes.MinVolatility;

    /// <summary>Highest volatility the implied-volatility solve searches (1000 %).</summary>
    public const double MaxImpliedVolatility = BlackScholes.MaxVolatility;

    // ------------------------------------------------------------------ //
    //  Mark-to-close helper                                               //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Computes the current BSM mark-to-close value of a short call position.
    /// Falls back to intrinsic value when IV is unavailable.
    /// </summary>
    public static decimal MarkToClose(
        decimal underlyingPrice,
        decimal strike,
        DateOnly asOf,
        DateOnly expiration,
        double impliedVolatility,
        double riskFreeRate)
    {
        int calendarDays = expiration.DayNumber - asOf.DayNumber;
        if (calendarDays <= 0)
            return Math.Max(0m, underlyingPrice - strike);

        double t = calendarDays / 365.0;
        double callValue = CallPrice(
            (double)underlyingPrice,
            (double)strike,
            riskFreeRate,
            impliedVolatility,
            t);

        return Math.Max(0m, (decimal)callValue);
    }

    /// <summary>
    /// Re-derives the implied volatility from the option's current mid price and
    /// updates the BSM mark accordingly.
    /// Returns the BSM price at the provided or estimated IV.
    /// </summary>
    public static (decimal price, double iv) MarkToCloseWithIv(
        decimal underlyingPrice,
        decimal strike,
        DateOnly asOf,
        DateOnly expiration,
        decimal optionMidPrice,
        double riskFreeRate,
        double? fallbackIv = null)
    {
        int calendarDays = expiration.DayNumber - asOf.DayNumber;
        if (calendarDays <= 0)
        {
            decimal intrinsic = Math.Max(0m, underlyingPrice - strike);
            return (intrinsic, 0.0);
        }

        double t = calendarDays / 365.0;
        double? iv = ImpliedVolatility(
            (double)optionMidPrice,
            (double)underlyingPrice,
            (double)strike,
            riskFreeRate,
            t);

        double usedIv = iv ?? fallbackIv ?? 0.20; // 20 % fallback
        double price = CallPrice((double)underlyingPrice, (double)strike, riskFreeRate, usedIv, t);
        return (Math.Max(0m, (decimal)price), usedIv);
    }
}
