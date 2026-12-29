/*
 * Portions of this file are derived from QuantConnect LEAN
 * (https://github.com/QuantConnect/Lean, commit 8d37eb82315f2c806a82cf467a72e335c78bdda8):
 *   Indicators/MassIndex.cs
 *   Indicators/KnowSureThing.cs
 *   Indicators/RogersSatchellVolatility.cs
 *   Indicators/InternalBarStrength.cs
 *   Indicators/NormalizedAverageTrueRange.cs
 *   Indicators/TimeSeriesForecast.cs
 *   Indicators/TargetDownsideDeviation.cs
 * and the building blocks they compose (ExponentialMovingAverage.cs, SimpleMovingAverage.cs,
 * Sum.cs, RateOfChange.cs, TrueRange.cs).
 *
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
 * MODIFICATION NOTICE (Meridian, 2026-12-16): the arithmetic, smoothing rules, readiness rules and
 * default parameters are LEAN's. LEAN's streaming IndicatorBase/Update model is replaced by a
 * whole-series pass over a QuantScript PriceSeries. Where LEAN emits a sentinel before it is ready
 * (MassIndex returns its sum period, KnowSureThing/RogersSatchell/TimeSeriesForecast return 0,
 * NormalizedAverageTrueRange and TargetDownsideDeviation return partial values), Meridian returns
 * null. Where LEAN substitutes 0 for an undefined value (a zero price in RogersSatchellVolatility or
 * NormalizedAverageTrueRange, a zero denominator in RateOfChange), Meridian returns null, and a
 * rolling window containing an undefined term stays null until the term leaves the window. Input
 * dates must be strictly increasing. See docs/integrations/external-engine-interop.md §5e.
 */

namespace Meridian.QuantScript.Api;

