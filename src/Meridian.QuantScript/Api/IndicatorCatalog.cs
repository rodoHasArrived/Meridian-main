using Meridian.Backtesting.Interop;

namespace Meridian.QuantScript.Api;

/// <summary>Where an indicator's implementation comes from.</summary>
public enum IndicatorSource
{
    /// <summary>Computed by the Skender.Stock.Indicators package (Apache-2.0), unmodified.</summary>
    SkenderPackage,

    /// <summary>Ported from QuantConnect LEAN source (Apache-2.0); Meridian maintains the port.</summary>
    LeanSourcePort
}

/// <summary>The bar fields, or universe, an indicator reads.</summary>
public enum IndicatorInputs
{
    /// <summary>Closing prices only.</summary>
    Close,

    /// <summary>High, low and close.</summary>
    HighLowClose,

    /// <summary>Open, high, low and close.</summary>
    OpenHighLowClose,

    /// <summary>High and low only.</summary>
    HighLow,

    /// <summary>Close and volume.</summary>
    CloseVolume,

    /// <summary>High, low, close and volume.</summary>
    HighLowCloseVolume,

    /// <summary>A universe of price series (closes and volumes) read through <see cref="MarketBreadth.Observe(IEnumerable{BreadthConstituent})"/>.</summary>
    Universe
}

/// <summary>One parameter of an indicator.</summary>
/// <param name="Name">The script argument name.</param>
/// <param name="DefaultValue">The value used when the argument is omitted.</param>
/// <param name="Minimum">The smallest accepted value.</param>
/// <param name="IsInteger">True for a bar count.</param>
public sealed record IndicatorParameterDescriptor(string Name, double DefaultValue, double Minimum, bool IsInteger);

/// <summary>
/// Discovery record for one QuantScript technical indicator: how to call it, what it reads, what it
/// returns, how long it needs before it produces a value, and whose code computes it.
/// </summary>
/// <param name="Id">Stable identifier.</param>
/// <param name="DisplayName">Operator-facing name.</param>
/// <param name="Family">Trend, Momentum, Volatility, Volume, Statistics or Breadth.</param>
/// <param name="ScriptCall">How a script calls it, with default arguments.</param>
/// <param name="Source">Which implementation computes it.</param>
/// <param name="Inputs">The bar fields or universe it reads.</param>
/// <param name="Parameters">Its parameters with defaults.</param>
/// <param name="Outputs">Result tuple fields after <c>Date</c>.</param>
/// <param name="WarmUpBarsAtDefaults">
/// Bars (for breadth: universe dates) up to and including the first one with a non-null primary
/// output, at default parameters, on a complete series.
/// </param>
/// <param name="WarmUpRule">The warm-up as a function of the parameters.</param>
/// <param name="Frequency">Bar frequency the series carries. QuantScript price series are daily.</param>
/// <param name="ComponentId">The external component identifier that supplies the code.</param>
/// <param name="ComponentVersion">The package version or upstream commit of that component.</param>
/// <param name="UpstreamPath">Upstream file the port is taken from, for ports.</param>
/// <param name="License">SPDX license of the code that computes it.</param>
/// <param name="Notes">Deliberate differences from upstream and conventions a user should know.</param>
public sealed record IndicatorDescriptor(
    string Id,
    string DisplayName,
    string Family,
    string ScriptCall,
    IndicatorSource Source,
    IndicatorInputs Inputs,
    IReadOnlyList<IndicatorParameterDescriptor> Parameters,
    IReadOnlyList<string> Outputs,
    int WarmUpBarsAtDefaults,
    string WarmUpRule,
    string Frequency,
    string ComponentId,
    string ComponentVersion,
    string? UpstreamPath,
    string License,
    string? Notes);

/// <summary>
/// The indicators available to QuantScript, with warm-up, inputs and provenance. The catalog is the
/// discovery surface for scripts, the Quant Lab (<c>GET /api/quant/indicators</c>) and research
/// evidence; a test keeps it aligned with the methods and their measured warm-up.
/// </summary>
public static class IndicatorCatalog
{
    /// <summary>Component identifier of the Skender.Stock.Indicators package.</summary>
    public const string SkenderComponentId = "daveskender.stock-indicators";

