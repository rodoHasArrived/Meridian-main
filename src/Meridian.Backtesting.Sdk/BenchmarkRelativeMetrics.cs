using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk;

/// <summary>Whether benchmark-relative metrics could be measured for a run.</summary>
public static class BenchmarkMetricsStatuses
{
    /// <summary>The benchmark series aligned with the strategy on enough dates to measure.</summary>
    public const string Available = "Available";

    /// <summary>
    /// The benchmark could not be measured (missing, too sparse, outside the sealed working set, or
    /// undefined returns). Every numeric field is null and <see cref="BenchmarkRelativeMetrics.UnavailableReason"/>
    /// says why; no figure is substituted.
    /// </summary>
    public const string Unavailable = "Unavailable";
}

/// <summary>
/// How the benchmark's closes were put on the same corporate-action basis as the strategy. The
/// engine chooses the treatment from the run's own corporate-action mode.
/// </summary>
public static class BenchmarkPriceTreatments
{
    /// <summary>
    /// The run back-adjusts bars through a corporate-action adjustment service, and the benchmark's
    /// bars were adjusted by the same service.
    /// </summary>
    public const string AdjustedBars = "AdjustedBars";

    /// <summary>
    /// The run accounts for actions through positions and cash (stored or explicit asset events, or
    /// canonical events). The benchmark's raw closes were restated with the same split and
    /// distribution events, distributions reinvested at the ex-date close, so the benchmark return
    /// is a total return on the same basis as the strategy's equity.
    /// </summary>
    public const string RawWithRunActions = "RawWithRunActions";

    /// <summary>
    /// The run applies no corporate actions, so neither does the benchmark: its return is a price
    /// return from raw closes, as the strategy's is.
    /// </summary>
    public const string RawPriceOnly = "RawPriceOnly";
}

