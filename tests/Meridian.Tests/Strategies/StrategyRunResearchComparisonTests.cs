using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Storage.Operations;
using NSubstitute;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.StrategyRunResearchComparisonTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The comparison is arithmetic over two retained results. Every expected figure below is worked
/// by hand from the fixture, in the comment beside it.
/// </summary>
public sealed class StrategyRunResearchComparisonTests
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");

    // Research: calendar 2024, Monday 1 January to Tuesday 31 December = 262 weekdays.
    // 524 fills, 26,200,000 traded, 13,100 commission on 1,000,000 starting capital.
    //   fills per weekday      524 / 262                    = 2.0
    //   turnover per weekday   26,200,000 / 1,000,000 / 262 = 0.10
    //   average fill           26,200,000 / 524             = 50,000
    //   commission             13,100 / 26,200,000 x 10,000 = 5.0 bps
    //   largest drawdown       0.08
    //   return per weekday     0.131 / 262                  = 0.0005
    internal static StrategyRunEntry Research(string runId = "bt-1") =>
        Run(runId, RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0.131m, maxDrawdown: 0.08m,
            tca: new TcaCostSummary(13_100m, 13_100_000m, 13_100_000m, 26_200_000m, 5.0, 524, 262, 262),
            retainedFillCount: 524);

    // Paper: Monday 2 to Friday 20 November 2026 = 15 weekdays, each fill 200 shares at 250.
    internal static StrategyRunEntry Paper(
        int fills = 75,
        decimal commissionPerFill = 10m,
        decimal maxDrawdown = 0.10m,
        DateOnly? to = null,
        string runId = "paper-1",
        string? parent = "bt-1") =>
        Run(runId, RunType.Paper, new DateOnly(2026, 11, 2), to ?? new DateOnly(2026, 11, 20),
            totalReturn: 0.03m, maxDrawdown: maxDrawdown,
            fills: Fills(fills, 200, 250m, commissionPerFill), parent: parent, summaryOnly: true);

    [Fact]
    public async Task PaperRun_IsReadAgainstItsParentBacktest_PerWeekday()
    {
        // Observed: 75 fills of 50,000 with 10 commission each over 15 weekdays.
        //   fills per weekday      75 / 15                     = 5.0    -> 2.5x, above the 2x bound (4.0)
        //   turnover per weekday   3,750,000 / 1,000,000 / 15  = 0.25   -> 2.5x, above the 2x bound (0.20)
        //   average fill           3,750,000 / 75              = 50,000 -> 1.0x, within 25,000 to 100,000
        //   commission             750 / 3,750,000 x 10,000    = 2.0bps -> 0.4x, below the 0.5x bound (2.5)
        //   largest drawdown       0.10                                 -> above the research maximum 0.08
        //   return per weekday     0.03 / 15                   = 0.002  -> shown, not judged
        var comparison = await Compare(Paper(), Research());

        comparison!.Status.Should().Be(Tokens.StatusCompared);
        comparison.ResearchRunId.Should().Be("bt-1");
        comparison.Observed.Should().Be(new StrategyRunBehaviourWindowDto(
            new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20), 15, 1_000_000m, 75, 3_750_000m));
        comparison.Research.Should().Be(new StrategyRunBehaviourWindowDto(
            new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31), 262, 1_000_000m, 524, 26_200_000m));

        Expect(comparison, "fills-per-day", research: 2m, observed: 5m, ratio: 2.5m, lower: 1m, upper: 4m, Tokens.ReadingAbove);
        Expect(comparison, "turnover-per-day", 0.1m, 0.25m, 2.5m, 0.05m, 0.2m, Tokens.ReadingAbove);
        Expect(comparison, "average-fill-notional", 50_000m, 50_000m, 1m, 25_000m, 100_000m, Tokens.ReadingWithin);
        Expect(comparison, "commission-bps", 5m, 2m, null, null, null, Tokens.ReadingNotJudged);
        Expect(comparison, "max-drawdown", 0.08m, 0.10m, 1.25m, null, 0.08m, Tokens.ReadingAbove);
        Expect(comparison, "return-per-day", 0.0005m, 0.002m, null, null, null, Tokens.ReadingNotJudged);

        comparison.Summary.Should().StartWith("3 of 4 measure(s) that could be read are outside the range set from research");
        comparison.Notes.Should().Contain(note => note.Contains("15 weekday(s) and the backtest 262"));
        comparison.Method.Should().Be(StrategyRunResearchComparisonService.Method);
    }

    [Fact]
    public async Task ObservedExactlyOnABound_IsWithinRange()
    {
        // 60 fills over 15 weekdays = 4.0 per weekday, exactly 2x research.
        // 12.50 commission on 50,000 = 2.5 bps, exactly 0.5x research. Drawdown equal to research.
        var comparison = await Compare(Paper(fills: 60, commissionPerFill: 12.5m, maxDrawdown: 0.08m), Research());

        Measure(comparison!, "fills-per-day").Reading.Should().Be(Tokens.ReadingWithin);
        Measure(comparison!, "commission-bps").Reading.Should().Be(Tokens.ReadingNotJudged);
        Measure(comparison!, "max-drawdown").Reading.Should().Be(Tokens.ReadingWithin);
        comparison!.Summary.Should().StartWith("All 4 measure(s) that could be read are within the range");
    }

    [Fact]
    public async Task ShortWindow_ShowsFiguresButReadsOnlyDrawdown()
    {
        // Monday 2 to Wednesday 4 November = 3 weekdays, 6 fills: below both sample floors.
        var comparison = await Compare(Paper(fills: 6, to: new DateOnly(2026, 11, 4)), Research());

        foreach (var code in new[] { "fills-per-day", "turnover-per-day", "average-fill-notional" })
        {
            var measure = Measure(comparison!, code);
            measure.Reading.Should().Be(Tokens.ReadingSmallSample, code);
            measure.Observed.Should().NotBeNull(code);
        }

        Measure(comparison!, "fills-per-day").Observed.Should().Be(2m, "6 fills over 3 weekdays");
        Measure(comparison!, "max-drawdown").Reading.Should().Be(Tokens.ReadingAbove,
            "a drawdown beyond the research maximum is read however short the window");
        comparison!.Summary.Should().Be(
            "1 of 1 measure(s) that could be read are outside the range set from research: " +
            "Largest fall from a peak, as a fraction of the peak. 3 could not be read.");
    }

    [Fact]
    public async Task ShortWindow_WithDrawdownInsideResearch_IsNotReadAsWithinRange()
    {
        // Three weekdays with a 2% fall against an 8% research maximum: too soon to say it held.
        var comparison = await Compare(Paper(fills: 6, maxDrawdown: 0.02m, to: new DateOnly(2026, 11, 4)), Research());

        Measure(comparison!, "max-drawdown").Reading.Should().Be(Tokens.ReadingSmallSample);
        comparison!.Summary.Should().StartWith("Nothing could be read against research yet");
    }

    [Fact]
    public async Task ThinResearch_IsTooLittleToReadAgainst()
    {
        // A backtest of 4 fills over Monday 1 to Wednesday 3 January 2024 (3 weekdays).
        var research = Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 3),
            totalReturn: 0.01m, maxDrawdown: 0.08m,
            tca: new TcaCostSummary(20m, 100_000m, 100_000m, 200_000m, 1.0, 4, 2, 2), retainedFillCount: 4);

        var comparison = await Compare(Paper(), research);

        foreach (var code in new[] { "fills-per-day", "turnover-per-day", "average-fill-notional" })
        {
            Measure(comparison!, code).Reading.Should().Be(Tokens.ReadingSmallSample, code);
        }

        Measure(comparison!, "commission-bps").Detail.Should().Contain("75 of 75 fills");
    }

    [Fact]
    public async Task Rebates_ReduceCommissionOnBothSides_AndANegativeResearchFigureIsNotJudged()
    {
        // 75 fills each paid a 5.00 rebate: -375 / 3,750,000 x 10,000 = -1.0 bps observed.
        var rebated = await Compare(Paper(commissionPerFill: -5m), Research());
        var observed = Measure(rebated!, "commission-bps");
        observed.Observed.Should().Be(-1m);
        observed.Reading.Should().Be(Tokens.ReadingNotJudged);

        // Research net rebate: -13,100 / 26,200,000 x 10,000 = -5.0 bps. No multiple of that is a range.
        var research = Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0.131m, maxDrawdown: 0.08m,
            tca: new TcaCostSummary(-13_100m, 13_100_000m, 13_100_000m, 26_200_000m, -5.0, 524, 262, 262),
            retainedFillCount: 524);
        var negative = Measure((await Compare(Paper(), research))!, "commission-bps");
        negative.Research.Should().Be(-5m);
        negative.Reading.Should().Be(Tokens.ReadingNotJudged);
        negative.LowerBound.Should().BeNull();
        negative.UpperBound.Should().BeNull();
    }

    [Fact]
    public async Task ReloadedRun_DistinguishesZeroMissingAndLegacyCommissionEvidence()
    {
        var root = Directory.CreateTempSubdirectory("meridian-fee-history-");
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(root.FullName));
            var started = StrategyRunEntry.Start("fee-study", "Fee study", RunType.Paper);
            var fills = Fills(3, 10, 100m, 0m);
            fills[1] = fills[1] with { ObservedCosts = new(1_000m, false) };
            fills[2] = fills[2] with { ObservedCosts = null };
            var result = Paper(fills: 3).Metrics! with { Fills = fills };
            await store.RecordRunAsync(started);
            await store.RecordRunAsync(started.Complete(result));

            var replayed = await new StrategyRunStore(new FileOperationalCaseHistoryStore(root.FullName))
                .GetRunByIdAsync(started.RunId);
            replayed!.Metrics!.Fills.Select(fill => fill.ObservedCosts)
                .Should().Equal(new ObservedFillCostEvidence(1_000m, true), new ObservedFillCostEvidence(1_000m, false), null);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MissingCommissionAndLegacyZero_WithholdTheFullTapeRate()
    {
        var fills = Fills(3, 10, 100m, 0m);
        fills[1] = fills[1] with { ObservedCosts = new(1_000m, false) };
        fills[2] = fills[2] with { ObservedCosts = null };
        var paper = Paper(fills: 3);
        paper = paper with { Metrics = paper.Metrics! with { Fills = fills } };

        var comparison = (await Compare(paper, Research()))!;

        var cost = Measure(comparison, "commission-bps");
        cost.Observed.Should().BeNull();
        cost.Research.Should().Be(5m);
        cost.Reading.Should().Be(Tokens.ReadingUnavailable);
        cost.Detail.Should().Contain("1 of 3 fills");
        Measure(comparison, "fills-per-day").Observed.Should().Be(0.2m);
        comparison.Notes.Should().Contain(note => note.Contains("0.005 per share, minimum 1 per order, uncapped"));
    }

    [Fact]
    public async Task PartialRetainedTape_ShowsKnownFeeEvidenceWithoutComputingTheFullTapeRate()
    {
        var observed = Run("paper", RunType.Paper, new(2026, 11, 2), new(2026, 11, 20), 0m, 0m,
            fills: Fills(2, 10, 100m, 0m), retainedFillCount: 5, parent: "bt-1");

        var measure = Measure((await Compare(observed, Research()))!, "commission-bps");
        measure.Detail.Should().Contain("2 of 5 fills");
        measure.Observed.Should().BeNull();

        var summaryOnly = observed with { Metrics = observed.Metrics! with { Fills = [] } };
        measure = Measure((await Compare(summaryOnly, Research()))!, "commission-bps");
        measure.Detail.Should().Contain("no observed fill rows");
        measure.Observed.Should().BeNull();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 10)]
    public async Task ReportedFees_UseExecutionPrincipalWithoutAssigningACrossCurrencyJudgment(int fee, int expectedRate)
    {
        // A one-contract fill quoted at ten with multiplier 100 has principal 1,000.
        var fill = Fills(1, 1, 10m, fee)[0] with { ObservedCosts = new(1_000m, true) };
        var paper = Paper(fills: 1);
        paper = paper with { Metrics = paper.Metrics! with { Fills = [fill] } };

        var cost = Measure((await Compare(paper, Research()))!, "commission-bps");

        cost.Observed.Should().Be(expectedRate);
        cost.Ratio.Should().BeNull();
        cost.Reading.Should().Be(Tokens.ReadingNotJudged);
    }

    [Fact]
    public async Task SummaryOnlyBacktest_WithNoFillEvidence_IsUnknown_NotZeroFills()
    {
        // An imported result: no fill rows, no retained count, no cost report.
        var research = Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0.131m, maxDrawdown: 0.08m, summaryOnly: true);

        var comparison = await Compare(Paper(), research);

        comparison!.Research!.FillCount.Should().BeNull();
        var frequency = Measure(comparison, "fills-per-day");
        frequency.Research.Should().BeNull();
        frequency.Reading.Should().Be(Tokens.ReadingUnavailable, "an unknown fill count must not make the run look overactive");
        var drawdown = Measure(comparison, "max-drawdown");
        drawdown.Research.Should().BeNull("an imported summary carries a placeholder zero, not a measured drawdown");
        drawdown.Reading.Should().Be(Tokens.ReadingUnavailable,
            "a 10% paper drawdown must not be read as above a research maximum nobody measured");
        drawdown.Detail.Should().StartWith("Research:");
    }

    [Fact]
    public async Task AccountBoundPaperRun_WithholdsItsWholeAccountReturnAndDrawdown()
    {
        // The session trades inside a fund account, so its retained return (3%) and drawdown
        // (10%) describe the whole account. The workspace withholds them; so does this.
        var paper = Paper() with { FundAccountId = Guid.Parse("7d1f3a52-0c4e-4b8a-9a61-2f0e5b8c4d11") };
        StrategyRunReadService.GetRetainedNetPnl(paper).Should().BeNull("the performance read withholds this run");

        var comparison = await Compare(paper, Research());

        comparison!.Status.Should().Be(Tokens.StatusCompared);
        var perDay = Measure(comparison, "return-per-day");
        perDay.Research.Should().Be(0.0005m);
        perDay.Observed.Should().BeNull("a whole-account return is not this run's return");
        perDay.Reading.Should().Be(Tokens.ReadingNotJudged);
        perDay.Detail.Should().Contain("Observed return is withheld");
        var drawdown = Measure(comparison, "max-drawdown");
        drawdown.Observed.Should().BeNull("a whole-account drawdown is not this run's drawdown");
        drawdown.Reading.Should().Be(Tokens.ReadingUnavailable);
        drawdown.Detail.Should().StartWith("Observed:");
        // Activity is measured from the session's own fills and is still read.
        Expect(comparison, "fills-per-day", research: 2m, observed: 5m, ratio: 2.5m, lower: 1m, upper: 4m, Tokens.ReadingAbove);

        StrategyRunResearchComparisonService.ReadRetainedFigures(paper)!.TotalReturn.Should().BeNull();
    }

    [Fact]
    public async Task PaperRunWithoutAFundAccount_KeepsItsReturn()
    {
        var comparison = await Compare(Paper(), Research());

        Measure(comparison!, "return-per-day").Observed.Should().Be(0.002m);
        Measure(comparison!, "max-drawdown").Observed.Should().Be(0.10m);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 0.0005)]
    public async Task LeanImportedResearch_ShowsOnlyAReportedReturn(bool returnReported, double? expected)
    {
        // A Lean import fills absent figures with zero or a fallback. Its return is shown only
        // when the report supplied one, and it never carries a measured drawdown.
        var research = Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: returnReported ? 0.131m : 0m, maxDrawdown: 0.08m,
            leanImport: new ImportedMetricCoverage(StartingCapital: false, TotalReturn: returnReported, SharpeRatio: false));

        var comparison = await Compare(Paper(), research);

        var perDay = Measure(comparison!, "return-per-day");
        perDay.Research.Should().Be((decimal?)expected);
        perDay.Observed.Should().Be(0.002m);
        perDay.Reading.Should().Be(Tokens.ReadingNotJudged);
        if (!returnReported)
            perDay.Detail.Should().Contain("Research return is withheld");
        Measure(comparison!, "max-drawdown").Research.Should().BeNull("a Lean import carries no measured drawdown");
    }

    [Fact]
    public async Task RunThatNeverTraded_ReportsZeroActivity_AndNoFillSizeOrCost()
    {
        var comparison = await Compare(Paper(fills: 0, maxDrawdown: 0m), Research());

        var frequency = Measure(comparison!, "fills-per-day");
        frequency.Observed.Should().Be(0m, "an empty fill list on a run that keeps its rows is a measured zero");
        frequency.Reading.Should().Be(Tokens.ReadingBelow);
        Measure(comparison!, "turnover-per-day").Reading.Should().Be(Tokens.ReadingBelow);
        Measure(comparison!, "average-fill-notional").Observed.Should().BeNull();
        Measure(comparison!, "average-fill-notional").Reading.Should().Be(Tokens.ReadingUnavailable);
        Measure(comparison!, "commission-bps").Observed.Should().BeNull();
        Measure(comparison!, "max-drawdown").Reading.Should().Be(Tokens.ReadingWithin);
    }

    [Fact]
    public async Task ResearchWithoutACostReport_LeavesNotionalMeasuresUnavailable()
    {
        // The backtest dropped its fill rows and kept only the count: 524 fills, no notional.
        var research = Run("bt-1", RunType.Backtest, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31),
            totalReturn: 0.131m, maxDrawdown: 0.08m, retainedFillCount: 524);

        var comparison = await Compare(Paper(), research);

        Measure(comparison!, "fills-per-day").Research.Should().Be(2m);
        Measure(comparison!, "fills-per-day").Reading.Should().Be(Tokens.ReadingAbove);
        var turnover = Measure(comparison!, "turnover-per-day");
        turnover.Research.Should().BeNull();
        turnover.Observed.Should().Be(0.25m);
        turnover.Reading.Should().Be(Tokens.ReadingUnavailable);
        turnover.Detail.Should().StartWith("Research:");
        comparison!.Research!.TradedNotional.Should().BeNull();
    }

    [Fact]
    public async Task LiveRun_FollowsItsParentsToTheBacktest()
    {
        var live = Run("live-1", RunType.Live, new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 27),
            totalReturn: 0m, maxDrawdown: 0m, fills: Fills(10, 200, 250m, 12.5m), parent: "paper-1", summaryOnly: true);

        var comparison = await Compare(live, Paper(), Research());

        comparison!.RunMode.Should().Be("Live");
        comparison.ResearchRunId.Should().Be("bt-1");
        comparison.Status.Should().Be(Tokens.StatusCompared);
    }

    [Fact]
    public async Task DifferentStrategyVersions_AreStated_NotHidden()
    {
        var paper = Paper() with { StrategyArtifactId = "sa1-" + new string('a', 64) };
        var research = Research() with { StrategyArtifactId = "sa1-" + new string('b', 64) };

        var comparison = await Compare(paper, research);

        comparison!.SameStrategyVersion.Should().BeFalse();
        comparison.Notes.Should().Contain(note => note.Contains("different strategy versions"));

        var unversioned = await Compare(Paper(), Research());
        unversioned!.SameStrategyVersion.Should().BeNull();
        unversioned.Notes.Should().Contain(note => note.Contains("unknown whether they ran the same strategy"));
    }

    [Fact]
    public async Task StatusesThatCannotBeCompared_ExplainWhy_AndCarryNoMeasures()
    {
        var backtestOnly = await Compare(Research());
        backtestOnly!.Status.Should().Be(Tokens.StatusNotDeployed);

        var orphan = await Compare(Paper(parent: null), Research());
        orphan!.Status.Should().Be(Tokens.StatusNoResearchRun);

        var open = Paper() with { Metrics = null, EndedAt = null };
        var notRetained = await Compare(open, Research());
        notRetained!.Status.Should().Be(Tokens.StatusObservedUnavailable);
        notRetained.Summary.Should().Contain("retains its result when it ends");

        var emptyResearch = await Compare(Paper(), Research() with { Metrics = null });
        emptyResearch!.Status.Should().Be(Tokens.StatusResearchUnavailable);

        foreach (var comparison in new[] { backtestOnly, orphan, notRetained, emptyResearch })
        {
            comparison.Measures.Should().BeEmpty();
            comparison.Observed.Should().BeNull();
            comparison.Research.Should().BeNull();
        }
    }

    [Fact]
    public async Task NamedResearchRun_MustBeABacktest_AndOverridesTheParent()
    {
        var other = Research("bt-2");
        var service = Service(out _, Paper(), Research(), other, Paper(runId: "paper-2"));

        (await service.GetAsync("paper-1", "bt-2", Scope))!.ResearchRunId.Should().Be("bt-2");
        (await service.GetAsync("paper-1", "paper-2", Scope))!.Status.Should().Be(Tokens.StatusNoResearchRun);
        (await service.GetAsync("paper-1", "missing", Scope)).Should().BeNull();
    }

    [Fact]
    public async Task RunsOfAnotherTenant_AreNotVisible()
    {
        var foreignScope = new Dictionary<string, string>
        {
            ["workstationTenantId"] = "tenant-b",
            ["workstationCompanyId"] = "company-b"
        };
        var foreignPaper = Paper() with { ParameterSet = foreignScope };
        (await Compare(foreignPaper, Research())).Should().BeNull("the run belongs to another tenant");

        var foreignResearch = Research() with { ParameterSet = foreignScope };
        var comparison = await Compare(Paper(), foreignResearch);
        comparison!.Status.Should().Be(Tokens.StatusNoResearchRun, "a parent in another tenant is treated as absent");
        comparison.ResearchRunId.Should().BeNull();
    }

    [Fact]
    public async Task Comparison_WritesNothing()
    {
        var service = Service(out var repository, Paper(), Research());

        await service.GetAsync("paper-1", null, Scope);

        await repository.DidNotReceiveWithAnyArgs().RecordRunAsync(default!, default);
        await repository.DidNotReceiveWithAnyArgs().RecordLifecycleEventAsync(default!, default, default);
    }

    [Theory]
    [InlineData("2026-11-02", "2026-11-06", 5)] // Monday to Friday
    [InlineData("2026-11-02", "2026-11-08", 5)] // the weekend adds none
    [InlineData("2026-11-07", "2026-11-08", 1)] // a weekend alone still divides by one
    [InlineData("2026-11-06", "2026-11-09", 2)] // Friday and Monday
    [InlineData("2024-01-01", "2024-12-31", 262)]
    [InlineData("2026-11-06", "2026-11-02", 5)] // reversed dates
    public void CountWeekdays_CountsMondayToFridayInclusive(string from, string to, int expected) =>
        StrategyRunResearchComparisonService.CountWeekdays(DateOnly.Parse(from), DateOnly.Parse(to))
            .Should().Be(expected);

    private static Task<StrategyRunResearchComparisonDto?> Compare(params StrategyRunEntry[] runs) =>
        Service(out _, runs).GetAsync(runs[0].RunId, null, Scope);

    private static StrategyRunResearchComparisonService Service(out IStrategyRepository repository, params StrategyRunEntry[] runs)
    {
        repository = Substitute.For<IStrategyRepository>();
        repository.GetRunByIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => runs.FirstOrDefault(run => run.RunId == call.Arg<string>()));
        return new StrategyRunResearchComparisonService(repository);
    }

    private static StrategyRunBehaviourMeasureDto Measure(StrategyRunResearchComparisonDto comparison, string code) =>
        comparison.Measures.Single(measure => measure.Code == code);

    private static void Expect(
        StrategyRunResearchComparisonDto comparison,
        string code,
        decimal? research,
        decimal? observed,
        decimal? ratio,
        decimal? lower,
        decimal? upper,
        string reading)
    {
        var measure = Measure(comparison, code);
        measure.Research.Should().Be(research, code);
        measure.Observed.Should().Be(observed, code);
        measure.Ratio.Should().Be(ratio, code);
        measure.LowerBound.Should().Be(lower, code);
        measure.UpperBound.Should().Be(upper, code);
        measure.Reading.Should().Be(reading, code);
    }

    internal static FillEvent[] Fills(int count, long quantity, decimal price, decimal commission) =>
        Enumerable.Range(0, count)
            .Select(index => new FillEvent(
                Guid.NewGuid(), Guid.NewGuid(), "AAPL",
                index % 2 == 0 ? quantity : -quantity, price, commission,
                new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero).AddMinutes(index))
            {
                ObservedCosts = new(Math.Abs((decimal)quantity) * price, true)
            })
            .ToArray();

    internal static StrategyRunEntry Run(
        string runId,
        RunType runType,
        DateOnly from,
        DateOnly to,
        decimal totalReturn,
        decimal maxDrawdown,
        FillEvent[]? fills = null,
        TcaCostSummary? tca = null,
        int? retainedFillCount = null,
        string? parent = null,
        bool summaryOnly = false,
        Guid? fundAccountId = null,
        ImportedMetricCoverage? leanImport = null)
    {
        const decimal capital = 1_000_000m;
        var metrics = new BacktestMetrics(
            InitialCapital: capital,
            FinalEquity: capital * (1m + totalReturn),
            GrossPnl: capital * totalReturn,
            NetPnl: capital * totalReturn,
            TotalReturn: totalReturn,
            AnnualizedReturn: totalReturn,
            SharpeRatio: 0d,
            SortinoRatio: 0d,
            CalmarRatio: 0d,
            MaxDrawdown: capital * maxDrawdown,
            MaxDrawdownPercent: maxDrawdown,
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
        var result = new BacktestResult(
            // Paper and live results are written by the live tracker, which marks its data root.
            Request: new BacktestRequest(from, to, ["AAPL"], capital,
                DataRoot: runType == RunType.Backtest ? "./data" : "live-feed"),
            Universe: new HashSet<string> { "AAPL" },
            Snapshots: [],
            CashFlows: [],
            Fills: fills ?? [],
            Metrics: metrics,
            Ledger: new global::Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.Zero,
            TotalEventsProcessed: 0,
            TcaReport: tca is null ? null : new TcaReport(DateTimeOffset.UnixEpoch, null, tca, [], []),
            EngineMetadata: leanImport is not null
                ? new BacktestEngineMetadata("Lean", ResultKind: BacktestResultKinds.SummaryOnly) { ImportedMetrics = leanImport }
                : new BacktestEngineMetadata(
                    runType == RunType.Backtest ? "MeridianNative" : "BrokerPaper",
                    ResultKind: summaryOnly ? BacktestResultKinds.SummaryOnly : BacktestResultKinds.Full));

        var startedAt = new DateTimeOffset(from.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero);
        var entry = StrategyRunEntry.Start("mean-reversion", "Mean reversion", runType) with
        {
            RunId = runId,
            StartedAt = startedAt,
            EndedAt = new DateTimeOffset(to.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero),
            Metrics = result,
            ParentRunId = parent,
            FundAccountId = fundAccountId,
            ParameterSet = new Dictionary<string, string>
            {
                ["workstationTenantId"] = "tenant-a",
                ["workstationCompanyId"] = "company-a"
            }
        };
        return retainedFillCount is { } count
            ? entry with
            {
                OutputMetadata = new Dictionary<string, string>
                {
                    ["retainedDetail"] = "summary",
                    [StrategyRunEntry.RetainedFillCountMetadataKey] = count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }
            }
            : entry;
    }
}