    private const string Daily = "daily";
    private const string Apache2 = "Apache-2.0";

    private static readonly string SkenderVersion =
        typeof(Skender.Stock.Indicators.Quote).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    /// <summary>Every indicator, Skender-backed first, then LEAN ports, then breadth.</summary>
    public static IReadOnlyList<IndicatorDescriptor> All { get; } = Build();

    /// <summary>Finds an indicator by <see cref="IndicatorDescriptor.Id"/> (ordinal, case-sensitive).</summary>
    public static IndicatorDescriptor? Find(string id) =>
        All.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));

    private static IReadOnlyList<IndicatorDescriptor> Build()
    {
        static IndicatorParameterDescriptor Bars(string name, int value, int minimum = 1) => new(name, value, minimum, true);
        static IndicatorParameterDescriptor Real(string name, double value, double minimum) => new(name, value, minimum, false);

        IndicatorDescriptor Skender(
            string id, string name, string family, string call, IndicatorInputs inputs,
            IndicatorParameterDescriptor[] parameters, string[] outputs, int warmUp, string rule, string? notes = null) =>
            new(id, name, family, call, IndicatorSource.SkenderPackage, inputs, parameters, outputs, warmUp, rule, Daily,
                SkenderComponentId, SkenderVersion, null, Apache2, notes);

        static IndicatorDescriptor Lean(
            string id, string name, string family, string call, IndicatorInputs inputs,
            IndicatorParameterDescriptor[] parameters, string[] outputs, int warmUp, string rule, string upstreamFile, string? notes = null) =>
            new(id, name, family, call, IndicatorSource.LeanSourcePort, inputs, parameters, outputs, warmUp, rule, Daily,
                ExternalComponentCatalog.LeanIndicators.Id, ExternalComponentCatalog.LeanIndicators.UpstreamCommit!,
                $"Indicators/{upstreamFile}", ExternalComponentCatalog.LeanIndicators.License, notes);

        const string LeanNullNote = "Null until ready and where undefined; LEAN emits sentinel values there.";

        return
        [
            // ── Skender.Stock.Indicators (TechnicalSeriesExtensions) ───────────────
            Skender("sma", "Simple moving average", "Trend", "series.Sma(period)", IndicatorInputs.Close,
                [Bars("period", 20)], ["Sma"], 20, "period"),
            Skender("ema", "Exponential moving average", "Trend", "series.Ema(period)", IndicatorInputs.Close,
                [Bars("period", 20)], ["Ema"], 20, "period"),
            Skender("adx", "Average directional index", "Trend", "series.Adx(14)", IndicatorInputs.HighLowClose,
                [Bars("period", 14)], ["Adx", "PlusDi", "MinusDi"], 28, "2 × period"),
            Skender("supertrend", "SuperTrend", "Trend", "series.SuperTrend(10, 3.0)", IndicatorInputs.HighLowClose,
                [Bars("lookbackPeriods", 10), Real("multiplier", 3.0, 0)], ["SuperTrend", "UpperBand", "LowerBand"], 11, "lookbackPeriods + 1"),
            Skender("rsi", "Relative strength index", "Momentum", "series.Rsi(14)", IndicatorInputs.Close,
                [Bars("period", 14)], ["Rsi"], 15, "period + 1"),
            Skender("macd", "MACD", "Momentum", "series.Macd(12, 26, 9)", IndicatorInputs.Close,
                [Bars("fastPeriod", 12), Bars("slowPeriod", 26), Bars("signalPeriod", 9)], ["Macd", "Signal", "Histogram"], 26,
                "slowPeriod (signal: slowPeriod + signalPeriod − 1)"),
            Skender("stochastic", "Stochastic oscillator", "Momentum", "series.Stochastic(14, 3, 3)", IndicatorInputs.HighLowClose,
                [Bars("lookbackPeriods", 14), Bars("signalPeriods", 3), Bars("smoothPeriods", 3)], ["Oscillator", "Signal"], 16,
                "lookbackPeriods + smoothPeriods − 1"),
            Skender("cci", "Commodity channel index", "Momentum", "series.Cci(20)", IndicatorInputs.HighLowClose,
                [Bars("period", 20)], ["Cci"], 20, "period"),
            Skender("williams-r", "Williams %R", "Momentum", "series.WilliamsR(14)", IndicatorInputs.HighLowClose,
                [Bars("period", 14)], ["WilliamsR"], 14, "period"),
            Skender("roc", "Rate of change (percent)", "Momentum", "series.Roc(20)", IndicatorInputs.Close,
                [Bars("period", 20)], ["Roc"], 21, "period + 1"),
            Skender("bollinger-bands", "Bollinger bands", "Volatility", "series.BollingerBands(20, 2.0)", IndicatorInputs.Close,
                [Bars("period", 20), Real("stdDevMultiplier", 2.0, 0)], ["Upper", "Mid", "Lower"], 20, "period"),
            Skender("atr", "Average true range", "Volatility", "series.Atr(14)", IndicatorInputs.HighLowClose,
                [Bars("period", 14)], ["Atr", "AtrPercent"], 15, "period + 1"),
            Skender("donchian", "Donchian channel", "Volatility", "series.Donchian(20)", IndicatorInputs.HighLow,
                [Bars("period", 20)], ["Upper", "Centerline", "Lower"], 21, "period + 1",
                "The channel on a bar covers the previous period bars, not the bar itself."),
            Skender("keltner", "Keltner channel", "Volatility", "series.Keltner(20, 2.0, 10)", IndicatorInputs.HighLowClose,
                [Bars("emaPeriods", 20), Real("multiplier", 2.0, 0), Bars("atrPeriods", 10)], ["Upper", "Centerline", "Lower"], 20,
                "max(emaPeriods, atrPeriods + 1)"),
            Skender("obv", "On-balance volume", "Volume", "series.Obv()", IndicatorInputs.CloseVolume,
                [], ["Obv"], 1, "1"),
            Skender("vwap", "Volume-weighted average price", "Volume", "series.Vwap()", IndicatorInputs.HighLowCloseVolume,
                [], ["Vwap"], 1, "1", "Accumulates from the first bar of the series on daily bars, not from a session open."),

            // ── LEAN source ports (LeanIndicatorExtensions) ───────────────────────
            Lean("lean-mass-index", "Mass index", "Volatility", "series.MassIndex(9, 25)", IndicatorInputs.HighLow,
                [Bars("emaPeriod", 9), Bars("sumPeriod", 25)], ["MassIndex"], 41, "2 × (emaPeriod − 1) + sumPeriod",
                "MassIndex.cs", LeanNullNote),
            Lean("lean-know-sure-thing", "Know sure thing", "Momentum", "series.KnowSureThing()", IndicatorInputs.Close,
                [Bars("roc1Period", 10), Bars("roc1MaPeriod", 10), Bars("roc2Period", 15), Bars("roc2MaPeriod", 10),
                 Bars("roc3Period", 20), Bars("roc3MaPeriod", 10), Bars("roc4Period", 30), Bars("roc4MaPeriod", 15), Bars("signalPeriod", 9)],
                ["Kst", "Signal"], 45, "max(rocN + rocNMa) (signal: + signalPeriod − 1)",
                "KnowSureThing.cs", LeanNullNote + " Simple moving averages only; the signal averages ready KST values."),
            Lean("lean-rogers-satchell-volatility", "Rogers–Satchell volatility", "Volatility", "series.RogersSatchellVolatility(20)",
                IndicatorInputs.OpenHighLowClose, [Bars("period", 20)], ["Volatility"], 20, "period",
                "RogersSatchellVolatility.cs", "Per-bar, not annualised. A bar with a non-positive price makes every window containing it null; LEAN returns 0 and skips the bar."),
            Lean("lean-internal-bar-strength", "Internal bar strength", "Momentum", "series.InternalBarStrength()",
                IndicatorInputs.HighLowClose, [], ["Ibs"], 1, "1",
                "InternalBarStrength.cs", "A bar with no range is 0.5 by convention."),
            Lean("lean-normalized-average-true-range", "Normalized average true range", "Volatility", "series.NormalizedAverageTrueRange(14)",
                IndicatorInputs.HighLowClose, [Bars("period", 14)], ["NatrPercent"], 15, "period + 1",
                "NormalizedAverageTrueRange.cs", LeanNullNote + " Wilder smoothing after a simple-average seed; percent of close."),
            Lean("lean-time-series-forecast", "Time series forecast", "Statistics", "series.TimeSeriesForecast(14)",
                IndicatorInputs.Close, [Bars("period", 14, 2)], ["Forecast"], 14, "period",
                "TimeSeriesForecast.cs", "The value on a bar is the forecast for the next bar, made from that bar and earlier."),
            Lean("lean-target-downside-deviation", "Target downside deviation", "Statistics", "series.TargetDownsideDeviation(20, 0.0)",
                IndicatorInputs.Close, [Bars("period", 20), Real("minimumAcceptableReturn", 0.0, double.MinValue)], ["DownsideDeviation"], 21,
                "period + 1", "TargetDownsideDeviation.cs", "Per-bar simple returns, not annualised. " + LeanNullNote),

            // ── LEAN breadth ports (MarketBreadth) ────────────────────────────────
            Lean("lean-advance-decline-difference", "Advance/decline difference", "Breadth",
                "MarketBreadth.AdvanceDeclineDifference(MarketBreadth.Observe(universe))", IndicatorInputs.Universe,
                [], ["Difference"], 2, "2 universe dates", "AdvanceDeclineDifference.cs",
                "A date with a missing expected constituent is null and names the symbols; LEAN repeats its previous value."),
            Lean("lean-advance-decline-ratio", "Advance/decline ratio", "Breadth",
                "MarketBreadth.AdvanceDeclineRatio(MarketBreadth.Observe(universe))", IndicatorInputs.Universe,
                [], ["Ratio"], 2, "2 universe dates", "AdvanceDeclineRatio.cs",
                "Null with no decliners; LEAN returns the advancer count."),
            Lean("lean-advance-decline-volume-ratio", "Advance/decline volume ratio", "Breadth",
                "MarketBreadth.AdvanceDeclineVolumeRatio(MarketBreadth.Observe(universe))", IndicatorInputs.Universe,
                [], ["Ratio"], 2, "2 universe dates", "AdvanceDeclineVolumeRatio.cs",
                "Null with no declining volume; LEAN returns the advancing volume."),
            Lean("lean-arms-index", "Arms index (TRIN)", "Breadth",
                "MarketBreadth.ArmsIndex(MarketBreadth.Observe(universe))", IndicatorInputs.Universe,
                [], ["Trin"], 2, "2 universe dates", "ArmsIndex.cs",
                "Null when either ratio is undefined; LEAN returns 0 for a zero volume ratio."),
            Lean("lean-mcclellan-oscillator", "McClellan oscillator", "Breadth",
                "MarketBreadth.McClellanOscillator(MarketBreadth.Observe(universe), 19, 39)", IndicatorInputs.Universe,
                [Bars("fastPeriod", 19), Bars("slowPeriod", 39)], ["Oscillator"], 40, "slowPeriod + 1 universe dates",
                "McClellanOscillator.cs", "Incomplete dates are null and do not advance the EMAs."),
            Lean("lean-mcclellan-summation-index", "McClellan summation index", "Breadth",
                "MarketBreadth.McClellanSummationIndex(MarketBreadth.Observe(universe), 19, 39, startingLevel)", IndicatorInputs.Universe,
                [Bars("fastPeriod", 19), Bars("slowPeriod", 39), Real("startingLevel", 0.0, double.MinValue)], ["Summation"], 40,
                "slowPeriod + 1 universe dates", "McClellanSummationIndex.cs",
                "Starts at startingLevel on the first ready oscillator value; LEAN also adds the oscillator's pre-ready output."),
        ];
    }
}
