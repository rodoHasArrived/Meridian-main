using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.HoldingsPeriodReplayTokens;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Share figures are worked by hand. Option figures come from a separate Python Black-Scholes over
/// <c>math.erf</c>, or are exercise values.
/// </summary>
public sealed class HoldingsPeriodReplayServiceTests : IDisposable
{
    // The index put expires at 16:00 in New York on 2027-06-18, exactly half a 365-day year after this.
    private static readonly DateTimeOffset Now = new DateTimeOffset(2027, 6, 18, 20, 0, 0, TimeSpan.Zero).AddDays(-182.5);
    private static readonly DateOnly Monday = new(2020, 3, 2);
    private const string IndexPut = "SPX270618P05000000";
    private const decimal IndexPutPrice = 232.34726721451352m;
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-replay-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Replay_CarriesTodaysValuesThroughThePath_AndFindsTheLowTheEndHides()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 90, 60, 80, 110]);
        await WriteAsync("BBB", Weekdays(5), [50, 50, 55, 40, 40]);
        // 20,000 of AAA today and 5,000 short of BBB. Day 3: -40% of 20,000 and +10% against the short.
        var replay = await Service().ReplayAsync(Book(Held("AAA", 100m, 20_000m), Held("BBB", -100m, -5_000m)), Period(Monday, Monday.AddDays(4)));

        replay.Status.Should().Be(Tokens.StatusReplayed);
        replay.Path.Select(point => point.Change).Should().Equal(0m, -2_000m, -8_500m, -3_000m, 3_000m);
        replay.Current.Should().Be(new HoldingsReplayMeasureDto(
            3_000m, 0.03m, -8_500m, -0.085m, Monday.AddDays(2), 8_500m, Monday, Monday.AddDays(2), Monday.AddDays(4)));
        replay.Holdings.Select(row => row.Change).Should().Equal(2_000m, 1_000m);
        replay.Holdings.Select(row => row.ChangeAtWorst).Should().Equal(-8_000m, -500m);
        replay.Holdings[0].PeriodReturn.Should().BeApproximately(0.10, 1e-12);
        replay.Holdings[0].ReturnAtWorst.Should().BeApproximately(-0.40, 1e-12);
        (replay.Sessions, replay.SkippedSessions, replay.CoveredGrossShare).Should().Be((4, 0, 1m));
        replay.Summary.Should().Be("If 2020-03-02 to 2020-03-06 happened again, today's holdings would gain 3,000.00 USD by the end. At the lowest point, 2020-03-04, they would be down 8,500.00 USD.");
    }

    [Fact]
    public async Task Replay_LargestFall_IsMeasuredFromTheHighNotFromTheStart()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 150, 120, 125, 130]);
        var replay = await Service().ReplayAsync(Book(Held("AAA", 100m, 10_000m)), Period(Monday, Monday.AddDays(4)));
        replay.Current.Should().Be(new HoldingsReplayMeasureDto(3_000m, 0.03m, 0m, 0m, null, 3_000m, Monday.AddDays(1), Monday.AddDays(2), null));
        replay.Holdings[0].ChangeAtWorst.Should().BeNull("the holdings never fell below today's value");
    }

    [Fact]
    public async Task Replay_StartsAndEndsOnTheLastCloseOnOrBeforeEachDate()
    {
        await WriteAsync("AAA", Weekdays(10), [100, 90, 90, 90, 80, 70, 70, 70, 70, 60]);
        // Both dates are Sundays: the closes are Friday's.
        var replay = await Service().ReplayAsync(Book(Held("AAA", 100m, 10_000m)), Period(new(2020, 3, 8), new(2020, 3, 15)));
        (replay.From, replay.To).Should().Be((new DateOnly(2020, 3, 6), new DateOnly(2020, 3, 13)));
        replay.Current!.EndChange.Should().Be(-2_500m, "80 to 60");
    }

    [Fact]
    public async Task Replay_MissingClose_LeavesThatDateOffThePathWithoutChangingLaterFigures()
    {
        var closes = Enumerable.Range(0, 20).Select(i => 100d - i).ToArray();
        await WriteAsync("AAA", Weekdays(20), closes);
        await WriteAsync("BBB", Weekdays(20), closes, omit: 7);
        await WriteAsync("CCC", Weekdays(20), [.. Enumerable.Repeat(100d, 20)]);
        var replay = await Service().ReplayAsync(Book(Held("AAA", 1m, 1_000m), Held("BBB", 1m, 1_000m), Held("CCC", 1m, 1_000m)), Period(Monday, Weekdays(20)[^1]));
        replay.Path.Should().HaveCount(19).And.NotContain(point => point.Date == Weekdays(20)[7]);
        replay.SkippedSessions.Should().Be(1);
        replay.Path.Single(point => point.Date == Weekdays(20)[8]).Change.Should().Be(-160m);
        replay.Current!.EndChange.Should().Be(-380m);
    }

    [Fact]
    public async Task Replay_IndexPut_IsRepricedAsTimePasses_AtTheVolatilityChosen()
    {
        DateOnly[] dates = [Monday, Monday.AddDays(29), Monday.AddDays(73)];
        await WriteAsync("SPX", dates, [2_500, 2_250, 2_000]);
        var book = Book(Option(IndexPut, 1m, IndexPutPrice)) with { ResolveMark = Marks(("SPX", 5_000m)) };

        var calm = await Service().ReplayAsync(book, Period(dates[0], dates[2]));
        calm.Path[1].Change.Should().BeApproximately(27_389.73m, 0.05m, "a 10% fall with 29 days gone");
        calm.Path[2].Change.Should().BeApproximately(71_301.63m, 0.05m, "a 20% fall with 73 days gone");
        calm.Limitations.Should().Contain(text => text.StartsWith("Option volatility is not read from history"));

        var panicked = await Service().ReplayAsync(book, Period(dates[0], dates[2]) with { VolatilityChangePoints = 15m });
        panicked.Path[1].Change.Should().BeApproximately(43_316.98m, 0.05m);
        panicked.Path[2].Change.Should().BeApproximately(76_615.03m, 0.05m);
        panicked.Path[0].Change.Should().Be(0m, "the period starts from today's price");
    }

    [Fact]
    public async Task Replay_OptionThatExpiresOnTheWay_KeepsItsExerciseValueAndIgnoresLaterPrices()
    {
        // The put has 182.5 days left. It is 1,000 in the money at its last close and would be worthless at the end.
        DateOnly[] dates = [Monday, Monday.AddDays(100), Monday.AddDays(182), Monday.AddDays(183), Monday.AddDays(300)];
        await WriteAsync("SPX", dates, [5_000, 4_500, 4_000, 5_500, 6_000]);
        var replay = await Service().ReplayAsync(
            Book(Option(IndexPut, 1m, IndexPutPrice)) with { ResolveMark = Marks(("SPX", 5_000m)) }, Period(dates[0], dates[^1]));

        var exercised = 100m * (1_000m - IndexPutPrice);
        replay.Path[^1].Change.Should().BeApproximately(exercised, 0.05m);
        replay.Path[3].Change.Should().BeApproximately(exercised, 0.05m);
        replay.Holdings.Single().ExpiresOn.Should().Be(new DateOnly(2027, 6, 18));
        replay.Methodology.Should().Contain(text => text.StartsWith("An option that expires during the period"));
    }

    [Fact]
    public async Task Replay_HoldingWithNoHistoryThen_IsLeftOutUntilAStandInIsNamed_AndItsOptionsFollowTheStandIn()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 100, 100, 100, 90]);
        await WriteAsync("OLD", Weekdays(5), [10, 9, 8, 6, 5]);
        await WriteAsync("SPX", [new(2026, 12, 17), new(2026, 12, 18)], [5_000, 5_000]);
        var book = Book(Held("AAA", 100m, 10_000m), Held("SPX", 1m, 5_000m), Option(IndexPut, 1m, IndexPutPrice));

        var without = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)));
        without.Status.Should().Be(Tokens.StatusPartial);
        without.Current!.EndChange.Should().Be(-1_000m);
        without.Holdings.Where(row => row.LeftOut == Tokens.LeftOutHistory).Select(row => row.Symbol).Should().Equal("SPX", IndexPut);
        without.Holdings[1].Excluded.Should().Be("Its stored closes start on 2026-12-17, after the period does.");
        without.Holdings[2].Excluded.Should().StartWith("What it follows, SPX: ");
        without.CoveredGrossShare.Should().BeApproximately(10_000m / (15_000m + 100m * IndexPutPrice), 0.0001m);

        var with = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)) with { StandIns = [new("spx", "old")] });
        with.Status.Should().Be(Tokens.StatusReplayed);
        with.Holdings[1].Should().Match<HoldingsReplayHoldingDto>(row => row.StandIn == "OLD" && row.Change == -2_500m && row.Underlying == "SPX");
        with.Holdings[2].StandIn.Should().Be("OLD");
        // Half of 5,000 is 2,500 below the strike. Deep in the money it is worth about the discounted strike less the price.
        with.Holdings[2].Change.Should().BeApproximately(100m * (5_000m * (decimal)Math.Exp(-0.04 * 178.5 / 365d) - 2_500m - IndexPutPrice), 5m);

        var missing = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)) with { StandIns = [new("SPX", "NONE"), new("ZZZ", "OLD")] });
        missing.Holdings[1].Excluded.Should().StartWith("Its stand-in NONE: No daily bars are stored");
        missing.Checks.Should().Contain(text => text.StartsWith("The stand-in for SPX (NONE), ZZZ (OLD) had no effect"));
    }

    [Fact]
    public async Task Search_FindsTheStretchThatHurtsTheseHoldings_NotTheOneTheMarketFellMost()
    {
        // The long loses 20% early; the short, twice its size, is hurt by the 30% rise later.
        double[] prices = [100, 100, 90, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80, 80];
        double[] rising = [100, 100, 100, 100, 100, 100, 100, 100, 100, 100, 115, 130, 130, 130, 130, 130, 130, 130, 130, 130, 130, 130];
        await WriteAsync("LONG", Weekdays(22), prices);
        await WriteAsync("SHRT", Weekdays(22), rising);
        var dates = Weekdays(22);

        var replay = await Service().ReplayAsync(Book(Held("LONG", 100m, 10_000m), Held("SHRT", -100m, -20_000m)), new(StretchSessions: 2, SearchSessions: 21));

        replay.Search!.Compared.Should().Be(20, "21 moves hold 20 stretches of two");
        replay.Search.Worst.Select(stretch => (stretch.From, stretch.To, stretch.Change, stretch.MainSymbol)).Should().Equal(
            (dates[9], dates[11], -6_000m, "SHRT"),
            (dates[1], dates[3], -2_000m, "LONG"));
        (replay.From, replay.To, replay.Current!.EndChange).Should().Be((dates[9], dates[11], -6_000m));
        replay.Path.Select(point => point.Change).Should().Equal(0m, -3_000m, -6_000m);
        replay.Summary.Should().StartWith("The costliest 2 sessions in a row were");
    }

    [Fact]
    public async Task Search_ATradeCanMoveTheWorstStretch_ButNeverTheHoldingsNow()
    {
        await WriteAsync("LONG", Weekdays(22), Steps(22, (3, 0.80)));
        await WriteAsync("SHRT", Weekdays(22), Steps(22, (12, 1.30)));
        var dates = Weekdays(22);
        var book = Book(Held("LONG", 100m, 10_000m)) with { ResolveMark = Marks(("SHRT", 100m)) };
        var request = new HoldingsPeriodReplayRequest(StretchSessions: 5, SearchSessions: 21);

        var alone = await Service().ReplayAsync(book, request);
        var hedged = await Service().ReplayAsync(book, request with { Trades = [new("SHRT", -100m)] });

        hedged.Current.Should().Be(alone.Current);
        hedged.Search!.Worst.Select(stretch => (stretch.From, stretch.Change)).Should().Equal(alone.Search!.Worst.Select(stretch => (stretch.From, stretch.Change)));
        hedged.Search.Worst[0].Change.Should().Be(-2_000m);
        hedged.Search.Worst[0].ProposedChange.Should().Be(-2_000m, "the short does nothing for this stretch");
        hedged.Search.WorstAfterTrades!.Change.Should().Be(0m);
        hedged.Search.WorstAfterTrades.ProposedChange.Should().Be(-3_000m, "the short creates a worse stretch of its own");
        hedged.Search.WorstAfterTrades.MainSymbol.Should().Be("SHRT");
        hedged.Search.WorstAfterTrades.To.Should().BeOnOrAfter(dates[12]);
        alone.Search.WorstAfterTrades.Should().BeNull();
    }

    [Fact]
    public async Task Search_WhenNoStretchLosesMoney_SaysSoInsteadOfInventingOne()
    {
        await WriteAsync("AAA", Weekdays(25), [.. Enumerable.Range(0, 25).Select(i => 100d + i)]);
        var replay = await Service().ReplayAsync(Book(Held("AAA", 100m, 10_000m)), new(StretchSessions: 5, SearchSessions: 24));
        replay.Status.Should().Be(Tokens.StatusReplayed);
        replay.Current.Should().BeNull();
        replay.Search!.Worst.Should().BeEmpty();
        replay.Summary.Should().StartWith("No 5-session stretch between 2020-03-02 and");
    }

    [Fact]
    public async Task Search_WhenOnlyTheTradesLoseMoney_ShowsTheStretchTheyCreate()
    {
        await WriteAsync("AAA", Weekdays(25), Steps(25, (10, 1.5)));
        var replay = await Service().ReplayAsync(Book(Held("AAA", 100m, 10_000m)), new(StretchSessions: 5, SearchSessions: 24, Trades: [new("AAA", -300m)]));
        replay.Search!.Worst.Should().BeEmpty();
        replay.Current!.EndChange.Should().Be(5_000m);
        replay.Proposed!.EndChange.Should().Be(-10_000m, "200 short at 100 when the price rises by half");
        replay.Summary.Should().StartWith("No 5-session stretch between").And.EndWith("would lose 10,000.00 USD.");
    }

    [Fact]
    public async Task Search_SaysWhatItCouldNotLookThrough()
    {
        // GAPS stops 5 sessions before the others, within the tenth that may be missing.
        await WriteAsync("AAA", Weekdays(100), Steps(100, (3, 0.9)));
        await WriteAsync("BBB", Weekdays(100), Steps(100, (3, 0.9)));
        await WriteAsync("GAPS", Weekdays(95), Steps(95, (3, 0.9)), omit: 50);
        var replay = await Service().ReplayAsync(Book(Held("AAA", 1m, 100m), Held("BBB", 1m, 100m), Held("GAPS", 1m, 100m)), new(StretchSessions: 5, SearchSessions: 99));
        replay.Checks.Should().Contain($"The latest close every holding has is {Weekdays(95)[^1]:yyyy-MM-dd}, where the closes of GAPS end. Anything since then was not looked through.");
        replay.Checks.Should().Contain(text => text.StartsWith("7 of 95 stretches were not compared"), "five end after GAPS does, and two touch its gap");
    }

    [Fact]
    public async Task Replay_WithoutHoldings_ARefusedTradeIsNotReportedAsNoChange()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 100, 100, 100, 90]);
        var replay = await Service().ReplayAsync(Book() with { ResolveMark = Marks(("AAA", 100m), ("NEW", 10m)) },
            Period(Monday, Monday.AddDays(4)) with { Trades = [new("AAA", 10m), new("NEW", 5m)] });
        replay.Status.Should().Be(Tokens.StatusUnavailable);
        replay.Current.Should().BeNull();
        replay.ProposalUnavailable.Should().Contain("NEW: No daily bars are stored");
    }

    [Fact]
    public async Task Replay_OnExpiryDay_UsesThatDaysClose_WhateverHourItRuns()
    {
        // Monday 14 June; the put expires on Friday 18 June, when the replayed close is 20% down.
        await WriteAsync("SPX", Weekdays(5), [5_000, 5_000, 5_000, 5_000, 4_000]);
        foreach (var hour in new[] { 14, 22 })
        {
            var now = new DateTimeOffset(2027, 6, 14, hour, 0, 0, TimeSpan.Zero);
            var replay = await Service(now: now).ReplayAsync(Book(Option(IndexPut, 1m, 40m)) with { ResolveMark = Marks(("SPX", 5_000m)) }, Period(Monday, Monday.AddDays(4)));
            replay.Current!.EndChange.Should().BeApproximately(100m * (1_000m - 40m), 0.05m);
            replay.Holdings.Single().ExpiresOn.Should().Be(new DateOnly(2027, 6, 18));
        }
    }

    [Fact]
    public async Task Replay_TradeOnASymbolHeldTwice_IsCountedOnce()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 100, 100, 100, 90]);
        var replay = await Service().ReplayAsync(Book(Held("AAA", 100m, 10_000m), Held("AAA", 50m, 5_000m)), Period(Monday, Monday.AddDays(4)) with { Trades = [new("AAA", -50m)] });
        replay.Proposed!.EndChange.Should().Be(-1_000m);
    }

    [Fact]
    public async Task Replay_TradeThatCannotBeReplayed_IsRefusedAndHoldingsStayAsTheyWere()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 100, 100, 100, 90]);
        await WriteAsync("GAPS", Weekdays(5), [100, 100, 100, 100, 90], omit: 2);
        var book = Book(Held("AAA", 100m, 10_000m)) with { ResolveMark = Marks(("GAPS", 10m)) };
        var replay = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)) with { Trades = [new("GAPS", 5m), new("AAA", -50m)] });
        replay.Status.Should().Be(Tokens.StatusReplayed, "every holding is in the figures");
        replay.Current!.EndChange.Should().Be(-1_000m);
        replay.Proposed.Should().BeNull();
        replay.ProposalUnavailable.Should().Contain("GAPS: It has no stored close on 1 of the 5 dates");
    }

    [Fact]
    public async Task Replay_WhatCannotBeReplayed_IsNamedWithTheKindOfReason()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        master.Add("TWIN");
        master.Reassign("TWIN", new DateOnly(2021, 1, 4));
        foreach (var symbol in new[] { "AAA", "EURO", "TWIN", "NOMARK" })
            await WriteAsync(symbol, Weekdays(5), [100, 100, 100, 100, 90]);
        await WriteAsync("GONE", Weekdays(3), [100, 100, 100]);

        var replay = await Service(master).ReplayAsync(Book(
            Held("AAA", 100m, 10_000m), Held("EURO", 1m, 100m), Held("TWIN", 1m, 100m), Held("NOMARK", 1m, null), Held("GONE", 1m, 100m)),
            Period(Monday, Monday.AddDays(20)));

        // Stored closes end on 6 March, more than a week before the period does.
        replay.Status.Should().Be(Tokens.StatusUnavailable);
        replay.Current.Should().BeNull("nothing measured is not no loss");

        replay = await Service(master).ReplayAsync(Book(
            Held("AAA", 100m, 10_000m), Held("EURO", 1m, 100m), Held("TWIN", 1m, 100m), Held("NOMARK", 1m, null), Held("GONE", 1m, 100m)),
            Period(Monday, Monday.AddDays(4)));
        replay.Holdings.ToDictionary(row => row.Symbol, row => row.LeftOut).Should().Equal(new Dictionary<string, string?>
        {
            ["AAA"] = null,
            ["EURO"] = Tokens.LeftOutPricing,
            ["TWIN"] = Tokens.LeftOutHistory,
            ["NOMARK"] = Tokens.LeftOutPricing,
            ["GONE"] = Tokens.LeftOutHistory
        });
        replay.Holdings.Single(row => row.Symbol == "TWIN").Excluded.Should().Contain("named a different security on 2020-03-02");
        replay.CoveredGrossShare.Should().BeNull("a holding without a value has no share");
        replay.Current!.EndChange.Should().Be(-1_000m);
    }

    [Fact]
    public async Task Replay_ProvidersThatDisagree_AreShownSideBySideAndNoneIsChosen()
    {
        await WriteAsync("DUAL", Weekdays(5), [100, 100, 100, 100, 90], "alpha");
        await WriteAsync("DUAL", Weekdays(5), [100, 100, 100, 100, 80], "beta");
        var book = Book(Held("DUAL", 100m, 10_000m));

        var unchosen = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)));
        unchosen.Current.Should().BeNull();
        unchosen.Holdings.Single().Excluded.Should().Contain("Choose which source to read");
        unchosen.Holdings.Single().StoredSources.Should().Equal("alpha", "beta");

        var replay = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)) with { BarSource = "beta" });
        replay.Current!.EndChange.Should().Be(-2_000m);
        replay.Holdings.Single().SourceMoves.Select(move => (move.Source, Math.Round(move.Return!.Value, 6))).Should().Equal(("alpha", -0.1), ("beta", -0.2));
        replay.Checks.Should().ContainSingle(text => text.StartsWith("Providers disagree about DUAL") && text.EndsWith("The figures read beta."));
    }

    [Fact]
    public async Task Replay_UndeclaredBasisIsRefusedUnlessAskedFor_AndASplitSizedMoveIsFlagged()
    {
        await WriteAsync("BARE", Weekdays(5), [100, 100, 50, 50, 50], basis: HistoricalPriceBasis.Unknown);
        var book = Book(Held("BARE", 100m, 10_000m));
        (await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)))).Status.Should().Be(Tokens.StatusUnavailable);

        var stored = await Service().ReplayAsync(book, Period(Monday, Monday.AddDays(4)) with { PriceBasis = HoldingsLossStudyTokens.BasisAsStored });
        stored.Checks.Should().Contain(text => text.StartsWith("The source of BARE does not declare"));
        stored.Checks.Should().Contain(text => text.StartsWith("BARE moved -50.0% from 2020-03-03 to 2020-03-04"));
    }

    [Fact]
    public async Task Replay_TooManyOptionValues_IsRefusedRatherThanLeftRunning()
    {
        await WriteAsync("SPX", Weekdays(1_000), [.. Enumerable.Repeat(5_000d, 1_000)]);
        var put = Option(IndexPut, 1m, IndexPutPrice);
        var book = Book([.. Enumerable.Repeat(put, 400)]) with { ResolveMark = Marks(("SPX", 5_000m)) };
        var search = await Service().ReplayAsync(book, new(StretchSessions: 21, SearchSessions: 900));
        search.Status.Should().Be(Tokens.StatusUnavailable);
        search.Summary.Should().Contain("more than one search may calculate");
    }

    [Fact]
    public async Task Replay_SameInputs_HaveTheSameDigest_AndACloseThatChangesTheSearchChangesIt()
    {
        await WriteAsync("AAA", Weekdays(25), Steps(25, (3, 0.9)));
        await WriteAsync("BBB", Weekdays(25), Steps(25, (3, 0.9), (20, 1.01)));
        async Task<string?> DigestAsync(string symbol) =>
            (await Service().ReplayAsync(Book(Held(symbol, 100m, 10_000m)), new(StretchSessions: 2, SearchSessions: 24))).InputDigest;
        var first = await DigestAsync("AAA");
        first.Should().HaveLength(64);
        (await DigestAsync("AAA")).Should().Be(first);
        (await DigestAsync("BBB")).Should().NotBe(first);
    }

    [Fact]
    public async Task Replay_WhenCancelled_ReturnsNothing()
    {
        await WriteAsync("AAA", Weekdays(5), [100, 100, 100, 100, 90]);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var replay = () => Service().ReplayAsync(Book(Held("AAA", 1m, 100m)), Period(Monday, Monday.AddDays(4)), cancelled.Token);
        await replay.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Validate_RefusesWhatCannotBeReplayed()
    {
        var dates = Period(Monday, Monday.AddDays(4));
        HoldingsPeriodReplayService.Validate(dates).Should().BeNull();
        HoldingsPeriodReplayService.Validate(new(StretchSessions: 21)).Should().BeNull();
        HoldingsPeriodReplayService.Validate(new()).Should().Contain("first and last date");
        HoldingsPeriodReplayService.Validate(dates with { StretchSessions = 5 }).Should().Contain("not both");
        HoldingsPeriodReplayService.Validate(dates with { To = Monday }).Should().Contain("end after it starts");
        HoldingsPeriodReplayService.Validate(dates with { To = Monday.AddDays(1_501) }).Should().Contain("at most");
        HoldingsPeriodReplayService.Validate(new(StretchSessions: 1)).Should().Contain("between 2 and 252");
        HoldingsPeriodReplayService.Validate(new(StretchSessions: 60, SearchSessions: 30)).Should().Contain("at least as long");
        HoldingsPeriodReplayService.Validate(dates with { PriceBasis = "raw" }).Should().Contain("price basis");
        HoldingsPeriodReplayService.Validate(dates with { StandIns = [new("AAA", " aaa ")] }).Should().Contain("itself");
        HoldingsPeriodReplayService.Validate(dates with { StandIns = [new(IndexPut, "AAA")] }).Should().Contain("not an option");
        HoldingsPeriodReplayService.Validate(dates with { StandIns = [new("AAA", "BBB"), new("aaa", "CCC")] }).Should().Contain("one stand-in");
        HoldingsPeriodReplayService.Validate(dates with { Trades = [new("AAA", 0m)] }).Should().Contain("other than zero");
    }

    // ------------------------------------------------------------------ //

    private HoldingsPeriodReplayService Service(FakeSecurityMaster? master = null, DateTimeOffset? now = null) =>
        new(new StrategyBuilderDiscoveryService(_root, new StrategyBuilderReferenceService(master)), new FixedClock(now ?? Now));

    private static HoldingsPeriodReplayRequest Period(DateOnly from, DateOnly to) => new(from, to);

    private static HoldingsScenarioPosition Held(string symbol, decimal quantity, decimal? value) => new(symbol, quantity, 1m, value);

    private static HoldingsScenarioPosition Option(string symbol, decimal contracts, decimal price) => new(symbol, contracts, 100m, contracts * 100m * price);

    private static HoldingsScenarioBook Book(params HoldingsScenarioPosition[] positions) => new(positions, "USD", 100_000m, static _ => null);

    private static Func<string, ScenarioMark?> Marks(params (string Symbol, decimal Price)[] marks) =>
        symbol => marks.Where(mark => mark.Symbol == symbol).Select(mark => (ScenarioMark?)new ScenarioMark(mark.Price, null)).FirstOrDefault();

    /// <summary>The first <paramref name="count"/> weekdays from Monday 2020-03-02.</summary>
    private static DateOnly[] Weekdays(int count) =>
        [.. Enumerable.Range(0, count * 2 + 7).Select(static i => Monday.AddDays(i)).Where(static date => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(count)];

    /// <summary>Closes of 100 that are multiplied by a factor from the named index on.</summary>
    private static double[] Steps(int count, params (int At, double Factor)[] named) =>
        [.. Enumerable.Range(0, count).Select(i => named.Where(step => i >= step.At).Aggregate(100d, static (price, step) => price * step.Factor))];

    private async Task WriteAsync(string symbol, DateOnly[] dates, double[] closes, string source = "alpha", int? omit = null,
        HistoricalPriceBasis basis = HistoricalPriceBasis.FullyAdjusted)
    {
        var lines = dates.Zip(closes).Select((day, i) => (day, i)).Where(item => item.i != omit).Select(item =>
        {
            var price = (decimal)item.day.Second;
            var bar = new HistoricalBar(symbol, item.day.First, price, price, price, price, 1_000, source, item.i + 1, PriceBasis: basis);
            return JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, source, bar.SequenceNumber), MarketDataJsonContext.HighPerformanceOptions);
        });
        var directory = Path.Combine(_root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.WriteAllLinesAsync(Path.Combine(directory, $"{source}.jsonl"), lines);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
