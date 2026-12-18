using System.Reflection;
using Meridian.Backtesting.Interop;

namespace Meridian.QuantScript.Tests.Indicators;

/// <summary>
/// Keeps <see cref="IndicatorCatalog"/> truthful (every indicator method is listed, and each
/// declared warm-up is the measured one) and checks the financial-integrity rules of the LEAN
/// ports: no look-ahead, no reordering, undefined values stay null, and breadth never treats a
/// missing constituent as unchanged.
/// </summary>
public sealed class IndicatorCatalogAndIntegrityTests
{
    private static readonly IReadOnlyDictionary<string, Func<PriceSeries, IReadOnlyList<double?>>> SingleSeriesProbes =
        new Dictionary<string, Func<PriceSeries, IReadOnlyList<double?>>>(StringComparer.Ordinal)
        {
            ["sma"] = s => [.. s.Sma(20).Select(r => r.Sma)],
            ["ema"] = s => [.. s.Ema(20).Select(r => r.Ema)],
            ["adx"] = s => [.. s.Adx().Select(r => r.Adx)],
            ["supertrend"] = s => [.. s.SuperTrend().Select(r => r.SuperTrend)],
            ["rsi"] = s => [.. s.Rsi().Select(r => r.Rsi)],
            ["macd"] = s => [.. s.Macd().Select(r => r.Macd)],
            ["stochastic"] = s => [.. s.Stochastic().Select(r => r.Oscillator)],
            ["cci"] = s => [.. s.Cci().Select(r => r.Cci)],
            ["williams-r"] = s => [.. s.WilliamsR().Select(r => r.WilliamsR)],
            ["roc"] = s => [.. s.Roc().Select(r => r.Roc)],
            ["bollinger-bands"] = s => [.. s.BollingerBands().Select(r => r.Mid)],
            ["atr"] = s => [.. s.Atr().Select(r => r.Atr)],
            ["donchian"] = s => [.. s.Donchian().Select(r => r.Centerline)],
            ["keltner"] = s => [.. s.Keltner().Select(r => r.Centerline)],
            ["obv"] = s => [.. s.Obv().Select(r => (double?)r.Obv)],
            ["vwap"] = s => [.. s.Vwap().Select(r => r.Vwap)],
            ["lean-mass-index"] = s => [.. s.MassIndex().Select(r => r.MassIndex)],
            ["lean-know-sure-thing"] = s => [.. s.KnowSureThing().Select(r => r.Kst)],
            ["lean-rogers-satchell-volatility"] = s => [.. s.RogersSatchellVolatility().Select(r => r.Volatility)],
            ["lean-internal-bar-strength"] = s => [.. s.InternalBarStrength().Select(r => r.Ibs)],
            ["lean-normalized-average-true-range"] = s => [.. s.NormalizedAverageTrueRange().Select(r => r.NatrPercent)],
            ["lean-time-series-forecast"] = s => [.. s.TimeSeriesForecast().Select(r => r.Forecast)],
            ["lean-target-downside-deviation"] = s => [.. s.TargetDownsideDeviation().Select(r => r.DownsideDeviation)],
        };

    private static readonly IReadOnlyDictionary<string, Func<IReadOnlyList<BreadthObservation>, IReadOnlyList<double?>>> BreadthProbes =
        new Dictionary<string, Func<IReadOnlyList<BreadthObservation>, IReadOnlyList<double?>>>(StringComparer.Ordinal)
        {
            ["lean-advance-decline-difference"] = o => [.. MarketBreadth.AdvanceDeclineDifference(o).Select(r => r.Difference)],
            ["lean-advance-decline-ratio"] = o => [.. MarketBreadth.AdvanceDeclineRatio(o).Select(r => r.Ratio)],
            ["lean-advance-decline-volume-ratio"] = o => [.. MarketBreadth.AdvanceDeclineVolumeRatio(o).Select(r => r.Ratio)],
            ["lean-arms-index"] = o => [.. MarketBreadth.ArmsIndex(o).Select(r => r.Trin)],
            ["lean-mcclellan-oscillator"] = o => [.. MarketBreadth.McClellanOscillator(o).Select(r => r.Oscillator)],
            ["lean-mcclellan-summation-index"] = o => [.. MarketBreadth.McClellanSummationIndex(o).Select(r => r.Summation)],
        };

    // ── Catalog ────────────────────────────────────────────────────────────

