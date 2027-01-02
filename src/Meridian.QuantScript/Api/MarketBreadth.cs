/*
 * Portions of this file are derived from QuantConnect LEAN
 * (https://github.com/QuantConnect/Lean, commit 8d37eb82315f2c806a82cf467a72e335c78bdda8):
 *   Indicators/AdvanceDeclineIndicator.cs
 *   Indicators/AdvanceDeclineRatio.cs
 *   Indicators/AdvanceDeclineDifference.cs
 *   Indicators/AdvanceDeclineVolumeRatio.cs
 *   Indicators/ArmsIndex.cs
 *   Indicators/McClellanOscillator.cs
 *   Indicators/McClellanSummationIndex.cs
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
 * MODIFICATION NOTICE (Meridian, 2026-12-16): LEAN's classification rules are kept: a constituent
 * advances when its close is above its previous period's close, declines when below, and is ignored
 * when unchanged or when it has no bar in the previous period; a period is not computed when any
 * expected constituent has no bar in it. The ratio formulas, the Arms Index (A/D ratio over A/D
 * volume ratio) and the McClellan EMAs (19/39, LEAN's EMA seeded with a simple average) are LEAN's.
 * Changes: LEAN's streaming per-symbol updates are replaced by a pass over QuantScript price series;
 * a constituent can carry an explicit membership window so a point-in-time universe is not treated
 * as missing outside it; a skipped period is null with the missing symbols named instead of
 * repeating LEAN's previous value; a ratio with zero decliners (LEAN returns the advancers) and an
 * Arms Index with a zero volume ratio (LEAN returns 0) are null; the McClellan Summation Index
 * starts at the first ready oscillator value from an explicit starting level, where LEAN also
 * accumulates the oscillator's pre-ready output. See docs/integrations/external-engine-interop.md §5e.
 */

namespace Meridian.QuantScript.Api;

/// <summary>
/// One constituent of a breadth universe. <paramref name="From"/> and <paramref name="To"/> bound
/// the dates on which the constituent is expected to have a bar (inclusive); leave them null for
/// a constituent that belongs to the universe on every date. Supplying the membership window keeps
/// a listing, delisting or index change from looking like missing data, and keeps a delisted
/// constituent in the history (no survivorship filter).
/// </summary>
public sealed record BreadthConstituent(PriceSeries Series, DateOnly? From = null, DateOnly? To = null)
{
    internal bool IsExpectedOn(DateOnly date) => (From is null || date >= From) && (To is null || date <= To);
}

/// <summary>
/// Advance/decline counts for one date. When <see cref="IsComplete"/> is false the date was not
/// computed because <see cref="MissingSymbols"/> had no bar, and every count is zero only because
/// nothing was counted.
/// </summary>
/// <param name="Date">The period date.</param>
/// <param name="Advancing">Constituents whose close rose from their previous-period close.</param>
/// <param name="Declining">Constituents whose close fell.</param>
/// <param name="Unchanged">Constituents whose close did not change.</param>
/// <param name="NotCompared">Constituents with a bar on this date but none on the previous universe date.</param>
/// <param name="AdvancingVolume">Measured advancing volume on this date.</param>
/// <param name="DecliningVolume">Measured declining volume on this date.</param>
/// <param name="MissingSymbols">Expected constituents with no bar on this date; non-empty means not computed.</param>
public sealed record BreadthObservation(
    DateOnly Date,
    int Advancing,
    int Declining,
    int Unchanged,
    int NotCompared,
    decimal? AdvancingVolume,
    decimal? DecliningVolume,
    IReadOnlyList<string> MissingSymbols)
{
    /// <summary>Advancing volume with any fractional shares, summed before conversion.</summary>
    public decimal? AdvancingQuantity => AdvancingVolume;

    /// <summary>Declining volume with any fractional shares, summed before conversion.</summary>
    public decimal? DecliningQuantity => DecliningVolume;

    /// <summary>True when every expected constituent had a bar and at least one could be compared.</summary>
    public bool IsComplete => MissingSymbols.Count == 0 && Advancing + Declining + Unchanged > 0;
}