/// <summary>
/// Strategy performance relative to a benchmark symbol, measured on the dates where the strategy's
/// day-end equity and the benchmark's daily close both exist. Returns are simple returns between
/// consecutive aligned dates, in fractions (0.05 = 5%).
/// </summary>
/// <remarks>
/// Conventions: annualization uses <see cref="PeriodsPerYear"/> aligned observations a year (252,
/// trading days). <see cref="AnnualizedAlpha"/> is Jensen's alpha,
/// <c>PeriodsPerYear × (mean(Rp − h) − Beta × (mean(Rb) − h))</c>, where the per-period hurdle
/// <c>h = AlphaRiskFreeRate / PeriodsPerYear</c> is the request's scalar
/// <see cref="BacktestRequest.RiskFreeRate"/> (a date-indexed risk-free series is not applied here).
/// <see cref="ActiveReturn"/> is the difference of compounded returns over the aligned window,
/// <see cref="StrategyAlignedReturn"/> minus <see cref="BenchmarkTotalReturn"/>. A ratio whose
/// denominator is zero (for example information ratio with zero tracking error, or correlation
/// against a constant series) is null rather than zero or infinity. When the request carries a
/// <see cref="BacktestRequest.RiskFreeRateSeries"/>, each return uses the series rate for its end
/// date (the scalar rate where the series has none), and <see cref="AlphaRiskFreeRate"/> is the mean
/// of those annual rates. Alpha is linear in the hurdle, so this equals averaging the per-period
/// excess returns, the convention Sharpe and Sortino use.
/// <para>
/// Before any figure is reported, the benchmark's daily bars are screened for overnight moves the
/// size of a stock split that no applied corporate action explains. A match makes the result
/// <see cref="BenchmarkMetricsStatuses.Unavailable"/>, so an unadjusted split is never measured as
/// a benchmark loss. <see cref="PriceTreatment"/> records how the benchmark was priced.
/// </para>
/// </remarks>
/// <param name="BenchmarkSymbol">The normalized benchmark symbol.</param>
/// <param name="Status">One of <see cref="BenchmarkMetricsStatuses"/>.</param>
/// <param name="UnavailableReason">Why the metrics are unavailable; null when available.</param>
/// <param name="AlignedObservations">Paired return observations used (aligned dates minus one).</param>
/// <param name="MinimumObservations">Fewest paired observations required to report metrics.</param>
/// <param name="PeriodsPerYear">Annualization frequency.</param>
/// <param name="AlphaRiskFreeRate">Annual hurdle used for alpha (the mean series rate when a series is set); null when it was not a finite number.</param>
/// <param name="FirstAlignedDate">First aligned date (the base of the first return), when any.</param>
/// <param name="LastAlignedDate">Last aligned date, when any.</param>
/// <param name="PriceBasis">Price basis of the benchmark bars read (for example <c>Raw</c>), when any were read.</param>
/// <param name="Beta">Covariance of strategy and benchmark returns over benchmark variance.</param>
/// <param name="AnnualizedAlpha">Annualized Jensen's alpha; see remarks.</param>
/// <param name="Correlation">Pearson correlation of strategy and benchmark returns.</param>
/// <param name="AnnualizedTrackingError">Sample deviation of active returns × √PeriodsPerYear.</param>
/// <param name="InformationRatio">Annualized mean active return over annualized tracking error.</param>
/// <param name="ActiveReturn">Strategy minus benchmark compounded return over the aligned window.</param>
/// <param name="StrategyAlignedReturn">Strategy compounded return over the aligned window.</param>
/// <param name="BenchmarkTotalReturn">Benchmark compounded return over the aligned window.</param>
/// <param name="BenchmarkMaxDrawdown">Benchmark worst peak-to-trough loss over the aligned window, as a positive fraction.</param>
public sealed record BenchmarkRelativeMetrics(
    string BenchmarkSymbol,
    string Status,
    string? UnavailableReason,
    int AlignedObservations,
    int MinimumObservations,
    int PeriodsPerYear,
    double? AlphaRiskFreeRate,
    DateOnly? FirstAlignedDate,
    DateOnly? LastAlignedDate,
    string? PriceBasis,
    double? Beta,
    double? AnnualizedAlpha,
    double? Correlation,
    double? AnnualizedTrackingError,
    double? InformationRatio,
    double? ActiveReturn,
    double? StrategyAlignedReturn,
    double? BenchmarkTotalReturn,
    double? BenchmarkMaxDrawdown)
{
    /// <summary>Default minimum number of paired return observations.</summary>
    public const int DefaultMinimumObservations = 20;

    /// <summary>Default annualization frequency for daily aligned observations.</summary>
    public const int DefaultPeriodsPerYear = 252;

    /// <summary>
    /// One of <see cref="BenchmarkPriceTreatments"/>; null when the engine did not get far enough to
    /// choose one, and for results computed outside the engine.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PriceTreatment { get; init; }

    /// <summary>Whether the numeric fields were measured.</summary>
    [JsonIgnore]
    public bool IsAvailable => string.Equals(Status, BenchmarkMetricsStatuses.Available, StringComparison.Ordinal);

    /// <summary>A structured unavailable result: no numbers, only the reason and what was observed.</summary>
    public static BenchmarkRelativeMetrics Unavailable(
        string benchmarkSymbol,
        string reason,
        double alphaRiskFreeRate,
        int alignedObservations = 0,
        DateOnly? firstAlignedDate = null,
        DateOnly? lastAlignedDate = null,
        string? priceBasis = null,
        int minimumObservations = DefaultMinimumObservations,
        int periodsPerYear = DefaultPeriodsPerYear) =>
        new(benchmarkSymbol, BenchmarkMetricsStatuses.Unavailable, reason, alignedObservations, minimumObservations,
            periodsPerYear, double.IsFinite(alphaRiskFreeRate) ? alphaRiskFreeRate : null, firstAlignedDate, lastAlignedDate, priceBasis,
            null, null, null, null, null, null, null, null, null);
}
