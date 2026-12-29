using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// The source comparison reruns one backtest on each stored source's bars alone. Every bar in
/// these fixtures has the same open, high, low and close, costs are zero, and the rule buys the
/// day after a close below 95 and sells three days later, so which source trades, and whether it
/// gains, follows from the closes written in each test.
/// </summary>
public sealed class StrategyBuilderProviderSensitivityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-builder-sources-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 3, 1), 30);

    public StrategyBuilderProviderSensitivityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Study_WhenTwoSourcesDisputeADipEachWay_FindsEachRunsOwnTradeAndTheOppositeResults()
    {
        // ALPHA prints 94 on session 10 where BETA prints 96, so only ALPHA's run buys; it fills
        // at 96 the next day and sells into 95.50, a loss. BETA prints 94 on session 20 where
        // ALPHA prints 96, so only BETA's run buys; it fills at 96 and sells into 100, a gain.
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", LosingDip(dipFor: "ALPHA"));
        await StoreAsync(mixed, "DIP", "BETA", LosingDip(dipFor: "ALPHA"));

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        response.Error.Should().BeNull();
        response.Runs.Should().NotBeNull();
        response.Runs!.Select(run => run.Source).Should().Equal("ALPHA", "BETA");
        response.Runs.Should().OnlyContain(run => run.Status == StrategyBuilderProviderRunStatus.Ran && run.Entries == 1);
        response.Runs[0].Summary!.NetPnl.Should().BeNegative("ALPHA bought at 96 and sold at 95.50");
        response.Runs[1].Summary!.NetPnl.Should().BePositive("BETA bought at 96 and sold at 100");

        var comparison = response.Comparisons.Should().ContainSingle().Subject;
        comparison.Agreement.Should().Be(StrategyBuilderProviderAgreement.DifferentTrades);
        comparison.Should().BeEquivalentTo(new { First = "ALPHA", Second = "BETA", SharedEntries = 0, OnlyInFirst = 1, OnlyInSecond = 1, NetPnlSignDiffers = true });
        comparison.NetPnlDifference.Should().Be(response.Runs[1].Summary!.NetPnl - response.Runs[0].Summary!.NetPnl);

        var prices = comparison.Prices.Should().ContainSingle().Subject;
        prices.SharedDays.Should().Be(30);
        prices.DisputedDays.Should().Be(2, "sessions 10 and 20 are the only closes that differ");
        // |94 - 96| over their average of 95 is 2 / 95 = 210.53 basis points.
        prices.LargestDifferenceBasisPoints.Should().Be(210.53m);
        new[] { prices.FirstClose, prices.SecondClose }.Should().BeEquivalentTo(new decimal?[] { 94m, 96m });
        comparison.Impact!.FirstDisputedClose.Should().Be(new StrategyBuilderProviderCloseObservation(_sessions[10], "X", "DIP", 94m, 96m));
        comparison.Impact.FirstOneSidedEntry.Should().Be(new StrategyBuilderProviderEntryObservation(_sessions[10], "dip", "ALPHA"));
        comparison.Impact.FirstFillDifference.Should().Be(_sessions[11], "the entry decision predates its simulated fill");

        comparison.EntryDifferences.Should().BeEquivalentTo(
            new[]
            {
                new { EntryDate = _sessions[10], TakenBy = "ALPHA", Cause = StrategyBuilderProviderDifferenceCause.PriceDisputedThatDay },
                new { EntryDate = _sessions[20], TakenBy = "BETA", Cause = StrategyBuilderProviderDifferenceCause.PriceDisputedThatDay }
            },
            options => options.WithStrictOrdering());
        response.Warnings.Should().Contain(warning => warning.Contains("makes money on one source and loses it on another"));
    }

    [Fact]
    public async Task Study_RunOnOneSource_MatchesAStoreThatHoldsOnlyThatSource()
    {
        // The oracle is the same engine on a store that never held the other source.
        var mixed = Root("mixed");
        var alone = Root("alone");
        await StoreAsync(mixed, "DIP", "ALPHA", LosingDip(dipFor: "ALPHA"));
        await StoreAsync(mixed, "DIP", "BETA", LosingDip(dipFor: "ALPHA"));
        await StoreAsync(alone, "DIP", "BETA", LosingDip(dipFor: "ALPHA"));
        var request = Request(BuyTheDip("DIP"));

        var study = await Research(mixed).ProviderSensitivityAsync(new(request));
        var restricted = await Service(mixed).RunAsync(request with { BarSources = ["beta"] });
        var expected = await Service(alone).RunAsync(request);

        expected.Summary.Should().NotBeNull();
        restricted.Summary.Should().Be(expected.Summary);
        restricted.Fills.Should().Equal(expected.Fills);
        restricted.DataSources.Should().Equal(new StrategyBuilderDataSource("DIP", "BETA", 30));
        study.Runs!.Single(run => run.Source == "BETA").Summary.Should().Be(expected.Summary);
    }

    [Fact]
    public async Task Backtest_WhenASessionIsStoredFromTwoSources_SaysItWasReplayedTwice()
    {
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", LosingDip(dipFor: "ALPHA"));
        await StoreAsync(mixed, "DIP", "BETA", LosingDip(dipFor: "ALPHA"));

        var asStored = await Service(mixed).RunAsync(Request(BuyTheDip("DIP")));
        var oneSource = await Service(mixed).RunAsync(Request(BuyTheDip("DIP")) with { BarSources = ["ALPHA"] });

        asStored.Warnings.Should().Contain(warning =>
            warning.Contains("DIP was read 60 bars for 30 trading days, so 30 sessions were replayed more than once"));
        oneSource.Warnings.Should().NotContain(warning => warning.Contains("replayed more than once"));
        oneSource.Warnings.Should().Contain(warning => warning.Contains("Only bars stored from ALPHA were read"));
    }

    [Fact]
    public async Task Study_WhenTheSourcesAgree_ReportsIdenticalRunsAndNoDisputedDay()
    {
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", Agreed());
        await StoreAsync(mixed, "DIP", "BETA", Agreed());

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        var comparison = response.Comparisons.Should().ContainSingle().Subject;
        comparison.Agreement.Should().Be(StrategyBuilderProviderAgreement.Identical);
        comparison.Should().BeEquivalentTo(new { SharedEntries = 1, OnlyInFirst = 0, OnlyInSecond = 0, ExitDifferences = 0, NetPnlDifference = 0m, NetPnlSignDiffers = false });
        comparison.Prices.Single().Should().BeEquivalentTo(new { DisputedDays = 0, LargestDifferenceBasisPoints = 0m });
        comparison.EntryDifferences.Should().BeEmpty();
        response.Warnings.Should().Contain(warning => warning.Contains("does not make either right"));
    }

    [Fact]
    public async Task Study_WhenOneSourceHasNoBarOnTheEntryDay_NamesTheMissingBarAsWhatDiffers()
    {
        // BETA has no bar at all for session 10; every close it does have equals ALPHA's.
        var closes = Agreed();
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", closes);
        await StoreAsync(mixed, "DIP", "BETA", closes, skip: 10);

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        var comparison = response.Comparisons.Should().ContainSingle().Subject;
        comparison.Prices.Single().Should().BeEquivalentTo(new { SharedDays = 29, DisputedDays = 0, OnlyInFirst = 1, OnlyInSecond = 0 });
        comparison.Impact!.FirstDisputedClose.Should().BeNull();
        comparison.Impact.FirstOneSidedClose.Should().Be(new StrategyBuilderProviderCloseObservation(_sessions[10], "X", "DIP", 94m, null));
        comparison.EntryDifferences.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { EntryDate = _sessions[10], TakenBy = "ALPHA", Cause = StrategyBuilderProviderDifferenceCause.BarMissingThatDay });
    }

    [Fact]
    public async Task Study_WhenOneSourceHoldsOnlyPartOfTheWindow_SaysTheRunsCoverDifferentHistories()
    {
        // BETA holds sessions 15 onward only, so it never sees the dip on session 10: every
        // close the two share agrees, and the different result is a different window.
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", Agreed());
        await StoreAsync(mixed, "DIP", "BETA", Agreed(), from: 15);

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        var comparison = response.Comparisons.Should().ContainSingle().Subject;
        comparison.Prices.Single().Should().BeEquivalentTo(new { SharedDays = 15, DisputedDays = 0, OnlyInFirst = 15, OnlyInSecond = 0 });
        comparison.EntryDifferences.Should().ContainSingle().Which.Cause.Should().Be(StrategyBuilderProviderDifferenceCause.BarMissingThatDay);
        response.Warnings.Should().Contain(warning =>
            warning.Contains("ALPHA and BETA cover different days for DIP: 15 in both, 15 only in ALPHA, 0 only in BETA"));
        response.Warnings.Should().NotContain(warning => warning.Contains("Settle which source is right for the disputed days"));
    }

    [Fact]
    public async Task Study_CarriesEachSourcesEquityCurveAndTheClosesBehindEachDivergence()
    {
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", LosingDip(dipFor: "ALPHA"));
        await StoreAsync(mixed, "DIP", "BETA", LosingDip(dipFor: "ALPHA"));

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        foreach (var run in response.Runs!)
        {
            run.Equity.Should().NotBeNull();
            run.Equity!.Count.Should().Be(run.EquityDays).And.BeLessThanOrEqualTo(StrategyBuilderResearchService.MaxProviderEquityPoints);
            run.Equity.Select(point => point.Date).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            run.Equity[^1].Equity.Should().Be(run.Summary!.FinalEquity, "the last point is the run's closing value");
        }

        var differences = response.Comparisons!.Single().EntryDifferences;
        var alphaOnly = differences.Single(difference => difference.TakenBy == "ALPHA");
        // Session 10: ALPHA closed at 94 and BETA at 96, 2 / 95 = 210.53 bp, above the 10 bp tolerance.
        alphaOnly.Closes.Should().ContainSingle().Which.Should().Be(
            new StrategyBuilderProviderDayClose("X", "DIP", 94m, 96m, 210.53m, Disputed: true));
        differences.Single(difference => difference.TakenBy == "BETA").Closes!.Single()
            .Should().Be(new StrategyBuilderProviderDayClose("X", "DIP", 96m, 94m, 210.53m, Disputed: true));
    }

    [Fact]
    public async Task Study_WhenOneSourceHasNoBarOnADivergenceDay_RetainsTheOneCloseThereIs()
    {
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", Agreed());
        await StoreAsync(mixed, "DIP", "BETA", Agreed(), from: 15);

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        var difference = response.Comparisons!.Single().EntryDifferences.Single();
        difference.Closes.Should().ContainSingle().Which.Should().Be(
            new StrategyBuilderProviderDayClose("X", "DIP", 94m, null, null, Disputed: false),
            "BETA holds no bar before session 15, so there is no difference to measure and nothing is disputed");
    }

    [Fact]
    public void SampleEvenly_KeepsShortSeriesWholeAndSpreadsLongOnesKeepingBothEnds()
    {
        var points = Enumerable.Range(0, 10).ToArray();

        StrategyBuilderResearchService.SampleEvenly(points, 10).Should().BeSameAs(points);
        StrategyBuilderResearchService.SampleEvenly(points, 4).Should().Equal(0, 3, 6, 9);
        StrategyBuilderResearchService.SampleEvenly(points, 2).Should().Equal(0, 9);
        var act = () => StrategyBuilderResearchService.SampleEvenly(points, 1);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Study_ResponseJson_OmitsNoOverlayFieldsAndReadsBackWithoutThem()
    {
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", LosingDip(dipFor: "ALPHA"));
        await StoreAsync(mixed, "DIP", "BETA", LosingDip(dipFor: "ALPHA"));
        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        var json = JsonSerializer.Serialize(response, StrategyBuilderJsonContext.Default.StrategyBuilderProviderSensitivityResponse);
        json.Should().Contain("\"equity\":[").And.Contain("\"equityDays\":").And.Contain("\"closes\":[");

        // A response written before the overlay existed has neither field and still reads.
        var legacy = new StrategyBuilderProviderRun("ALPHA", StrategyBuilderProviderRunStatus.Ran, [], []);
        var legacyJson = JsonSerializer.Serialize(legacy, StrategyBuilderJsonContext.Default.StrategyBuilderProviderRun);
        legacyJson.Should().NotContain("equity");
        JsonSerializer.Deserialize(legacyJson, StrategyBuilderJsonContext.Default.StrategyBuilderProviderRun)!.Equity.Should().BeNull();
    }

    [Fact]
    public async Task Study_ForwardsAWarningOnlyOneSourcesRunRaised()
    {
        // BETA's own store holds session 5 twice at different prices, so only its run replays a
        // session twice. An identical copy would be one observation and raise nothing.
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", Agreed());
        await StoreAsync(mixed, "DIP", "BETA", Agreed());
        await StoreAsync(mixed, "DIP", "BETA", (source, session) => Agreed()(source, session) + 0.01m, from: 5, to: 5, file: "again");

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        response.Warnings.Should().Contain(warning =>
            warning.StartsWith("BETA: DIP was read 31 bars for 30 trading days, so 1 sessions were replayed more than once"));
        response.Warnings.Should().NotContain(warning => warning.StartsWith("ALPHA: "));
        response.Comparisons!.Single().Impact.Should().BeEquivalentTo(new
        {
            FirstRepeatedSessions = false,
            SecondRepeatedSessions = true,
            Incomplete = true,
            NeedsReview = true
        });
    }

    [Fact]
    public async Task Study_WhenASourceLacksAnInstrument_DoesNotRunItAndSubstitutesNothing()
    {
        var mixed = Root("mixed");
        await StoreAsync(mixed, "DIP", "ALPHA", Flat());
        await StoreAsync(mixed, "DIP", "BETA", Flat());
        await StoreAsync(mixed, "HOLD", "ALPHA", Flat());
        var definition = BuyTheDip("DIP") with
        {
            Instruments = [new() { Alias = "X", Symbol = "DIP" }, new() { Alias = "H", Symbol = "HOLD" }],
            BaseAllocations = [new() { Instrument = "H", Weight = 0.2m }]
        };

        var response = await Research(mixed).ProviderSensitivityAsync(new(Request(definition)));

        response.Error.Should().BeNull();
        var beta = response.Runs!.Single(run => run.Source == "BETA");
        beta.Status.Should().Be(StrategyBuilderProviderRunStatus.IncompleteCoverage);
        beta.MissingSymbols.Should().Equal("HOLD");
        beta.Summary.Should().BeNull();
        response.Runs!.Single(run => run.Source == "ALPHA").Status.Should().Be(StrategyBuilderProviderRunStatus.Ran);
        response.Comparisons.Should().BeEmpty();
        response.Warnings.Should().Contain(warning => warning.Contains("BETA holds no bars for HOLD") && warning.Contains("not substituted"));

        var restricted = await Service(mixed).RunAsync(Request(definition) with { BarSources = ["BETA"] });
        restricted.Summary.Should().BeNull();
        restricted.Error.Should().Contain("No daily bars from BETA are stored for HOLD").And.Contain("not substituted");
    }

    [Fact]
    public async Task Study_WithOneStoredSource_ComparesNothingAndSaysWhy()
    {
        var single = Root("single");
        await StoreAsync(single, "DIP", "ALPHA", Flat());

        var response = await Research(single).ProviderSensitivityAsync(new(Request(BuyTheDip("DIP"))));

        response.Runs.Should().ContainSingle().Which.Status.Should().Be(StrategyBuilderProviderRunStatus.Ran);
        response.Comparisons.Should().BeEmpty();
        response.Warnings.Should().Contain(warning => warning.Contains("came from ALPHA") && warning.Contains("nothing to compare"));
    }

    [Fact]
    public async Task Study_OverLimit_ReturnsInventoryForRetryAndPreservesUnrestrictedBaseline()
    {
        var root = Root("seven");
        string[] names = ["A", "B", "C", "D", "E", "F", "G"];
        foreach (var name in names)
            await StoreAsync(root, "DIP", name, Flat());

        var request = Request(BuyTheDip("DIP"));
        var service = Research(root);
        var refused = await service.ProviderSensitivityAsync(new(request));
        refused.Error.Should().Contain("at most 6");
        refused.Runs.Should().BeNull();
        refused.StoredSources.Should().Equal(names);

        var retry = await service.ProviderSensitivityAsync(new(request, Sources: [" g ", "a"]));
        retry.Error.Should().BeNull();
        retry.StoredSources.Should().Equal(names);
        retry.AsStored.Should().Be(refused.AsStored);
        retry.Runs!.Select(run => run.Source).Should().Equal("A", "G");
        var pair = retry.Comparisons.Should().ContainSingle().Subject;
        pair.Prices.Should().ContainSingle().Which.Should().BeEquivalentTo(new { SharedDays = 30, DisputedDays = 0 });
    }

    [Fact]
    public async Task Study_SealedSubset_CompletesEveryPairAndStillChecksExcludedPartitions()
    {
        var root = Root("sealed");
        string[] names = ["A", "B", "C", "D", "E", "F", "G"];
        foreach (var name in names)
            await StoreAsync(root, "DIP", name, Flat());

        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = root })
            .SealAsync(new ResearchWorkingSetRequest("Seven sources", ["DIP"], _sessions[0], _sessions[^1]), "researcher");
        var backtest = Request(BuyTheDip("DIP")) with { WorkingSetId = manifest.WorkingSetId };
        var selection = new StrategyBuilderProviderSensitivityRequest(backtest, Sources: names[..6]);
        var service = Research(root);

        var result = await service.ProviderSensitivityAsync(selection);
        result.Error.Should().BeNull();
        result.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        result.StoredSources.Should().Equal(names);
        result.Runs.Should().HaveCount(6).And.OnlyContain(run => run.Status == StrategyBuilderProviderRunStatus.Ran);
        result.Comparisons.Should().HaveCount(15).And.OnlyContain(pair => pair.Prices.Single().SharedDays == 30);

        // A restriction never narrows the integrity boundary of the sealed baseline.
        await StoreAsync(root, "DIP", "G", LosingDip("G"));
        var altered = await service.ProviderSensitivityAsync(selection);
        altered.Error.Should().Contain("working set check failed");
        altered.Comparisons.Should().BeNull();
    }

    [Fact]
    public async Task Study_RefusesASourceThatIsNotStoredAndABlankRestriction()
    {
        var single = Root("single");
        await StoreAsync(single, "DIP", "ALPHA", Flat());
        var request = Request(BuyTheDip("DIP"));

        var unknown = await Research(single).ProviderSensitivityAsync(new(request, Sources: ["GAMMA"]));
        unknown.Runs.Should().BeNull();
        unknown.StoredSources.Should().Equal("ALPHA");
        unknown.Error.Should().Contain("GAMMA").And.Contain("Stored sources: ALPHA");

        (await Research(single).ProviderSensitivityAsync(new(request, PriceToleranceBasisPoints: -1m)))
            .Error.Should().Contain("tolerance");
        (await Service(single).RunAsync(request with { BarSources = [] })).Error.Should().Contain("at least one source");
        (await Service(single).RunAsync(request with { BarSources = [" "] })).Error.Should().Contain("cannot be blank");
    }

    [Fact]
    public void Compare_WhenClosesDifferWithinTheTolerance_CountsNoDisputedDayButStillReportsTheWidest()
    {
        // 100.00 against 100.05 is 0.05 / 100.025 = 5.00 basis points: inside a 10 bp tolerance,
        // outside a 4 bp one.
        var day = new DateOnly(2021, 3, 1);
        StrategyBuilderBacktestResponse Run(decimal close) => new(
            new StrategyBuilderValidation(true, []),
            new StrategyBuilderBacktestSummary(1_000m, 1_000m, 0m, 0m, 0m, null, 0m, 0, null, 0m, 0m, 0, 1),
            Trades: [],
            Daily: new StrategyBuilderDailySeries(
                [day],
                new Dictionary<string, IReadOnlyList<double?>>(),
                new Dictionary<string, IReadOnlyList<decimal?>> { ["X"] = [close] }));
        var definition = BuyTheDip("DIP");

        var loose = StrategyBuilderResearchService.Compare("A", Run(100.00m), "B", Run(100.05m), definition, 10m);
        var tight = StrategyBuilderResearchService.Compare("A", Run(100.00m), "B", Run(100.05m), definition, 4m);

        loose.Prices.Single().Should().BeEquivalentTo(new { DisputedDays = 0, LargestDifferenceBasisPoints = 5.00m, LargestDifferenceDate = day });
        tight.Prices.Single().DisputedDays.Should().Be(1);
        loose.Impact!.FirstDisputedClose.Should().BeNull();
        tight.Impact!.FirstDisputedClose.Should().Be(new StrategyBuilderProviderCloseObservation(day, "X", "DIP", 100m, 100.05m));
        loose.Agreement.Should().Be(StrategyBuilderProviderAgreement.Identical);
    }

    [Fact]
    public void Compare_UnorderedInstrumentsAndSessions_PreservesEarliestExactClosesDespiteLargerLaterGaps()
    {
        var definition = BuyTheDip("DIP") with
        {
            Instruments = [new() { Alias = "X", Symbol = "DIP" }, new() { Alias = "Y", Symbol = "hedge" }]
        };
        StrategyBuilderBacktestResponse Run(decimal?[] x, decimal?[] y) => new(
            new StrategyBuilderValidation(true, []),
            new StrategyBuilderBacktestSummary(1_000m, 1_000m, 0m, 0m, 0m, null, 0m, 0, null, 0m, 0m, 0, 4),
            Trades: [],
            Daily: new StrategyBuilderDailySeries(
                [_sessions[4], _sessions[3], _sessions[1], _sessions[2]],
                new Dictionary<string, IReadOnlyList<double?>>(),
                new Dictionary<string, IReadOnlyList<decimal?>> { ["X"] = x, ["Y"] = y }));
        var first = Run([100, 10, 123, null], [100, 75, null, 100.000000000000001m]);
        var second = Run([110, null, 123, 20], [110, 76, 0, 100.000000000000002m]);
        var pair = StrategyBuilderResearchService.Compare("A", first, "B", second, definition, 0m);

        pair.Prices.Last().LargestDifferenceDate.Should().Be(_sessions[4]);
        pair.Impact!.FirstDisputedClose.Should().Be(new StrategyBuilderProviderCloseObservation(
            _sessions[2], "Y", "HEDGE", 100.000000000000001m, 100.000000000000002m));
        pair.Impact.FirstOneSidedClose.Should().Be(new StrategyBuilderProviderCloseObservation(_sessions[1], "Y", "HEDGE", null, 0m));
        pair.Impact.FirstOneSidedEntry.Should().BeNull();

        var contract = StrategyBuilderJsonContext.Default.StrategyBuilderProviderSensitivityResponse;
        var response = new StrategyBuilderProviderSensitivityResponse(new(true, []), 0m, Comparisons: [pair]);
        var wire = JsonSerializer.SerializeToElement(response, contract);
        var impact = wire.GetProperty("comparisons")[0].GetProperty("impact");
        impact.GetProperty("firstDisputedClose").GetProperty("firstClose").GetString().Should().Be("100.000000000000001");
        impact.GetProperty("firstDisputedClose").GetProperty("secondClose").GetString().Should().Be("100.000000000000002");
        impact.GetProperty("firstOneSidedClose").GetProperty("firstClose").ValueKind.Should().Be(JsonValueKind.Null);
        impact.GetProperty("firstOneSidedClose").GetProperty("secondClose").GetString().Should().Be("0");
        wire.Deserialize(contract)!.Comparisons!.Single().Impact.Should().Be(pair.Impact);
    }

    [Fact]
    public void Compare_SharedEntries_KeepsTheFirstDifferentExitSignalAndBothReasonsSeparateFromFills()
    {
        ComposedTrade Trade(int entry, int? exit, string? reason) => new("dip",
            exit is null ? ComposedTradeStatus.Open : ComposedTradeStatus.Closed,
            _sessions[entry], exit is { } day ? _sessions[day] : null, reason,
            exit is { } end ? _sessions[end + 1] : null, exit - entry, 100m, null, 0m, []);
        static StrategyBuilderBacktestResponse Run(params ComposedTrade[] trades) => new(
            new StrategyBuilderValidation(true, []),
            new StrategyBuilderBacktestSummary(1_000m, 1_000m, 0m, 0m, 0m, null, 0m, 0, null, 0m, 0m, 0, 30),
            Trades: trades);
        var first = Run(Trade(10, 13, "time"), Trade(1, 5, "profit"), Trade(20, 23, "time"));
        var second = Run(Trade(10, 13, "stop"), Trade(1, 3, "stop"), Trade(20, null, null));
        var pair = StrategyBuilderResearchService.Compare("A", first, "B", second, BuyTheDip("DIP"), 10m);

        pair.ExitDifferences.Should().Be(3);
        pair.Agreement.Should().Be(StrategyBuilderProviderAgreement.DifferentTrades);
        pair.Impact!.FirstOneSidedEntry.Should().BeNull();
        pair.Impact.FirstDifferentExit.Should().Be(new StrategyBuilderProviderExitObservation(
            "dip", _sessions[1], _sessions[5], "profit", _sessions[3], "stop"));
        pair.Impact.FirstDifferentExit!.Date.Should().Be(_sessions[3]);
        pair.Impact.FirstFillDifference.Should().BeNull();
    }

    private string Root(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// 100 throughout, except: session 10 closes at 94 for <paramref name="dipFor"/> and 96 for
    /// the other source, sessions 11 to 16 close at 96 then 95.50, session 20 closes at 94 for the
    /// other source and 96 for <paramref name="dipFor"/>, and session 21 closes at 96.
    /// </summary>
    private static Func<string, int, decimal> LosingDip(string dipFor) => (source, session) => session switch
    {
        10 => source == dipFor ? 94m : 96m,
        11 => 96m,
        >= 12 and <= 16 => 95.5m,
        20 => source == dipFor ? 96m : 94m,
        21 => 96m,
        _ => 100m
    };

    /// <summary>The series ALPHA has in <see cref="LosingDip"/>, for every source: one dip, on session 10.</summary>
    private static Func<string, int, decimal> Agreed() => (_, session) => LosingDip("ALPHA")("ALPHA", session);

    private static Func<string, int, decimal> Flat() => (_, _) => 100m;

    private static StrategyDefinition BuyTheDip(string symbol) => new()
    {
        Name = "Buy the dip",
        Instruments = [new() { Alias = "X", Symbol = symbol }],
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = "X.close < 95",
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 3" }]
            }
        ]
    };

    private StrategyBuilderBacktestRequest Request(StrategyDefinition definition) =>
        new(definition, _sessions[0], _sessions[^1], MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
            SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private static StrategyBuilderBacktestService Service(string root) =>
        new(_ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(root, new StorageOptions())), root);

    private static StrategyBuilderResearchService Research(string root) => new(Service(root));

    /// <summary>Stores one source's daily bars beside whatever the symbol already has.</summary>
    private async Task StoreAsync(string root, string symbol, string source, Func<string, int, decimal> close, int? skip = null,
        int from = 0, int? to = null, string file = "bars")
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            if (i == skip || i < from || i > (to ?? int.MaxValue))
                continue;
            var price = close(source, i);
            csv.Append(CultureInfo.InvariantCulture, $"{_sessions[i]:yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, symbol, source, HistoricalPriceBasis.Raw);
        var directory = Path.Combine(root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source, bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory, $"{file}_{source.ToLowerInvariant()}_{_sessions[0]:yyyy-MM-dd}.jsonl"), lines);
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