/// <summary>
/// Cross-sectional market breadth indicators ported from QuantConnect LEAN. They need a universe
/// of price series rather than one series, which Skender.Stock.Indicators does not cover.
/// </summary>
public static class MarketBreadth
{
    /// <summary>Builds per-date advance/decline counts for a universe expected on every date.</summary>
    public static IReadOnlyList<BreadthObservation> Observe(IEnumerable<PriceSeries> universe)
    {
        ArgumentNullException.ThrowIfNull(universe);
        return Observe(universe.Select(static s => new BreadthConstituent(s)));
    }

    /// <summary>
    /// Builds per-date advance/decline counts. Dates are the union of every constituent's bar dates.
    /// A constituent's close is compared with its close on the previous universe date; if it had no
    /// bar there, it is counted in <see cref="BreadthObservation.NotCompared"/> rather than compared
    /// across a gap. The first universe date is never complete.
    /// </summary>
    public static IReadOnlyList<BreadthObservation> Observe(IEnumerable<BreadthConstituent> constituents)
    {
        ArgumentNullException.ThrowIfNull(constituents);
        var members = constituents.ToList();
        if (members.Count == 0)
        {
            throw new ArgumentException("A breadth universe needs at least one constituent.", nameof(constituents));
        }

        var bySymbol = new Dictionary<string, Dictionary<DateOnly, PriceBar>>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            ArgumentNullException.ThrowIfNull(member);
            var bars = LeanIndicatorExtensions.Validated(member.Series);
            if (!bySymbol.TryAdd(member.Series.Symbol, bars.ToDictionary(static b => b.Date)))
            {
                throw new ArgumentException(
                    $"Symbol '{member.Series.Symbol}' appears more than once in the breadth universe.", nameof(constituents));
            }

            if (member.From is { } from && member.To is { } to && to < from)
            {
                throw new ArgumentException(
                    $"Membership of '{member.Series.Symbol}' ends ({to:yyyy-MM-dd}) before it starts ({from:yyyy-MM-dd}).", nameof(constituents));
            }
        }

        var dates = bySymbol.Values.SelectMany(static d => d.Keys).Distinct().Order().ToList();
        var result = new List<BreadthObservation>(dates.Count);
        for (var i = 0; i < dates.Count; i++)
        {
            var date = dates[i];
            var missing = new List<string>();
            int advancing = 0, declining = 0, unchanged = 0, notCompared = 0;
            decimal? advancingVolume = 0, decliningVolume = 0;
            foreach (var member in members)
            {
                var symbol = member.Series.Symbol;
                var bars = bySymbol[symbol];
                if (!member.IsExpectedOn(date))
                {
                    continue;
                }

                if (!bars.TryGetValue(date, out var bar))
                {
                    missing.Add(symbol);
                    continue;
                }

                if (i == 0 || !bars.TryGetValue(dates[i - 1], out var previous))
                {
                    notCompared++;
                }
                else if (bar.Close > previous.Close)
                {
                    advancing++;
                    advancingVolume += bar.TradedQuantity;
                }
                else if (bar.Close < previous.Close)
                {
                    declining++;
                    decliningVolume += bar.TradedQuantity;
                }
                else
                {
                    unchanged++;
                }
            }

            result.Add(missing.Count > 0
                ? new BreadthObservation(date, 0, 0, 0, 0, 0, 0, missing)
                : new BreadthObservation(date, advancing, declining, unchanged, notCompared, advancingVolume, decliningVolume, []));
        }

