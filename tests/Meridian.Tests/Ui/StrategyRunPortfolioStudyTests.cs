using Meridian.Strategies.Interfaces;
using NSubstitute;
using FluentAssertions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Backtesting.RunStudies;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.StrategyRunPortfolioStudyTokens;

namespace Meridian.Tests.Ui;

/// <summary>
/// The study is arithmetic over values the runs retained. Every expected figure below is worked by
/// hand from the fixture, in the comment beside it.
/// </summary>
public sealed class StrategyRunPortfolioStudyTests
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");

    private static readonly DateOnly D1 = new(2024, 3, 4);  // Monday
    private static readonly DateOnly D2 = new(2024, 3, 5);
    private static readonly DateOnly D3 = new(2024, 3, 6);
    private static readonly DateOnly D4 = new(2024, 3, 7);
    private static readonly DateOnly D5 = new(2024, 3, 8);  // Friday

    // Run A, 100,000 starting capital. Holds AAPL long from D2 and MSFT long on D2 and D3.
    //   value       100,000  102,000  101,000   99,000  103,000
    //   cash        100,000   40,000   40,000   70,000   20,000
    //   cash drawn        0   60,000   60,000   30,000   80,000
    internal static StrategyRunEntry RunA(string runId = "run-a") => Run(runId, "momentum", RunType.Backtest, 100_000m,
        Day(D1, 100_000m, 100_000m),
        Day(D2, 102_000m, 40_000m, ("AAPL", 100), ("MSFT", 50)),
        Day(D3, 101_000m, 40_000m, ("AAPL", 100), ("MSFT", 50)),
        Day(D4, 99_000m, 70_000m, ("AAPL", 100)),
        Day(D5, 103_000m, 20_000m, ("AAPL", 100)));

    // Run B, 50,000 starting capital. Short AAPL on D3 and D4, long MSFT on D5.
    //   value        50,000   49,000   50,500   52,000   51,000
    //   cash         50,000   50,000   10,000   10,000   30,000
    //   cash drawn        0        0   40,000   40,000   20,000
    internal static StrategyRunEntry RunB(string runId = "run-b") => Run(runId, "reversal", RunType.Backtest, 50_000m,
        Day(D1, 50_000m, 50_000m),
        Day(D2, 49_000m, 50_000m),
        Day(D3, 50_500m, 10_000m, ("AAPL", -30)),
        Day(D4, 52_000m, 10_000m, ("AAPL", -30)),
        Day(D5, 51_000m, 30_000m, ("MSFT", 10)));

    [Theory]
    [InlineData(19, Tokens.ReadingUnavailable, null)]
    [InlineData(20, Tokens.ReadingSmallSample, -0.10)]
    [InlineData(21, Tokens.ReadingSmallSample, -0.04)]
    [InlineData(99, Tokens.ReadingSmallSample, 0.01)]
    [InlineData(100, Tokens.ReadingMeasured, 0.01)]
    public async Task EmpiricalTail_UsesInverseCdfRanksAndSampleThresholds(int intervals, string reading, double? expected)
    {
        // USD combined starts at 1,000,000. Changes are -10%, -4%, then only +1%.
        // R1 rank is ceil(0.05*n): at 20 it is 1 (-10%), at 21 it is 2 (-4%),
        // and at 99 or 100 it is 5 (+1%). The second run stays at 1,000.
        var combined = 1_000_000m;
        var first = new List<(DateOnly Date, decimal Equity, decimal Cash, (string Symbol, long Quantity)[] Positions)>
        {
            Day(D1, combined - 1_000m, 999_000m)
        };
        var second = new List<(DateOnly Date, decimal Equity, decimal Cash, (string Symbol, long Quantity)[] Positions)>
        {
            Day(D1, 1_000m, 1_000m)
        };
        for (var i = 1; i <= intervals; i++)
        {
            combined = decimal.Round(combined * (i == 1 ? 0.9m : i == 2 ? 0.96m : 1.01m), 8);
            first.Add(Day(D1.AddDays(i), combined - 1_000m, 999_000m));
            second.Add(Day(D1.AddDays(i), 1_000m, 1_000m));
        }

        var study = await Study(new(["a", "b"]),
            Run("a", "a", RunType.Backtest, 999_000m, first.ToArray()),
            Run("b", "b", RunType.Backtest, 1_000m, second.ToArray()));
        var tail = study!.EmpiricalTail!;
        tail.Reading.Should().Be(reading);
        tail.ObservationCount.Should().Be(intervals);
        tail.ExcludedCount.Should().Be(0);
        tail.MinIntervalDays.Should().Be(1);
        tail.MaxIntervalDays.Should().Be(1);
        if (expected is null)
            tail.FifthPercentile.Should().BeNull();
        else
            tail.FifthPercentile!.Value.Should().BeApproximately(expected.Value, 1e-12);
    }

    [Fact]
    public async Task StudyReadsTheAuthorizedEvidenceOnlyOncePerRun()
    {
        var repository = Substitute.For<IStrategyRepository>();
        repository.GetRunByIdAsync("run-a", default).Returns(RunA());
        repository.GetRunByIdAsync("run-b", default).Returns(RunB());
        var service = new StrategyRunPortfolioStudyService(
            new StrategyRunReadService(repository, new PortfolioReadService(), new LedgerReadService()));
        var result = await service.StudyAsync(new(["run-a", "run-b"]), Scope);
        result!.Status.Should().Be(Tokens.StatusStudied);
        await repository.Received(1).GetRunByIdAsync("run-a", default);
        await repository.Received(1).GetRunByIdAsync("run-b", default);
    }

    [Fact]
    public async Task EmpiricalTail_ExcludesBothSidesOfCarriedDateAndNonpositivePriorTotal()
    {
        // Grid offsets 0,1,3,4,7,8. B is missing offset 1. Combined at offsets
        // 3 and 4 is zero, so 3->4 and 4->7 cannot be observations either.
        var a = Run("a", "a", RunType.Backtest, 100m,
            Day(D1, 100m, 100m), Day(D1.AddDays(1), 110m, 100m),
            Day(D1.AddDays(3), -50m, 100m), Day(D1.AddDays(4), -50m, 100m),
            Day(D1.AddDays(7), 100m, 100m), Day(D1.AddDays(8), 105m, 100m));
        var b = Run("b", "b", RunType.Backtest, 50m,
            Day(D1, 50m, 50m), Day(D1.AddDays(3), 50m, 50m),
            Day(D1.AddDays(4), 50m, 50m), Day(D1.AddDays(7), 50m, 50m),
            Day(D1.AddDays(8), 50m, 50m));
        var tail = (await Study(new(["a", "b"]), a, b))!.EmpiricalTail!;
        tail.Reading.Should().Be(Tokens.ReadingUnavailable);
        tail.FifthPercentile.Should().BeNull();
        tail.ObservationCount.Should().Be(1);
        tail.ExcludedCount.Should().Be(4);
        tail.MinIntervalDays.Should().Be(1);
        tail.MaxIntervalDays.Should().Be(1);
    }

    [Fact]
    public async Task EmpiricalTail_PositiveOnlyIntervalsRemainPositiveAndReportUnequalLengths()
    {
        // Alternating one- and three-day intervals, each +10 on a starting total of 200.
        // The smallest of 20 changes is 10/390, not zero or a negated loss.
        var dates = Enumerable.Range(0, 21).Select(i => D1.AddDays(i * 2 - i % 2)).ToArray();
        var first = dates.Select((date, i) => Day(date, 100m + 10m * i, 100m)).ToArray();
        var second = dates.Select(date => Day(date, 100m, 100m)).ToArray();
        var tail = (await Study(new(["a", "b"]),
            Run("a", "a", RunType.Backtest, 100m, first),
            Run("b", "b", RunType.Backtest, 100m, second)))!.EmpiricalTail!;
        tail.FifthPercentile!.Value.Should().BeApproximately(10d / 390d, 1e-12);
        tail.Reading.Should().Be(Tokens.ReadingSmallSample);
        tail.MinIntervalDays.Should().Be(1);
        tail.MaxIntervalDays.Should().Be(3);
    }

    [Fact]
    public async Task EmpiricalTail_AllIntervalsExcludedHasNoDurationAndLegacyJsonStillReads()
    {
        var a = Run("a", "a", RunType.Backtest, 100m, Day(D1, 100m, 100m), Day(D3, 110m, 100m));
        var b = Run("b", "b", RunType.Backtest, 100m, Day(D1, 100m, 100m), Day(D2, 101m, 100m), Day(D3, 102m, 100m));
        var study = (await Study(new(["a", "b"]), a, b))!;
        study.EmpiricalTail!.ObservationCount.Should().Be(0);
        study.EmpiricalTail.ExcludedCount.Should().Be(2);
        study.EmpiricalTail.MinIntervalDays.Should().BeNull();
        study.EmpiricalTail.MaxIntervalDays.Should().BeNull();
        study.EmpiricalTail.FifthPercentile.Should().BeNull();

        var json = JsonSerializer.Serialize(study);
        JsonSerializer.Deserialize<StrategyRunPortfolioStudyDto>(json)!.EmpiricalTail.Should().Be(study.EmpiricalTail);
        var legacy = JsonNode.Parse(json)!.AsObject();
        legacy.Remove("EmpiricalTail").Should().BeTrue();
        JsonSerializer.Deserialize<StrategyRunPortfolioStudyDto>(legacy.ToJsonString())!.EmpiricalTail.Should().BeNull();
    }

    [Fact]
    public async Task EmpiricalTail_RejectsCurrencyKnownOnlyOutsideTheSharedWindow()
    {
        var dates = Enumerable.Range(0, 22).Select(i => Day(D1.AddDays(i), 100m + 10m * i, 100m)).ToArray();
        var a = Run("a", "a", RunType.Backtest, 100m, "EUR", dates);
        var snapshots = a.Metrics!.Snapshots.Select((snapshot, i) =>
            i == 21 ? snapshot with { FunctionalCurrency = "USD" } : snapshot).ToArray();
        a = a with { Metrics = a.Metrics with { Snapshots = snapshots } };
        var b = Run("b", "b", RunType.Backtest, 100m, dates.Take(21).ToArray());

        var study = (await Study(new(["a", "b"]), a, b))!;
        study.Currency.Should().Be("USD");
        study.EmpiricalTail!.FifthPercentile.Should().BeNull();
        study.EmpiricalTail.ObservationCount.Should().Be(0);
        study.EmpiricalTail.CurrencyExcludedCount.Should().Be(20);
        study.EmpiricalTail.ExcludedCount.Should().Be(20);
    }

    [Fact]
    public async Task EmpiricalTail_ExcludesAnIntervalWithMissingEndpointCurrency()
    {
        var dates = Enumerable.Range(0, 22).Select(i => Day(D1.AddDays(i), 100m + 10m * i, 100m)).ToArray();
        var a = Run("a", "a", RunType.Backtest, 100m, dates);
        var snapshots = a.Metrics!.Snapshots.Select((snapshot, i) =>
            i == 0 ? snapshot with { FunctionalCurrency = null } : snapshot).ToArray();
        a = a with { Metrics = a.Metrics with { Snapshots = snapshots } };
        var b = Run("b", "b", RunType.Backtest, 100m,
            dates.Select(day => Day(day.Date, 100m, 100m)).ToArray());

        var tail = (await Study(new(["a", "b"]), a, b))!.EmpiricalTail!;
        tail.ObservationCount.Should().Be(20);
        tail.CurrencyExcludedCount.Should().Be(1);
        tail.ExcludedCount.Should().Be(1);
        tail.FifthPercentile!.Value.Should().BeApproximately(0.025d, 1e-12);
    }

    [Fact]
    public async Task EmpiricalTail_ExcludesBothSidesOfCurrencyChange()
    {
        var dates = Enumerable.Range(0, 22).Select(i => Day(D1.AddDays(i), 100m + 10m * i, 100m)).ToArray();
        var a = Run("a", "a", RunType.Backtest, 100m, dates);
        var snapshots = a.Metrics!.Snapshots.Select((snapshot, i) =>
            i == 11 ? snapshot with { FunctionalCurrency = "EUR" } : snapshot).ToArray();
        a = a with { Metrics = a.Metrics with { Snapshots = snapshots } };
        var b = Run("b", "b", RunType.Backtest, 100m, dates);

        var tail = (await Study(new(["a", "b"]), a, b))!.EmpiricalTail!;
        tail.ObservationCount.Should().Be(19);
        tail.CurrencyExcludedCount.Should().Be(2);
        tail.ExcludedCount.Should().Be(2);
        tail.FifthPercentile.Should().BeNull();
    }

    [Fact]
    public async Task TwoRuns_AreAddedOverTheirSharedDates()
    {
        // Combined value   150,000  151,000  151,500  151,000  154,000
        //   return          154,000 / 150,000 - 1                = 0.02666...
        //   largest fall    151,500 -> 151,000                   = 500, 500 / 151,500 of the high
        //   A largest fall  102,000 -> 99,000                    = 3,000, 3,000 / 102,000
        //   B largest fall  50,000 -> 49,000 (and 52,000 -> 51,000) = 1,000, at most 1,000 / 50,000 = 0.02
        //   sum of falls    3,000 + 1,000                        = 4,000
        //   worst date      changes +1,000 +500 -500 +3,000      -> D4, -500
        //   start weights   100,000 / 150,000 and 50,000 / 150,000
        var study = await Study(new(["run-a", "run-b"]), RunA(), RunB());

        study!.Status.Should().Be(Tokens.StatusStudied);
        study.From.Should().Be(D1);
        study.To.Should().Be(D5);
        study.CommonDates.Should().Be(5);
        study.Currency.Should().Be("USD");
        study.Combined.Should().NotBeNull();
        study.Combined!.StartValue.Should().Be(150_000m);
        study.Combined.EndValue.Should().Be(154_000m);
        study.Combined.NetChange.Should().Be(4_000m);
        study.Combined.Return.Should().Be(154_000m / 150_000m - 1m);
        study.Combined.MaxDrawdownAmount.Should().Be(500m);
        study.Combined.MaxDrawdownFraction.Should().BeApproximately(500m / 151_500m, 1e-12m);
        study.Combined.SumOfRunMaxDrawdowns.Should().Be(4_000m);
        study.Combined.WorstDate.Should().Be(D4);
        study.Combined.WorstDateChange.Should().Be(-500m);

        var a = study.Runs.Single(run => run.RunId == "run-a");
        a.StartValue.Should().Be(100_000m);
        a.EndValue.Should().Be(103_000m);
        a.Return.Should().Be(0.03m);
        a.MaxDrawdownAmount.Should().Be(3_000m);
        a.MaxDrawdownFraction.Should().BeApproximately(3_000m / 102_000m, 1e-12m);
        a.StartWeight.Should().BeApproximately(2m / 3m, 1e-12m);
        a.OwnDates.Should().Be(5);
        a.CarriedDates.Should().Be(0);
        a.Scale.Should().Be(1m);

        var b = study.Runs.Single(run => run.RunId == "run-b");
        b.Return.Should().Be(0.02m);
        b.MaxDrawdownAmount.Should().Be(1_000m);
        b.MaxDrawdownFraction.Should().BeApproximately(0.02m, 1e-12m);
        b.StartWeight.Should().BeApproximately(1m / 3m, 1e-12m);

        (a.RiskShare!.Value + b.RiskShare!.Value).Should().BeApproximately(1d, 1e-9, "the shares divide the combined variance");
        study.Equity.Select(point => point.Combined).Should().Equal(150_000m, 151_000m, 151_500m, 151_000m, 154_000m);
        study.Equity[2].RunValues.Should().Equal(101_000m, 50_500m);
        study.Method.Should().Be(StrategyRunPortfolioStudyService.Method);
    }

    [Fact]
    public async Task EachRun_ShowsWhatTheOthersWouldHaveDoneWithoutIt()
    {
        // Run C, 10,000 starting capital, all kept as cash:  10,000  8,000  11,000  12,000  9,000
        // All three:  160,000 159,000 162,500 163,000 163,000   change 3,000, fall 1,000
        // Without A:   60,000  57,000  61,500  64,000  60,000   change     0, fall 4,000, cash  40,000
        // Without B:  110,000 110,000 112,000 111,000 112,000   change 2,000, fall 1,000, cash  80,000
        // Without C:  150,000 151,000 151,500 151,000 154,000   change 4,000, fall   500, cash 100,000
        var c = Run("run-c", "carry", RunType.Paper, 10_000m,
            Day(D1, 10_000m, 10_000m), Day(D2, 8_000m, 10_000m), Day(D3, 11_000m, 10_000m),
            Day(D4, 12_000m, 10_000m), Day(D5, 9_000m, 10_000m));

        var study = (await Study(new(["run-a", "run-b", "run-c"], SharedCash: 70_000m), RunA(), RunB(), c))!;

        study.Combined!.NetChange.Should().Be(3_000m);
        study.Combined.MaxDrawdownAmount.Should().Be(1_000m);
        study.Cash!.DatesOverSharedCash.Should().Be(2);
        study.Runs.Select(run => run.Without).Should().Equal(
            new StrategyRunPortfolioWithoutDto(0m, 4_000m, 40_000m, 0),
            new StrategyRunPortfolioWithoutDto(2_000m, 1_000m, 80_000m, 1),
            new StrategyRunPortfolioWithoutDto(4_000m, 500m, 100_000m, 2));

        var noSharedCash = (await Study(new(["run-a", "run-b"]), RunA(), RunB()))!;
        noSharedCash.Runs[0].Without.Should().Be(new StrategyRunPortfolioWithoutDto(1_000m, 1_000m, 40_000m, null));
    }

    [Fact]
    public async Task CashDrawnOnTheSameDates_IsSetAgainstSharedCash()
    {
        // Combined cash drawn  0  60,000  100,000  70,000  100,000 -> peak 100,000, first on D3.
        // Each run's own peak  80,000 (A, D5) + 40,000 (B, D3)      = 120,000.
        // Shared cash 90,000 is exceeded on D3 and D5, by 10,000 at most.
        var study = await Study(new(["run-a", "run-b"], SharedCash: 90_000m), RunA(), RunB());

        var cash = study!.Cash!;
        cash.Reading.Should().Be(Tokens.ReadingMeasured);
        cash.TotalStudyCapital.Should().Be(150_000m);
        cash.PeakCombinedCashDrawn.Should().Be(100_000m);
        cash.PeakDate.Should().Be(D3);
        cash.SumOfRunPeaks.Should().Be(120_000m);
        cash.SharedCash.Should().Be(90_000m);
        cash.DatesOverSharedCash.Should().Be(2);
        cash.FirstDateOverSharedCash.Should().Be(D3);
        cash.LargestShortfall.Should().Be(10_000m);
        study.Runs.Single(run => run.RunId == "run-a").PeakCashDrawn.Should().Be(80_000m);
        study.Runs.Single(run => run.RunId == "run-a").PeakCashDrawnDate.Should().Be(D5);
        study.Summary.Should().Contain("drew more than the shared cash on 2 date(s)");
    }

    [Fact]
    public async Task SharedCashThatCoversEveryDate_ReportsNoShortfall_AndNoneGivenReportsNoCount()
    {
        var covered = await Study(new(["run-a", "run-b"], SharedCash: 100_000m), RunA(), RunB());
        covered!.Cash!.DatesOverSharedCash.Should().Be(0, "drawing exactly the shared cash does not exceed it");
        covered.Cash.FirstDateOverSharedCash.Should().BeNull();
        covered.Cash.LargestShortfall.Should().Be(0m);

        var notAsked = await Study(new(["run-a", "run-b"]), RunA(), RunB());
        notAsked!.Cash!.DatesOverSharedCash.Should().BeNull("no shared cash was given, which is not the same as none exceeded");
        notAsked.Cash.LargestShortfall.Should().BeNull();
        notAsked.Cash.PeakCombinedCashDrawn.Should().Be(100_000m);
    }

    [Fact]
    public async Task AnAllocation_ScalesTheRunInProportion_AndSaysSo()
    {
        // B at 100,000 in place of 50,000: every value and cash figure doubles.
        //   combined value   200,000  200,000  202,000  203,000  205,000
        //   cash drawn             0   60,000  140,000  110,000  120,000 -> peak 140,000 on D3
        var study = await Study(
            new(["run-a", "run-b"], [new StrategyRunPortfolioAllocationDto("run-b", 100_000m)]), RunA(), RunB());

        study!.Equity.Select(point => point.Combined).Should().Equal(200_000m, 200_000m, 202_000m, 203_000m, 205_000m);
        var b = study.Runs.Single(run => run.RunId == "run-b");
        b.RetainedCapital.Should().Be(50_000m);
        b.StudyCapital.Should().Be(100_000m);
        b.Scale.Should().Be(2m);
        b.Return.Should().Be(0.02m, "scaling changes amounts, not a run's own return");
        b.MaxDrawdownAmount.Should().Be(2_000m);
        b.StartWeight.Should().Be(0.5m);
        study.Cash!.TotalStudyCapital.Should().Be(200_000m);
        study.Cash.PeakCombinedCashDrawn.Should().Be(140_000m);
        study.Cash.PeakDate.Should().Be(D3);
        study.Notes.Should().Contain(note => note.StartsWith("Scaled to an allocation") && note.Contains("run-b"));
    }

    [Fact]
    public async Task Correlation_IsWorkedFromSharedReturns_AndASmallSampleIsLabelled()
    {
        // Returns A: 1%, 2%, 3%.  Returns B: 1%, 3%, 2%.  Both average 2%.
        //   deviations A (-1, 0, +1)%, B (-1, +1, 0)%: cross product 1, squares 2 and 2 -> 1 / 2 = 0.5
        var first = Run("first", "one", RunType.Backtest, 100m,
            Day(D1, 100m, 100m), Day(D2, 101m, 100m), Day(D3, 103.02m, 100m), Day(D4, 106.1106m, 100m));
        var second = Run("second", "two", RunType.Backtest, 100m,
            Day(D1, 100m, 100m), Day(D2, 101m, 100m), Day(D3, 104.03m, 100m), Day(D4, 106.1106m, 100m));

        var study = await Study(new(["first", "second"]), first, second);

        var pair = study!.Pairs.Should().ContainSingle().Subject;
        pair.SharedReturns.Should().Be(3);
        pair.Correlation.Should().BeApproximately(0.5, 1e-9);
        pair.DatesBothFell.Should().Be(0);
        pair.Reading.Should().Be(Tokens.ReadingSmallSample, "three returns are fewer than the 20 the reading asks for");
        study.Summary.Should().Contain("No pair has 20 shared returns");
    }

    [Fact]
    public async Task RunsThatMoveTogetherOrApart_ReadPlusOneAndMinusOne_OverEnoughReturns()
    {
        // 21 dates, 20 returns. "up" alternates +100 / -50; "same" holds twice as much of the same
        // path, so its returns are identical; "apart" loses whenever "up" gains, in proportion.
        var dates = Enumerable.Range(0, 21).Select(offset => new DateOnly(2024, 4, 1).AddDays(offset)).ToArray();
        var up = new decimal[21];
        var apart = new decimal[21];
        up[0] = 10_000m;
        apart[0] = 10_000m;
        for (var t = 1; t < 21; t++)
        {
            var change = t % 2 == 1 ? 0.01m : -0.005m;
            up[t] = up[t - 1] * (1m + change);
            apart[t] = apart[t - 1] * (1m - change);
        }

        var study = await Study(
            new(["up", "same", "apart"]),
            Run("up", "one", RunType.Backtest, 10_000m, [.. dates.Select((date, t) => Day(date, up[t], 0m))]),
            Run("same", "two", RunType.Backtest, 20_000m, [.. dates.Select((date, t) => Day(date, 2m * up[t], 0m))]),
            Run("apart", "three", RunType.Backtest, 10_000m, [.. dates.Select((date, t) => Day(date, apart[t], 0m))]));

        var together = study!.Pairs.Single(pair => pair is { FirstRunId: "up", SecondRunId: "same" });
        together.SharedReturns.Should().Be(20);
        together.Correlation.Should().BeApproximately(1d, 1e-9);
        together.Reading.Should().Be(Tokens.ReadingMeasured);
        together.DatesBothFell.Should().Be(10, "both lose on each of the ten falling dates");

        var opposed = study.Pairs.Single(pair => pair is { FirstRunId: "up", SecondRunId: "apart" });
        opposed.Correlation.Should().BeApproximately(-1d, 1e-9);
        opposed.DatesBothFell.Should().Be(0);
        study.Summary.Should().Contain("most closely related pair is up and same");
    }

    [Fact]
    public async Task ASymbolHeldByTwoRunsOnOneDate_IsListed_WithTheDatesTheyWereOpposed()
    {
        // AAPL: A long D2 to D5, B short D3 and D4 -> together on 2 dates, opposed on both.
        // MSFT: A on D2 and D3, B on D5 -> never on the same date, so not an overlap.
        var study = await Study(new(["run-a", "run-b"]), RunA(), RunB());

        study!.SymbolOverlapCount.Should().Be(1);
        study.SymbolOverlaps.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new StrategyRunPortfolioSymbolOverlapDto("AAPL", ["run-a", "run-b"], 2, 2, D3, D4));
    }

    [Fact]
    public async Task ADateOneRunHasNoValueFor_CarriesItsPreviousValue_AndStaysOutOfItsCorrelation()
    {
        // B has no D3: its D2 value 49,000 is carried, so combined D3 = 101,000 + 49,000.
        // Dates both runs have: D1, D2, D4, D5 -> 3 shared returns.
        var sparse = Run("run-b", "reversal", RunType.Backtest, 50_000m,
            Day(D1, 50_000m, 50_000m), Day(D2, 49_000m, 50_000m), Day(D4, 52_000m, 10_000m), Day(D5, 51_000m, 30_000m));

        var study = await Study(new(["run-a", "run-b"]), RunA(), sparse);

        study!.CommonDates.Should().Be(5);
        study.Equity[2].Combined.Should().Be(150_000m);
        var b = study.Runs.Single(run => run.RunId == "run-b");
        b.OwnDates.Should().Be(4);
        b.CarriedDates.Should().Be(1);
        study.Pairs.Single().SharedReturns.Should().Be(3);
        study.Notes.Should().Contain(note => note.Contains("run-b (1)"));
    }

    [Fact]
    public async Task TheWindow_IsTheDatesEveryRunCovers_MeasuredFromItsFirstDate()
    {
        // B starts on D3: the window is D3 to D5. A is measured from its D3 value of 101,000, so
        // A's fall is 101,000 -> 99,000 = 2,000, not the 3,000 from its D2 high outside the window.
        var late = Run("run-b", "reversal", RunType.Backtest, 50_000m,
            Day(D3, 50_500m, 10_000m), Day(D4, 52_000m, 10_000m), Day(D5, 51_000m, 30_000m));

        var study = await Study(new(["run-a", "run-b"]), RunA(), late);

        study!.From.Should().Be(D3);
        study.To.Should().Be(D5);
        study.CommonDates.Should().Be(3);
        var a = study.Runs.Single(run => run.RunId == "run-a");
        a.RetainedFrom.Should().Be(D1);
        a.StartValue.Should().Be(101_000m);
        a.MaxDrawdownAmount.Should().Be(2_000m);
        study.Combined!.StartValue.Should().Be(151_500m);
    }

    [Fact]
    public async Task RunsWithNoSharedDates_AreNotAdded()
    {
        var later = Run("later", "reversal", RunType.Backtest, 50_000m,
            Day(new DateOnly(2024, 6, 3), 50_000m, 50_000m), Day(new DateOnly(2024, 6, 4), 51_000m, 50_000m));

        var study = await Study(new(["run-a", "later"]), RunA(), later);

        study!.Status.Should().Be(Tokens.StatusNoCommonWindow);
        study.Combined.Should().BeNull();
        study.Cash.Should().BeNull();
        study.Equity.Should().BeEmpty();
        study.Runs.Should().OnlyContain(run => run.Usable);
    }

    [Fact]
    public async Task ARunThatRetainedTotalsOnly_StopsTheStudy_RatherThanCountingAsFlat()
    {
        var totalsOnly = Run("totals", "imported", RunType.Backtest, 50_000m);

        var study = await Study(new(["run-a", "totals"]), RunA(), totalsOnly);

        study!.Status.Should().Be(Tokens.StatusResultUnavailable);
        study.Combined.Should().BeNull();
        study.EmpiricalTail.Should().BeNull();
        study.Summary.Should().Contain("totals");
        study.Runs.Single(run => run.RunId == "totals").Usable.Should().BeFalse();
        study.Runs.Single(run => run.RunId == "totals").Detail.Should().Contain("totals only");
        study.Runs.Single(run => run.RunId == "run-a").Usable.Should().BeTrue();
    }

    [Fact]
    public async Task RunsInDifferentCurrencies_AreNotAdded_AndAnUnknownCurrencyIsDisclosed()
    {
        var euro = Run("euro", "reversal", RunType.Backtest, 50_000m, "EUR",
            Day(D1, 50_000m, 50_000m), Day(D2, 49_000m, 50_000m));
        var mixed = await Study(new(["run-a", "euro"]), RunA(), euro);
        mixed!.Status.Should().Be(Tokens.StatusMixedCurrency);
        mixed.Combined.Should().BeNull();
        mixed.Summary.Should().Contain("EUR").And.Contain("USD");

        var unknown = Run("unknown", "reversal", RunType.Backtest, 50_000m, currency: null,
            Day(D1, 50_000m, 50_000m), Day(D2, 49_000m, 50_000m));
        var disclosed = await Study(new(["run-a", "unknown"]), RunA(), unknown);
        disclosed!.Status.Should().Be(Tokens.StatusStudied);
        disclosed.Currency.Should().BeNull("one run's currency is not known, so the study does not name one");
        disclosed.Notes.Should().Contain(note => note.StartsWith("At least one run retained no reporting currency"));
    }

    [Fact]
    public async Task MixedModesAndVariantsOfOneStrategy_AreDisclosed()
    {
        var paper = RunB() with { RunType = RunType.Paper, StrategyId = "momentum" };

        var study = await Study(new(["run-a", "run-b"]), RunA(), paper);

        study!.Notes.Should().Contain(note => note.StartsWith("The study mixes simulated and deployed runs (Backtest, Paper)"));
        study.Notes.Should().Contain(note => note.StartsWith("2 runs are of one strategy (momentum)"));
        study.Runs.Single(run => run.RunId == "run-b").RunMode.Should().Be("Paper");
    }

    [Fact]
    public async Task ACoveredCallRun_IsValuedFromItsOptionLayer_AndItsCashIsNotRead()
    {
        // The option layer values the run at 50,000 then 50,400; the underlying account's own
        // snapshots say 50,000 then 49,000 and are not the strategy's value.
        var coveredCall = RunB("covered");
        coveredCall = coveredCall with
        {
            Metrics = coveredCall.Metrics! with
            {
                CoveredCallPerformance = new CoveredCallPerformance(
                    [new CoveredCallEquityObservation(D1, 50_000m), new CoveredCallEquityObservation(D2, 50_400m)], 1, false)
            }
        };

        var study = await Study(new(["run-a", "covered"]), RunA(), coveredCall);

        study!.To.Should().Be(D2);
        study.Equity.Select(point => point.Combined).Should().Equal(150_000m, 152_400m);
        study.Cash!.Reading.Should().Be(Tokens.ReadingUnavailable);
        study.Cash.PeakCombinedCashDrawn.Should().BeNull();
        study.Cash.Detail.Should().Contain("covered");
        study.Runs.Should().OnlyContain(run => run.PeakCashDrawn == null);
    }

    [Theory]
    [InlineData("covered-call-overwrite")]
    [InlineData("covered-call-overwrite:tenant-a:company-a")]
    public async Task ACoveredCallBacktestWithoutItsOptionLayer_StopsTheStudy(string strategyId)
    {
        // Daily snapshots exist, but they value the underlying account only. Adding them would
        // present the stock leg as the whole strategy.
        var legacy = RunB("legacy") with { StrategyId = strategyId };

        var study = await Study(new(["run-a", "legacy"]), RunA(), legacy);

        study!.Status.Should().Be(Tokens.StatusResultUnavailable);
        study.Combined.Should().BeNull();
        study.Cash.Should().BeNull();
        var member = study.Runs.Single(run => run.RunId == "legacy");
        member.Usable.Should().BeFalse();
        member.Detail.Should().Contain("underlying account only");
    }

    [Fact]
    public async Task APaperRunObservedAtAccountLevel_StopsTheStudy_SoOneAccountIsNotCountedTwice()
    {
        // Both paper runs trade in one financial account and each retained that account's whole
        // cash and value. Adding them would count the account twice.
        static StrategyRunEntry AccountLevel(StrategyRunEntry run) => run with
        {
            RunType = RunType.Paper,
            Metrics = run.Metrics! with
            {
                EngineMetadata = run.Metrics.EngineMetadata! with
                {
                    CoverageWarnings = [Meridian.Strategies.Live.LiveRunCoverage.AccountObservationWarning]
                }
            }
        };

        var study = await Study(new(["run-a", "run-b"]), AccountLevel(RunA()), AccountLevel(RunB()));

        study!.Status.Should().Be(Tokens.StatusResultUnavailable);
        study.Combined.Should().BeNull();
        study.Runs.Should().OnlyContain(run => !run.Usable && run.Detail.Contains("whole financial account"));
    }

    [Fact]
    public async Task ARunOutsideTheCallersScope_IsTreatedAsAbsent()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(RunA());
        await store.RecordRunAsync(RunB() with
        {
            ParameterSet = new Dictionary<string, string> { ["workstationTenantId"] = "tenant-b", ["workstationCompanyId"] = "company-b" }
        });

        (await Service(store).StudyAsync(new(["run-a", "run-b"]), Scope)).Should().BeNull();
        (await Service(store).StudyAsync(new(["run-a", "missing"]), Scope)).Should().BeNull();
    }

    [Fact]
    public async Task AnInvalidRequest_IsRefusedBeforeAnyRunIsRead()
    {
        var service = Service(new StrategyRunStore());

        await FluentActions.Awaiting(() => service.StudyAsync(new(["only-one"]), Scope))
            .Should().ThrowAsync<ArgumentException>().WithMessage("Name between 2 and 8 runs*");
        await FluentActions.Awaiting(() => service.StudyAsync(new(["a", "a"]), Scope))
            .Should().ThrowAsync<ArgumentException>().WithMessage("Each run can be named once*");
        await FluentActions.Awaiting(() => service.StudyAsync(new([.. Enumerable.Range(0, 9).Select(i => $"run-{i}")]), Scope))
            .Should().ThrowAsync<ArgumentException>().WithMessage("Name between 2 and 8 runs*");
        await FluentActions.Awaiting(() => service.StudyAsync(new(["a", "b"], SharedCash: -1m), Scope))
            .Should().ThrowAsync<ArgumentException>().WithMessage("Shared cash cannot be negative*");
        await FluentActions.Awaiting(() => service.StudyAsync(new(["a", "b"], [new("c", 10m)]), Scope))
            .Should().ThrowAsync<ArgumentException>().WithMessage("An allocation names a run that is not in the study*");
        await FluentActions.Awaiting(() => service.StudyAsync(new(["a", "b"], [new("a", 0m)]), Scope))
            .Should().ThrowAsync<ArgumentException>().WithMessage("The allocation for run 'a' must be greater than zero*");
    }

    [Fact]
    public async Task Studying_ChangesNoRun()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(RunA());
        await store.RecordRunAsync(RunB());
        var before = await store.GetRunByIdAsync("run-a");

        await Service(store).StudyAsync(new(["run-a", "run-b"], SharedCash: 1m), Scope);

        var after = await store.GetRunByIdAsync("run-a");
        after!.LastLifecycleEvent.Should().Be(before!.LastLifecycleEvent);
        after.EndedAt.Should().Be(before.EndedAt);
        after.Metrics!.Snapshots.Should().HaveCount(5);
        (await ((Meridian.Strategies.Interfaces.IStrategyRepository)store).GetAllRunsAsync().ToListAsync()).Should().HaveCount(2, "a study retains nothing");
    }

    private static StrategyRunPortfolioStudyService Service(StrategyRunStore store) =>
        new(new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService()));

    private static async Task<StrategyRunPortfolioStudyDto?> Study(StrategyRunPortfolioStudyRequest request, params StrategyRunEntry[] runs)
    {
        var store = new StrategyRunStore();
        foreach (var run in runs)
            await store.RecordRunAsync(run);
        return await Service(store).StudyAsync(request, Scope);
    }

    internal static (DateOnly Date, decimal Equity, decimal Cash, (string Symbol, long Quantity)[] Positions) Day(
        DateOnly date,
        decimal equity,
        decimal cash,
        params (string Symbol, long Quantity)[] positions) => (date, equity, cash, positions);

    internal static StrategyRunEntry Run(
        string runId,
        string strategyId,
        RunType runType,
        decimal capital,
        params (DateOnly Date, decimal Equity, decimal Cash, (string Symbol, long Quantity)[] Positions)[] days) =>
        Run(runId, strategyId, runType, capital, "USD", days);

    internal static StrategyRunEntry Run(
        string runId,
        string strategyId,
        RunType runType,
        decimal capital,
        string? currency,
        params (DateOnly Date, decimal Equity, decimal Cash, (string Symbol, long Quantity)[] Positions)[] days)
    {
        var snapshots = days
            .Select(day => new PortfolioSnapshot(
                new DateTimeOffset(day.Date.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
                day.Date,
                day.Cash,
                MarginBalance: 0m,
                LongMarketValue: 0m,
                ShortMarketValue: 0m,
                TotalEquity: day.Equity,
                DailyReturn: 0m,
                Positions: day.Positions.ToDictionary(
                    static position => position.Symbol,
                    static position => new Position(position.Symbol, position.Quantity, 100m, 0m, 0m)),
                Accounts: new Dictionary<string, FinancialAccountSnapshot>(),
                DayCashFlows: [])
            {
                FunctionalCurrency = currency
            })
            .ToArray();
        var final = days.Length == 0 ? capital : days[^1].Equity;
        var metrics = new BacktestMetrics(
            InitialCapital: capital,
            FinalEquity: final,
            GrossPnl: final - capital,
            NetPnl: final - capital,
            TotalReturn: capital == 0m ? 0m : final / capital - 1m,
            AnnualizedReturn: 0m,
            SharpeRatio: 0d,
            SortinoRatio: 0d,
            CalmarRatio: 0d,
            MaxDrawdown: 0m,
            MaxDrawdownPercent: 0m,
            MaxDrawdownRecoveryDays: 0,
            ProfitFactor: double.NaN,
            WinRate: double.NaN,
            TotalTrades: 0,
            WinningTrades: 0,
            LosingTrades: 0,
            TotalCommissions: 0m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: double.NaN,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var from = days.Length == 0 ? D1 : days[0].Date;
        var to = days.Length == 0 ? D5 : days[^1].Date;
        var result = new BacktestResult(
            Request: new BacktestRequest(from, to, ["AAPL"], capital),
            Universe: new HashSet<string> { "AAPL" },
            Snapshots: snapshots,
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new global::Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.Zero,
            TotalEventsProcessed: 0,
            EngineMetadata: new BacktestEngineMetadata(
                runType == RunType.Backtest ? "MeridianNative" : "BrokerPaper",
                ResultKind: days.Length == 0 ? BacktestResultKinds.SummaryOnly : BacktestResultKinds.Full));

        return StrategyRunEntry.Start(strategyId, strategyId, runType) with
        {
            RunId = runId,
            StartedAt = new DateTimeOffset(from.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero),
            EndedAt = new DateTimeOffset(to.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
            Metrics = result,
            ParameterSet = new Dictionary<string, string>
            {
                ["workstationTenantId"] = "tenant-a",
                ["workstationCompanyId"] = "company-a"
            }
        };
    }
}
