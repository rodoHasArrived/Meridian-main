using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.HoldingsLossStudyTokens;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Expected figures are worked by hand from the moves each test writes, never taken from the
/// service. The base case replays 20 moves at 90%, so the tail is exactly the two worst sessions.
/// </summary>
public sealed class HoldingsLossStudyServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 21, 0, 0, TimeSpan.Zero);
    private static readonly HoldingsLossStudyRequest Twenty = new(20, 0.90m);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-loss-study-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Study_FractionalTailWithTiedLosses_KeepsOriginalEvidence()
    {
        var moves = Enumerable.Range(0, 30).Select(i => i % 2 == 0 ? -0.5 : 1.0).ToArray();
        await WriteAsync("TIE", moves);
        var study = await Service().StudyAsync(Book(Held("TIE", 10, 100)), new(30, 0.95m, Trades: [new("TIE", -5)]));
        study.TailSessions.Should().Be(1.5);
        study.Current!.ValueAtRisk.Should().Be(50);
        study.Current.ExpectedShortfall.Should().BeApproximately(50, 1e-12);
        study.Proposed!.ExpectedShortfall.Should().BeApproximately(25, 1e-12);
        study.WorstDays.Select(row => row.Date).Should().Equal(Sessions(31).Where((_, i) => i % 2 == 1).Reverse().Take(5));
        var legacy = JsonSerializer.Serialize(study with { Distribution = null }, JsonSerializerOptions.Web);
        legacy.Should().NotContain("distribution");
        var reopened = JsonSerializer.Deserialize<HoldingsLossStudyDto>(legacy, JsonSerializerOptions.Web)!;
        reopened.Distribution.Should().BeNull();
        reopened.InputDigest.Should().Be("dc0ed812b9afdc8e0481fbd0141b80bee5de363d05677f2a41ffb315b81c86f6");
        JsonSerializer.Serialize(reopened, JsonSerializerOptions.Web).Should().Be(legacy);
        study.Current.AnnualVolatility.Should().BeApproximately(1210.941497490621, 1e-10);
        study.Current.WorstDate.Should().Be(new DateOnly(2026, 11, 9));
        study.Proposed.AnnualVolatility.Should().BeApproximately(605.4707487453105, 1e-10);
        study.Distribution!.Current.MeanLoss.Value.Should().Be(-25);
        study.Distribution.Current.StandardDeviation.Value.Should().Be(75);
    }

    [Fact]
    public async Task Study_SameSessionsIncludeGainsAndCompareBeforeRounding()
    {
        await WriteAsync("AAA", Enumerable.Repeat(new[] { 0.01, 0.01, 0.01, -0.03 }, 5).SelectMany(x => x).ToArray());
        var book = Book(Held("AAA", 10, 100));
        var request = Twenty with { Trades = [new("AAA", -5)] };
        var study = await Service().StudyAsync(book, request);
        var d = study.Distribution!;
        d.Method.Should().Be("distribution/1");
        d.Sessions.Should().Be(20);
        d.From.Should().Be(Sessions(21)[0]);
        d.To.Should().Be(Sessions(21)[^1]);
        d.CoveredGrossShare.Should().Be(1);
        d.Currency.Should().Be("USD");
        study.Series.Select(p => p.Date).Should().Equal(Sessions(21).Skip(1));
        for (int i = 0; i < 20; i++)
        {
            double move = i % 4 == 3 ? -3 : 1;
            study.Series[i].Change.Should().BeApproximately(move, 1e-10);
            study.Series[i].ProposedChange.Should().BeApproximately(move / 2, 1e-10);
        }
        foreach (var side in new[] { d.Current, d.Proposed! })
        {
            side.MeanLoss.Value.Should().BeApproximately(0, 1e-10);
            side.Skewness.Value.Should().BeApproximately(2 / Math.Sqrt(3), 1e-10);
            side.ExcessKurtosis.Value.Should().BeApproximately(-2d / 3, 1e-10);
        }
        d.Current.StandardDeviation.Value.Should().BeApproximately(Math.Sqrt(3), 1e-10);
        d.Proposed!.StandardDeviation.Value.Should().BeApproximately(Math.Sqrt(3) / 2, 1e-10);
        d.Change!.MeanLoss.Value.Should().BeApproximately(0, 1e-10);
        d.Change.StandardDeviation.Value.Should().BeApproximately(-Math.Sqrt(3) / 2, 1e-10);
        d.Change.Skewness.Value.Should().BeApproximately(0, 1e-12);
        d.Change.ExcessKurtosis.Value.Should().BeApproximately(0, 1e-12);
        var wire = JsonSerializer.Serialize(study, JsonSerializerOptions.Web);
        JsonSerializer.Deserialize<HoldingsLossStudyDto>(wire, JsonSerializerOptions.Web)!.Should().BeEquivalentTo(study);

        var shortStudy = await Service().StudyAsync(Book(Held("AAA", -10, -100)), Twenty);
        shortStudy.Distribution!.Current.Skewness.Value.Should().BeApproximately(-2 / Math.Sqrt(3), 1e-10);
        shortStudy.Distribution.Proposed.Should().BeNull();
        shortStudy.Distribution.Change.Should().BeNull();

        var exit = await Service().StudyAsync(book, Twenty with { Trades = [new("AAA", -10)] });
        exit.Distribution!.Proposed!.StandardDeviation.Value.Should().Be(0);
        double.IsNegative(exit.Distribution.Proposed.MeanLoss.Value!.Value).Should().BeFalse();
        exit.Distribution.Proposed.Skewness.Unavailable.Should().Be("Zero variance");
        exit.Distribution.Change!.ExcessKurtosis.Value.Should().BeNull();

        var unknown = await Service().StudyAsync(book with { Currency = null, PortfolioValue = null }, request);
        unknown.Current!.ExpectedShortfallOfPortfolio.Should().BeNull();
        unknown.Distribution!.Change.Should().BeNull();
        unknown.Distribution.ComparisonUnavailable.Should().Be("Currency unknown");

        // A later session cannot change a study at the same as-of time. A duplicate close is
        // still one session, and the lower sequence must not displace the selected revision.
        var file = Path.Combine(_root, "AAA", "HistoricalBar", "alpha.jsonl");
        foreach (var date in new[] { Sessions(21)[10], new DateOnly(2026, 12, 23) })
        {
            var bar = new HistoricalBar("AAA", date, 300m, 300m, 300m, 300m, 1_000, "alpha", 1,
                PriceBasis: HistoricalPriceBasis.FullyAdjusted);
            await File.AppendAllLinesAsync(file, [JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "AAA", bar, "alpha", 1),
                MarketDataJsonContext.HighPerformanceOptions)]);
        }
        (await Service().StudyAsync(book, request)).Should().BeEquivalentTo(study);
    }

    [Fact]
    public async Task Study_OffsettingPositionsUseRealizedChangesAndRejectUnpairedValues()
    {
        var moves = Moves(20, (3, 0.25), (9, -0.5));
        await WriteAsync("AAA", moves);
        await WriteAsync("BBB", moves);
        var book = Book(Held("AAA", 10, 100), Held("BBB", -10, -100));
        var study = await Service().StudyAsync(book, Twenty with { Trades = [new("BBB", 10)] });
        study.Distribution!.Current.StandardDeviation.Value.Should().Be(0);
        study.Distribution.Current.Skewness.Unavailable.Should().Be("Zero variance");
        study.Distribution.Proposed!.StandardDeviation.Value.Should().BePositive();
        var current = study.Series.Select(x => x.Change).ToArray();
        var after = study.Series.Select(x => x.ProposedChange!.Value).ToArray();
        var badDates = study with { Series = [study.Series[0], .. study.Series.Take(19)] };
        foreach (var invalid in new[]
        {
            HoldingsLossDistribution.Create(study, current, after[1..]),
            HoldingsLossDistribution.Create(study, current, after.Reverse().ToArray()),
            HoldingsLossDistribution.Create(badDates, current, after)
        })
        {
            invalid.Change.Should().BeNull();
            invalid.ComparisonUnavailable.Should().Be("Sessions do not match");
        }
        (await Service().StudyAsync(Book(), Twenty)).Distribution.Should().BeNull();
    }

    [Fact]
    public async Task Study_NumericLimitAffectsOnlyTheDistribution()
    {
        await WriteAsync("AAA", Moves(20, (3, -0.5)));
        var study = await Service().StudyAsync(Book(Held("AAA", 10, 100)), Twenty);
        var series = study.Series.ToArray();
        series[0] = series[0] with { Change = double.MaxValue };
        series[1] = series[1] with { Change = double.Epsilon };
        var distribution = HoldingsLossDistribution.Create(study with { Series = series }, series.Select(p => p.Change).ToArray(), null);
        distribution.Current.MeanLoss.Value.Should().BeNull();
        distribution.Current.Skewness.Unavailable.Should().Be("Outside numeric range");
        study.Current!.ExpectedShortfall.Should().BeApproximately(25, 1e-12);
        JsonSerializer.Serialize(distribution).Should().NotContain("NaN");
    }

    [Fact]
    public async Task Study_LongAndShort_ReportsTheTailItsDriversAndTheTradedAlternative()
    {
        // AAA +10,000 falls 10% on move 5 and 5% on move 9. BBB -5,000 falls 4% then rises 2%.
        // Move 5: -1,000 + 200 = -800. Move 9: -500 - 100 = -600. All other moves are zero.
        await WriteAsync("AAA", Moves(20, (5, -0.10), (9, -0.05)));
        await WriteAsync("BBB", Moves(20, (5, -0.04), (9, 0.02)));
        var book = Book(Held("AAA", 100m, 10_000m), Held("BBB", -50m, -5_000m));

        var study = await Service().StudyAsync(book, Twenty with { Trades = [new("AAA", -50m)] });

        study.Status.Should().Be(Tokens.StatusStudied);
        study.Sessions.Should().Be(20);
        study.TailSessions.Should().BeApproximately(2d, 1e-12);
        study.Reading.Should().Be(Tokens.ReadingSmallSample, "two tail sessions are not a reliable sample");
        study.CoveredGrossShare.Should().Be(1d);
        study.Current!.ExpectedShortfall.Should().BeApproximately(700d, 0.01, "(800 + 600) / 2");
        study.Current.ValueAtRisk.Should().BeApproximately(600d, 0.01);
        study.Current.WorstLoss.Should().BeApproximately(800d, 0.01);
        study.Current.WorstDate.Should().Be(Sessions(21)[5]);
        study.Current.ExpectedShortfallOfPortfolio.Should().BeApproximately(0.007, 1e-6, "700 of 100,000");
        study.Holdings.Single(row => row.Symbol == "AAA").ShortfallContribution.Should().BeApproximately(750d, 0.01, "(1,000 + 500) / 2");
        study.Holdings.Single(row => row.Symbol == "BBB").ShortfallContribution.Should().BeApproximately(-50d, 0.01, "the short gained 200 then lost 100");

        // Selling 50 leaves AAA at 5,000: move 5 is -500 + 200 = -300 and move 9 is -250 - 100 = -350.
        study.Proposed!.ExpectedShortfall.Should().BeApproximately(325d, 0.01);
        study.Proposed.ValueAtRisk.Should().BeApproximately(300d, 0.01);
        study.Holdings.Single(row => row.Symbol == "AAA").ProposedMarketValue.Should().Be(5_000m);

        study.WorstDays.Should().HaveCount(2, "days without a loss are not listed");
        study.WorstDays[0].Change.Should().BeApproximately(-800d, 0.01);
        study.WorstDays[0].ProposedChange.Should().BeApproximately(-300d, 0.01);
        study.WorstDays[0].Moves.Select(move => move.Symbol).Should().Equal("AAA", "BBB");
        study.WorstDays[0].Moves[0].Return.Should().BeApproximately(-0.10, 1e-8);
        study.SourceComparison.Should().BeNull("only one source stores these bars");
        study.Summary.Should().Contain("worst 10% of 20 past sessions").And.Contain("700.00 USD");
    }

    [Fact]
    public async Task Study_HoldingWithoutEnoughHistory_IsLeftOutByNameAndDoesNotShortenTheWindow()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10), (9, -0.05)));
        await WriteAsync("NEW", Moves(8, (3, -0.50)));
        var study = await Service().StudyAsync(
            Book(Held("AAA", 100m, 10_000m), Held("NEW", 10m, 2_000m), Held("NONE", 10m, 8_000m)), Twenty);

        study.Status.Should().Be(Tokens.StatusPartial);
        study.Sessions.Should().Be(20);
        study.Current!.ExpectedShortfall.Should().BeApproximately(750d, 0.01, "only AAA is measured");
        study.CoveredGrossShare.Should().BeApproximately(0.5, 1e-12, "10,000 of 20,000");
        study.Distribution!.CoveredGrossShare.Should().BeApproximately(0.5, 1e-12);
        study.Distribution.Current.MeanLoss.Value.Should().BeApproximately(75, 1e-8);
        study.Summary.Should().Contain("1 of today's 3 holdings");
        study.Holdings.Single(row => row.Symbol == "NEW").Excluded.Should().Contain("9 of the window's 21 dates");
        var none = study.Holdings.Single(row => row.Symbol == "NONE");
        none.Excluded.Should().Contain("No daily bars are stored");
        none.ShortfallContribution.Should().BeNull("an unmeasured holding is not a riskless one");
    }

    [Fact]
    public async Task Study_TradeThatCannotBeMeasured_WithholdsTheComparisonAndKeepsTheHoldings()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10), (9, -0.05)));
        var study = await Service().StudyAsync(Book(Held("AAA", 100m, 10_000m)), Twenty with { Trades = [new("none", 5m)] });

        study.Status.Should().Be(Tokens.StatusStudied);
        study.Current!.ExpectedShortfall.Should().BeApproximately(750d, 0.01);
        study.Proposed.Should().BeNull();
        study.ProposalUnavailable.Should().Contain("NONE");
        study.Distribution!.ComparisonUnavailable.Should().Be(study.ProposalUnavailable);
        study.Distribution.Change.Should().BeNull();
        study.Series.Should().OnlyContain(point => point.ProposedChange == null);
    }

    [Fact]
    public async Task Study_NewSymbolAsAHedge_IsValuedAtItsStoredCloseAndNeverChangesTheHoldings()
    {
        // HDG ends at 100: 100 * (1 - 0) with moves of +10% and -9.0909...% cancelling out.
        await WriteAsync("AAA", Moves(20, (5, -0.10), (9, -0.05)));
        await WriteAsync("HDG", Moves(20, (5, 0.10), (6, 1d / 1.1d - 1d)));
        var study = await Service().StudyAsync(Book(Held("AAA", 100m, 10_000m)), Twenty with { Trades = [new("HDG", 50m)] });

        // HDG adds 5,000: move 5 becomes -1,000 + 500, move 6 becomes -454.55, move 9 stays -500.
        study.Current!.ExpectedShortfall.Should().BeApproximately(750d, 0.01);
        study.Proposed!.ExpectedShortfall.Should().BeApproximately(500d, 0.01);
        var row = study.Holdings.Single(item => item.Symbol == "HDG");
        row.Quantity.Should().Be(0m);
        row.MarketValue.Should().Be(0m);
        row.ProposedMarketValue.Should().BeApproximately(5_000m, 0.01m);
        row.ValuedAt.Should().Be(Tokens.ValuedAtStoredClose);
        row.ValuedOn.Should().Be(Sessions(1)[0]);
    }

    [Fact]
    public async Task Study_TryingATradeOnAnUnmeasuredBook_GivesNoFigureInsteadOfAZeroLoss()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10)));
        var study = await Service().StudyAsync(Book(Held("NONE", 10m, 5_000m)), Twenty with { Trades = [new("AAA", 10m)] });
        study.Status.Should().Be(Tokens.StatusUnavailable);
        study.Current.Should().BeNull();
        study.Proposed.Should().BeNull();
    }

    [Fact]
    public async Task Study_TradesNeverMoveTheHoldingsFigures_WhateverTheirOwnHistoryLooksLike()
    {
        await WriteAsync("AAA", Moves(60, (5, -0.10), (9, -0.05), (50, -0.02)));
        await WriteAsync("NEWA", Moves(25));
        await WriteAsync("NEWB", Moves(25));
        await WriteAsync("COINA", Moves(100, (90, -0.01)), everyDay: true);
        await WriteAsync("COINB", Moves(100), everyDay: true);
        var book = Book(Held("AAA", 100m, 10_000m));
        var request = new HoldingsLossStudyRequest(60, 0.90m);
        var alone = await Service().StudyAsync(book, request);
        alone.Sessions.Should().Be(60);

        var listings = await Service().StudyAsync(book, request with { Trades = [new("NEWA", 1m), new("NEWB", 1m)] });
        listings.Current.Should().Be(alone.Current);
        listings.Proposed.Should().BeNull();
        listings.ProposalUnavailable.Should().Contain("NEWA: It has no stored close on 35 of the 61 dates");

        var coins = await Service().StudyAsync(book, request with { Trades = [new("COINA", 1m), new("COINB", 1m)] });
        coins.Current.Should().Be(alone.Current);
        coins.Proposed.Should().NotBeNull();
        coins.Checks.Should().Contain(check => check.Contains("COINA, COINB is not in the Security Master"));
    }

    [Fact]
    public async Task Study_BookMostlyInCoins_KeepsItsSharesByReplayingTradingWeekdays()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10)));
        await WriteAsync("COINA", Moves(60), everyDay: true);
        await WriteAsync("COINB", Moves(60), everyDay: true);
        var study = await Service().StudyAsync(Book(Held("AAA", 1m, 100m), Held("COINA", 1m, 100m), Held("COINB", 1m, 100m)), Twenty);
        study.Status.Should().Be(Tokens.StatusStudied);
        study.Current!.WorstLoss.Should().BeApproximately(10d, 0.01);

        var coins = await Service().StudyAsync(Book(Held("COINA", 1m, 100m), Held("COINB", 1m, 100m)), Twenty);
        coins.Series.Should().Contain(point => point.Date.DayOfWeek == DayOfWeek.Sunday, "coins on their own trade every day");
    }

    [Fact]
    public async Task Study_ChosenSource_IsReadEvenBeyondTheComparisonLimit_AndItsRealProblemIsReported()
    {
        foreach (var source in new[] { "a", "b", "c", "d", "e" })
            await WriteAsync("MANY", Moves(20, (5, -0.10)), source, basis: source == "e" ? HistoricalPriceBasis.Raw : HistoricalPriceBasis.FullyAdjusted);
        var book = Book(Held("MANY", 100m, 10_000m));
        (await Service().StudyAsync(book, Twenty with { BarSource = "e" })).Holdings.Single().Excluded.Should().Contain("closes are Raw, not adjusted");
        var read = await Service().StudyAsync(book, Twenty with { BarSource = "e", PriceBasis = Tokens.BasisAsTraded });
        read.Current!.WorstLoss.Should().BeApproximately(1_000d, 0.01);
        read.SourceComparison!.Unavailable.Should().Contain("5 sources");
    }

    [Fact]
    public async Task Study_UnheldInstrumentWhoseUnitValueIsUnknown_IsRefused()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("BILL", assetClass: "TreasuryBill");
        await WriteAsync("AAA", Moves(20, (5, -0.10)));
        await WriteAsync("BILL", Moves(20));
        var study = await Service(master).StudyAsync(Book(Held("AAA", 100m, 10_000m)), Twenty with { Trades = [new("BILL", 10_000m)] });
        study.Proposed.Should().BeNull();
        study.ProposalUnavailable.Should().Contain("TreasuryBill that is not held");
    }

    [Fact]
    public async Task Study_TwoSources_ComparesTheSameHoldingsAndSessionsWithoutChoosingOne()
    {
        // The feeds agree except on move 9, where alpha stored -5% and beta stored -8%.
        await WriteAsync("DUAL", Moves(20, (5, -0.10), (9, -0.05)), "alpha");
        await WriteAsync("DUAL", Moves(20, (5, -0.10), (9, -0.08)), "beta");
        await WriteAsync("SOLO", Moves(20, (9, -0.01)), "alpha");
        var book = Book(Held("DUAL", 100m, 10_000m), Held("SOLO", 10m, 1_000m));

        var undecided = await Service().StudyAsync(book, Twenty);
        undecided.Holdings.Single(row => row.Symbol == "DUAL").Excluded.Should().Contain("alpha and beta").And.Contain("Choose which source");
        undecided.SourceComparison!.Sources.Select(side => side.Source).Should().Equal("alpha", "beta");

        var study = await Service().StudyAsync(book, Twenty with { BarSource = "beta" });
        study.Status.Should().Be(Tokens.StatusStudied);
        study.Current!.ExpectedShortfall.Should().BeApproximately(905d, 0.01, "beta's 1,000 and 800 + SOLO's 10");
        study.Holdings.Single(row => row.Symbol == "SOLO").Source.Should().Be("alpha", "it has no other source");

        var comparison = study.SourceComparison!;
        comparison.Unavailable.Should().BeNull();
        comparison.Symbols.Should().Equal("DUAL");
        comparison.LeftOut.Should().Equal("SOLO");
        comparison.Sources[1].PriceBases.Should().Equal("FullyAdjusted");
        comparison.Sources[0].Measure.ExpectedShortfall.Should().BeApproximately(750d, 0.01, "alpha: (1,000 + 500) / 2");
        comparison.Sources[1].Measure.ExpectedShortfall.Should().BeApproximately(900d, 0.01, "beta: (1,000 + 800) / 2");
        comparison.WidestDate.Should().Be(Sessions(21)[9]);
        comparison.WidestDifference.Should().BeApproximately(300d, 0.01);
        comparison.WidestSymbol.Should().Be("DUAL");
        comparison.WidestReturns[1].Should().BeApproximately(-0.08, 1e-8);
    }

    [Fact]
    public async Task Study_SourcesThatAgree_ReportNoDisagreement()
    {
        await WriteAsync("DUAL", Moves(20, (5, -0.10)), "alpha");
        await WriteAsync("DUAL", Moves(20, (5, -0.10)), "beta");
        var study = await Service().StudyAsync(Book(Held("DUAL", 100m, 10_000m)), Twenty with { BarSource = "alpha" });
        study.SourceComparison!.WidestDate.Should().BeNull();
        study.SourceComparison.WidestDifference.Should().BeNull();
    }

    [Fact]
    public async Task Study_InstrumentsPastMovesCannotDescribe_AreLeftOutWithTheReason()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        master.Add("TWIN");
        master.Reassign("TWIN", new DateOnly(2026, 12, 10));
        foreach (var symbol in new[] { "AAA", "EURO", "TWIN", "AAPL270115C00200000" })
            await WriteAsync(symbol, Moves(20, (5, -0.10)));

        var study = await Service(master).StudyAsync(Book(
            Held("AAA", 100m, 10_000m), Held("EURO", 1m, 100m), Held("TWIN", 1m, 100m), Held("AAPL270115C00200000", 1m, 100m)), Twenty);

        study.Holdings.Where(row => row.Excluded is null).Select(row => row.Symbol).Should().Equal("AAA");
        study.Holdings.Single(row => row.Symbol == "EURO").Excluded.Should().Contain("trades in EUR and the book is in USD");
        study.Holdings.Single(row => row.Symbol == "TWIN").Excluded.Should().Contain("named a different security");
        study.Holdings.Single(row => row.Symbol.StartsWith("AAPL", StringComparison.Ordinal)).Excluded.Should().Contain("option");
    }

    [Fact]
    public async Task Study_HoldingThatTradesAtWeekends_IsMeasuredOverTheSameSessionsAsTheRest()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10)));
        await WriteAsync("COIN", [.. Enumerable.Range(0, 60).Select(_ => 0d)], everyDay: true);
        var study = await Service().StudyAsync(Book(Held("AAA", 100m, 10_000m), Held("COIN", 1m, 10_000m)), Twenty);

        study.Status.Should().Be(Tokens.StatusStudied);
        study.Sessions.Should().Be(20);
        study.Series.Should().OnlyContain(point => point.Date.DayOfWeek != DayOfWeek.Saturday && point.Date.DayOfWeek != DayOfWeek.Sunday);
    }

    [Fact]
    public async Task Study_MissingClose_DropsBothMovesThatNeedItInsteadOfJoiningThem()
    {
        await WriteAsync("AAA", Moves(24, (5, -0.10)), omit: 12);
        await WriteAsync("BBB", Moves(24, (5, -0.10)));
        await WriteAsync("CCC", Moves(24, (12, -0.20)));
        var study = await Service().StudyAsync(
            Book(Held("AAA", 1m, 100m), Held("BBB", 1m, 100m), Held("CCC", 1m, 1_000m)), new(24, 0.90m));
        study.Distribution!.SkippedSessions.Should().Be(2);
        study.Distribution.Sessions.Should().Be(22);
        study.Sessions.Should().Be(22);
        study.SkippedSessions.Should().Be(2);
        study.Current!.WorstLoss.Should().BeApproximately(20d, 0.01, "CCC's fall ends on the date AAA has no close for");
    }

    [Fact]
    public async Task Study_WithoutAMark_UsesARecentStoredCloseAndRefusesAnOldOne()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10), (6, 1d / 0.9d - 1d)));
        await WriteAsync("BOND", Moves(20));
        await WriteAsync("OLD", Moves(20), endOffset: 20);
        var study = await Service().StudyAsync(Book(
            Held("AAA", 100m, null), new HoldingsLossPosition("BOND", 1_000m, 0.01m, null), Held("OLD", 1m, null)), Twenty);

        study.Holdings.Single(row => row.Symbol == "AAA").MarketValue.Should().BeApproximately(10_000m, 0.01m);
        study.Holdings.Single(row => row.Symbol == "BOND").MarketValue.Should().BeApproximately(1_000m, 0.01m, "1,000 of face quoted at 100% of par");
        var old = study.Holdings.Single(row => row.Symbol == "OLD");
        old.MarketValue.Should().BeNull();
        old.Excluded.Should().Contain("more than 7 days old");
        study.CoveredGrossShare.Should().BeNull("a holding without a value has no share");
        study.Limitations.Should().Contain(text => text.Contains("latest stored close"));
    }

    [Fact]
    public async Task Study_AsTradedSplit_IsFlaggedAndAdjustedBarsAreNotReadInItsPlace()
    {
        await WriteAsync("SPLT", Moves(20, (5, -0.50)), basis: HistoricalPriceBasis.Raw);
        var book = Book(Held("SPLT", 100m, 10_000m));

        var traded = await Service().StudyAsync(book, Twenty with { PriceBasis = Tokens.BasisAsTraded });
        traded.Checks.Should().ContainSingle().Which.Should().Contain("SPLT moved -50.0%").And.Contain("unadjusted split");
        var adjusted = await Service().StudyAsync(book, Twenty);
        adjusted.Status.Should().Be(Tokens.StatusUnavailable);
        adjusted.Current.Should().BeNull();
        adjusted.Holdings.Single().Excluded.Should().Contain("closes are Raw, not adjusted").And.Contain("not substituted");
    }

    [Fact]
    public async Task Study_AcceptsEitherDeclaredAdjustment_AndAnUndeclaredOneOnlyWhenAsked()
    {
        await WriteAsync("FULL", Moves(20, (5, -0.10)));
        await WriteAsync("SPLT", Moves(20, (5, -0.10)), basis: HistoricalPriceBasis.SplitAdjusted);
        await WriteAsync("BARE", Moves(20, (5, -0.10)), basis: HistoricalPriceBasis.Unknown);
        await WriteAsync("BOTH", Moves(20, (5, -0.10)), basis: HistoricalPriceBasis.Raw, append: HistoricalPriceBasis.FullyAdjusted);
        var book = Book(Held("FULL", 1m, 100m), Held("SPLT", 1m, 100m), Held("BARE", 1m, 100m), Held("BOTH", 1m, 100m));

        var adjusted = await Service().StudyAsync(book, Twenty);
        adjusted.Holdings.Where(row => row.Excluded is null).Select(row => (row.Symbol, row.PriceBasis))
            .Should().Equal(("FULL", "FullyAdjusted"), ("SPLT", "SplitAdjusted"));
        adjusted.Holdings.Single(row => row.Symbol == "BARE").Excluded.Should().Contain("Study prices as stored to include it");
        adjusted.Checks.Should().BeEmpty();

        var stored = await Service().StudyAsync(book, Twenty with { PriceBasis = Tokens.BasisAsStored });
        stored.Holdings.Where(row => row.Excluded is null).Select(row => row.Symbol).Should().Equal("FULL", "SPLT", "BARE");
        stored.Checks.Should().ContainSingle().Which.Should().StartWith("The source of BARE does not declare");
        stored.Holdings.Single(row => row.Symbol == "BOTH").Excluded.Should().Contain("mix price bases", "one series on two bases has no meaningful move between them");
    }

    [Fact]
    public async Task Study_TooFewSessions_GivesNoFigureRatherThanAZeroLoss()
    {
        await WriteAsync("AAA", Moves(12, (5, -0.10)));
        var study = await Service().StudyAsync(Book(Held("AAA", 100m, 10_000m)), Twenty);
        study.Status.Should().Be(Tokens.StatusUnavailable);
        study.Current.Should().BeNull();
        study.Sessions.Should().Be(12);
        study.Summary.Should().Contain("Only 12 sessions");

        await WriteAsync("BBB", Moves(50, (5, -0.10)));
        var strict = await Service().StudyAsync(Book(Held("BBB", 100m, 10_000m)), new(50, 0.99m));
        strict.Current.Should().BeNull("50 sessions hold only half of one 1% tail observation");
    }

    [Fact]
    public async Task Study_SameInputs_HaveTheSameDigest_AndADifferentMoveChangesIt()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10)));
        await WriteAsync("BBB", Moves(20, (5, -0.11)));
        async Task<string?> DigestAsync(string symbol) =>
            (await Service().StudyAsync(Book(Held(symbol, 100m, 10_000m)), Twenty)).InputDigest;
        var first = await DigestAsync("AAA");
        first.Should().HaveLength(64);
        (await DigestAsync("AAA")).Should().Be(first);
        (await DigestAsync("BBB")).Should().NotBe(first);
    }

    [Fact]
    public async Task Study_WhenCancelled_ReturnsNothing()
    {
        await WriteAsync("AAA", Moves(20, (5, -0.10)));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var study = () => Service().StudyAsync(Book(Held("AAA", 1m, 100m)), Twenty, cancelled.Token);
        await study.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Validate_RefusesWhatCannotBeStudied()
    {
        HoldingsLossStudyService.Validate(new()).Should().BeNull();
        HoldingsLossStudyService.Validate(new(19)).Should().Contain("between 20 and 1000");
        HoldingsLossStudyService.Validate(new(Confidence: 0.5m)).Should().Contain("confidence");
        HoldingsLossStudyService.Validate(new(PriceBasis: "raw")).Should().Contain("price basis");
        HoldingsLossStudyService.Validate(new(Trades: [new("AAA", 0m)])).Should().Contain("other than zero");
        HoldingsLossStudyService.Validate(new(Trades: [new("AAA", 1e28m)])).Should().Contain("too large");
        HoldingsLossStudyService.Validate(new(Trades: [new("AAA", 1m), new(" aaa ", 2m)])).Should().Contain("once");
    }

    // ------------------------------------------------------------------ //

    private HoldingsLossStudyService Service(FakeSecurityMaster? master = null) =>
        new(new StrategyBuilderDiscoveryService(_root, new StrategyBuilderReferenceService(master)), new FixedClock(Now));

    private static HoldingsLossPosition Held(string symbol, decimal quantity, decimal? value) => new(symbol, quantity, 1m, value);

    private static HoldingsLossBook Book(params HoldingsLossPosition[] positions) => new(positions, "USD", 100_000m, static _ => null);

    /// <summary><paramref name="count"/> moves, all zero but the ones named (counted from 1).</summary>
    private static double[] Moves(int count, params (int Move, double Return)[] named)
    {
        var moves = new double[count];
        foreach (var (move, value) in named)
            moves[move - 1] = value;
        return moves;
    }

    /// <summary>The last <paramref name="count"/> weekdays up to Friday 2026-12-18, oldest first.</summary>
    private static DateOnly[] Sessions(int count, int endOffset = 0, bool everyDay = false) =>
    [
        .. Enumerable.Range(0, 400).Select(static back => new DateOnly(2026, 12, 18).AddDays(-back))
            .Where(date => everyDay || date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Skip(endOffset).Take(count).Reverse()
    ];

    private async Task WriteAsync(string symbol, double[] moves, string source = "alpha", int endOffset = 0, bool everyDay = false,
        int? omit = null, HistoricalPriceBasis basis = HistoricalPriceBasis.FullyAdjusted, HistoricalPriceBasis? append = null)
    {
        var dates = Sessions(moves.Length + 1, endOffset, everyDay);
        var price = 100m;
        var lines = new List<string>();
        for (var i = 0; i < dates.Length; i++)
        {
            if (i > 0)
                price = Math.Round(price * (1m + (decimal)moves[i - 1]), 12);
            if (i == omit)
                continue;
            var bar = new HistoricalBar(symbol, dates[i], price, price, price, price, 1_000, source, i + 1,
                PriceBasis: append is { } later && i > dates.Length / 2 ? later : basis);
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber),
                MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(_root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.WriteAllLinesAsync(Path.Combine(directory, $"{source}.jsonl"), lines);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
