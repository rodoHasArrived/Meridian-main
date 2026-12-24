using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Metrics;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Benchmark-relative metrics on synthetic series: a strategy that holds the benchmark, a cash-only
/// strategy, a 2x daily-leveraged strategy, and missing, sparse or undefined inputs that must be
/// reported as unavailable rather than as numbers. Strategy equity is recorded every calendar day
/// and the benchmark only on weekdays, so alignment on common dates is exercised throughout.
/// </summary>
public sealed class BenchmarkRelativeMetricsCalculatorTests
{
    private const string Benchmark = "SPY";
    private static readonly DateOnly Start = new(2024, 1, 1);

    [Fact]
    public void StrategyHoldingTheBenchmark_HasUnitBetaZeroAlphaAndNoTrackingError()
    {
        var closes = BenchmarkCloses(weekdays: 60);
        var snapshots = CalendarSnapshots(closes, date => 1_000m * LastClose(closes, date));

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, riskFreeRate: 0.04, priceBasis: "Raw");

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Available);
        metrics.IsAvailable.Should().BeTrue();
        metrics.UnavailableReason.Should().BeNull();
        metrics.AlignedObservations.Should().Be(59, "60 aligned dates give 59 paired returns");
        metrics.FirstAlignedDate.Should().Be(closes.Keys.Min());
        metrics.LastAlignedDate.Should().Be(closes.Keys.Max());
        metrics.PriceBasis.Should().Be("Raw");
        metrics.Beta.Should().BeApproximately(1.0, 1e-9);
        metrics.Correlation.Should().BeApproximately(1.0, 1e-9);
        metrics.AnnualizedAlpha.Should().BeApproximately(0.0, 1e-9, "the hurdle cancels when beta is one");
        metrics.AnnualizedTrackingError.Should().Be(0.0);
        metrics.InformationRatio.Should().BeNull("an information ratio over zero tracking error is undefined, not zero or infinite");
        metrics.ActiveReturn.Should().BeApproximately(0.0, 1e-12);
        var expectedBenchmarkReturn = (double)(closes[closes.Keys.Max()] / closes[closes.Keys.Min()] - 1m);
        metrics.BenchmarkTotalReturn.Should().BeApproximately(expectedBenchmarkReturn, 1e-12);
        metrics.StrategyAlignedReturn.Should().BeApproximately(expectedBenchmarkReturn, 1e-12);
        metrics.BenchmarkMaxDrawdown.Should().BeApproximately(ExpectedMaxDrawdown(closes), 1e-12);
    }

    [Fact]
    public void CashOnlyStrategy_HasZeroBetaAndUndefinedCorrelation()
    {
        var closes = BenchmarkCloses(weekdays: 40);
        var snapshots = CalendarSnapshots(closes, _ => 100_000m);

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, riskFreeRate: 0.04);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Available);
        metrics.Beta.Should().Be(0.0);
        metrics.Correlation.Should().BeNull("a constant series has no variance to correlate");
        metrics.AnnualizedAlpha.Should().BeApproximately(-0.04, 1e-12,
            "Jensen's alpha of uninvested cash earning nothing is minus the risk-free hurdle");
        metrics.AnnualizedTrackingError.Should().BeGreaterThan(0.0);
        metrics.InformationRatio.Should().NotBeNull();
        metrics.StrategyAlignedReturn.Should().Be(0.0);
        metrics.ActiveReturn.Should().BeApproximately(-metrics.BenchmarkTotalReturn!.Value, 1e-12);
    }

    [Fact]
    public void DailyTwiceLeveragedStrategy_HasBetaOfTwoAndPerfectCorrelation()
    {
        var closes = BenchmarkCloses(weekdays: 60);
        var dates = closes.Keys.Order().ToArray();
        var equity = new Dictionary<DateOnly, decimal> { [dates[0]] = 100_000m };
        for (var i = 1; i < dates.Length; i++)
        {
            var benchmarkReturn = closes[dates[i]] / closes[dates[i - 1]] - 1m;
            equity[dates[i]] = equity[dates[i - 1]] * (1m + 2m * benchmarkReturn);
        }

        var snapshots = CalendarSnapshots(closes, date => equity[dates.Last(d => d <= date)]);

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, riskFreeRate: 0.0);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Available);
        metrics.Beta.Should().BeApproximately(2.0, 1e-9);
        metrics.Correlation.Should().BeApproximately(1.0, 1e-9);
        metrics.AnnualizedAlpha.Should().BeApproximately(0.0, 1e-9);
        metrics.AnnualizedTrackingError.Should().BeGreaterThan(0.0);
        metrics.InformationRatio.Should().NotBeNull();
    }

    [Fact]
    public void MissingBenchmarkData_IsUnavailableWithAReasonAndNoNumbers()
    {
        var closes = BenchmarkCloses(weekdays: 40);
        var snapshots = CalendarSnapshots(closes, _ => 100_000m);

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, new Dictionary<DateOnly, decimal>(), 0.04);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.IsAvailable.Should().BeFalse();
        metrics.UnavailableReason.Should().Contain("No daily bars for SPY");
        metrics.AlignedObservations.Should().Be(0);
        AllNumbersAreNull(metrics);
    }

    [Fact]
    public void FewerThanTwentyAlignedObservations_IsUnavailable()
    {
        var closes = BenchmarkCloses(weekdays: 20);
        var snapshots = CalendarSnapshots(closes, date => 1_000m * LastClose(closes, date));

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, 0.04);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.AlignedObservations.Should().Be(19);
        metrics.MinimumObservations.Should().Be(20);
        metrics.UnavailableReason.Should().Contain("at least 20");
        AllNumbersAreNull(metrics);
    }

    [Fact]
    public void BenchmarkDatesOutsideTheEquitySeries_AreNotAligned()
    {
        var closes = BenchmarkCloses(weekdays: 60);
        // The run only covers the first ten weekdays; later benchmark closes have no equity.
        var lastRunDate = closes.Keys.Order().ElementAt(9);
        var snapshots = CalendarSnapshots(closes, date => 1_000m * LastClose(closes, date))
            .Where(snapshot => snapshot.Date <= lastRunDate).ToArray();

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, 0.04);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.AlignedObservations.Should().Be(9);
        metrics.LastAlignedDate.Should().Be(lastRunDate);
    }

    [Fact]
    public void NonPositiveStrategyEquity_IsUnavailableRatherThanAnUndefinedReturn()
    {
        var closes = BenchmarkCloses(weekdays: 40);
        var wipeOut = closes.Keys.Order().ElementAt(10);
        var snapshots = CalendarSnapshots(closes, date => date >= wipeOut ? 0m : 100_000m);

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, 0.04);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.UnavailableReason.Should().Contain("zero or negative");
        AllNumbersAreNull(metrics);
    }

    [Fact]
    public void NonFiniteRiskFreeRate_IsUnavailable_AndStillSerializes()
    {
        var closes = BenchmarkCloses(weekdays: 40);
        var snapshots = CalendarSnapshots(closes, date => 1_000m * LastClose(closes, date));

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, double.NaN);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.AlphaRiskFreeRate.Should().BeNull();
        AllNumbersAreNull(metrics);
        var serialize = () => JsonSerializer.Serialize(metrics);
        serialize.Should().NotThrow("a retained run must not fail to persist because its hurdle was not a number");
    }

    [Fact]
    public void NoEquity_IsUnavailable()
    {
        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, [], BenchmarkCloses(weekdays: 40), 0.04);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.UnavailableReason.Should().Contain("no day-end equity");
    }

    [Fact]
    public void Metrics_RoundTripThroughJson_AndAreOmittedWhenNoBenchmarkWasNamed()
    {
        var closes = BenchmarkCloses(weekdays: 30);
        var snapshots = CalendarSnapshots(closes, date => 1_000m * LastClose(closes, date));
        var benchmark = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, 0.04, "Raw");
        var plain = BacktestMetricsEngine.Compute(snapshots, [], [], new BacktestRequest(Start, Start.AddDays(60)));
        var withBenchmark = plain with { BenchmarkRelative = benchmark };

        var plainJson = JsonSerializer.SerializeToElement(plain);
        var benchmarkJson = JsonSerializer.SerializeToElement(withBenchmark);
        var restored = benchmarkJson.Deserialize<BacktestMetrics>()!;

        plainJson.TryGetProperty(nameof(BacktestMetrics.BenchmarkRelative), out _).Should().BeFalse();
        var node = benchmarkJson.GetProperty(nameof(BacktestMetrics.BenchmarkRelative));
        node.TryGetProperty(nameof(BenchmarkRelativeMetrics.IsAvailable), out _).Should().BeFalse();
        node.GetProperty(nameof(BenchmarkRelativeMetrics.InformationRatio)).ValueKind.Should().Be(JsonValueKind.Null);
        restored.BenchmarkRelative.Should().Be(benchmark);
    }

    private static void AllNumbersAreNull(BenchmarkRelativeMetrics metrics)
    {
        metrics.Beta.Should().BeNull();
        metrics.AnnualizedAlpha.Should().BeNull();
        metrics.Correlation.Should().BeNull();
        metrics.AnnualizedTrackingError.Should().BeNull();
        metrics.InformationRatio.Should().BeNull();
        metrics.ActiveReturn.Should().BeNull();
        metrics.StrategyAlignedReturn.Should().BeNull();
        metrics.BenchmarkTotalReturn.Should().BeNull();
        metrics.BenchmarkMaxDrawdown.Should().BeNull();
    }

    [Fact]
    public void RiskFreeRateSeries_SetsTheAlphaHurdle_AsSharpeAndSortinoUseIt()
    {
        var closes = BenchmarkCloses(weekdays: 41);
        var snapshots = CalendarSnapshots(closes, _ => 100_000m);
        var dates = closes.Keys.Order().ToArray();
        // 0.02 on the first half of the return dates; the scalar 0.04 applies where the series has none.
        var series = dates.Skip(1).Take(20).ToDictionary(static date => date, static _ => 0.02);

        var scalar = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, riskFreeRate: 0.04);
        var dated = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, riskFreeRate: 0.04,
            riskFreeRateSeries: series);

        dated.Status.Should().Be(BenchmarkMetricsStatuses.Available);
        dated.AlphaRiskFreeRate.Should().BeApproximately(0.03, 1e-12, "half the 40 returns use 0.02 and half the scalar 0.04");
        dated.AnnualizedAlpha.Should().BeApproximately(-0.03, 1e-12, "uninvested cash earning nothing trails the dated hurdle");
        scalar.AnnualizedAlpha.Should().BeApproximately(-0.04, 1e-12);
        dated.Beta.Should().Be(scalar.Beta);
        dated.AnnualizedTrackingError.Should().Be(scalar.AnnualizedTrackingError);
    }

    [Fact]
    public void NonFiniteRiskFreeRateSeriesValue_IsUnavailable()
    {
        var closes = BenchmarkCloses(weekdays: 30);
        var snapshots = CalendarSnapshots(closes, _ => 100_000m);
        var series = new Dictionary<DateOnly, double> { [closes.Keys.Max()] = double.NaN };

        var metrics = BenchmarkRelativeMetricsCalculator.Compute(Benchmark, snapshots, closes, riskFreeRate: 0.04,
            riskFreeRateSeries: series);

        metrics.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        metrics.UnavailableReason.Should().Contain("not a finite number");
        metrics.AnnualizedAlpha.Should().BeNull();
    }

    [Fact]
    public void BenchmarkLevels_RestateSplitsAndReinvestDistributions()
    {
        var days = new[] { new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), new DateOnly(2024, 1, 4), new DateOnly(2024, 1, 5) };
        var bars = new (DateOnly, HistoricalBar)[]
        {
            (days[0], Bar(days[0], 100m)),
            (days[1], Bar(days[1], 51m)),   // 2-for-1 split: one share became two at 51
            (days[2], Bar(days[2], 50m)),   // 1.00 dividend per new share
            (days[3], Bar(days[3], 55m))
        };
        var actions = new[]
        {
            new AssetEvent(new DateTimeOffset(days[1].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), Benchmark, AssetEventType.Split, PositionFactor: 2m),
            new AssetEvent(new DateTimeOffset(days[2].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), Benchmark, AssetEventType.Dividend, CashPerShare: 1m)
        };

        BacktestEngine.TryBuildBenchmarkLevels(bars, actions, out var levels, out var failure).Should().BeTrue(failure);

        levels[days[0]].Should().Be(100m);
        levels[days[1]].Should().Be(102m, "two shares at 51");
        levels[days[2]].Should().Be(102m * 51m / 51m, "two shares at 50 plus 2.00 of dividends");
        levels[days[3]].Should().Be(102m * 55m / 50m, "the reinvested dividend earns the next return");
        BacktestEngine.TryBuildBenchmarkLevels(bars, [], out var raw, out _).Should().BeTrue();
        raw.Values.Should().Equal(100m, 51m, 50m, 55m);
    }

    [Fact]
    public void BenchmarkLevels_RefuseAnActionWhosePriceEffectIsNotStated()
    {
        var days = new[] { new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3) };
        var bars = new (DateOnly, HistoricalBar)[] { (days[0], Bar(days[0], 100m)), (days[1], Bar(days[1], 80m)) };
        var spinOff = new AssetEvent(new DateTimeOffset(days[1].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), Benchmark, AssetEventType.SpinOff);

        BacktestEngine.TryBuildBenchmarkLevels(bars, [spinOff], out _, out var failure).Should().BeFalse();

        failure.Should().Contain("SpinOff").And.Contain("2024-01-03");
    }

    private static HistoricalBar Bar(DateOnly session, decimal close) =>
        new(Benchmark, session, close, close, close, close, 1_000_000, "fixture", PriceBasis: HistoricalPriceBasis.Raw);

    /// <summary>Deterministic weekday closes with rises and declines.</summary>
    internal static Dictionary<DateOnly, decimal> BenchmarkCloses(int weekdays)
    {
        var closes = new Dictionary<DateOnly, decimal>();
        var price = 100m;
        var i = 0;
        for (var date = Start; closes.Count < weekdays; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            if (i > 0)
                price = Math.Round(price * (1m + (decimal)(0.012 * Math.Sin(i * 0.7) + 0.004 * Math.Cos(i * 1.9))), 4);
            closes[date] = price;
            i++;
        }

        return closes;
    }

    private static decimal LastClose(IReadOnlyDictionary<DateOnly, decimal> closes, DateOnly date) =>
        closes[closes.Keys.Where(d => d <= date).Max()];

    private static double ExpectedMaxDrawdown(IReadOnlyDictionary<DateOnly, decimal> closes)
    {
        var peak = 0m;
        var worst = 0.0;
        foreach (var close in closes.OrderBy(pair => pair.Key).Select(pair => pair.Value))
        {
            peak = Math.Max(peak, close);
            worst = Math.Max(worst, 1.0 - (double)close / (double)peak);
        }

        return worst;
    }

    /// <summary>A day-end snapshot for every calendar day from the first to the last close.</summary>
    private static IReadOnlyList<PortfolioSnapshot> CalendarSnapshots(
        IReadOnlyDictionary<DateOnly, decimal> closes, Func<DateOnly, decimal> equityOn)
    {
        var snapshots = new List<PortfolioSnapshot>();
        var previous = 0m;
        for (var date = closes.Keys.Min(); date <= closes.Keys.Max(); date = date.AddDays(1))
        {
            var equity = equityOn(date);
            snapshots.Add(new PortfolioSnapshot(
                Timestamp: new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero),
                Date: date,
                Cash: equity,
                MarginBalance: 0m,
                LongMarketValue: 0m,
                ShortMarketValue: 0m,
                TotalEquity: equity,
                DailyReturn: previous == 0m ? 0m : (equity - previous) / previous,
                Positions: new Dictionary<string, Position>(),
                Accounts: new Dictionary<string, FinancialAccountSnapshot>(),
                DayCashFlows: []));
            previous = equity;
        }

        return snapshots;
    }
}