    [Fact]
    public void Catalog_ListsEveryIndicatorMethod_WithUniqueIds()
    {
        IndicatorCatalog.All.Select(d => d.Id).Should().OnlyHaveUniqueItems();

        var catalogued = IndicatorCatalog.All
            .Select(d => d.ScriptCall)
            .Select(call => call.StartsWith("MarketBreadth.", StringComparison.Ordinal)
                ? call["MarketBreadth.".Length..call.IndexOf('(')]
                : call["series.".Length..call.IndexOf('(')])
            .ToHashSet(StringComparer.Ordinal);

        var published = new[] { typeof(TechnicalSeriesExtensions), typeof(LeanIndicatorExtensions), typeof(MarketBreadth) }
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.Name != nameof(MarketBreadth.Observe))
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        catalogued.Should().BeEquivalentTo(published, "every script-visible indicator must be discoverable, and every entry must exist");
    }

    [Fact]
    public void Catalog_ProvenanceMatchesTheComponentsThatComputeEachIndicator()
    {
        var skenderVersion = typeof(Skender.Stock.Indicators.Quote).Assembly.GetName().Version!.ToString(3);
        foreach (var d in IndicatorCatalog.All)
        {
            d.Frequency.Should().Be("daily");
            if (d.Source == IndicatorSource.SkenderPackage)
            {
                d.ComponentId.Should().Be(IndicatorCatalog.SkenderComponentId);
                d.ComponentVersion.Should().Be(skenderVersion, "the catalog reports the package actually loaded");
                d.License.Should().Be("Apache-2.0");
                d.UpstreamPath.Should().BeNull();
            }
            else
            {
                d.ComponentId.Should().Be(ExternalComponentCatalog.LeanIndicators.Id);
                d.ComponentVersion.Should().Be(ExternalComponentCatalog.LeanIndicators.UpstreamCommit);
                d.License.Should().Be("Apache-2.0");
                d.UpstreamPath.Should().StartWith("Indicators/").And.EndWith(".cs");
            }
        }

        ExternalComponentCatalog.All.Should().Contain(ExternalComponentCatalog.LeanIndicators);
        ExternalComponentCatalog.LeanIndicators.Mechanism.Should().Be(ExternalIntegrationMechanism.SelectiveSourcePort);
        ExternalComponentCatalog.LeanIndicators.ModifiedByMeridian.Should().BeTrue();
    }

    [Fact]
    public void Catalog_DeclaredWarmUp_IsTheMeasuredFirstValue_ForEveryIndicator()
    {
        var series = Walk("SPY", 160, seed: 7);
        var universe = Enumerable.Range(0, 12).Select(i => Walk($"S{i:00}", 160, seed: 100 + i)).ToList();
        var observations = MarketBreadth.Observe(universe);

        (SingleSeriesProbes.Count + BreadthProbes.Count).Should().Be(IndicatorCatalog.All.Count, "every catalog entry needs a probe");

        var mismatches = new List<string>();
        foreach (var descriptor in IndicatorCatalog.All)
        {
            var values = descriptor.Inputs == IndicatorInputs.Universe
                ? BreadthProbes[descriptor.Id](observations)
                : SingleSeriesProbes[descriptor.Id](series);
            var measured = values.ToList().FindIndex(v => v is not null) + 1;
            if (measured != descriptor.WarmUpBarsAtDefaults)
            {
                mismatches.Add($"{descriptor.Id}: declares {descriptor.WarmUpBarsAtDefaults} ({descriptor.WarmUpRule}), measured {measured}");
            }
        }

        mismatches.Should().BeEmpty("a declared warm-up that drifts from the implementation would let a script read warm-up values as signals");
    }

    // ── No look-ahead, ordering, determinism ────────────────────────────────

    [Fact]
    public void LeanPorts_UseNoLaterBar_ValueOnEachBarEqualsTheValueOnATruncatedSeries()
    {
        var full = Walk("SPY", 80, seed: 11);
        var leanIds = SingleSeriesProbes.Keys.Where(id => id.StartsWith("lean-", StringComparison.Ordinal)).ToList();
        var fullValues = leanIds.ToDictionary(id => id, id => SingleSeriesProbes[id](full));

        foreach (var cut in new[] { 20, 41, 50, 79 })
        {
            var truncated = new PriceSeries("SPY", [.. full.Bars.Take(cut)]);
            foreach (var id in leanIds)
            {
                SingleSeriesProbes[id](truncated).Should().Equal(fullValues[id].Take(cut), $"{id} on the first {cut} bars");
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LeanPorts_RefuseOutOfOrderOrDuplicateDates(bool duplicate)
    {
        var bars = Walk("SPY", 30, seed: 3).Bars.ToList();
        bars[10] = bars[10] with { Date = duplicate ? bars[9].Date : bars[8].Date };
        var series = new PriceSeries("SPY", bars);

        var act = () => series.MassIndex();
        act.Should().Throw<ArgumentException>().WithMessage("*strictly increasing date order at index 10*");
        FluentActions.Invoking(() => MarketBreadth.Observe([series])).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void LeanPorts_RefuseInvalidParameters()
    {
        var series = Walk("SPY", 30, seed: 3);
        FluentActions.Invoking(() => series.TimeSeriesForecast(1)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => series.MassIndex(0)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => series.TargetDownsideDeviation(5, double.NaN)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => MarketBreadth.McClellanOscillator([], 40, 39)).Should().Throw<ArgumentException>();
    }

    // ── Undefined values stay missing ───────────────────────────────────────

    [Fact]
    public void RogersSatchell_ZeroPriceBar_IsMissingForEveryWindowContainingIt_NotZero()
    {
        var bars = Walk("SPY", 40, seed: 5).Bars.ToList();
        bars[15] = bars[15] with { Low = 0m };
        var result = new PriceSeries("SPY", bars).RogersSatchellVolatility(5);

        result.Take(4).Should().OnlyContain(r => r.Volatility == null);
        result.Skip(4).Take(11).Should().OnlyContain(r => r.Volatility > 0, "bars 5–15 form complete windows before the bad bar");
        result.Skip(15).Take(5).Should().OnlyContain(r => r.Volatility == null, "every window that contains bar 16 is undefined");
        result.Skip(20).Should().OnlyContain(r => r.Volatility > 0, "the value returns once the bad bar leaves the window");
    }

    [Fact]
    public void TargetDownsideDeviation_MatchesHandComputedShortfalls()
    {
        // Returns: +10%, -10%, -5%; with a 0 target the shortfalls are 0, -0.1, -0.05.
        var result = Closes(100m, 110m, 99m, 94.05m).TargetDownsideDeviation(3);
        var expected = Math.Sqrt((0d + 0.01d + 0.0025d) / 3d);

        result.Take(3).Should().OnlyContain(r => r.DownsideDeviation == null);
        result[3].DownsideDeviation.Should().BeApproximately(expected, 1e-12);
    }

    [Fact]
    public void InternalBarStrength_HandComputed_AndZeroRangeConvention()
    {
        var start = new DateOnly(2026, 3, 2);
        var series = new PriceSeries("X",
        [
            new PriceBar(start, 10m, 12m, 8m, 11m, 1),
            new PriceBar(start.AddDays(1), 10m, 10m, 10m, 10m, 1)
        ]);

        series.InternalBarStrength().Select(r => r.Ibs).Should().Equal(0.75, 0.5);
    }

    // ── Breadth ─────────────────────────────────────────────────────────────

    [Fact]
    public void Breadth_MissingConstituent_IsNamedAndNotCountedAsUnchanged()
    {
        var d = new DateOnly(2026, 4, 1);
        var a = Closes("A", d, 10m, 11m, 12m, 13m);
        var b = Closes("B", d, 20m, 19m, 18m, 17m);
        var c = new PriceSeries("C", [.. Closes("C", d, 5m, 6m, 7m, 8m).Bars.Where((_, i) => i != 2)]);

        var observations = MarketBreadth.Observe([a, b, c]);
        var ratio = MarketBreadth.AdvanceDeclineRatio(observations);

        observations[2].IsComplete.Should().BeFalse();
        observations[2].MissingSymbols.Should().Equal("C");
        ratio[2].Ratio.Should().BeNull();

        // Day 4: C has no bar on day 3, so it is not compared across the gap.
        observations[3].Should().BeEquivalentTo(new { Advancing = 1, Declining = 1, Unchanged = 0, NotCompared = 1 });
        ratio[3].Ratio.Should().Be(1d);
        ratio[1].Ratio.Should().Be(2d);
    }

    [Fact]
    public void Breadth_MembershipWindow_KeepsListingsAndDelistingsOutOfTheMissingSet()
    {
        var d = new DateOnly(2026, 4, 1);
        var incumbent = Closes("OLD", d, 10m, 9m, 8m, 7m);
        var listed = new PriceSeries("NEW", [.. Closes("NEW", d, 0m, 0m, 5m, 6m).Bars.Skip(2)]);
        var delisted = new PriceSeries("GONE", [.. Closes("GONE", d, 3m, 4m).Bars]);

        var withoutMembership = MarketBreadth.Observe([incumbent, listed, delisted]);
        withoutMembership.Skip(1).Should().OnlyContain(o => !o.IsComplete, "without membership every partial date looks incomplete");

        var observations = MarketBreadth.Observe(
        [
            new BreadthConstituent(incumbent),
            new BreadthConstituent(listed, From: d.AddDays(2)),
            new BreadthConstituent(delisted, To: d.AddDays(1))
        ]);

        observations.Skip(1).Should().OnlyContain(o => o.IsComplete);
        observations[1].Should().BeEquivalentTo(new { Advancing = 1, Declining = 1 }, "GONE is still in the universe on its last day");
        observations[2].Should().BeEquivalentTo(new { Advancing = 0, Declining = 1, NotCompared = 1 }, "NEW has no previous bar on its first day");
        observations[3].Should().BeEquivalentTo(new { Advancing = 1, Declining = 1 });
    }

    [Fact]
    public void McClellan_MatchesIndependentEmaCalculation_AndSkipsIncompleteDates()
    {
        // Three constituents; A/D difference sequence driven by hand-chosen closes.
        var d = new DateOnly(2026, 5, 4);
        var a = Closes("A", d, 10m, 11m, 12m, 11m, 12m, 13m, 12m);
        var b = Closes("B", d, 10m, 11m, 10m, 9m, 10m, 11m, 10m);
        var c = Closes("C", d, 10m, 9m, 10m, 9m, 8m, 9m, 10m);
        // Differences for days 2..7: (+1+1-1)=1, (+1-1+1)=1, (-1-1-1)=-3, (+1+1-1)=1, (+1+1+1)=3, (-1-1+1)=-1
        decimal[] differences = [1m, 1m, -3m, 1m, 3m, -1m];

        var observations = MarketBreadth.Observe([a, b, c]);
        MarketBreadth.AdvanceDeclineDifference(observations).Skip(1).Select(r => (decimal)r.Difference!.Value).Should().Equal(differences);

        var oscillator = MarketBreadth.McClellanOscillator(observations, fastPeriod: 2, slowPeriod: 3);
        var summation = MarketBreadth.McClellanSummationIndex(observations, 2, 3, startingLevel: 100m);

        var fast = IndependentEma(differences, 2);
        var slow = IndependentEma(differences, 3);
        var expected = differences.Select((_, i) => fast[i] is { } f && slow[i] is { } s ? f - s : (decimal?)null).ToList();

        oscillator[0].Oscillator.Should().BeNull();
        oscillator.Skip(1).Select(r => r.Oscillator is { } v ? (decimal?)Math.Round((decimal)v, 10) : null)
            .Should().Equal(expected.Select(v => v is { } x ? (decimal?)Math.Round(x, 10) : null));

        var running = 100m;
        for (var i = 0; i < expected.Count; i++)
        {
            if (expected[i] is { } mo)
            {
                running += mo;
                summation[i + 1].Summation.Should().BeApproximately((double)running, 1e-9);
            }
            else
            {
                summation[i + 1].Summation.Should().BeNull();
            }
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>EMA seeded with the simple average of the first <paramref name="period"/> values, k = 2/(n+1).</summary>
    private static List<decimal?> IndependentEma(IReadOnlyList<decimal> values, int period)
    {
        var k = 2m / (period + 1);
        var result = new List<decimal?>();
        decimal? ema = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (i + 1 < period)
            {
                result.Add(null);
                continue;
            }

            ema = i + 1 == period ? values.Take(period).Average() : values[i] * k + ema!.Value * (1 - k);
            result.Add(ema);
        }

        return result;
    }

    private static PriceSeries Walk(string symbol, int count, int seed)
    {
        var random = new Random(seed);
        var date = new DateOnly(2025, 1, 2);
        var close = 100m;
        var bars = new List<PriceBar>(count);
        for (var i = 0; i < count; i++)
        {
            var open = close;
            close = Math.Round(close * (1m + (decimal)((random.NextDouble() - 0.5) * 0.04)), 2);
            var high = Math.Max(open, close) + Math.Round((decimal)random.NextDouble(), 2) + 0.01m;
            var low = Math.Min(open, close) - Math.Round((decimal)random.NextDouble(), 2) - 0.01m;
            bars.Add(new PriceBar(date, open, high, low, close, 1_000_000 + random.Next(500_000)));
            date = date.AddDays(1);
        }

        return new PriceSeries(symbol, bars);
    }

    private static PriceSeries Closes(params decimal[] closes) => Closes("X", new DateOnly(2026, 1, 2), closes);

    private static PriceSeries Closes(string symbol, DateOnly start, params decimal[] closes) =>
        new(symbol, [.. closes.Select((c, i) => new PriceBar(start.AddDays(i), c, c, c, c, 100))]);
}
