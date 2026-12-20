namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Asks whether one run's entry dates did better than entering the same instruments on random
/// dates for the same holding lengths.
/// </summary>
/// <param name="Backtest">The run whose closed trades are compared.</param>
/// <param name="Draws">Random-timing portfolios to draw, between <see cref="PlaceboStatistics.MinDraws"/> and <see cref="PlaceboStatistics.MaxDraws"/>.</param>
/// <param name="Seed">Seed of the random number generator; the same seed and run give the same figures.</param>
public sealed record StrategyBuilderPlaceboRequest(
    StrategyBuilderBacktestRequest? Backtest,
    int Draws = PlaceboStatistics.DefaultDraws,
    int Seed = PlaceboStatistics.DefaultSeed);

/// <summary>What a placebo comparison supports about the timing of this sample's trades.</summary>
public enum StrategyBuilderPlaceboReading
{
    /// <summary>At most 5% of random-timing draws did as well as the actual entry dates.</summary>
    BeatsRandomTiming,

    /// <summary>The actual entry dates are not distinguishable from random ones in this sample.</summary>
    Inconclusive,

    /// <summary>At most 5% of random-timing draws did as badly as the actual entry dates.</summary>
    WorseThanRandomTiming
}

/// <summary>Where the actual figure sits against the spread of random-timing draws.</summary>
public enum StrategyBuilderPlaceboActualPosition
{
    /// <summary>Inside the range the draws cover; <see cref="StrategyBuilderPlaceboResult.ActualBin"/> names the bin.</summary>
    WithinRange,

    /// <summary>Below the lowest draw.</summary>
    BelowRange,

    /// <summary>Above the highest draw.</summary>
    AboveRange
}

/// <summary>One bar of the histogram of random-timing draws.</summary>
/// <param name="Lower">Lower edge, inclusive.</param>
/// <param name="Upper">Upper edge; exclusive except for the last bin.</param>
/// <param name="Count">Draws whose mean return per trade fell in the bin.</param>
public sealed record StrategyBuilderPlaceboBin(double Lower, double Upper, int Count);

/// <summary>
/// Figures of a placebo comparison. Every return is a decimal fraction per trade, measured from
/// close to close and before costs, so the actual and the random-timing figures are priced alike.
/// </summary>
/// <param name="TradesCompared">Closed trades in the comparison.</param>
/// <param name="ExcludedTrades">Closed trades left out because they could not be priced close to close.</param>
/// <param name="Sessions">Days on which every traded instrument has a close: the dates a random entry may fall on.</param>
/// <param name="Draws">Random-timing portfolios drawn.</param>
/// <param name="Seed">Seed the draws used.</param>
/// <param name="ActualMeanReturn">Mean close-to-close return per trade over its real holding sessions: from the close of the session after the entry decision to the close of the session after the exit decision.</param>
/// <param name="RealizedNetMeanReturn">For reference only: the engine's mean return per trade at its fills, after costs. Not used in the comparison.</param>
/// <param name="PlaceboMeanReturn">Mean over the draws of each draw's mean return per trade.</param>
/// <param name="PlaceboMedian">Median draw, by nearest rank.</param>
/// <param name="PlaceboP05">5th percentile of the draws, by nearest rank.</param>
/// <param name="PlaceboP95">95th percentile of the draws, by nearest rank.</param>
/// <param name="PlaceboStandardDeviation">Sample standard deviation of the draws.</param>
/// <param name="TimingContribution"><paramref name="ActualMeanReturn"/> less <paramref name="PlaceboMeanReturn"/>: what is left after the instruments' own drift.</param>
/// <param name="DrawsAtOrAboveActual">Draws that did at least as well as the actual dates.</param>
/// <param name="DrawsAtOrBelowActual">Draws that did no better than the actual dates.</param>
/// <param name="PValue">One-sided: (<paramref name="DrawsAtOrAboveActual"/> + 1) / (<paramref name="Draws"/> + 1). It cannot be smaller than 1 / (<paramref name="Draws"/> + 1).</param>
/// <param name="LowerTailPValue">The same for the other side: (<paramref name="DrawsAtOrBelowActual"/> + 1) / (<paramref name="Draws"/> + 1).</param>
/// <param name="Histogram">The draws in equal-width bins from the lowest to the highest; one bin when they do not vary.</param>
/// <param name="ActualPosition">Whether the actual figure lies inside the range of the draws.</param>
/// <param name="ActualBin">Index of the bin holding the actual figure; null when it lies outside the range.</param>
/// <param name="Reading">What the comparison supports.</param>
/// <param name="Reason">The reading in a sentence, with its figures.</param>
public sealed record StrategyBuilderPlaceboResult(
    int TradesCompared,
    int ExcludedTrades,
    int Sessions,
    int Draws,
    int Seed,
    double ActualMeanReturn,
    double? RealizedNetMeanReturn,
    double PlaceboMeanReturn,
    double PlaceboMedian,
    double PlaceboP05,
    double PlaceboP95,
    double PlaceboStandardDeviation,
    double TimingContribution,
    int DrawsAtOrAboveActual,
    int DrawsAtOrBelowActual,
    double PValue,
    double LowerTailPValue,
    IReadOnlyList<StrategyBuilderPlaceboBin> Histogram,
    StrategyBuilderPlaceboActualPosition ActualPosition,
    int? ActualBin,
    StrategyBuilderPlaceboReading Reading,
    string Reason);

/// <summary>
/// Result of a placebo study. It is a research diagnostic about past trades in one sample: it
/// records nothing, is not a forecast and gives no authority to trade.
/// </summary>
/// <param name="Validation">Findings about the definition as posted.</param>
/// <param name="Result">The figures; null when the study did not run. A missing figure is never reported as zero.</param>
/// <param name="Method">The assumptions the figures rest on.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Error">Why the study could not run.</param>
public sealed record StrategyBuilderPlaceboResponse(
    StrategyBuilderValidation Validation,
    StrategyBuilderPlaceboResult? Result = null,
    IReadOnlyList<string>? Method = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);
