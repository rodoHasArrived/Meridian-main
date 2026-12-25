using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Xunit;
using RecordTokens = Meridian.Contracts.Workstation.HoldingsScenarioRecordTokens;
using Tokens = Meridian.Contracts.Workstation.HoldingsPeriodReplayTokens;

namespace Meridian.Backtesting.Tests;

/// <summary>Figures are worked by hand in the comments, over synthetic closes from Monday 2020-03-02 on.</summary>
public sealed class HoldingsReplayRecordServiceTests : IDisposable
{
    // The index put expires at 16:00 in New York on 2027-06-18, exactly half a 365-day year after this.
    private static readonly DateTimeOffset Kept = new DateTimeOffset(2027, 6, 18, 20, 0, 0, TimeSpan.Zero).AddDays(-182.5);
    private static readonly DateOnly Monday = new(2020, 3, 2);
    private const string IndexPut = "SPX270618P05000000";
    private const decimal IndexPutPrice = 232.34726721451352m;
    private static readonly HoldingsScenarioScope Paper = new(null, RecordTokens.SourcePaper);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-replay-records-").FullName;
    private readonly MovingClock _clock = new() { Now = Kept };

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Since_CarriesBothSetsOfHoldingsThroughTheKeptPeriod_AndThePartsAddUp()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        await WriteAsync("CCC", 10, 10, 10, 9);
        await WriteAsync("DDD", 50, 50, 50, 55);
        // Then: 100 AAA at 200 end 20% down, -4,000, and 100 CCC at 10 end 10% down, -100.
        var record = await KeepAsync(Book(Held("AAA", 100m, 20_000m), Held("CCC", 100m, 1_000m)), Period(3));
        record.Result.Current!.EndChange.Should().Be(-4_100m);
        _clock.Now = Kept.AddDays(30);

        // Now: 150 AAA at 160 lose 4,800 and 20 DDD at 50 gain 100. CCC was sold.
        var since = await SinceAsync(record, Book(Held("AAA", 150m, 24_000m), Held("DDD", 20m, 1_000m)));

