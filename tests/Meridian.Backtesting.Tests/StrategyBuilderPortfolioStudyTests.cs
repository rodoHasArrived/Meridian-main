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
/// The period study splits one run's result by calendar period, and the combination study adds
/// several runs into one portfolio. Expected figures in the arithmetic tests are worked by hand in
/// the comments; the service tests check the studies against the same runs made one at a time.
/// </summary>
public sealed class StrategyBuilderPortfolioStudyTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-builder-portfolio-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2020, 11, 2), 90);

    public StrategyBuilderPortfolioStudyTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public void SplitByPeriod_AttributesEachYearItsOwnChangeBaselineAndTrades()
    {
        // 1,000 grows to 1,100 by the end of 2020 while the rules-off baseline reaches 1,050, so
        // 2020 made 100, of which the rules added 50. In 2021 the run goes 1,100 -> 1,200 (100)
        // and the baseline 1,050 -> 1,070 (20), so the rules added 80. The 2021 low of 1,050 is
        // 50 below that year's opening 1,100: a drawdown of 50 / 1,100.
        StrategyBuilderEquityPoint[] equity =
        [
            new(new DateOnly(2020, 12, 30), 1_010m, 1_000m),
            new(new DateOnly(2020, 12, 31), 1_100m, 1_050m),
            new(new DateOnly(2021, 1, 4), 1_050m, 1_060m),
            new(new DateOnly(2021, 1, 5), 1_200m, 1_070m)
        ];
        ComposedTrade[] trades =
        [
            Trade(new DateOnly(2020, 12, 31), 30m),
            Trade(new DateOnly(2021, 1, 5), -10m),
            Trade(null, 999m, ComposedTradeStatus.Open)
        ];

        var periods = PortfolioStudyStatistics.SplitByPeriod(
            equity, trades, 1_000m, new DateOnly(2020, 12, 30), new DateOnly(2021, 1, 5), StrategyBuilderPeriodLength.Year);

        periods.Select(period => period.Label).Should().Equal("2020", "2021");
        periods[0].Should().BeEquivalentTo(new
        {
            StartEquity = 1_000m,
            EndEquity = 1_100m,
            NetPnl = 100m,
            BaselineNetPnl = 50m,
            RuleContribution = 50m,
            ClosedTrades = 1,
            Wins = 1,
            ClosedTradePnl = 30m,
            IsPartial = true,
            MaxDrawdownPercent = 0d
        });
        periods[0].Return.Should().BeApproximately(0.10, 1e-12);
        periods[1].Should().BeEquivalentTo(new
        {
            StartEquity = 1_100m,
            EndEquity = 1_200m,
            NetPnl = 100m,
            BaselineNetPnl = 20m,
            RuleContribution = 80m,
            ClosedTrades = 1,
            Wins = 0,
            ClosedTradePnl = -10m,
            IsPartial = true
        });
        periods[1].MaxDrawdownPercent.Should().BeApproximately(50d / 1_100d, 1e-12);

        var concentration = PortfolioStudyStatistics.Concentrate(periods)!;
        concentration.Measure.Should().Be(StrategyBuilderPeriodMeasure.RuleContribution);
        concentration.Total.Should().Be(130m);
        concentration.PositivePeriods.Should().Be(2);
        concentration.BestPeriod.Should().Be(1);
        concentration.WorstPeriod.Should().Be(0);
        concentration.TotalWithoutBest.Should().Be(50m);
        concentration.BestShareOfGains.Should().BeApproximately(80d / 130d, 1e-12);
    }

    [Fact]
    public void SplitByPeriod_NamesQuartersAndMonths_AndTreatsAYearOpeningAfterNewYearAsWhole()
    {
        StrategyBuilderEquityPoint[] equity =
        [
            new(new DateOnly(2021, 1, 4), 100m), new(new DateOnly(2021, 3, 31), 101m),
            new(new DateOnly(2021, 4, 1), 102m), new(new DateOnly(2021, 12, 31), 103m)
        ];
        var from = new DateOnly(2021, 1, 4); // first session of the year
        var to = new DateOnly(2021, 12, 31);

        PortfolioStudyStatistics.SplitByPeriod(equity, [], 100m, from, to, StrategyBuilderPeriodLength.Quarter)
            .Select(period => period.Label).Should().Equal("2021-Q1", "2021-Q2", "2021-Q4");
        PortfolioStudyStatistics.SplitByPeriod(equity, [], 100m, from, to, StrategyBuilderPeriodLength.Month)
            .Select(period => period.Label).Should().Equal("2021-01", "2021-03", "2021-04", "2021-12");
        PortfolioStudyStatistics.SplitByPeriod(equity, [], 100m, from, to, StrategyBuilderPeriodLength.Year)
            .Should().ContainSingle().Which.IsPartial.Should().BeFalse("starting on the first session after New Year misses no trading");
    }

    [Fact]
    public void SplitByPeriod_JudgesAPartialPeriodOnTheDaysTheRunHasValuesFor()
    {
        // The window opens on 1 January but the bars start in November: 2020 is two months.
        var periods = PortfolioStudyStatistics.SplitByPeriod(
            [new(new DateOnly(2020, 11, 2), 100m), new(new DateOnly(2020, 12, 31), 101m), new(new DateOnly(2021, 1, 4), 101m), new(new DateOnly(2021, 12, 31), 102m)],
            [], 100m, new DateOnly(2020, 1, 1), new DateOnly(2021, 12, 31), StrategyBuilderPeriodLength.Year);

        periods.Select(period => period.IsPartial).Should().Equal(true, false);
    }

    [Fact]
    public void SplitByPeriod_AllowsAMonthFourDaysAtEitherEnd_NotAWeek()
    {
        static bool Partial(int firstDay) => PortfolioStudyStatistics.SplitByPeriod(
            [new(new DateOnly(2021, 3, firstDay), 100m), new(new DateOnly(2021, 3, 31), 101m)],
            [], 100m, new DateOnly(2021, 3, 1), new DateOnly(2021, 3, 31), StrategyBuilderPeriodLength.Month).Single().IsPartial;

        Partial(5).Should().BeFalse("a month that opens after a long weekend is still a whole month");
        Partial(8).Should().BeTrue("a week is a quarter of a month");
    }

    [Fact]
    public void Concentrate_WithoutABaseline_RanksOnNetResult_AndTheEarliestPeriodWinsATie()
    {
        // Net results of +40, -70, +40: nothing was gained overall, the first +40 is "best", and
        // it is half of the 80 the gaining periods made.
        var periods = PortfolioStudyStatistics.SplitByPeriod(
        [
            new(new DateOnly(2019, 6, 28), 1_040m), new(new DateOnly(2020, 6, 30), 970m), new(new DateOnly(2021, 6, 30), 1_010m)
        ], [], 1_000m, new DateOnly(2019, 1, 1), new DateOnly(2021, 12, 31), StrategyBuilderPeriodLength.Year);

        var concentration = PortfolioStudyStatistics.Concentrate(periods)!;

        concentration.Measure.Should().Be(StrategyBuilderPeriodMeasure.NetPnl);
        concentration.Total.Should().Be(10m);
        concentration.BestPeriod.Should().Be(0);
        concentration.WorstPeriod.Should().Be(1);
        concentration.TotalWithoutBest.Should().Be(-30m);
        concentration.BestShareOfGains.Should().BeApproximately(0.5, 1e-12);
    }

    [Fact]
    public void Concentrate_ReportsNoShareOfGainsWhenNoPeriodGained()
    {
        var periods = PortfolioStudyStatistics.SplitByPeriod(
            [new(new DateOnly(2020, 6, 30), 990m), new(new DateOnly(2021, 6, 30), 980m)],
            [], 1_000m, new DateOnly(2020, 1, 1), new DateOnly(2021, 12, 31), StrategyBuilderPeriodLength.Year);

        PortfolioStudyStatistics.Concentrate(periods)!.BestShareOfGains.Should().BeNull();
        PortfolioStudyStatistics.Concentrate([]).Should().BeNull();
    }

    [Fact]
    public void Align_CarriesASleevesLastValueAcrossDaysItHasNone_AndItsCapitalBeforeItsFirst()
    {
        var monday = new DateOnly(2024, 3, 4);
        var (dates, values, carried) = PortfolioStudyStatistics.Align(
        [
            (100m, [(monday, 101m), (monday.AddDays(1), 102m), (monday.AddDays(2), 103m)]),
            (500m, [(monday.AddDays(1), 510m)])
        ]);

        dates.Should().Equal(monday, monday.AddDays(1), monday.AddDays(2));
        values[0].Should().Equal(101m, 102m, 103m);
        values[1].Should().Equal(500m, 510m, 510m);
        carried.Should().Equal(0, 2);
    }

    [Fact]
    public void MaxDrawdown_MeasuresTheLargestFallFromARunningHigh()
    {
        // Highs of 100, 110, 120; the fall from 120 to 90 is 30, a quarter of the high.
        var (amount, percent) = PortfolioStudyStatistics.MaxDrawdown(100m, [110m, 99m, 120m, 90m]);

        amount.Should().Be(30m);
        percent.Should().BeApproximately(0.25, 1e-12);
        PortfolioStudyStatistics.MaxDrawdown(100m, [95m]).Should().Be((5m, 0.05), "the starting value counts as the first high");
    }

    [Fact]
    public void Correlation_MatchesHandWorkedValues()
    {
        PortfolioStudyStatistics.Correlation([1d, 2d, 3d], [2d, 4d, 6d]).Should().BeApproximately(1d, 1e-12);
        PortfolioStudyStatistics.Correlation([1d, 2d, 3d], [3d, 2d, 1d]).Should().BeApproximately(-1d, 1e-12);

        // Deviations (-1.5, -0.5, 0.5, 1.5) and (-1.5, 0.5, -0.5, 1.5): cross products sum to 4,
        // each sum of squares is 5, so the correlation is 4 / 5.
        PortfolioStudyStatistics.Correlation([1d, 2d, 3d, 4d], [1d, 3d, 2d, 4d]).Should().BeApproximately(0.8, 1e-12);

        PortfolioStudyStatistics.Correlation([1d, 2d, 3d], [5d, 5d, 5d]).Should().BeNull("a series that does not vary has no correlation");
        PortfolioStudyStatistics.Correlation([1d, 2d], [1d, 2d, 3d]).Should().BeNull();
    }

    [Fact]
    public void RiskShares_GiveIdleCashNoneOfTheRisk_AndSplitIdenticalSleevesEvenly()
    {
        decimal[] moving = [100m, 110m, 99m, 105m];
        decimal[] cash = [100m, 100m, 100m, 100m];

        var withCash = PortfolioStudyStatistics.RiskShares([moving, cash])!;
        withCash[0].Should().BeApproximately(1d, 1e-12);
        withCash[1].Should().BeApproximately(0d, 1e-12);

        var twins = PortfolioStudyStatistics.RiskShares([moving, moving])!;
        twins.Should().AllSatisfy(share => share.Should().BeApproximately(0.5, 1e-12));
    }

    [Fact]
    public void RiskShares_AddToOne_AndAreNegativeForASleeveThatMovesAgainstTheRest()
    {
        // The hedge moves against the larger sleeve by a third as much, so it takes risk away.
        decimal[] main = [300m, 330m, 297m, 318m];
        decimal[] hedge = [100m, 90m, 101m, 94m];

        var shares = PortfolioStudyStatistics.RiskShares([main, hedge])!;

        shares.Sum().Should().BeApproximately(1d, 1e-12);
        shares[1].Should().BeNegative();
        shares[0].Should().BeGreaterThan(1d);
    }

    [Fact]
    public void RiskShares_AreNotReportedWhenTheCombinedValueDoesNotVary()
    {
        PortfolioStudyStatistics.RiskShares([[100m, 100m, 100m], [50m, 50m, 50m]]).Should().BeNull();
        PortfolioStudyStatistics.RiskShares([[100m, 110m], [50m, 50m]]).Should().BeNull("one return has no variance");
    }

    [Fact]
    public void OffsettingTrades_CountSharesOneSleeveBoughtWhileAnotherSold()
    {
        var day = new DateOnly(2024, 3, 4);
        // Sleeve 0 buys 100 at 10.00 and sleeve 1 sells 60 at 10.20: 60 shares crossed. The
        // day's average fill price is (100 * 10.00 + 60 * 10.20) / 160 = 10.075, so 604.50.
        var totals = PortfolioStudyStatistics.OffsettingTrades(
        [
            [new(day, "XYZ", 100, 10.00m, 0m), new(day.AddDays(1), "XYZ", 40, 11m, 0m)],
            [new(day, "xyz", -60, 10.20m, 0m), new(day.AddDays(1), "ABC", -40, 5m, 0m)]
        ]);

        totals.Should().ContainSingle();
        totals["XYZ"].Should().Be((1, 60L, 604.50m));
    }

    [Fact]
    public void OffsettingTrades_IgnoreASleeveTradingAgainstItself()
    {
        var day = new DateOnly(2024, 3, 4);

        PortfolioStudyStatistics.OffsettingTrades(
        [
            [new(day, "XYZ", 50, 10m, 0m), new(day, "XYZ", -50, 10m, 0m)],
            [new(day, "XYZ", 10, 10m, 0m)]
        ]).Should().BeEmpty("sleeve 0 nets to nothing on the day, and sleeve 1 only bought");
    }

    [Fact]
    public void MixedSourceWarnings_NameAnInstrumentWhoseBarsCameFromTwoSources()
    {
        var warnings = StrategyBuilderBacktestService.MixedSourceWarnings(
        [
            new("AAA", "ALPACA", 200), new("AAA", "STOOQ", 52), new("BBB", "ALPACA", 252)
        ]).ToArray();

        warnings.Should().ContainSingle().Which.Should().Contain("AAA").And.Contain("ALPACA: 200").And.Contain("STOOQ: 52");
        StrategyBuilderBacktestService.MixedSourceWarnings(null).Should().BeEmpty();
    }

    [Fact]
    public async Task Backtest_ReportsWhichSourceEachInstrumentsBarsCameFrom()
    {
        await ImportAsync("AAA", i => 100m + i);

        var response = await Service().RunAsync(Request(Hold("AAA")));

        response.Error.Should().BeNull();
        var source = response.DataSources.Should().ContainSingle().Subject;
        source.Symbol.Should().Be("AAA");
        source.Source.Should().NotBeNullOrWhiteSpace();
        source.Bars.Should().Be(_sessions.Count);
        response.Warnings.Should().NotContain(warning => warning.Contains("sources ("));
    }

    [Fact]
    public async Task Periods_AddUpToTheRunsNetResult()
    {
        await ImportAsync("AAA", i => 100m + i); // rises a point a session across the year end
        var request = Request(Hold("AAA"));
        var run = await Service().RunAsync(request);

        var study = await Research().PeriodsAsync(new StrategyBuilderPeriodRequest(request, StrategyBuilderPeriodLength.Year));

        study.Error.Should().BeNull();
        study.Periods!.Select(period => period.Label).Should().Equal("2020", "2021");
        study.Periods![0].StartEquity.Should().Be(request.InitialCash);
        study.Periods[1].StartEquity.Should().Be(study.Periods[0].EndEquity);
        study.Periods!.Sum(period => period.NetPnl).Should().Be(run.Summary!.NetPnl);
        study.Periods!.Should().OnlyContain(period => period.NetPnl > 0m && period.RuleContribution == null);
        study.Concentration!.Measure.Should().Be(StrategyBuilderPeriodMeasure.NetPnl);
        study.Concentration!.Total.Should().Be(run.Summary.NetPnl);
        study.Warnings!.Should().Contain(warning => warning.Contains("no trade rules"));
    }

    [Fact]
    public async Task Periods_WithTradeRules_AddUpToWhatTheRulesAdded_AndPlaceTheTradeInTheMonthItClosed()
    {
        // Flat around 100 with one dip that the mean-reversion rule buys and then exits.
        await ImportAsync("XYZ", i => i switch
        {
            40 => 90m,
            41 => 91m,
            42 => 92m,
            > 42 => 95m + 0.5m * (decimal)Math.Sin(i * 1.3),
            _ => 100m + (decimal)Math.Sin(i * 1.3)
        });
        var request = Request(StrategyDefinitionExamples.MeanReversionDip("XYZ"));
        var run = await Service().RunAsync(request);
        run.TradeStatistics!.ClosedTrades.Should().Be(1, "the fixture is built to open and close one trade");
        var closedOn = run.Trades!.Single().ClosedDate!.Value;

        var study = await Research().PeriodsAsync(new StrategyBuilderPeriodRequest(request, StrategyBuilderPeriodLength.Month));

        study.Error.Should().BeNull();
        study.Concentration!.Measure.Should().Be(StrategyBuilderPeriodMeasure.RuleContribution);
        study.Periods!.Sum(period => period.RuleContribution!.Value).Should().Be(run.Attribution!.RuleContribution);
        study.Concentration!.Total.Should().Be(run.Attribution.RuleContribution);
        var withTrade = study.Periods!.Single(period => period.ClosedTrades == 1);
        withTrade.Label.Should().Be(closedOn.ToString("yyyy-MM", CultureInfo.InvariantCulture));
        withTrade.ClosedTradePnl.Should().Be(run.TradeStatistics.TotalRelativePnl);
    }

    [Fact]
    public async Task Periods_CallAYearPartial_WhenTheWindowOpensLongBeforeTheBars()
    {
        await ImportAsync("AAA", i => 100m + i); // bars start on 2 November 2020
        var request = Request(Hold("AAA")) with { From = new DateOnly(2020, 1, 1) };

        var study = await Research().PeriodsAsync(new StrategyBuilderPeriodRequest(request, StrategyBuilderPeriodLength.Year));

        study.Error.Should().BeNull();
        study.Periods!.Single(period => period.Label == "2020").IsPartial.Should().BeTrue(
            "the portfolio is valued from January, but there is nothing to trade until November");
        study.Warnings.Should().Contain(warning => warning.Contains("2020") && warning.Contains("only part of the calendar year"));
    }

    [Fact]
    public async Task Combination_DoesNotCallAShrinkingSleeveDiversification()
    {
        // The two instruments move as one: every day the slow one's return is a tenth of the fast
        // one's. The fast one trends down, so it becomes a smaller part of the whole. Nothing was
        // diversified, and weighting by starting capital would have reported that something was.
        var fast = new decimal[_sessions.Count];
        var slow = new decimal[_sessions.Count];
        fast[0] = slow[0] = 100m;
        for (var i = 1; i < fast.Length; i++)
        {
            var move = -0.01 + 0.03 * Math.Sin(i * 1.7);
            fast[i] = fast[i - 1] * (decimal)(1d + move);
            slow[i] = slow[i - 1] * (decimal)(1d + move / 10d);
        }

        await ImportAsync("AAA", i => fast[i]);
        await ImportAsync("BBB", i => slow[i]);

        var study = await Research().CombineAsync(new StrategyBuilderCombinationRequest(
            [new("Fast", Request(Hold("AAA"))), new("Slow", Request(Hold("BBB")))]));

        study.Error.Should().BeNull();
        study.Correlations!.Single().Correlation.Should().BeGreaterThan(0.99);
        study.Combined!.DiversificationRatio.Should().BeInRange(0.97, 1.03);
    }

    [Fact]
    public async Task Periods_RefuseARunThatCannotBeMade()
    {
        var study = await Research().PeriodsAsync(new StrategyBuilderPeriodRequest(Request(Hold("MISSING"))));

        study.Periods.Should().BeNull();
        study.Concentration.Should().BeNull();
        study.Error.Should().Contain("MISSING");
        (await Research().PeriodsAsync(new StrategyBuilderPeriodRequest(null))).Error.Should().Contain("definition is required");
    }

    [Fact]
    public async Task Combination_IsTheSumOfTheSleevesRunOnTheirOwn()
    {
        await ImportAsync("AAA", i => 100m + 3m * (decimal)Math.Sin(i * 0.9) + 0.1m * i);
        await ImportAsync("BBB", i => 50m - 1.5m * (decimal)Math.Sin(i * 0.9) + 0.05m * i); // mirrors AAA's swings
        var first = Request(Hold("AAA")) with { InitialCash = 60_000m };
        var second = Request(Hold("BBB")) with { InitialCash = 40_000m };
        var alone = new[] { await Service().RunAsync(first), await Service().RunAsync(second) };

        var study = await Research().CombineAsync(new StrategyBuilderCombinationRequest([new("Growth", first), new(null, second)]));

        study.Error.Should().BeNull();
        study.Sleeves!.Select(sleeve => sleeve.Label).Should().Equal("Growth", "Hold BBB");
        study.Sleeves!.Select(sleeve => sleeve.CapitalShare).Should().Equal(0.6, 0.4);
        var combined = study.Combined!;
        combined.InitialCapital.Should().Be(100_000m);
        combined.FinalEquity.Should().Be(alone.Sum(run => run.Summary!.FinalEquity));
        combined.NetPnl.Should().Be(alone.Sum(run => run.Summary!.NetPnl));
        combined.TotalReturn.Should().Be(combined.NetPnl / 100_000m);

        // Every day's combined value is the two stand-alone values added.
        var expected = alone[0].Equity!.Zip(alone[1].Equity!, (a, b) => (a.Date, Equity: a.Equity + b.Equity)).ToArray();
        study.Equity!.Select(point => (point.Date, point.Equity)).Should().Equal(expected);
        study.Equity!.Should().OnlyContain(point => point.Sleeves.Sum() == point.Equity);

        study.Sleeves!.Sum(sleeve => sleeve.PnlShare!.Value).Should().BeApproximately(1d, 1e-9);
        study.Sleeves!.Sum(sleeve => sleeve.RiskShare!.Value).Should().BeApproximately(1d, 1e-9);
        study.Sleeves!.Should().OnlyContain(sleeve => sleeve.CarriedDays == 0 && sleeve.Error == null);

        // The two instruments swing in opposite directions, so together they vary less than
        // their capital-weighted average and their worst stretches do not coincide.
        var correlation = study.Correlations!.Should().ContainSingle().Subject;
        (correlation.First, correlation.Second).Should().Be((0, 1));
        correlation.Correlation.Should().BeLessThan(-0.5);
        combined.DiversificationRatio.Should().BeGreaterThan(1.5);
        combined.AnnualizedVolatility.Should().BeLessThan(combined.WeightedSleeveVolatility!.Value);
        combined.MaxDrawdownAmount.Should().BeLessThan(combined.SumOfSleeveDrawdowns);
        combined.DrawdownOverlap.Should().BeLessThan(1d);

        study.SharedInstruments!.Should().BeEmpty();
        study.Method!.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Combination_MeasuresVolatilityOnTheSummedWeekdayReturns()
    {
        await ImportAsync("AAA", i => 100m + 3m * (decimal)Math.Sin(i * 0.9) + 0.1m * i);
        await ImportAsync("BBB", i => 50m - 1.5m * (decimal)Math.Sin(i * 0.9) + 0.05m * i);
        var first = Request(Hold("AAA")) with { InitialCash = 60_000m };
        var second = Request(Hold("BBB")) with { InitialCash = 40_000m };
        var alone = new[] { await Service().RunAsync(first), await Service().RunAsync(second) };

        var study = await Research().CombineAsync(new StrategyBuilderCombinationRequest([new("A", first), new("B", second)]));

        // Worked here from the two stand-alone runs: add them, drop weekends, take returns, and
        // scale the sample deviation by the square root of 261 weekday periods.
        static double Annualized(IEnumerable<(DateOnly Date, decimal Value)> series)
        {
            var closes = series.Where(point => point.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                .Select(point => (double)point.Value).ToArray();
            var returns = closes.Skip(1).Select((close, i) => close / closes[i] - 1d).ToArray();
            var mean = returns.Average();
            return Math.Sqrt(returns.Sum(value => (value - mean) * (value - mean)) / (returns.Length - 1)) * Math.Sqrt(261d);
        }

        var summed = alone[0].Equity!.Zip(alone[1].Equity!, (a, b) => (a.Date, a.Equity + b.Equity));
        var sleeveVolatility = alone.Select(run => Annualized(run.Equity!.Select(point => (point.Date, point.Equity)))).ToArray();
        study.Combined!.AnnualizedVolatility.Should().BeApproximately(Annualized(summed), 1e-12);
        study.Sleeves!.Select(sleeve => sleeve.AnnualizedVolatility!.Value).Should().Equal(
            sleeveVolatility, (actual, expected) => Math.Abs(actual - expected) < 1e-12);
        // Each sleeve's volatility is weighted by its average share of the combined value on the
        // weekdays the returns start from (every weekday but the last).
        var weekdayPoints = alone[0].Equity!.Zip(alone[1].Equity!, (a, b) => (a.Date, A: (double)a.Equity, B: (double)b.Equity))
            .Where(point => point.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToArray();
        var shareOfFirst = weekdayPoints.Take(weekdayPoints.Length - 1).Average(point => point.A / (point.A + point.B));
        var weighted = shareOfFirst * sleeveVolatility[0] + (1d - shareOfFirst) * sleeveVolatility[1];
        study.Combined.WeightedSleeveVolatility.Should().BeApproximately(weighted, 1e-9);
        study.Combined.DiversificationRatio.Should().BeApproximately(weighted / Annualized(summed), 1e-9);
    }

    [Fact]
    public async Task Combination_ReportsNoSharesOfTheResult_WhenASleeveLost()
    {
        await ImportAsync("AAA", i => 100m + i);          // gains
        await ImportAsync("BBB", i => 100m - 0.2m * i);   // loses less than AAA gains
        var study = await Research().CombineAsync(new StrategyBuilderCombinationRequest(
            [new("Up", Request(Hold("AAA"))), new("Down", Request(Hold("BBB")))]));

        study.Combined!.NetPnl.Should().BePositive();
        study.Sleeves!.Single(sleeve => sleeve.Label == "Down").Summary!.NetPnl.Should().BeNegative();
        study.Sleeves.Should().OnlyContain(sleeve => sleeve.PnlShare == null, "a gain and a loss partly cancel, so neither is a share of the total");
        study.Warnings.Should().Contain(warning => warning.Contains("shares of the net result are not reported"));
        study.Sleeves.Sum(sleeve => sleeve.RiskShare!.Value).Should().BeApproximately(1d, 1e-9, "risk shares do not depend on the sign of the result");
    }

    [Fact]
    public async Task Studies_RepeatWhatEachRunSaidAboutItsInputs()
    {
        await ImportAsync("AAA", i => 100m + i);
        var request = Request(Hold("AAA"));
        var run = await Service().RunAsync(request);
        run.Warnings.Should().NotBeEmpty("every run states how corporate actions were applied");

        var periods = await Research().PeriodsAsync(new StrategyBuilderPeriodRequest(request));
        var combination = await Research().CombineAsync(new StrategyBuilderCombinationRequest([new("One", request), new("Two", request)]));

        periods.Warnings.Should().Contain(run.Warnings!);
        combination.Warnings.Should().Contain(run.Warnings!.Select(warning => $"One: {warning}"))
            .And.Contain(run.Warnings!.Select(warning => $"Two: {warning}"));
        combination.Validation.SecurityMasterAvailable.Should().Be(run.Validation.SecurityMasterAvailable);
    }

    [Fact]
    public async Task Combination_OfTheSameStrategyTwice_ShowsNoDiversification_AndNamesTheSharedInstrument()
    {
        await ImportAsync("AAA", i => 100m + 3m * (decimal)Math.Sin(i * 0.9) + 0.1m * i);
        var request = Request(Hold("AAA"));

        var study = await Research().CombineAsync(new StrategyBuilderCombinationRequest([new("One", request), new("Two", request)]));

        study.Error.Should().BeNull();
        study.Correlations!.Single().Correlation.Should().BeApproximately(1d, 1e-9);
        study.Combined!.DiversificationRatio.Should().BeApproximately(1d, 1e-9);
        study.Combined!.DrawdownOverlap.Should().BeApproximately(1d, 1e-9);
        study.Sleeves!.Should().AllSatisfy(sleeve => sleeve.RiskShare.Should().BeApproximately(0.5, 1e-9));

        var shared = study.SharedInstruments!.Should().ContainSingle().Subject;
        shared.Symbol.Should().Be("AAA");
        shared.Sleeves.Should().Equal("One", "Two");
        shared.OffsettingShares.Should().Be(0, "both sleeves trade the same way");
        study.Warnings!.Should().Contain(warning => warning.Contains("AAA") && warning.Contains("participation cap"));
    }

    [Fact]
    public async Task Combination_RefusesWhenASleeveCannotRun_InsteadOfCombiningTheRest()
    {
        await ImportAsync("AAA", i => 100m + i);

        var study = await Research().CombineAsync(new StrategyBuilderCombinationRequest(
            [new("Has data", Request(Hold("AAA"))), new("No data", Request(Hold("MISSING")))]));

        study.Combined.Should().BeNull();
        study.Equity.Should().BeNull();
        study.Error.Should().Contain("No data").And.Contain("nothing was combined");
        study.Sleeves!.Single(sleeve => sleeve.Label == "No data").Error.Should().Contain("MISSING");
        study.Sleeves!.Single(sleeve => sleeve.Label == "Has data").Summary.Should().NotBeNull();
    }

    [Fact]
    public async Task Combination_RefusesRequestsThatCannotBeAddedDayByDay()
    {
        var request = Request(Hold("AAA"));
        var research = Research();

        (await research.CombineAsync(new StrategyBuilderCombinationRequest([new("Only", request)])))
            .Error.Should().Contain("between 2 and 8 sleeves");
        (await research.CombineAsync(new StrategyBuilderCombinationRequest(null))).Combined.Should().BeNull();
        (await research.CombineAsync(new StrategyBuilderCombinationRequest([new("A", request), new("a", request)])))
            .Error.Should().Contain("its own label");
        (await research.CombineAsync(new StrategyBuilderCombinationRequest([new("A", request), new("B", null)])))
            .Error.Should().Contain("Every sleeve needs");
        (await research.CombineAsync(new StrategyBuilderCombinationRequest(
            [new("A", request), new("B", request with { To = request.To.AddDays(-7) })])))
            .Error.Should().Contain("same window");
    }

    private static ComposedTrade Trade(DateOnly? closed, decimal pnl, ComposedTradeStatus status = ComposedTradeStatus.Closed) =>
        new("rule", status, new DateOnly(2020, 12, 1), closed, closed is null ? null : "exit", closed, 1, 1_000m, pnl, 0m, []);

    private static StrategyDefinition Hold(string symbol) => new()
    {
        Name = $"Hold {symbol}",
        Instruments = [new() { Alias = "X", Symbol = symbol }],
        BaseAllocations = [new() { Instrument = "X", Weight = 0.9m }]
    };

    private StrategyBuilderBacktestRequest Request(StrategyDefinition definition) =>
        new(definition, _sessions[0], _sessions[^1], CommissionPerShare: 0m, CommissionMinimum: 0m, SlippageBasisPoints: 0m);

    private StrategyBuilderBacktestService Service() =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())), _dataRoot);

    private StrategyBuilderResearchService Research() => new(Service());

    private async Task ImportAsync(string symbol, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = Math.Round(close(i), 2);
            csv.Append(CultureInfo.InvariantCulture,
                $"{_sessions[i]:yyyy-MM-dd},{price},{price + 0.05m},{price - 0.05m},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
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
