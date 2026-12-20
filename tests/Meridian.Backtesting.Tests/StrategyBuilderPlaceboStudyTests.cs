using System.Globalization;
using System.Text;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// The placebo study compares a run's entry dates with random ones. Expected figures are worked
/// by hand or in closed form in each test; none is taken from the code under test.
/// </summary>
public sealed class StrategyBuilderPlaceboStudyTests : IDisposable
{
    private const string Symbol = "PLCB";

    /// <summary>Offsets from 100 over one six-session cycle; the second session is the low.</summary>
    private static readonly decimal[] Cycle = [0m, -4m, -2m, 1m, 4m, 2m];

    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-builder-placebo-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 1, 4), 144);

    public StrategyBuilderPlaceboStudyTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    // ------------------------------------------------------------------ //
    //  Arithmetic                                                          //
    // ------------------------------------------------------------------ //

    [Fact]
    public void TradeReturn_IsTheWeightedSignedCloseToCloseChange()
    {
        var closes = new Dictionary<string, double[]>
        {
            ["A"] = [100d, 110d, 99d, 108.9d],
            ["B"] = [50d, 55d, 44d, 44d]
        };

        // Long A from 100 to 110: +10%.
        PlaceboStatistics.TradeReturn(closes, new PlaceboTrade(0, 1, [new("A", 1d, 1)]), 0)
            .Should().BeApproximately(0.10, 1e-15);

        // Sessions 1 to 2: A falls 110 -> 99 (-10%), B falls 55 -> 44 (-20%). Long 60% A and
        // short 40% B: 0.6 x -0.10 + 0.4 x -1 x -0.20 = -0.06 + 0.08 = +0.02.
        var pair = new PlaceboTrade(1, 1, [new("A", 0.6, 1), new("B", 0.4, -1)]);
        PlaceboStatistics.TradeReturn(closes, pair, 1).Should().BeApproximately(0.02, 1e-15);

        // The same pair moved to sessions 0 to 2: A -1%, B -12%: -0.006 + 0.048 = +0.042.
        PlaceboStatistics.TradeReturn(closes, pair with { Holding = 2 }, 0).Should().BeApproximately(0.042, 1e-15);
    }

    [Fact]
    public void TradeReturn_OfASoldLegIsPositiveWhenThePriceFalls()
    {
        var closes = new Dictionary<string, double[]> { ["A"] = [100d, 90d] };

        PlaceboStatistics.TradeReturn(closes, new PlaceboTrade(0, 1, [new("A", 1d, -1)]), 0)
            .Should().BeApproximately(0.10, 1e-15, "selling at 100 what is worth 90 a session later gains 10%");
        PlaceboStatistics.TradeReturn(closes, new PlaceboTrade(0, 1, [new("A", 1d, 1)]), 0)
            .Should().BeApproximately(-0.10, 1e-15);
    }

    [Fact]
    public void NearestRank_TakesTheValueAtTheCeilingOfTheRank_WithoutInterpolating()
    {
        double[] ten = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

        // 5% of 10 is 0.5, which rounds up to the 1st value; 50% is the 5th; 95% is 9.5, the 10th.
        PlaceboStatistics.NearestRank(ten, 5).Should().Be(1);
        PlaceboStatistics.NearestRank(ten, 50).Should().Be(5);
        PlaceboStatistics.NearestRank(ten, 95).Should().Be(10);

        // 20 values: 5% is exactly the 1st, 95% exactly the 19th.
        double[] twenty = [.. Enumerable.Range(1, 20).Select(value => (double)value)];
        PlaceboStatistics.NearestRank(twenty, 5).Should().Be(1);
        PlaceboStatistics.NearestRank(twenty, 95).Should().Be(19);
    }

    [Fact]
    public void Run_OnASeriesThatCompoundsSteadily_FindsNoTiming_AndReadsATieAsInconclusive()
    {
        // close(t) = 100 x 1.01^t, so every window of h sessions returns 1.01^h - 1 wherever it
        // starts: moving a trade changes nothing and the random draws all equal the actual.
        var closes = new Dictionary<string, double[]>
        {
            ["A"] = [.. Enumerable.Range(0, 60).Select(t => 100d * Math.Pow(1.01, t))]
        };
        int[] holdings = [1, 2, 3, 5, 8, 13, 1, 2, 3, 5, 8, 13];
        PlaceboTrade[] trades = [.. holdings.Select((holding, index) => new PlaceboTrade(index * 3, holding, [new("A", 1d, 1)]))];
        var expected = holdings.Average(holding => Math.Pow(1.01, holding) - 1d);

        var result = PlaceboStatistics.Run(closes, trades, draws: 500, seed: 7).Result!;

        result.TradesCompared.Should().Be(12);
        result.Sessions.Should().Be(60);
        result.Draws.Should().Be(500);
        result.Seed.Should().Be(7);
        result.ActualMeanReturn.Should().BeApproximately(expected, 1e-12);
        result.PlaceboMeanReturn.Should().BeApproximately(expected, 1e-12);
        result.PlaceboMedian.Should().BeApproximately(expected, 1e-12);
        result.PlaceboP05.Should().BeApproximately(expected, 1e-12);
        result.PlaceboP95.Should().BeApproximately(expected, 1e-12);
        result.PlaceboStandardDeviation.Should().BeApproximately(0d, 1e-12);
        result.TimingContribution.Should().BeApproximately(0d, 1e-12);
        result.DrawsAtOrAboveActual.Should().Be(500, "draws equal to the actual within rounding count as ties");
        result.DrawsAtOrBelowActual.Should().Be(500);
        result.PValue.Should().Be(1d);
        result.LowerTailPValue.Should().Be(1d);
        result.Reading.Should().Be(StrategyBuilderPlaceboReading.Inconclusive, "a tie with every draw is not worse than random timing");
        result.Histogram.Should().ContainSingle().Which.Count.Should().Be(500);
        result.ActualPosition.Should().Be(StrategyBuilderPlaceboActualPosition.WithinRange);
        result.ActualBin.Should().Be(0);
    }

    [Fact]
    public void Run_WhenEveryTradeHoldsTheUpDay_BeatsRandomTiming()
    {
        // 100, 105, 100, 105, ... over 40 sessions: an even start gains 5%, an odd start loses
        // 100/105 - 1 = -4.76%. Ten trades all hold an up day, so the actual mean is 5%.
        var (closes, up, down) = Sawtooth(40);
        PlaceboTrade[] trades = [.. Enumerable.Range(0, 10).Select(index => new PlaceboTrade(index * 2, 1, [new("A", 1d, 1)]))];

        var result = PlaceboStatistics.Run(closes, trades, draws: 1_000, seed: 11).Result!;

        result.ActualMeanReturn.Should().BeApproximately(0.05, 1e-15);
        // A one-session trade may start on sessions 0 to 38: 20 even (up) and 19 odd (down).
        var expectedPlacebo = (20d * up + 19d * down) / 39d;
        // One draw's mean of ten trades has a standard deviation near 0.0154, so the mean of
        // 1,000 draws is within 0.003 (six standard errors) of its expectation.
        result.PlaceboMeanReturn.Should().BeApproximately(expectedPlacebo, 0.003);
        result.TimingContribution.Should().Be(result.ActualMeanReturn - result.PlaceboMeanReturn);
        result.TimingContribution.Should().BeGreaterThan(0.04);
        // A draw matches the actual only when all ten trades land on up days: (20/39)^10 is
        // about 0.0013, so about one draw in 1,000 and nowhere near the 49 that p <= 0.05 allows.
        result.DrawsAtOrAboveActual.Should().BeLessThan(20);
        result.PValue.Should().Be((result.DrawsAtOrAboveActual + 1d) / 1_001d);
        result.PValue.Should().BeLessThan(0.05);
        result.LowerTailPValue.Should().Be((result.DrawsAtOrBelowActual + 1d) / 1_001d);
        result.Reading.Should().Be(StrategyBuilderPlaceboReading.BeatsRandomTiming);
        result.Reason.Should().Contain("5.00%").And.Contain("10 trades").And.Contain("1000");
        result.PlaceboP05.Should().BeLessThanOrEqualTo(result.PlaceboMedian);
        result.PlaceboMedian.Should().BeLessThanOrEqualTo(result.PlaceboP95);
        result.PlaceboP05.Should().BeGreaterThanOrEqualTo(down - 1e-12);
        result.PlaceboP95.Should().BeLessThanOrEqualTo(up + 1e-12);
        result.PlaceboStandardDeviation.Should().BeInRange(0.012, 0.019);
    }

    [Fact]
    public void Run_WhenEveryTradeHoldsTheDownDay_IsWorseThanRandomTiming()
    {
        var (closes, _, down) = Sawtooth(40);
        PlaceboTrade[] trades = [.. Enumerable.Range(0, 10).Select(index => new PlaceboTrade(index * 2 + 1, 1, [new("A", 1d, 1)]))];

        var result = PlaceboStatistics.Run(closes, trades, draws: 1_000, seed: 11).Result!;

        result.ActualMeanReturn.Should().BeApproximately(down, 1e-15);
        result.ActualMeanReturn.Should().BeApproximately(100d / 105d - 1d, 1e-15);
        // All ten on down days: (19/39)^10 is about 0.0008.
        result.DrawsAtOrBelowActual.Should().BeLessThan(20);
        result.DrawsAtOrAboveActual.Should().Be(1_000);
        result.PValue.Should().Be(1d);
        result.LowerTailPValue.Should().BeLessThan(0.05);
        result.TimingContribution.Should().BeLessThan(-0.04);
        result.Reading.Should().Be(StrategyBuilderPlaceboReading.WorseThanRandomTiming);
    }

    [Fact]
    public void Run_ShortingTheDownDay_BeatsRandomTiming()
    {
        var (closes, _, down) = Sawtooth(40);
        PlaceboTrade[] trades = [.. Enumerable.Range(0, 10).Select(index => new PlaceboTrade(index * 2 + 1, 1, [new("A", 1d, -1)]))];

        var result = PlaceboStatistics.Run(closes, trades, draws: 1_000, seed: 11).Result!;

        result.ActualMeanReturn.Should().BeApproximately(-down, 1e-15, "a sold leg gains what the price loses");
        result.Reading.Should().Be(StrategyBuilderPlaceboReading.BeatsRandomTiming);
    }

    [Fact]
    public void Run_IsRepeatableForASeed_AndOnlyTheDrawsChangeWithIt()
    {
        var (closes, _, _) = Sawtooth(40);
        PlaceboTrade[] trades = [.. Enumerable.Range(0, 10).Select(index => new PlaceboTrade(index * 2, 1, [new("A", 1d, 1)]))];

        var first = PlaceboStatistics.Run(closes, trades, 1_000, seed: 3).Result!;
        var again = PlaceboStatistics.Run(closes, trades, 1_000, seed: 3).Result!;
        var other = PlaceboStatistics.Run(closes, trades, 1_000, seed: 4).Result!;

        again.Should().BeEquivalentTo(first, options => options.WithStrictOrdering());
        other.ActualMeanReturn.Should().Be(first.ActualMeanReturn);
        other.Seed.Should().Be(4);
        other.PlaceboMeanReturn.Should().NotBe(first.PlaceboMeanReturn);
        other.Histogram.Select(bin => bin.Count).Should().NotEqual(first.Histogram.Select(bin => bin.Count));
    }

    [Fact]
    public void Run_BinsEveryDrawOnce_InContiguousBins_AndSaysWhenTheActualLiesOutside()
    {
        // Thirty trades all on up days: a draw matches only with probability (20/39)^30, about
        // 2 in a billion, so the actual 5% lies above every draw and p is at its floor.
        var (closes, _, _) = Sawtooth(40);
        PlaceboTrade[] trades = [.. Enumerable.Range(0, 30).Select(index => new PlaceboTrade(index % 19 * 2, 1, [new("A", 1d, 1)]))];

        var result = PlaceboStatistics.Run(closes, trades, draws: 1_000, seed: 5).Result!;

        result.Histogram.Should().HaveCount(PlaceboStatistics.HistogramBins);
        result.Histogram.Sum(bin => bin.Count).Should().Be(1_000);
        for (var index = 1; index < result.Histogram.Count; index++)
            result.Histogram[index].Lower.Should().Be(result.Histogram[index - 1].Upper, "bins share their edges exactly");
        result.Histogram.Should().OnlyContain(bin => bin.Upper > bin.Lower);
        result.Histogram[0].Lower.Should().BeLessThanOrEqualTo(result.PlaceboP05);
        result.Histogram[^1].Upper.Should().BeGreaterThanOrEqualTo(result.PlaceboP95);
        result.Histogram[^1].Upper.Should().BeLessThan(0.05);
        result.ActualMeanReturn.Should().BeApproximately(0.05, 1e-15);
        result.DrawsAtOrAboveActual.Should().Be(0);
        result.PValue.Should().Be(1d / 1_001d, "the add-one correction keeps p above zero");
        result.ActualPosition.Should().Be(StrategyBuilderPlaceboActualPosition.AboveRange);
        result.ActualBin.Should().BeNull();
    }

    [Fact]
    public void Run_PlacesAnActualInsideTheRangeInItsBin()
    {
        // Five trades on up days and five on down days: the actual mean is the midpoint of the
        // two returns, which random draws straddle.
        var (closes, up, down) = Sawtooth(40);
        PlaceboTrade[] trades = [.. Enumerable.Range(0, 10).Select(index => new PlaceboTrade(index, 1, [new("A", 1d, 1)]))];

        var result = PlaceboStatistics.Run(closes, trades, draws: 1_000, seed: 5).Result!;

        result.ActualMeanReturn.Should().BeApproximately((up + down) / 2d, 1e-15);
        result.Reading.Should().Be(StrategyBuilderPlaceboReading.Inconclusive);
        result.ActualPosition.Should().Be(StrategyBuilderPlaceboActualPosition.WithinRange);
        var bin = result.Histogram[result.ActualBin!.Value];
        bin.Lower.Should().BeLessThanOrEqualTo(result.ActualMeanReturn);
        bin.Upper.Should().BeGreaterThanOrEqualTo(result.ActualMeanReturn);
    }

    [Fact]
    public void Run_RefusesWhatItCannotCompare_WithoutFigures()
    {
        var (closes, _, _) = Sawtooth(40);
        PlaceboTrade[] ten = [.. Enumerable.Range(0, 10).Select(index => new PlaceboTrade(index * 2, 1, [new("A", 1d, 1)]))];

        var fewTrades = PlaceboStatistics.Run(closes, ten[..9]);
        fewTrades.Result.Should().BeNull();
        fewTrades.Error.Should().Contain("at least 10 closed trades");

        foreach (var draws in new[] { 99, 5_001, 0, -1 })
        {
            var refused = PlaceboStatistics.Run(closes, ten, draws);
            refused.Result.Should().BeNull();
            refused.Error.Should().Be("Draws must be between 100 and 5000.");
        }

        PlaceboStatistics.Run(closes, ten, 100).Result.Should().NotBeNull();
        PlaceboStatistics.Run(closes, ten, 5_000).Result.Should().NotBeNull();

        var fewSessions = PlaceboStatistics.Run(Sawtooth(29).Closes, ten);
        fewSessions.Result.Should().BeNull();
        fewSessions.Error.Should().Contain("at least 30 sessions").And.Contain("29");

        var zeroPrice = new Dictionary<string, double[]> { ["A"] = [.. closes["A"]] };
        zeroPrice["A"][7] = 0d;
        var unpriced = PlaceboStatistics.Run(zeroPrice, ten);
        unpriced.Result.Should().BeNull();
        unpriced.Error.Should().Contain("positive");

        var outside = PlaceboStatistics.Run(closes, [.. ten[..9], new PlaceboTrade(39, 1, [new("A", 1d, 1)])]);
        outside.Result.Should().BeNull();
        outside.Error.Should().Contain("inside the sessions");
    }

    // ------------------------------------------------------------------ //
    //  Through the engine                                                  //
    // ------------------------------------------------------------------ //

    [Fact]
    public async Task Placebo_ComparesTheRunsClosedTrades_PricedFromTheImportedCloses()
    {
        await ImportAsync();
        var request = Request(BuyTheLow(entryBelow: 96.5));
        var run = await Service().RunAsync(request);
        var closed = run.Trades!.Where(trade => trade.Status == ComposedTradeStatus.Closed).ToArray();

        var response = await Research().PlaceboAsync(new StrategyBuilderPlaceboRequest(request, Draws: 400, Seed: 99));

        response.Error.Should().BeNull();
        response.Validation.IsRunnable.Should().BeTrue();
        var result = response.Result!;

        // The rule decides to buy on each cycle's low, the second of its six sessions, and to
        // sell two sessions later. It fills on the session after each decision, so every trade
        // is held from the close of session 6k + 2 to the close of session 6k + 4.
        closed.Length.Should().BeGreaterThanOrEqualTo(20);
        closed.Should().OnlyContain(trade => _sessions.IndexOf(trade.EntryDate) % 6 == 1);
        closed.Should().OnlyContain(trade => _sessions.IndexOf(trade.ExitDate!.Value) == _sessions.IndexOf(trade.EntryDate) + 2);
        result.ExcludedTrades.Should().Be(0);
        result.TradesCompared.Should().Be(closed.Length - result.ExcludedTrades);
        result.Sessions.Should().Be(_sessions.Count);
        result.Draws.Should().Be(400);
        result.Seed.Should().Be(99);

        // Recomputed from the fixture's own price function: one bought leg, so each trade's
        // return is close(session after the exit decision) / close(session after the entry
        // decision) - 1.
        var expected = closed.Average(trade =>
            (double)Close(_sessions.IndexOf(trade.ExitDate!.Value) + 1) / (double)Close(_sessions.IndexOf(trade.EntryDate) + 1) - 1d);
        result.ActualMeanReturn.Should().BeApproximately(expected, 1e-12);
        // The same in closed form: the first held closes are 98, 97.8 and 97.6 in turn and the
        // last 104, 104.4 and 104.8, about 6.1%, 6.7% and 7.4%. Priced from the decision-day
        // lows instead (96 to 101, at most 101.2/95.2 - 1 = 6.3%) the mean would be lower than
        // the last bound below, so that bound fails if the uncapturable session is counted.
        result.ActualMeanReturn.Should().BeInRange(104d / 98d - 1d, 104.8 / 97.6 - 1d);
        result.ActualMeanReturn.Should().BeGreaterThan(101.2 / 95.2 - 1d, "the decision-day window never returns this much");

        result.RealizedNetMeanReturn.Should().BeApproximately(closed.Average(trade => trade.Return!.Value), 1e-12);
        result.RealizedNetMeanReturn.Should().NotBe(result.ActualMeanReturn, "the run is priced at its fills and after costs");
        result.TimingContribution.Should().Be(result.ActualMeanReturn - result.PlaceboMeanReturn);
        result.PValue.Should().Be((result.DrawsAtOrAboveActual + 1d) / 401d);
        result.Histogram.Sum(bin => bin.Count).Should().Be(400);
        result.Reading.Should().Be(StrategyBuilderPlaceboReading.BeatsRandomTiming, "each trade gains over 6% in two sessions, while a two-session window chosen at random gains nothing on average");
        response.Method.Should().Contain(line => line.Contains("no authority to trade"));
        response.Method.Should().Contain(line => line.Contains("not a forecast") && line.Contains("selection evidence"));
        response.Warnings.Should().Contain(warning => warning.Contains("before costs"));

        var again = await Research().PlaceboAsync(new StrategyBuilderPlaceboRequest(request, Draws: 400, Seed: 99));
        again.Result.Should().BeEquivalentTo(result, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task Placebo_WithTooFewClosedTrades_ExplainsWhatIsMissing_AndReportsNoFigures()
    {
        await ImportAsync();
        // Only every third cycle's low (95.2) is under 95.3.
        var request = Request(BuyTheLow(entryBelow: 95.3));
        var run = await Service().RunAsync(request);
        var closed = run.Trades!.Count(trade => trade.Status == ComposedTradeStatus.Closed);
        closed.Should().BeInRange(1, 9);

        var response = await Research().PlaceboAsync(new StrategyBuilderPlaceboRequest(request));

        response.Result.Should().BeNull("a comparison that could not be made has no figures, not zeros");
        response.Error.Should().Be($"A placebo comparison needs at least 10 closed trades; this run closed {closed}.");
        response.Validation.IsRunnable.Should().BeTrue();
    }

    [Fact]
    public async Task Placebo_RefusesAMissingBacktestAndDrawsOutOfRange_BeforeRunningAnything()
    {
        var research = Research();

        var missing = await research.PlaceboAsync(new StrategyBuilderPlaceboRequest(null));
        missing.Validation.IsRunnable.Should().BeFalse();
        missing.Result.Should().BeNull();
        missing.Error.Should().Contain("strategy definition is required");

        // No bars are imported: a request that ran would fail for that reason instead.
        foreach (var draws in new[] { 99, 5_001 })
        {
            var refused = await research.PlaceboAsync(new StrategyBuilderPlaceboRequest(Request(BuyTheLow(96.5)), Draws: draws));
            refused.Validation.IsRunnable.Should().BeFalse();
            refused.Result.Should().BeNull();
            refused.Error.Should().Be("Draws must be between 100 and 5000.");
        }
    }

    [Fact]
    public async Task Placebo_ReturnsTheRunsFailure_WhenTheDefinitionCannotRun()
    {
        await ImportAsync();
        var broken = BuyTheLow(96.5) with { Series = [new() { Name = "s", Expression = "X.close + nope" }] };

        var response = await Research().PlaceboAsync(new StrategyBuilderPlaceboRequest(Request(broken)));

        response.Result.Should().BeNull();
        response.Validation.IsRunnable.Should().BeFalse();
        response.Error.Should().Contain("nope");
    }

    /// <summary>100, 105, 100, 105, ... with the return of an up session and of a down one.</summary>
    private static (Dictionary<string, double[]> Closes, double Up, double Down) Sawtooth(int sessions) =>
        (new Dictionary<string, double[]> { ["A"] = [.. Enumerable.Range(0, sessions).Select(t => t % 2 == 0 ? 100d : 105d)] },
            105d / 100d - 1d, 100d / 105d - 1d);

    /// <summary>
    /// The fixture's close on session <paramref name="i"/>: a six-session cycle around 100 whose
    /// swings are 1.0, 1.1 and 1.2 times <see cref="Cycle"/> in turn.
    /// </summary>
    private static decimal Close(int i) => 100m + (1m + 0.1m * (i / 6 % 3)) * Cycle[i % 6];

    private static StrategyDefinition BuyTheLow(double entryBelow) => new()
    {
        Name = "Buy the low",
        Instruments = [new() { Alias = "X", Symbol = Symbol }],
        Parameters = new Dictionary<string, double> { ["entry_below"] = entryBelow },
        Rules =
        [
            new()
            {
                Name = "low",
                Entry = "X.close < entry_below",
                Notional = "5000",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "held", When = "holding_days >= 2" }]
            }
        ]
    };

    private StrategyBuilderBacktestRequest Request(StrategyDefinition definition) =>
        new(definition, _sessions[0], _sessions[^1]);

    private StrategyBuilderBacktestService Service() =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())), _dataRoot);

    private StrategyBuilderResearchService Research() => new(Service());

    private async Task ImportAsync()
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = Close(i);
            csv.Append(CultureInfo.InvariantCulture,
                $"{_sessions[i]:yyyy-MM-dd},{price},{price + 0.05m},{price - 0.05m},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, $"{Symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, Symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count)
    {
        var days = new List<DateOnly>(count);
        for (var date = start; days.Count < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days.Add(date);
        }

        return days;
    }
}