        since.Reproduced.Should().BeTrue(since.ReproductionNote);
        (since.From, since.To).Should().Be((Monday, Monday.AddDays(3)));
        (since.Then!.EndChange, since.Now!.EndChange).Should().Be((-4_100m, -4_700m));
        // The low is Wednesday at 60: AAA down 40%. CCC and DDD had not moved.
        (since.Then.WorstChange, since.Now.WorstChange).Should().Be((-8_000m, -9_600m));
        // AAA: holdings 50 x -40 = -2,000; market 100 x (-32 - -40) = 800; both 50 x 8 = 400. CCC sold: +100. DDD bought: +100.
        since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(-600m, -1_800m, 800m, 400m, 0m));
        since.Rows.Select(row => (row.Symbol, row.Status)).Should().Equal(("AAA", RecordTokens.RowHeld), ("CCC", RecordTokens.RowClosed), ("DDD", RecordTokens.RowOpened));
        since.Summary.Should().StartWith("If 2020-03-02 to 2020-03-05 happened again, the holdings kept on 2026-12-18 would lose 4,100.00 USD and today's would lose 4,700.00 USD by the end.")
            .And.Contain("600.00 USD worse, and the largest part is changes in what you hold");
        since.Checks.Should().Equal("AAA, CCC, DDD: not found in the Security Master, so taken to be a share in the book's currency.");
    }

    [Fact]
    public async Task Since_LaterCorrectionsToStoredHistory_ArePointedOut_AndNeverLookLikeRisk()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        var book = Book(Held("AAA", 100m, 20_000m));
        var record = await KeepAsync(book, Period(3));

        await WriteAsync("AAA", 100, 90, 60, 90);
        var corrected = await SinceAsync(record, book);
        corrected.Reproduced.Should().BeTrue("the kept closes are used, not today's");
        corrected.Difference!.Total.Should().Be(0m);
        Warnings(corrected).Should().ContainSingle().Which.Should().StartWith("Stored closes for AAA have changed since: -20.00% from 2020-03-02 to 2020-03-05 in alpha when kept, -10.00% in alpha now.");

        // Only the lowest day was corrected. The end is the same, but the lowest point shown rests on it.
        await WriteAsync("AAA", 100, 90, 85, 80);
        Warnings(await SinceAsync(record, book)).Should().ContainSingle().Which.Should().Contain("-40.00% from 2020-03-02 to 2020-03-04 in alpha when kept, -15.00%");
        // It still decides the kept side after the holding was sold.
        Warnings(await SinceAsync(record, Book())).Should().ContainSingle().Which.Should().Contain("Stored closes for AAA have changed since");
        // A later dividend or split rescales every adjusted close alike, which is no correction.
        await WriteAsync("AAA", 50, 45, 30, 40);
        Warnings(await SinceAsync(record, book)).Should().BeEmpty();

        Directory.Delete(Path.Combine(_root, "AAA"), recursive: true);
        var gone = await SinceAsync(record, book);
        gone.Reproduced.Should().BeTrue();
        gone.Now!.EndChange.Should().Be(-4_000m);
        Warnings(gone).Should().ContainSingle().Which.Should().StartWith("The closes kept for AAA can no longer all be read");
    }

    [Fact]
    public async Task Since_WhatIsHeldToday_NeverMovesTheKeptDates()
    {
        // A coin over a whole week from Saturday 2020-03-07: 100 to 80.
        await WriteOnAsync("BTC", new(2020, 3, 7), 100, 98, 95, 90, 85, 82, 81, 80);
        await WriteAsync("AAA", [.. Enumerable.Range(0, 15).Select(i => 100d - i)]);
        var record = await KeepAsync(Book(Held("BTC", 1m, 10_000m)), new(new(2020, 3, 7), new(2020, 3, 14)));
        record.Result.Current!.EndChange.Should().Be(-2_000m);

        // A share has no weekend closes. It is left out; the coin keeps its own dates and its loss.
        var both = await SinceAsync(record, Book(Held("BTC", 1m, 10_000m), Held("AAA", 10m, 1_000m)));
        both.Now!.EndChange.Should().Be(-2_000m);
        both.Difference!.Total.Should().Be(0m);
        both.Rows.Single(row => row.Symbol == "AAA").Reason.Should().StartWith("Now: It does not trade at weekends and the kept replay's dates include them");
        var share = await SinceAsync(record, Book(Held("AAA", 10m, 1_000m)));
        (share.Now, share.Difference).Should().Be((null, null));
    }

    [Fact]
    public async Task Since_ANewHoldingMissingADay_IsLeftOut_AndTheLowestDayStays()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        await WriteAsync("DDD", 50, 50, 50, 55);
        var record = await KeepAsync(Book(Held("AAA", 100m, 10_000m)), Period(3));
        var file = Path.Combine(_root, "DDD", "HistoricalBar", "alpha.jsonl");
        var lines = await File.ReadAllLinesAsync(file);
        await File.WriteAllLinesAsync(file, lines.Where((_, i) => i != 2));

        var since = await SinceAsync(record, Book(Held("AAA", 100m, 10_000m), Held("DDD", 20m, 1_000m)));

        (since.Now!.WorstChange, since.Now.WorstDate).Should().Be((-4_000m, Monday.AddDays(2)));
        since.Rows.Single(row => row.Symbol == "DDD").Reason.Should().Be("Now: It has no stored close on 1 of the 4 dates the kept replay used.");
    }

    [Fact]
    public async Task Since_AHoldingTheSearchLeftOut_IsExplainedAsCoverage()
    {
        await WriteAsync("AAA", [.. Enumerable.Range(0, 41).Select(i => i < 35 ? 100d : 70d)]);
        await WriteAsync("NEW", [.. Enumerable.Range(0, 41).Select(i => i < 35 ? 10d : 8d)]);
        var file = Path.Combine(_root, "NEW", "HistoricalBar", "alpha.jsonl");
        var lines = await File.ReadAllLinesAsync(file);
        await File.WriteAllLinesAsync(file, lines.Skip(20));
        var book = Book(Held("AAA", 100m, 10_000m), Held("NEW", 100m, 1_000m));
        var record = await KeepAsync(book, new(StretchSessions: 2, SearchSessions: 40));
        record.Result.Holdings.Single(row => row.Symbol == "NEW").Excluded.Should().NotBeNull();

        var since = await SinceAsync(record, book);

        since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(-200m, 0m, 0m, 0m, -200m));
        since.Checks.Should().Contain(text => text.StartsWith("Left out of the kept search but in today's figures: NEW."));
    }

    [Fact]
    public async Task Since_WarningsAboutEitherSidesFigures_AreCarriedOver_OnceWhenShared()
    {
        await WriteAsync("AAA", 100, 50, 50, 50);
        await WriteAsync("BBB", 100, 100, 40, 40);
        var record = await KeepAsync(Book(Held("AAA", 100m, 10_000m)), Period(3));

        var since = await SinceAsync(record, Book(Held("AAA", 100m, 10_000m), Held("BBB", 1m, 100m)));

        since.Checks.Should().HaveCount(3);
        since.Checks[0].Should().StartWith("AAA moved -50.0% from 2020-03-02 to 2020-03-03");
        since.Checks[1].Should().StartWith("Today: BBB moved -60.0% from 2020-03-03 to 2020-03-04");
        since.Checks[2].Should().StartWith("AAA, BBB: not found in the Security Master");
    }

    [Fact]
    public async Task Since_ASearchedStretch_IsReplayedAndNotSearchedForAgain()
    {
        // Two moves of 10% down on days 3 and 4, then a 30% fall on day 15.
        var closes = Enumerable.Range(0, 22).Select(i => i < 3 ? 100d : i == 3 ? 90d : i < 15 ? 81d : 56.7d).ToArray();
        await WriteAsync("AAA", closes);
        await WriteAsync("BBB", [.. Enumerable.Range(0, 22).Select(i => i < 4 ? 100d : 50d)]);
        var record = await KeepAsync(Book(Held("AAA", 100m, 10_000m)), new(StretchSessions: 2, SearchSessions: 21));
        record.Result.Current!.EndChange.Should().Be(-3_000m);

        // A holding whose own worst stretch is elsewhere does not move the period compared.
        var since = await SinceAsync(record, Book(Held("BBB", 100m, 10_000m)));

        since.Reproduced.Should().BeTrue(since.ReproductionNote);
        (since.From, since.To).Should().Be((record.Result.From!.Value, record.Result.To!.Value));
        since.Now!.EndChange.Should().Be(0m);
        since.Difference!.Total.Should().Be(3_000m);
        since.Checks.Should().Contain(text => text.StartsWith("The kept replay searched for the costliest stretch"));
        since.Assumptions.StretchSessions.Should().BeNull();
    }

    [Fact]
    public async Task Since_WhatWasLeftOutThen_StaysOut_AndCountsAsCoverageOnceItsHistoryArrives()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        var book = Book(Held("AAA", 100m, 10_000m), Held("NEW", 10m, 1_000m));
        var record = await KeepAsync(book, Period(3));
        record.Result.Status.Should().Be(Tokens.StatusPartial);

        await WriteAsync("NEW", 10, 10, 10, 5);
        var since = await SinceAsync(record, book);

        since.Reproduced.Should().BeTrue("the reason was kept with it");
        since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(-500m, 0m, 0m, 0m, -500m));
        since.Rows.Single(row => row.Symbol == "NEW").Reason.Should().StartWith("Then: No daily bars are stored");
        since.Checks.Should().Contain(text => text.StartsWith("Left out then: NEW"));
    }

    [Fact]
    public async Task Since_AnOptionAndAStandIn_AreReproducedFromDisk_TradesIncluded()
    {
        await WriteAsync("OLD", 100, 95, 90, 80);
        var book = Book(Held("SPX", 1m, 5_000m), Option(IndexPut, 1m, IndexPutPrice));
        var record = await KeepAsync(book, Period(3) with { StandIns = [new("SPX", "OLD")], VolatilityChangePoints = 10m, Trades = [new(IndexPut, 1m)] });
        record.Result.Proposed!.EndChange.Should().BeGreaterThan(record.Result.Current!.EndChange, "a second put helps in a fall");
        _clock.Now = Kept.AddDays(20);

        var since = await SinceAsync(record, book);

        since.Reproduced.Should().BeTrue(since.ReproductionNote);
        since.Then!.EndChange.Should().Be(record.Result.Current.EndChange);
        since.Difference!.FromHoldings.Should().Be(0m);
        since.Difference.FromMarket.Should().Be(since.Difference.Total, "only the put's remaining time and volatility changed").And.NotBe(0m);
        since.Checks.Should().Contain(text => text.Contains("also tried trades"));
    }

    [Fact]
    public async Task Since_EverythingSold_AnotherCurrency_OrAnotherKindOfBook()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        var record = await KeepAsync(Book(Held("AAA", 100m, 10_000m)), Period(3));

        var sold = await SinceAsync(record, Book());
        sold.Now!.EndChange.Should().Be(0m);
        sold.Difference.Should().Be(new HoldingsScenarioDifferenceDto(2_000m, 2_000m, 0m, 0m, 0m));

        var euros = await SinceAsync(record, Book(Held("AAA", 100m, 10_000m)) with { Currency = "EUR" });
        euros.Difference.Should().BeNull();
        (euros.CurrencyThen, euros.Currency).Should().Be(("USD", "EUR"));

        var unpriced = await SinceAsync(record, Book(Held("AAA", 100m, null)));
        unpriced.Now.Should().BeNull();
        unpriced.Difference.Should().BeNull();
        unpriced.Rows.Should().OnlyContain(row => row.ChangeNow == null && row.Difference == null);

        var broker = () => Records().CompareSinceAsync(new(null, RecordTokens.SourceBroker), Book(), record.RecordId);
        await broker.Should().ThrowAsync<HoldingsScenarioConflictException>();
    }

    [Fact]
    public async Task Since_WhenTodaysModelDisagrees_KeepsTheKeptFigure_AndSaysWhatDiffers()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        var book = Book(Held("AAA", 100m, 10_000m));
        var (result, baseline) = await Replays().ReplayAndCaptureAsync(book, Period(3));
        async Task<string?> NoteAsync(HoldingsPeriodReplayDto kept) =>
            (await Replays().CompareSinceAsync(new(new string('a', 32), "Kept", null, Kept, "tester", RecordTokens.SourcePaper, kept, ""), baseline!, book)).ReproductionNote;

        (await NoteAsync(result)).Should().BeNull();
        (await NoteAsync(result with { ModelVersion = "holdings-period-replay/0", Current = result.Current! with { EndChange = -1m } })).Should().Contain("-2,000.00").And.Contain("holdings-period-replay/0");
        (await NoteAsync(result with { Current = result.Current! with { WorstChange = -1m } })).Should().Contain("the lowest point");
        (await NoteAsync(result with { Path = [.. result.Path.Take(2)] })).Should().Contain("the path");
    }

    [Fact]
    public async Task Records_AreListedNewestFirst_BelongToOneAccount_AndCanBeDeleted()
    {
        await WriteAsync("AAA", 100, 90, 60, 80);
        var book = Book(Held("AAA", 100m, 10_000m), Held("NEW", 10m, 1_000m));
        var first = await Records().KeepAsync(Paper, book, new(Period(3), "  Early 2020 ", " why "), "ops");
        _clock.Now = Kept.AddDays(1);
        var second = await KeepAsync(book, Period(2));

        var list = await Records().ListAsync(null);
        list.Records.Select(record => record.RecordId).Should().Equal(second.RecordId, first.RecordId);
        list.Records[1].Should().BeEquivalentTo(new { Name = "Early 2020", Note = "why", From = Monday, To = Monday.AddDays(3), EndChange = -2_000m, WorstChange = -4_000m, LeftOut = 1, Currency = "USD" });
        (await Records().GetAsync(null, first.RecordId))!.Should().BeEquivalentTo(first, options => options.WithStrictOrdering());
        (await Records().GetAsync(Guid.NewGuid(), first.RecordId)).Should().BeNull();

        var path = Path.Combine(_root, "risk", "holdings-replays", "whole-book", $"{second.RecordId}.json");
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace(":-4000", ":-400", StringComparison.Ordinal));
        var edited = () => Records().GetAsync(null, second.RecordId);
        (await edited.Should().ThrowAsync<InvalidDataException>()).WithMessage("Kept replay * no longer matches what was kept*");
        (await Records().ListAsync(null)).Unreadable.Should().Be(1);
        (await Records().DeleteAsync(null, second.RecordId)).Should().BeTrue();
        (await Records().DeleteAsync(null, second.RecordId)).Should().BeFalse();
        (await Records().ListAsync(null)).Records.Should().ContainSingle().Which.RecordId.Should().Be(first.RecordId);
    }

    [Fact]
    public async Task Records_KeptByAnEarlierVersion_StillOpenAndReproduce()
    {
        // A fixed file with a field no type here has. Its digest was made with Python's hashlib over the
        // content text. Never regenerate it: it stands for files people already have.
        var folder = Directory.CreateDirectory(Path.Combine(_root, "risk", "holdings-replays", "whole-book")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "holdings-scenario", "kept-replay-v1.json"), Path.Combine(folder, "0123456789abcdef0123456789abcdef.json"));

        var record = (await Records().GetAsync(null, "0123456789abcdef0123456789abcdef"))!;

        record.Result.Current!.EndChange.Should().Be(-4_000m);
        var since = await SinceAsync(record, Book(Held("AAA", 100m, 20_000m)));
        since.Reproduced.Should().BeTrue(since.ReproductionNote);
        since.Difference!.Total.Should().Be(0m);
    }

    [Fact]
    public async Task Keep_WithNoPeriodToShow_StoresNothing()
    {
        var unpriced = () => KeepAsync(Book(Held("AAA", 1m, null)), Period(3));
        await unpriced.Should().ThrowAsync<HoldingsScenarioConflictException>();
        await WriteAsync("AAA", [.. Enumerable.Range(0, 25).Select(i => 100d + i)]);
        var harmless = () => KeepAsync(Book(Held("AAA", 100m, 10_000m)), new(StretchSessions: 5, SearchSessions: 24));
        (await harmless.Should().ThrowAsync<HoldingsScenarioConflictException>()).WithMessage("There is no replay to keep. No 5-session stretch*");
        Directory.Exists(Path.Combine(_root, "risk")).Should().BeFalse();

        HoldingsReplayRecordService.Validate(new(Period(3), " ")).Should().Contain("Give the replay a name");
        HoldingsReplayRecordService.Validate(new(new(), "x")).Should().Contain("first and last date");
        HoldingsReplayRecordService.Validate(new(null!, "x")).Should().Contain("Give the replay to keep");
    }

    // ------------------------------------------------------------------ //

    private HoldingsPeriodReplayService Replays() => new(new StrategyBuilderDiscoveryService(_root), _clock);

    // A new instance each time, so nothing can be remembered outside the files.
    private HoldingsReplayRecordService Records() => new(Replays(), _root, _clock);

    private Task<HoldingsReplayRecordDto> KeepAsync(HoldingsScenarioBook book, HoldingsPeriodReplayRequest request) => Records().KeepAsync(Paper, book, new(request, "Kept"), "ops");

    private async Task<HoldingsReplaySinceDto> SinceAsync(HoldingsReplayRecordDto record, HoldingsScenarioBook book) => (await Records().CompareSinceAsync(Paper, book, record.RecordId))!;

    // Nothing here has a Security Master, so every comparison also says that.
    private static IEnumerable<string> Warnings(HoldingsReplaySinceDto since) => since.Checks.Where(static check => !check.Contains("not found in the Security Master", StringComparison.Ordinal));

    private static HoldingsPeriodReplayRequest Period(int days) => new(Monday, Monday.AddDays(days));

    private static HoldingsScenarioPosition Held(string symbol, decimal quantity, decimal? value) => new(symbol, quantity, 1m, value);

    private static HoldingsScenarioPosition Option(string symbol, decimal contracts, decimal price) => new(symbol, contracts, 100m, contracts * 100m * price);

    private static HoldingsScenarioBook Book(params HoldingsScenarioPosition[] positions) => new(positions, "USD", 100_000m, static _ => null);

    private Task WriteAsync(string symbol, params double[] closes) =>
        WriteAsync(symbol, Enumerable.Range(0, closes.Length * 2 + 7).Select(static i => Monday.AddDays(i)).Where(static date => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)), closes);

    /// <summary>Every day of the week, as a coin trades.</summary>
    private Task WriteOnAsync(string symbol, DateOnly start, params double[] closes) => WriteAsync(symbol, Enumerable.Range(0, closes.Length).Select(i => start.AddDays(i)), closes);

    private async Task WriteAsync(string symbol, IEnumerable<DateOnly> dates, double[] closes)
    {
        var lines = dates.Zip(closes).Select(static (day, i) => (day, i)).Select(item =>
        {
            var price = (decimal)item.day.Second;
            var bar = new HistoricalBar(symbol, item.day.First, price, price, price, price, 1_000, "alpha", item.i + 1, PriceBasis: HistoricalPriceBasis.FullyAdjusted);
            return JsonSerializer.Serialize(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "alpha", bar.SequenceNumber), MarketDataJsonContext.HighPerformanceOptions);
        });
        var directory = Path.Combine(_root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.WriteAllLinesAsync(Path.Combine(directory, "alpha.jsonl"), lines);
    }

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