        return result;
    }

    /// <summary>Advancing minus declining constituents; null on an incomplete date.</summary>
    public static IReadOnlyList<(DateOnly Date, double? Difference)> AdvanceDeclineDifference(
        IReadOnlyList<BreadthObservation> observations) =>
        Map(observations, static o => o.Advancing - o.Declining);

    /// <summary>Advancing over declining constituents; null on an incomplete date or with no decliners.</summary>
    public static IReadOnlyList<(DateOnly Date, double? Ratio)> AdvanceDeclineRatio(
        IReadOnlyList<BreadthObservation> observations) =>
        Map(observations, static o => Ratio(o.Advancing, o.Declining));

    /// <summary>Advancing over declining volume; null on an incomplete date or with no declining volume.</summary>
    public static IReadOnlyList<(DateOnly Date, double? Ratio)> AdvanceDeclineVolumeRatio(
        IReadOnlyList<BreadthObservation> observations) =>
        Map(observations, static o => Ratio(o.AdvancingQuantity, o.DecliningQuantity));

    /// <summary>
    /// Arms Index (TRIN): the advance/decline ratio divided by the advance/decline volume ratio.
    /// Null when either ratio is undefined or the volume ratio is zero.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Trin)> ArmsIndex(
        IReadOnlyList<BreadthObservation> observations) =>
        Map(observations, static o =>
            Ratio(o.Advancing, o.Declining) is { } ad && Ratio(o.AdvancingQuantity, o.DecliningQuantity) is { } volume && volume != 0m
                ? Ratio(ad, volume)
                : null);

    /// <summary>
    /// McClellan Oscillator: the <paramref name="fastPeriod"/>-period EMA of the advance/decline
    /// difference minus its <paramref name="slowPeriod"/>-period EMA. Only complete dates feed the
    /// EMAs; an incomplete date is null and does not advance them. Ready after
    /// <paramref name="slowPeriod"/> complete dates.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Oscillator)> McClellanOscillator(
        IReadOnlyList<BreadthObservation> observations,
        int fastPeriod = 19,
        int slowPeriod = 39) =>
        [.. Oscillator(observations, fastPeriod, slowPeriod)
            .Select(static p => (p.Date, LeanIndicatorExtensions.ToDouble(p.Value)))];

    /// <summary>
    /// McClellan Summation Index: <paramref name="startingLevel"/> plus the running sum of the
    /// McClellan Oscillator from its first ready value. Published summation indexes carry a long
    /// history, so pass the published level for the day before the series starts to continue one;
    /// the default of zero starts a new index. Null on incomplete dates.
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, double? Summation)> McClellanSummationIndex(
        IReadOnlyList<BreadthObservation> observations,
        int fastPeriod = 19,
        int slowPeriod = 39,
        decimal startingLevel = 0m)
    {
        var oscillator = Oscillator(observations, fastPeriod, slowPeriod);
        var running = startingLevel;
        var result = new (DateOnly, double?)[oscillator.Length];
        for (var i = 0; i < oscillator.Length; i++)
        {
            var (date, value) = oscillator[i];
            if (value is { } v)
            {
                running += v;
                result[i] = (date, (double)running);
            }
            else
            {
                result[i] = (date, null);
            }
        }

        return result;
    }

    private static (DateOnly Date, decimal? Value)[] Oscillator(
        IReadOnlyList<BreadthObservation> observations,
        int fastPeriod,
        int slowPeriod)
    {
        ArgumentNullException.ThrowIfNull(observations);
        LeanIndicatorExtensions.RequirePeriod(fastPeriod, 1, nameof(fastPeriod));
        if (slowPeriod < fastPeriod)
        {
            throw new ArgumentException("fastPeriod must not exceed slowPeriod.", nameof(fastPeriod));
        }

        var fast = new LeanIndicatorExtensions.Ema(fastPeriod);
        var slow = new LeanIndicatorExtensions.Ema(slowPeriod);
        var result = new (DateOnly, decimal?)[observations.Count];
        for (var i = 0; i < observations.Count; i++)
        {
            var o = observations[i];
            decimal? value = null;
            if (o.IsComplete)
            {
                decimal difference = o.Advancing - o.Declining;
                fast.Add(difference);
                slow.Add(difference);
                value = fast.Value is { } f && slow.Value is { } s ? f - s : null;
            }

            result[i] = (o.Date, value);
        }

        return result;
    }

    private static decimal? Ratio(decimal? numerator, decimal? denominator)
    {
        try
        {
            return denominator == 0m ? null : numerator / denominator;
        }
        catch (OverflowException)
        {
            // A measured fractional denominator can produce an unrepresentable ratio.
            return null;
        }
    }

    private static IReadOnlyList<(DateOnly Date, double? Value)> Map(
        IReadOnlyList<BreadthObservation> observations,
        Func<BreadthObservation, decimal?> compute)
    {
        ArgumentNullException.ThrowIfNull(observations);
        var result = new (DateOnly, double?)[observations.Count];
        for (var i = 0; i < observations.Count; i++)
        {
            var o = observations[i];
            result[i] = (o.Date, o.IsComplete ? LeanIndicatorExtensions.ToDouble(compute(o)) : null);
        }

        return result;
    }
}
