using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Xunit;
using RecordTokens = Meridian.Contracts.Workstation.HoldingsScenarioRecordTokens;
using Tokens = Meridian.Contracts.Workstation.HoldingsScenarioTokens;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Share figures are worked by hand in the comments. Option figures come from a separate Python
/// Black-Scholes over <c>math.erf</c>. Every book here is synthetic.
/// </summary>
public sealed class HoldingsScenarioRecordServiceTests : IDisposable
{
    // The index put expires at 16:00 in New York on 2027-06-18, exactly half a 365-day year after this.
    private static readonly DateTimeOffset Kept = new DateTimeOffset(2027, 6, 18, 20, 0, 0, TimeSpan.Zero).AddDays(-182.5);
    private const string IndexPut = "SPX270618P05000000";
    private const decimal IndexPutPrice = 232.34726721451352m;
    private static readonly HoldingsScenarioScope Paper = new(null, RecordTokens.SourcePaper);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-scenario-records-").FullName;
    private readonly MovingClock _clock = new() { Now = Kept };

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Since_SplitsTheDifferenceIntoHoldingsMarketAndBoth_AndThePartsAddUp()
    {
        // Then: 1,500 AAA at 100 lose 30,000 and 200 CCC at 10 lose 400.
        var record = await KeepAsync(Book(100_000m, Held("AAA", 1_500m, 150_000m), Held("CCC", 200m, 2_000m)), new(-20m, LossLimitPercent: 30m));
        _clock.Now = Kept.AddDays(30);

        // Now: 1,000 AAA at 120 lose 24,000 and 100 BBB at 50 lose 1,000. CCC was sold.
        var since = await SinceAsync(record, Book(80_000m, Held("AAA", 1_000m, 120_000m), Held("BBB", 100m, 5_000m)));

        since.Reproduced.Should().BeTrue(since.ReproductionNote);
        (since.Then!.Change, since.Now!.Change).Should().Be((-30_400m, -25_000m));
        // AAA: holdings (1,000 - 1,500) x -20 = 10,000; market 1,500 x (-24 - -20) = -6,000; both -500 x -4 = 2,000.
        // CCC sold: +400. BBB bought: -1,000.
        since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(5_400m, 9_400m, -6_000m, 2_000m, 0m));
        since.Rows.Select(row => (row.Symbol, row.Status)).Should().Equal(("AAA", RecordTokens.RowHeld), ("BBB", RecordTokens.RowOpened), ("CCC", RecordTokens.RowClosed));
        since.Rows[0].Difference.Should().Be(new HoldingsScenarioDifferenceDto(6_000m, 10_000m, -6_000m, 2_000m, 0m));
        since.Rows.Sum(row => row.Difference!.Total).Should().Be(since.Difference!.Total);
        // 30% of 100,000 is 30,000 of 152,000 held. 30% of 80,000 is 24,000 of 125,000 held.
        since.FallThen!.PriceChangePercent.Should().BeApproximately(-19.74m, 0.01m);
        since.FallNow!.PriceChangePercent.Should().BeApproximately(-19.20m, 0.01m);
        since.Summary.Should().Contain("would lose 30,400.00 USD and today's would lose 25,000.00 USD").And.Contain("5,400.00 USD better").And.Contain("changes in what you hold");
        since.Checks.Should().Equal("AAA, CCC, BBB: not found in the Security Master, so taken to be a share in the book's currency.");
    }

    [Fact]
    public async Task Since_AnOption_IsReproducedFromDisk_AndItsAgeingCountsAsMarket()
    {
        var book = Book(1_000_000m, Option(IndexPut, 1m, IndexPutPrice)) with { ResolveMark = Marks(("SPX", 5_000m)) };
        var record = await KeepAsync(book, new(-20m));
        _clock.Now = Kept.AddDays(73);

        // 73 days on, the index is at 4,500 and the put trades at 25% volatility: 535.36 by Black-Scholes.
        var since = await SinceAsync(record, Book(1_000_000m, Option(IndexPut, 1m, 535.3567671291098m)) with { ResolveMark = Marks(("SPX", 4_500m)) });

        since.Reproduced.Should().BeTrue("the option is aged from when it was kept, not from today");
        since.Then!.Change.Should().BeApproximately(68_978.70m, 0.05m);
        since.Now!.Change.Should().BeApproximately(80_704.27m, 0.05m);
        since.Difference!.FromMarket.Should().Be(since.Difference.Total, "the quantity did not change");
        since.Difference.Total.Should().BeApproximately(11_725.57m, 0.1m);
    }

    [Fact]
    public async Task Since_WhatCouldBeRepricedAtOnlyOneTime_IsCoverage_AndNeverMarket()
    {
        var record = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m), Held("BBB", 100m, 5_000m), Held("NONE", 1m, null)), new(-20m));

        var since = await SinceAsync(record, Book(100_000m, Held("AAA", 100m, 10_000m), Held("BBB", 100m, null), Held("NONE", 1m, 1_000m)));

        // BBB's 1,000 loss can no longer be measured and NONE's 200 now can.
        since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(800m, 0m, 0m, 0m, 800m));
        var lost = since.Rows.Single(row => row.Symbol == "BBB");
        (lost.Status, lost.ChangeThen, lost.ChangeNow).Should().Be((RecordTokens.RowCoverage, (decimal?)-1_000m, (decimal?)null));
        lost.Reason.Should().StartWith("Now: ").And.Contain("no current price");
        since.Rows.Single(row => row.Symbol == "NONE").Reason.Should().StartWith("Then: ");
        since.Checks.Should().Contain(text => text.StartsWith("Left out then: NONE")).And.Contain(text => text.StartsWith("Left out now: BBB"));
        since.Summary.Should().Contain("repriced at only one of the two times");
    }

    [Fact]
    public async Task Since_EverythingSold_IsAnAnswer_ButNothingPricedIsNot()
    {
        var record = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));

        var sold = await SinceAsync(record, Book(100_000m));
        sold.Now!.Change.Should().Be(0m);
        sold.FallNow.Should().BeNull("no loss was looked for");
        sold.Difference.Should().Be(new HoldingsScenarioDifferenceDto(2_000m, 2_000m, 0m, 0m, 0m));

        var unpriced = await SinceAsync(record, Book(100_000m, Held("AAA", 100m, null)));
        unpriced.Now.Should().BeNull();
        unpriced.Difference.Should().BeNull("an unpriced holding is not one that stopped losing");
        unpriced.Rows.Should().OnlyContain(row => row.Difference == null);
        unpriced.Summary.Should().Contain("cannot be compared");
    }

    [Fact]
    public async Task Since_AnotherCurrencyOrBook_IsNotCompared()
    {
        var record = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));

        var euros = await SinceAsync(record, Book(100_000m, Held("AAA", 100m, 10_000m)) with { Currency = "EUR" });
        euros.Difference.Should().BeNull();
        (euros.CurrencyThen, euros.Currency).Should().Be(("USD", "EUR"), "kept dollars are not shown as euros");
        euros.Checks.Should().Contain(text => text.Contains("No exchange rate is assumed"));

        var broker = () => Records().CompareSinceAsync(new(null, RecordTokens.SourceBroker), Book(1m), record.RecordId);
        (await broker.Should().ThrowAsync<HoldingsScenarioConflictException>()).WithMessage("*one is simulated*");
    }

    [Fact]
    public async Task Since_WhenTodaysModelDisagrees_KeepsTheKeptFigure_AndSaysSo()
    {
        var (result, baseline) = await Scenarios().EvaluateAndCaptureAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));
        var older = result with { ModelVersion = "holdings-scenario/0", Current = result.Current! with { Change = -1_900m } };
        var record = new HoldingsScenarioRecordDto(new string('a', 32), "Older", null, Kept, "tester", RecordTokens.SourcePaper, older, "");

        var since = await Scenarios().CompareSinceAsync(record, baseline, Book(100_000m, Held("AAA", 100m, 10_000m)));

        since.Reproduced.Should().BeFalse();
        since.ReproductionNote.Should().Contain("-2,000.00").And.Contain("not the kept -1,900.00").And.Contain("holdings-scenario/0");
        since.Then!.Change.Should().Be(-2_000m, "both columns use one model");
        since.Difference!.Total.Should().Be(0m);
        since.Checks.Should().ContainSingle(text => text.Contains("Both columns use today's model"));
    }

    [Fact]
    public async Task Since_WhenTodayHasNoFiguresAtAll_NoHoldingIsShownAsUnchanged()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        var (result, baseline) = await Scenarios(master).EvaluateAndCaptureAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));
        var record = new HoldingsScenarioRecordDto(new string('a', 32), "Kept", null, Kept, "tester", RecordTokens.SourcePaper, result, "");

        var since = await Scenarios(master).CompareSinceAsync(record, baseline,
            Book(100_000m, Held("AAA", 100m, 10_000m), Held("EURO", 1m, 100m)) with { Currency = null });

        since.Now.Should().BeNull("two currencies cannot be added");
        since.Rows.Should().OnlyContain(row => row.ChangeNow == null && row.Difference == null && row.Status == RecordTokens.RowCoverage);
        since.Rows.Single(row => row.Symbol == "AAA").ChangeThen.Should().Be(-2_000m);
    }

    [Fact]
    public async Task Since_ReproductionCoversTheGridAndCauses_NotOnlyTheTotal()
    {
        var book = Book(100_000m, Held("AAA", 100m, 10_000m));
        var (result, baseline) = await Scenarios().EvaluateAndCaptureAsync(book, new(-20m, LossLimitPercent: 1m));
        async Task<string?> NoteAsync(HoldingsScenarioDto kept) =>
            (await Scenarios().CompareSinceAsync(new(new string('a', 32), "Kept", null, Kept, "tester", RecordTokens.SourcePaper, kept, ""), baseline, book)).ReproductionNote;

        (await NoteAsync(result)).Should().BeNull();
        (await NoteAsync(result with { Current = result.Current! with { PriceEffect = -1m } })).Should().Contain("the causes");
        (await NoteAsync(result with { Grid = result.Grid! with { Cells = [[new(1m, null)]] } })).Should().Contain("the grid");
        (await NoteAsync(result with { LossLimit = result.LossLimit! with { Falling = new(Tokens.BreachReached, -50m) } })).Should().Contain("the move that reaches the loss");
    }

    [Fact]
    public async Task Choices_OneChoiceInAnotherCurrency_LeavesDoingNothingAndTheOthersAlone()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        var book = Book(100_000m, Held("AAA", 100m, 10_000m)) with { Currency = null, ResolveMark = Marks(("EURO", 50m)) };

        var result = await Scenarios(master).CompareChoicesAsync(book, new([new("Fall", -20m)], [new("Euro", [new("EURO", 1m)]), new("Sell", [new("AAA", -50m)])]));

        result.DoingNothing!.Changes.Should().Equal(-2_000m);
        result.Choices[0].Unavailable.Should().Contain("trades in EUR and the holdings trade in USD");
        result.Choices[1].Changes.Should().Equal(-1_000m);
    }

    [Fact]
    public async Task Choices_OnAKeptOption_DoNotPriceItsUnderlying_WhoseDetailsWereNeverRead()
    {
        var record = await KeepAsync(Book(1_000_000m, Option(IndexPut, 1m, IndexPutPrice)) with { ResolveMark = Marks(("SPX", 5_000m)) }, new());

        var result = (await Records().CompareChoicesAsync(null, new([new("Fall", -20m)], [new("Buy index", [new("SPX", 1m)])], RecordId: record.RecordId)))!;

        result.DoingNothing!.Changes!.Single().Should().BeApproximately(68_978.70m, 0.05m);
        result.Choices.Single().Unavailable.Should().Contain("were not kept", "nothing says what SPX is, only what it cost");
    }

    [Fact]
    public async Task Keep_StoresWhatWasSeen_ListsItNewestFirst_AndLaterChangesDoNotReachIt()
    {
        var book = Book(100_000m, Held("AAA", 100m, 10_000m), Held("NONE", 1m, null));
        var first = await Records().KeepAsync(Paper, book, new(new(-20m, Trades: [new("aaa", -50m)]), "  Before earnings ", " why "), "ops");
        _clock.Now = Kept.AddDays(1);
        var second = await KeepAsync(Book(100_000m, Held("AAA", 100m, 11_000m)), new(-30m));

        var list = await Records().ListAsync(null);
        list.Records.Select(record => record.RecordId).Should().Equal(second.RecordId, first.RecordId);
        list.Records[1].Should().BeEquivalentTo(new { Name = "Before earnings", Note = "why", KeptBy = "ops", Change = -2_000m, OfPortfolio = -0.02m, LeftOut = 1, Currency = "USD" });
        (list.Unreadable, list.NotShown).Should().Be((0, 0));
        var again = (await Records().GetAsync(null, first.RecordId))!;
        again.Should().BeEquivalentTo(first, options => options.WithStrictOrdering());
        again.Result.Proposed!.Change.Should().Be(-1_000m);
        again.KeptAt.Should().Be(Kept);
        // The trade is not a holding, so the comparison leaves it out and says so.
        (await SinceAsync(first, book)).Checks.Should().Contain(text => text.Contains("also tried trades"));
    }

    [Fact]
    public async Task Records_BelongToOneAccount_AndAnIdCannotNameAnotherPath()
    {
        var account = Guid.NewGuid();
        var record = await Records().KeepAsync(new(account, RecordTokens.SourcePaper), Book(1_000m, Held("AAA", 1m, 100m)), new(new(), "Mine"), "ops");

        (await Records().GetAsync(account, record.RecordId)).Should().NotBeNull();
        (await Records().GetAsync(null, record.RecordId)).Should().BeNull();
        (await Records().GetAsync(Guid.NewGuid(), record.RecordId)).Should().BeNull();
        (await Records().ListAsync(null)).Records.Should().BeEmpty();
        (await Records().GetAsync(null, $"../{account:N}/{record.RecordId}")).Should().BeNull();
        (await Records().GetAsync(account, record.RecordId.ToUpperInvariant() + "x")).Should().BeNull();
    }

    [Fact]
    public async Task Records_KeptByAnEarlierVersion_StillOpen()
    {
        // A fixed file, as this version writes it but with a field no type here has. Its digest was made with
        // Python's hashlib over the content text. Never regenerate it: it stands for files people already have.
        var folder = Directory.CreateDirectory(Path.Combine(_root, "risk", "holdings-scenarios", "whole-book")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "holdings-scenario", "kept-scenario-v1.json"), Path.Combine(folder, "0123456789abcdef0123456789abcdef.json"));

        var record = (await Records().GetAsync(null, "0123456789abcdef0123456789abcdef"))!;

        record.Name.Should().Be("Été – review");
        record.Result.Current!.Change.Should().Be(-2_000m);
        (await Records().ListAsync(null)).Records.Should().ContainSingle();
        var since = await SinceAsync(record, Book(100_000m, Held("AAA", 100m, 10_000m)));
        since.Reproduced.Should().BeTrue(since.ReproductionNote);
        since.Difference!.Total.Should().Be(0m);
    }

    [Fact]
    public async Task Since_AShareSplit_IsPointedOut_AndNotCalledATrade()
    {
        var record = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));

        // Two for one, and then the price rose from 50 to 52.
        var split = await SinceAsync(record, Book(100_000m, Held("AAA", 200m, 10_400m)));
        split.Difference!.Total.Should().Be(-80m);
        split.Summary.Should().Contain("share split may be mixed").And.NotContain("largest part");
        split.Checks.Should().ContainSingle(text => text.StartsWith("AAA: the quantity and the price changed"));

        // Twice as many at the same price is a purchase.
        var bought = await SinceAsync(record, Book(100_000m, Held("AAA", 200m, 20_000m)));
        bought.Checks.Should().Equal("AAA: not found in the Security Master, so taken to be a share in the book's currency.");
        bought.Summary.Should().Contain("largest part is changes in what you hold");
    }

    [Fact]
    public async Task Since_ABookThatNeverStatesItsCurrency_UsesItsHoldings_OrWarns()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        async Task<HoldingsScenarioSinceDto> CompareAsync(HoldingsScenarioPosition was, HoldingsScenarioPosition isNow)
        {
            var (result, baseline) = await Scenarios(master).EvaluateAndCaptureAsync(Book(null, was) with { Currency = null }, new(-20m));
            return await Scenarios(master).CompareSinceAsync(new(new string('a', 32), "Kept", null, Kept, "tester", RecordTokens.SourcePaper, result, ""), baseline, Book(null, isNow) with { Currency = null });
        }

        var changed = await CompareAsync(Held("AAA", 1m, 100m), Held("EURO", 1m, 100m));
        changed.Difference.Should().BeNull();
        (changed.CurrencyThen, changed.Currency).Should().Be(("USD", "EUR"));
        (await CompareAsync(Held("AAA", 1m, 100m), Held("AAA", 2m, 200m))).Checks.Should().NotContain(text => text.Contains("currency"));
        (await CompareAsync(Held("ODD", 1m, 100m), Held("ODD", 2m, 200m))).Checks.Should().ContainSingle(text => text.StartsWith("The currency is not known"));
    }

    [Fact]
    public async Task Delete_RemovesOnlyThatRecordOfThatAccount_EvenWhenItIsDamaged()
    {
        var book = Book(100_000m, Held("AAA", 100m, 10_000m));
        var (gone, stays, damaged) = (await KeepAsync(book, new()), await KeepAsync(book, new()), await KeepAsync(book, new()));
        var folder = Path.Combine(_root, "risk", "holdings-scenarios", "whole-book");
        await File.WriteAllTextAsync(Path.Combine(folder, $"{damaged.RecordId}.json"), "{");

        (await Records().DeleteAsync(Guid.NewGuid(), gone.RecordId)).Should().BeFalse("it belongs to another account");
        (await Records().DeleteAsync(null, $"../whole-book/{gone.RecordId}")).Should().BeFalse();
        (await Records().GetAsync(null, gone.RecordId)).Should().NotBeNull();

        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Records().DeleteAsync(null, gone.RecordId))));
        attempts.Count(static removed => removed).Should().Be(1, "only one caller removed it");
        (await Records().DeleteAsync(null, damaged.RecordId)).Should().BeTrue();

        (await Records().GetAsync(null, gone.RecordId)).Should().BeNull();
        (await Records().ListAsync(null)).Should().BeEquivalentTo(new { Unreadable = 0, NotShown = 0 });
        Directory.GetFiles(folder).Should().ContainSingle().Which.Should().EndWith($"{stays.RecordId}.json");
        book.Positions.Single().Quantity.Should().Be(100m);
    }

    [Fact]
    public async Task Records_ThatWereEditedOrDamaged_AreRefusedInsteadOfShown()
    {
        var edited = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));
        var damaged = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m)), new(-20m));
        string PathOf(string id) => Path.Combine(_root, "risk", "holdings-scenarios", "whole-book", $"{id}.json");
        var text = await File.ReadAllTextAsync(PathOf(edited.RecordId));
        text.Should().Contain(":-2000");
        await File.WriteAllTextAsync(PathOf(edited.RecordId), text.Replace(":-2000", ":-200", StringComparison.Ordinal));
        await File.WriteAllTextAsync(PathOf(damaged.RecordId), "{\"format\":");

        var read = () => Records().GetAsync(null, edited.RecordId);
        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage("*no longer matches what was kept*");
        var broken = () => Records().GetAsync(null, damaged.RecordId);
        await broken.Should().ThrowAsync<InvalidDataException>();
        (await Records().ListAsync(null)).Should().BeEquivalentTo(new { Records = Array.Empty<object>(), Unreadable = 2 }, "a list leaves out what opening refuses");
    }

    [Fact]
    public async Task Keep_WithNothingToShow_OrCancelled_StoresNothing()
    {
        var unpriced = () => KeepAsync(Book(100m, Held("AAA", 1m, null)), new());
        await unpriced.Should().ThrowAsync<HoldingsScenarioConflictException>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopped = () => Records().KeepAsync(Paper, Book(100m, Held("AAA", 1m, 100m)), new(new(), "x"), "ops", cancelled.Token);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        Directory.Exists(Path.Combine(_root, "risk")).Should().BeFalse();

        HoldingsScenarioRecordService.Validate(new(new(), " ")).Should().Contain("name");
        HoldingsScenarioRecordService.Validate(new(new(), "x", new string('n', 501))).Should().Contain("note");
        HoldingsScenarioRecordService.Validate(new(new(-100m), "x")).Should().Contain("price change");
        HoldingsScenarioRecordService.Validate(new(null!, "x")).Should().Contain("scenario");
    }

    [Fact]
    public async Task Choices_GoThroughTheSameConditions_AndShowTheCashTheyNeed()
    {
        // 100 units at 5,000. One put covers them; its figures are from the separate Python model.
        var book = Book(500_000m, Held("SPX", 100m, 500_000m)) with { ResolveMark = Marks((IndexPut, IndexPutPrice)), Cash = 10_000m };
        var result = await Scenarios().CompareChoicesAsync(book, new(
            [new("Fall", -20m), new("Panic", -20m, VolatilityChangePoints: 15m), new("Rise", 10m)],
            [new("Sell half", [new("spx", -50m)]), new("Buy a put", [new(IndexPut, 1m)])]));

        result.Status.Should().Be(Tokens.StatusEvaluated);
        result.DoingNothing!.Changes.Should().Equal(-100_000m, -100_000m, 50_000m);
        result.DoingNothing.OfPortfolio.Should().Equal(-0.2m, -0.2m, 0.1m);
        (result.DoingNothing.CashChange, result.DoingNothing.CashAfter, result.DoingNothing.WorstCondition).Should().Be((0m, 10_000m, 0));
        var (half, put) = (result.Choices[0], result.Choices[1]);
        half.Changes.Should().Equal(-50_000m, -50_000m, 25_000m);
        (half.CashChange, half.CashAfter).Should().Be((250_000m, 260_000m));
        put.Changes![0].Should().BeApproximately(-100_000m + 68_978.70m, 0.05m);
        put.Changes[1].Should().BeApproximately(-100_000m + 79_502.48m, 0.05m);
        put.Changes[2].Should().BeApproximately(50_000m - 14_657.88m, 0.05m, "protection costs money when prices rise");
        put.CashChange.Should().BeApproximately(-23_234.73m, 0.01m);
        put.CashAfter.Should().BeApproximately(-13_234.73m, 0.01m);
        result.Checks.Should().ContainSingle(text => text.StartsWith("Buy a put needs 13,234.73 USD more cash than the book has"));
        result.Summary.Should().StartWith("Doing nothing loses most, 100,000.00 USD, in \"Fall\".");
        book.Positions.Single().Quantity.Should().Be(100m);
    }

    [Fact]
    public async Task Choices_AgreeWithTheSingleScenario()
    {
        var book = Book(1_000_000m, Held("SPX", 10m, 50_000m), Option(IndexPut, -2m, IndexPutPrice), Held("AAA", -5m, -500m));
        var request = new HoldingsScenarioRequest(-13m, [new("AAA", 40m)], 9m, 75m, 40, 3m, 1m, Trades: [new("AAA", 5m), new(IndexPut, 1m)]);

        var single = await Scenarios().EvaluateAsync(book, request);
        var column = await Scenarios().CompareChoicesAsync(book, new([new("Same", -13m, 9m, 75m, 40, [new("aaa", 40m)])], [new("Both", request.Trades!)], 3m, 1m));

        column.DoingNothing!.Changes!.Single().Should().BeApproximately(single.Current!.Change, 0.0001m);
        column.Choices.Single().Changes!.Single().Should().BeApproximately(single.Proposed!.Change, 0.0001m);
    }

    [Fact]
    public async Task Choices_ThatCannotBePriced_AreNamed_AndLeaveTheOthersAlone()
    {
        var result = await Scenarios().CompareChoicesAsync(Book(100_000m, Held("AAA", 100m, 10_000m), Held("NONE", 1m, null)),
            new([new("Fall", -20m)], [new("Unknown", [new("ZZZ", 1m)]), new("Sell", [new("AAA", -100m)])]));

        result.Status.Should().Be(Tokens.StatusPartial);
        result.LeftOut.Should().ContainSingle().Which.Symbol.Should().Be("NONE");
        result.Choices[0].Should().BeEquivalentTo(new { Changes = (decimal[]?)null, CashChange = (decimal?)null, WorstCondition = (int?)null, Unavailable = "ZZZ: It has no current price." });
        result.Choices[1].Changes.Should().Equal(0m);
        result.Choices[1].WorstCondition.Should().BeNull();
        result.Choices[1].CashAfter.Should().BeNull("the book did not state its cash");
        result.Summary.Should().Contain("counting 1 of 2 holdings").And.Contain("Unknown could not be measured").And.Contain("Sell loses in none");
    }

    [Fact]
    public async Task Choices_OnAKeptScenario_UseItsPrices_AndRefuseAPriceThatWasNotKept()
    {
        var record = await KeepAsync(Book(100_000m, Held("AAA", 100m, 10_000m)) with { ResolveMark = Marks(("BBB", 50m)) }, new());
        _clock.Now = Kept.AddDays(9);

        var result = (await Records().CompareChoicesAsync(null, new([new("Fall", -20m)], [new("Sell", [new("AAA", -50m)]), new("Buy", [new("BBB", 1m)])], RecordId: record.RecordId)))!;

        result.StartedFrom.Should().Be(Kept);
        result.DoingNothing!.Changes.Should().Equal(-2_000m);
        result.Choices[0].Changes.Should().Equal(-1_000m);
        result.Choices[1].Unavailable.Should().Contain("were not kept");
        (await Records().CompareChoicesAsync(null, new([new("Fall")], [], RecordId: new string('0', 32)))).Should().BeNull();
    }

    [Fact]
    public void Choices_Validate_NamesTheConditionOrChoiceAtFault()
    {
        HoldingsConditionDto[] fall = [new("Fall", -20m)];
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest(fall, [])).Should().BeNull();
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest([], [])).Should().Contain("between one and 8");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest([new("Too far", -100m)], [])).Should().StartWith("Too far: The price change");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest([new("Fall"), new(" fall ")], [])).Should().Contain("Two conditions are called");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest(fall, [new(" do nothing", [new("A", 1m)])])).Should().Contain("always shown");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest(fall, [new("Empty", [])])).Should().StartWith("Empty: give at least one trade");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest(fall, [new("Zero", [new("A", 0m)])])).Should().StartWith("Zero: Each trade needs");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest(fall, [.. Enumerable.Range(0, 6).Select(i => new HoldingsChoiceDto($"c{i}", [new("A", 1m)]))])).Should().Contain("at most 5");
        HoldingsScenarioService.ValidateChoices(new HoldingsChoicesRequest(fall, [], OptionRatePercent: 26m)).Should().Contain("interest rate for options");
    }

    // ------------------------------------------------------------------ //

    private HoldingsScenarioService Scenarios(FakeSecurityMaster? master = null) =>
        new(new StrategyBuilderDiscoveryService(_root, new StrategyBuilderReferenceService(master)), _clock);

    // A new instance each time, so nothing can be remembered outside the files.
    private HoldingsScenarioRecordService Records() => new(Scenarios(), _root, _clock);

    private Task<HoldingsScenarioRecordDto> KeepAsync(HoldingsScenarioBook book, HoldingsScenarioRequest request) => Records().KeepAsync(Paper, book, new(request, "Kept"), "ops");

    private async Task<HoldingsScenarioSinceDto> SinceAsync(HoldingsScenarioRecordDto record, HoldingsScenarioBook book) => (await Records().CompareSinceAsync(Paper, book, record.RecordId))!;

    private static HoldingsScenarioPosition Held(string symbol, decimal quantity, decimal? value) => new(symbol, quantity, 1m, value);

    private static HoldingsScenarioPosition Option(string symbol, decimal contracts, decimal price) => new(symbol, contracts, 100m, contracts * 100m * price);

    private static HoldingsScenarioBook Book(decimal? value, params HoldingsScenarioPosition[] positions) => new(positions, "USD", value, static _ => null);

    private static Func<string, ScenarioMark?> Marks(params (string Symbol, decimal Price)[] marks) =>
        symbol => marks.Where(mark => mark.Symbol == symbol).Select(mark => (ScenarioMark?)new ScenarioMark(mark.Price, null)).FirstOrDefault();

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