/// <summary>
/// Technical indicators ported from QuantConnect LEAN that Skender.Stock.Indicators does not
/// provide. Every result is dated from its own bar, is <see langword="null"/> until the
/// indicator is ready, and is <see langword="null"/> where the value is undefined rather than
/// a substituted zero. <see cref="IndicatorCatalog"/> lists each one with its warm-up, inputs
/// and provenance.
/// </summary>
public static class LeanIndicatorExtensions
{
    /// <summary>
    /// Mass Index (Dorsey): the <paramref name="sumPeriod"/>-bar sum of the ratio of a single
    /// <paramref name="emaPeriod"/>-bar EMA of the high-low range to an EMA of that EMA.
    /// Ready after <c>2 × (emaPeriod − 1) + sumPeriod</c> bars.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? MassIndex)> MassIndex(
        this PriceSeries series,
        int emaPeriod = 9,
        int sumPeriod = 25)
    {
        var bars = Validated(series);
        RequirePeriod(emaPeriod, 1, nameof(emaPeriod));
        RequirePeriod(sumPeriod, 1, nameof(sumPeriod));

        var ema1 = new Ema(emaPeriod);
        var ema2 = new Ema(emaPeriod);
        var sum = new RollingSum(sumPeriod);
        var result = new (DateOnly, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            ema1.Add(bar.High - bar.Low);
            decimal? massValue = null;
            if (ema1.Value is { } single)
            {
                // LEAN chains ema2 with waitForFirstToReady, so it sees only ready ema1 values.
                ema2.Add(single);
                if (ema2.Value is { } dbl)
                {
                    // LEAN's SafeDivision returns 0 for a zero denominator; a zero double-EMA of
                    // ranges means every range was zero, so the ratio is undefined here instead.
                    sum.Add(dbl == 0m ? null : single / dbl);
                    massValue = sum.Sum;
                }
            }

            result[i] = (bar.Date, ToDouble(massValue));
        }

        return result;
    }

    /// <summary>
    /// Know Sure Thing (Pring): a weighted sum (1, 2, 3, 4) of four simple moving averages of
    /// rate of change in percent, with a simple-moving-average signal line of the KST.
    /// LEAN's defaults for the test vector are (10, 10, 15, 10, 20, 10, 30, 15, 9); the classic
    /// daily parameters below are the ones LEAN's unit test uses.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Kst, double? Signal)> KnowSureThing(
        this PriceSeries series,
        int roc1Period = 10,
        int roc1MaPeriod = 10,
        int roc2Period = 15,
        int roc2MaPeriod = 10,
        int roc3Period = 20,
        int roc3MaPeriod = 10,
        int roc4Period = 30,
        int roc4MaPeriod = 15,
        int signalPeriod = 9)
    {
        var bars = Validated(series);
        foreach (var (period, name) in new[]
                 {
                     (roc1Period, nameof(roc1Period)), (roc1MaPeriod, nameof(roc1MaPeriod)),
                     (roc2Period, nameof(roc2Period)), (roc2MaPeriod, nameof(roc2MaPeriod)),
                     (roc3Period, nameof(roc3Period)), (roc3MaPeriod, nameof(roc3MaPeriod)),
                     (roc4Period, nameof(roc4Period)), (roc4MaPeriod, nameof(roc4MaPeriod)),
                     (signalPeriod, nameof(signalPeriod))
                 })
        {
            RequirePeriod(period, 1, name);
        }

        var legs = new (int RocPeriod, RollingSum Ma, decimal Weight)[]
        {
            (roc1Period, new RollingSum(roc1MaPeriod), 1m),
            (roc2Period, new RollingSum(roc2MaPeriod), 2m),
            (roc3Period, new RollingSum(roc3MaPeriod), 3m),
            (roc4Period, new RollingSum(roc4MaPeriod), 4m)
        };
        var signal = new RollingSum(signalPeriod);
        var result = new (DateOnly, double?, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            decimal? kst = 0m;
            foreach (var (rocPeriod, ma, weight) in legs)
            {
                if (i >= rocPeriod)
                {
                    // LEAN's RateOfChange is ready once it has seen period + 1 values.
                    ma.Add(Roc(bars[i - rocPeriod].Close, bars[i].Close) is { } roc ? 100m * roc : null);
                }

                kst = ma.Average is { } average && kst is { } running ? running + weight * average : null;
            }

            decimal? signalValue = null;
            if (kst is not null)
            {
                signal.Add(kst);
                signalValue = signal.Average;
            }

            result[i] = (bars[i].Date, ToDouble(kst), ToDouble(signalValue));
        }

        return result;
    }

    /// <summary>
    /// Rogers–Satchell volatility over <paramref name="period"/> bars:
    /// <c>sqrt(mean(ln(H/C)·ln(H/O) + ln(L/C)·ln(L/O)))</c>, per bar (not annualised).
    /// A bar with a non-positive price has no defined term, so every window containing it is null.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Volatility)> RogersSatchellVolatility(
        this PriceSeries series,
        int period = 20)
    {
        var bars = Validated(series);
        RequirePeriod(period, 1, nameof(period));

        var window = new RollingSum(period);
        var result = new (DateOnly, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            decimal? term = null;
            if (b.Open > 0m && b.High > 0m && b.Low > 0m && b.Close > 0m)
            {
                // LEAN evaluates the logarithms in double precision and casts the term to decimal.
                term = (decimal)(Math.Log((double)b.High / (double)b.Close) * Math.Log((double)b.High / (double)b.Open)
                    + Math.Log((double)b.Low / (double)b.Close) * Math.Log((double)b.Low / (double)b.Open));
            }

            window.Add(term);
            result[i] = (b.Date, window.Sum is { } total ? Math.Sqrt((double)total / period) : null);
        }

        return result;
    }

    /// <summary>
    /// Internal bar strength: where the close sits in the bar's range, <c>(C − L) / (H − L)</c>.
    /// A bar with no range is 0.5 by LEAN's (and the indicator's usual) convention.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Ibs)> InternalBarStrength(this PriceSeries series)
    {
        var bars = Validated(series);
        var result = new (DateOnly, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            result[i] = (b.Date, b.High == b.Low ? 0.5 : (double)((b.Close - b.Low) / (b.High - b.Low)));
        }

        return result;
    }

    /// <summary>
    /// Normalized average true range: Wilder ATR as a percentage of the close. The first ATR is the
    /// simple average of the first <paramref name="period"/> true ranges (the first bar's true range
    /// is its high-low range); later values use Wilder smoothing. Ready after
    /// <c>period + 1</c> bars, as in LEAN.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? NatrPercent)> NormalizedAverageTrueRange(
        this PriceSeries series,
        int period = 14)
    {
        var bars = Validated(series);
        RequirePeriod(period, 1, nameof(period));

        var trWindow = new RollingSum(period);
        decimal? atr = null;
        var result = new (DateOnly, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            var tr = b.High - b.Low;
            if (i > 0)
            {
                var previousClose = bars[i - 1].Close;
                tr = Math.Max(tr, Math.Max(Math.Abs(previousClose - b.High), Math.Abs(previousClose - b.Low)));
            }

            decimal? value = null;
            if (i < period)
            {
                // LEAN's simple ATR consumes the first `period` true ranges, but NATR is not ready
                // until it has seen period + 1 bars.
                trWindow.Add(tr);
            }
            else if (i == period)
            {
                // LEAN updates its simple ATR once more on the ready bar, so the seed is the mean of
                // true ranges 2..period+1 (the window has rolled past the first bar's range).
                trWindow.Add(tr);
                atr = trWindow.Average;
            }
            else if (atr is { } previous)
            {
                atr = (previous * (period - 1) + tr) / period;
            }

            if (atr is { } current && i >= period)
            {
                value = b.Close == 0m ? null : current / b.Close * 100m;
            }

            result[i] = (b.Date, ToDouble(value));
        }

        return result;
    }

    /// <summary>
    /// Time series forecast: the least-squares line through the last <paramref name="period"/>
    /// closes, evaluated one bar ahead (Tulip Indicators' <c>tsf</c>, as LEAN computes it). The
    /// value on a bar is the forecast for the next bar; it uses no later data.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Forecast)> TimeSeriesForecast(
        this PriceSeries series,
        int period = 14)
    {
        var bars = Validated(series);
        RequirePeriod(period, 2, nameof(period));

        decimal x1 = 0m, x2 = 0m;
        for (var k = 1; k <= period; k++)
        {
            x1 += k;
            x2 += k * k;
        }

        var bd = 1m / (period * x2 - x1 * x1);
        var result = new (DateOnly, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            decimal? forecast = null;
            if (i >= period - 1)
            {
                decimal xy = 0m, y = 0m;
                for (var k = 1; k <= period; k++)
                {
                    // k = 1 is the oldest close in the window, k = period the newest.
                    var close = bars[i - period + k].Close;
                    xy += close * k;
                    y += close;
                }

                var slope = (period * xy - x1 * y) * bd;
                var intercept = (y - slope * x1) * (1m / period);
                forecast = intercept + slope * (period + 1);
            }

            result[i] = (bars[i].Date, ToDouble(forecast));
        }

        return result;
    }

    /// <summary>
    /// Target downside deviation: the root mean square of the one-bar simple returns' shortfall
    /// below <paramref name="minimumAcceptableReturn"/>, over the last <paramref name="period"/>
    /// returns. Returns above the target count as zero shortfall. Ready after <c>period + 1</c> bars.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? DownsideDeviation)> TargetDownsideDeviation(
        this PriceSeries series,
        int period = 20,
        double minimumAcceptableReturn = 0d)
    {
        var bars = Validated(series);
        RequirePeriod(period, 1, nameof(period));
        if (!double.IsFinite(minimumAcceptableReturn))
        {
            throw new ArgumentOutOfRangeException(nameof(minimumAcceptableReturn), "The minimum acceptable return must be finite.");
        }

        var shortfalls = new RollingSum(period);
        var result = new (DateOnly, double?)[bars.Count];
        for (var i = 0; i < bars.Count; i++)
        {
            if (i > 0)
            {
                decimal? squared = null;
                if (Roc(bars[i - 1].Close, bars[i].Close) is { } r)
                {
                    var shortfall = Math.Min(0d, (double)r - minimumAcceptableReturn);
                    squared = (decimal)(shortfall * shortfall);
                }

                shortfalls.Add(squared);
            }

            result[i] = (bars[i].Date, shortfalls.Average is { } mean ? Math.Sqrt((double)mean) : null);
        }

        return result;
    }

    // ── Shared building blocks ──────────────────────────────────────────────

    internal static IReadOnlyList<PriceBar> Validated(PriceSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        var bars = series.Bars;
        for (var i = 1; i < bars.Count; i++)
        {
            if (bars[i].Date <= bars[i - 1].Date)
            {
                throw new ArgumentException(
                    $"Series '{series.Symbol}' is not in strictly increasing date order at index {i} " +
                    $"({bars[i - 1].Date:yyyy-MM-dd} then {bars[i].Date:yyyy-MM-dd}). Indicators do not reorder or de-duplicate bars.",
                    nameof(series));
            }
        }

        return bars;
    }

    internal static void RequirePeriod(int period, int minimum, string name)
    {
        if (period < minimum)
        {
            throw new ArgumentOutOfRangeException(name, period, $"Must be at least {minimum}.");
        }
    }

    /// <summary>LEAN's one-step rate of change, with an undefined (null) result for a zero base.</summary>
    private static decimal? Roc(decimal from, decimal to) => from == 0m ? null : (to - from) / from;

    internal static double? ToDouble(decimal? value) => value is { } v ? (double)v : null;

    /// <summary>
    /// LEAN's exponential moving average: not ready until <c>period</c> values, seeded with their
    /// simple average, then <c>k = 2 / (period + 1)</c>.
    /// </summary>
    internal sealed class Ema(int period)
    {
        private readonly decimal _k = 2.0m / (1 + period);
        private decimal _seedSum;
        private int _samples;

        public decimal? Value { get; private set; }

        public void Add(decimal input)
        {
            _samples++;
            if (_samples < period)
            {
                _seedSum += input;
                return;
            }

            if (_samples == period)
            {
                _seedSum += input;
                Value = _seedSum / period;
                return;
            }

            Value = input * _k + Value!.Value * (1 - _k);
        }
    }

    /// <summary>
    /// Fixed-length rolling window of possibly-undefined terms. <see cref="Sum"/> and
    /// <see cref="Average"/> are null until the window is full and while any term in it is undefined.
    /// </summary>
    internal sealed class RollingSum(int period)
    {
        private readonly Queue<decimal?> _window = new(period);
        private int _undefined;
        private decimal _sum;

        public decimal? Sum => _window.Count == period && _undefined == 0 ? _sum : null;

        public decimal? Average => Sum is { } total ? total / period : null;

        public void Add(decimal? term)
        {
            if (_window.Count == period)
            {
                var removed = _window.Dequeue();
                if (removed is { } r)
                {
                    _sum -= r;
                }
                else
                {
                    _undefined--;
                }
            }

            _window.Enqueue(term);
            if (term is { } t)
            {
                _sum += t;
            }
            else
            {
                _undefined++;
            }
        }
    }
}
