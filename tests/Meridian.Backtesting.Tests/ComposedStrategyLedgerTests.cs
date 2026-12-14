using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Tests for what a run reports about itself: each trade's outcome against not having traded,
/// and how complete and trustworthy the price history it ran on was.
/// </summary>
public sealed class ComposedStrategyLedgerTests
{
    private static readonly DateOnly Start = new(2016, 1, 4);

    // ------------------------------------------------------------------ //
    //  Trade ledger                                                        //
    // ------------------------------------------------------------------ //

    [Fact]
    public void BuyTrade_RecordsFillsHoldingPeriodAndGain()
    {
        var strategy = new ComposedStrategy(OneInstrument() with { Rules = [BuyOnDay(1, exitAfter: 3)] });

        // Decided on day 0 at 100, filled on day 1 at 100; exit decided on day 3, filled on day 4 at 110.
        Drive(strategy, Days(("XYZ", [100m, 100m, 104m, 108m, 110m, 110m])));

        var trade = strategy.Trades.Should().ContainSingle().Subject;
        trade.Should().BeEquivalentTo(new
        {
            Rule = "buy",
            Status = ComposedTradeStatus.Closed,
            EntryDate = Start,
            ExitDate = (DateOnly?)Start.AddDays(3),
            ExitReason = "time",
            ClosedDate = (DateOnly?)Start.AddDays(4),
            HoldingDays = (int?)3,
            Notional = 1_000m,
            RelativePnl = (decimal?)100m,
            Commissions = 0m
        });
        trade.Return.Should().Be(0.1);
        trade.Legs.Should().ContainSingle().Which.Should().BeEquivalentTo(new ComposedTradeLeg(
            "X", "XYZ", TradeLegSide.Buy, EntryQuantity: 10, EntryNotional: 1_000m, ExitQuantity: 10, ExitNotional: 1_100m, Commission: 0m));
    }

    [Fact]
    public void RotationTrade_IsMeasuredAgainstNotHavingRotated()
    {
        var definition = new StrategyDefinition
        {
            Name = "Rotation",
            Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }],
            BaseAllocations = [new() { Instrument = "B", Weight = 0.8m }],
            Rules =
            [
                new()
                {
                    Name = "into_a",
                    Entry = "trading_day == 3",
                    Notional = "5000",
                    Legs = [new() { Instrument = "B", Side = TradeLegSide.Sell }, new() { Instrument = "A", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);

        // B is flat at 50. A is bought at 100 and sold at 110: the rotation made 10% on what it moved.
        Drive(strategy, Days(("AAA", [100m, 100m, 100m, 100m, 105m, 110m, 110m, 110m]), ("BBB", [50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m])));

        var trade = strategy.Trades.Should().ContainSingle().Subject;
        trade.Status.Should().Be(ComposedTradeStatus.Closed);
        trade.Notional.Should().Be(5_000m, "the rotation is sized by what it sold");
        trade.RelativePnl.Should().Be(500m);
        trade.Legs.Select(leg => (leg.Instrument, leg.Side, leg.EntryQuantity, leg.ExitQuantity)).Should().Equal(
            ("B", TradeLegSide.Sell, 100L, 105L), // bought back with the proceeds expected at the exit-day close of 105
            ("A", TradeLegSide.Buy, 50L, 50L));
    }

    [Fact]
    public void RotationWhoseBuyCostMoreThanItsSaleRaised_ReturnsTheDifferenceToCashOnExit()
    {
        var definition = new StrategyDefinition
        {
            Name = "Rotation",
            Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }],
            BaseAllocations = [new() { Instrument = "B", Weight = 0.8m }],
            Rules =
            [
                new()
                {
                    Name = "into_a",
                    Entry = "trading_day == 3",
                    Notional = "5000",
                    Legs = [new() { Instrument = "B", Side = TradeLegSide.Sell }, new() { Instrument = "A", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);

        // Sized at A = 100 but filled at 120: 100 B sold for 5,000, 50 A bought for 6,000, the
        // extra 1,000 drawn from cash. A is then flat, so reversing must leave B where it started.
        Drive(strategy, Days(("AAA", [100m, 100m, 100m, 120m, 120m, 120m, 120m, 120m]), ("BBB", [50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m])));

        var trade = strategy.Trades.Should().ContainSingle().Subject;
        trade.Notional.Should().Be(6_000m, "the larger side is the money the trade moved");
        trade.RelativePnl.Should().Be(0m);
        trade.Legs.Select(leg => (leg.Instrument, leg.EntryQuantity, leg.ExitQuantity)).Should().Equal(
            ("B", 100L, 100L), // not 120: the 1,000 the entry drew from cash goes back to cash
            ("A", 50L, 50L));
    }

    [Fact]
    public void LosingAndUnfinishedTrades_AreReportedHonestly()
    {
        var strategy = new ComposedStrategy(OneInstrument() with
        {
            Rules = [BuyOnDay(1, exitAfter: 2) with { Entry = "trading_day == 1 || trading_day == 6" }]
        });

        // First trade: in at 100, out at 90. Second: decided on day 5 at 90, filled on the last
        // day at 99, and never told to exit, so it is marked at 99 for no gain.
        Drive(strategy, Days(("XYZ", [100m, 100m, 95m, 90m, 90m, 90m, 99m])));

        strategy.Trades.Select(trade => (trade.Status, trade.RelativePnl)).Should().Equal(
            (ComposedTradeStatus.Closed, -100m),
            (ComposedTradeStatus.Open, 0m));
        strategy.TradeStatistics.Should().BeEquivalentTo(new
        {
            ClosedTrades = 1,
            UnfinishedTrades = 1,
            Wins = 0,
            WinRate = (double?)0d,
            TotalRelativePnl = -100m,
            AverageReturn = (double?)-0.1,
            AverageHoldingDays = (double?)2d
        });
        strategy.TradeStatistics.ByExitReason.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ComposedExitReasonStatistics("time", 1, 0, -100m, -0.1));
    }

    [Fact]
    public void Statistics_OverNoTrades_AreEmptyRatherThanZero()
    {
        var statistics = ComposedTradeStatistics.From([]);

        statistics.ClosedTrades.Should().Be(0);
        statistics.WinRate.Should().BeNull();
        statistics.AverageReturn.Should().BeNull();
        statistics.ByExitReason.Should().BeEmpty();
    }

    // ------------------------------------------------------------------ //
    //  Data quality                                                        //
    // ------------------------------------------------------------------ //

    [Fact]
    public void DataQuality_CountsPrintedCarriedStaleAndZeroVolumeDays()
    {
        var definition = new StrategyDefinition
        {
            Name = "Pair",
            Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }],
            Data = new DataPolicy { MaxStaleDays = 2 }
        };
        var strategy = new ComposedStrategy(definition);
        // B: missing on day 0 (before its first bar), then prints, then is absent for five days.
        decimal?[] b = [null, 20m, 20m, null, null, null, null, null, 20m, 20m];
        var days = Enumerable.Range(0, 10)
            .Select(i => new Dictionary<string, (decimal, long)?> { ["AAA"] = (10m, i == 4 ? 0 : 100), ["BBB"] = b[i] is { } p ? (p, 100) : null })
            .ToList();

        Drive(strategy, days);

        var report = strategy.DataQuality;
        report.TradingDays.Should().Be(10);
        report.DaysWithCarriedPrice.Should().Be(2);
        report.Instruments[0].Should().BeEquivalentTo(new { Instrument = "A", PrintedDays = 10, CarriedForwardDays = 0, StaleDays = 0, ZeroVolumeDays = 1 });
        report.Instruments[1].Should().BeEquivalentTo(new
        {
            Instrument = "B",
            PrintedDays = 4,
            CarriedForwardDays = 2,
            StaleDays = 3,
            DaysBeforeFirstBar = 1,
            FirstBar = (DateOnly?)Start.AddDays(1),
            LastBar = (DateOnly?)Start.AddDays(9)
        });
        report.Warnings.Should().Contain(w => w.StartsWith("BBB had no bar on 6 of 10 trading days (60%)"))
            .And.Contain(w => w.StartsWith("On 2 of 10 trading days (20%) at least one instrument's price was carried forward"));
    }

    [Fact]
    public void DataQuality_FlagsYearsWhosePricesDoNotLookAsTraded()
    {
        var strategy = new ComposedStrategy(OneInstrument());
        // 2016: prices with a third decimal on every day, as a back-adjusted series has. 2017: whole cents.
        var days = Enumerable.Range(0, 120)
            .Select(i => new Dictionary<string, (decimal, long)?> { ["XYZ"] = (i < 60 ? 23.413m + i * 0.007m : 25.50m + i * 0.01m, 100) })
            .ToList();

        Drive(strategy, days, firstDay: new DateOnly(2016, 11, 2));

        var instrument = strategy.DataQuality.Instruments.Single();
        instrument.SuspectAdjustedYears.Should().Equal(2016);
        instrument.WholeCentCloseShare.Should().BeInRange(0.45, 0.6);
        strategy.DataQuality.Warnings.Should().ContainSingle(w => w.StartsWith("XYZ prices in 2016 look back-adjusted"));
    }

    [Fact]
    public void CleanData_ProducesNoWarnings()
    {
        var strategy = new ComposedStrategy(OneInstrument());

        Drive(strategy, Days(("XYZ", [.. Enumerable.Range(0, 60).Select(i => 20m + i * 0.01m)])));

        strategy.DataQuality.Warnings.Should().BeEmpty();
        strategy.DataQuality.Instruments.Single().WholeCentCloseShare.Should().Be(1d);
    }

    [Fact]
    public void ZeroStaleLimitWithoutReset_CountsOnlyObservationsWhereEveryLegTraded()
    {
        var definition = new StrategyDefinition
        {
            Name = "Fresh only",
            Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }],
            Series =
            [
                new() { Name = "spread", Expression = "A.close - B.close" },
                new() { Name = "observations", Expression = "count(spread, 50)" }
            ],
            Data = new DataPolicy { MaxStaleDays = 0, ResetWindowsOnGap = false }
        };
        var strategy = new ComposedStrategy(definition);
        var days = Enumerable.Range(0, 10)
            .Select(i => new Dictionary<string, (decimal, long)?> { ["AAA"] = (30m, 100), ["BBB"] = i % 2 == 0 ? (20m, 100) : null })
            .ToList();

        Drive(strategy, days);

        strategy.Journal.Select(row => row.Series["spread"]).Should().Equal(10d, null, 10d, null, 10d, null, 10d, null, 10d, null);
        strategy.Journal[8].Series["observations"].Should().Be(5d, "a day on which B did not trade adds nothing, and the window is not reset by it");
    }

    // ------------------------------------------------------------------ //
    //  Plumbing                                                            //
    // ------------------------------------------------------------------ //

    [Theory]
    [InlineData(false, 50L, 6_000)]
    [InlineData(true, 41L, 4_920)]
    public void BalanceLegs_BuysOnlyWhatTheSaleRaised(bool balance, long expectedBought, int expectedCost)
    {
        var definition = new StrategyDefinition
        {
            Name = "Rotation",
            Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }],
            BaseAllocations = [new() { Instrument = "B", Weight = 0.8m }],
            Rules =
            [
                new()
                {
                    Name = "into_a",
                    Entry = "trading_day == 3",
                    Notional = "5000",
                    BalanceLegs = balance,
                    Legs = [new() { Instrument = "B", Side = TradeLegSide.Sell }, new() { Instrument = "A", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "time", When = "holding_days >= 4" }]
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);

        // Sized with A at 100, but A is 120 by the time anything fills. 100 B sell for 5,000.
        // Unbalanced, the 50 A planned are bought for 6,000; balanced, the 5,000 buys 41.
        Drive(strategy, Days(
            ("AAA", [100m, 100m, 100m, 120m, 120m, 120m, 120m, 120m, 120m]),
            ("BBB", [50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m])));

        var trade = strategy.Trades.Should().ContainSingle().Subject;
        var bought = trade.Legs.Single(leg => leg.Side == TradeLegSide.Buy);
        bought.EntryQuantity.Should().Be(expectedBought);
        bought.EntryNotional.Should().Be(expectedCost);
        trade.Legs.Single(leg => leg.Side == TradeLegSide.Sell).EntryNotional.Should().Be(5_000m);
        trade.Status.Should().Be(ComposedTradeStatus.Closed);
        bought.ExitQuantity.Should().Be(expectedBought, "the unwind sells exactly what was bought");
    }

    [Fact]
    public void BalanceLegs_CreditsEachBuyLegItsOwnShareAcrossSeparateSaleFills()
    {
        var definition = new StrategyDefinition
        {
            Name = "Two into two",
            Instruments =
            [
                new() { Alias = "S1", Symbol = "SONE" }, new() { Alias = "S2", Symbol = "STWO" },
                new() { Alias = "X", Symbol = "XXX" }, new() { Alias = "Y", Symbol = "YYY" }
            ],
            BaseAllocations = [new() { Instrument = "S1", Weight = 0.4m }, new() { Instrument = "S2", Weight = 0.4m }],
            Rules =
            [
                new()
                {
                    Name = "swap",
                    Entry = "trading_day == 3",
                    Notional = "300",
                    BalanceLegs = true,
                    Legs =
                    [
                        new() { Instrument = "S1", Side = TradeLegSide.Sell }, new() { Instrument = "S2", Side = TradeLegSide.Sell },
                        new() { Instrument = "X", Side = TradeLegSide.Buy }, new() { Instrument = "Y", Side = TradeLegSide.Buy }
                    ],
                    Exits = [new() { Reason = "time", When = "holding_days >= 6" }]
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);
        var days = Days(
            ("SONE", [50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m]),
            ("STWO", [50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m, 50m]),
            ("XXX", [1m, 1m, 1m, 1m, 1m, 1m, 1m, 1m, 1m, 1m, 1m]),
            ("YYY", [100m, 100m, 100m, 100m, 100m, 100m, 100m, 100m, 100m, 100m, 100m]));
        days[3]["STWO"] = null; // the second sale fills a day after the first

        // Two sales of 150 arrive on separate days. Each credits 75 to X and 75 to Y: X buys 75
        // shares twice, and Y, at 100 a share, can afford one only once its credit reaches 150.
        // Pooling the unspent money instead would let X take Y's first 75 and end with 187.
        Drive(strategy, days);

        var trade = strategy.Trades.Should().ContainSingle().Subject;
        trade.Legs.Where(leg => leg.Side == TradeLegSide.Sell).Select(leg => leg.EntryNotional).Should().Equal(150m, 150m);
        trade.Legs.Single(leg => leg.Instrument == "X").EntryQuantity.Should().Be(150);
        trade.Legs.Single(leg => leg.Instrument == "Y").EntryQuantity.Should().Be(1);
    }

    [Fact]
    public void Significance_SaysWhenThereAreTooFewTradesToJudge()
    {
        ComposedTrade Trade(double result) => new(
            "r", ComposedTradeStatus.Closed, Start, Start, "x", Start, 1, 1_000m, (decimal)result * 1_000m, 0m, []);

        var none = ComposedTradeSignificance.From([]);
        var few = ComposedTradeSignificance.From([Trade(0.02), Trade(-0.01), Trade(0.03)]);
        var strong = ComposedTradeSignificance.From([.. Enumerable.Range(0, 40).Select(i => Trade(0.01 + 0.001 * (i % 5)))]);
        var mixed = ComposedTradeSignificance.From([.. Enumerable.Range(0, 40).Select(i => Trade(i % 2 == 0 ? 0.03 : -0.03))]);

        none.Should().BeEquivalentTo(new { ClosedTrades = 0, MeanReturn = (double?)null, MeanReturnLow = (double?)null });
        few.ClosedTrades.Should().Be(3);
        few.MeanReturn.Should().BeApproximately(0.04 / 3, 1e-12);
        few.Verdict.Should().StartWith("Only 3 closed trades");
        strong.MeanReturnLow.Should().BeGreaterThan(0d);
        strong.ShareOfResamplesPositive.Should().Be(1d);
        strong.TStatistic.Should().BeGreaterThan(10d);
        strong.Verdict.Should().Contain("above zero");
        mixed.MeanReturn.Should().BeApproximately(0d, 1e-12);
        mixed.MeanReturnLow.Should().BeLessThan(0d);
        mixed.MeanReturnHigh.Should().BeGreaterThan(0d);
        mixed.Verdict.Should().Contain("not distinguishable from zero");
        ComposedTradeSignificance.From([.. Enumerable.Range(0, 40).Select(i => Trade(i % 2 == 0 ? 0.03 : -0.03))])
            .Should().Be(mixed, "the resampling is seeded, so the same trades give the same interval");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireFreshPrices_HidesACarriedPriceFromSignalsWithoutResettingWindows(bool requireFresh)
    {
        var definition = new StrategyDefinition
        {
            Name = "Fresh",
            Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }],
            Data = new DataPolicy { RequireFreshPrices = requireFresh },
            Series =
            [
                new() { Name = "gap", Expression = "A.close - B.close" },
                new() { Name = "seen", Expression = "count(A.close, 10)" }
            ]
        };
        var strategy = new ComposedStrategy(definition);
        var days = Days(("AAA", [10m, 11m, 12m, 13m]), ("BBB", [5m, 5m, 5m, 5m]));
        days[2]["AAA"] = null; // A prints nothing on the third day

        Drive(strategy, days);

        strategy.Journal.Select(row => row.Series["gap"]).Should().Equal(
            requireFresh ? [5d, 6d, null, 8d] : [5d, 6d, 6d, 8d]);
        strategy.Journal[^1].Series["seen"].Should().Be(
            requireFresh ? 3d : 4d, "the window keeps its earlier observations and only skips the day without a bar");
        strategy.DailyCloses.Select(day => day[0]).Should().Equal(10m, 11m, null, 13m);
        strategy.InstrumentAliases.Should().Equal("A", "B");
    }

    private static StrategyDefinition OneInstrument() => new()
    {
        Name = "One",
        Instruments = [new() { Alias = "X", Symbol = "XYZ" }]
    };

    private static TradeRule BuyOnDay(int tradingDay, int exitAfter) => new()
    {
        Name = "buy",
        Entry = $"trading_day == {tradingDay}",
        Notional = "1000",
        Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
        Exits = [new() { Reason = "time", When = $"holding_days >= {exitAfter}" }]
    };

    private static List<Dictionary<string, (decimal, long)?>> Days(params (string Symbol, decimal[] Closes)[] series) =>
        [.. Enumerable.Range(0, series[0].Closes.Length).Select(i => series.ToDictionary(s => s.Symbol, s => ((decimal, long)?)(s.Closes[i], 1_000L)))];

    /// <summary>Orders placed at one day end fill in full at the next day's close.</summary>
    private static ScriptedBacktestContext Drive(
        ComposedStrategy strategy, IReadOnlyList<Dictionary<string, (decimal Price, long Volume)?>> days, DateOnly? firstDay = null)
    {
        var symbols = strategy.Symbols.ToArray();
        var context = new ScriptedBacktestContext(25_000m, symbols);
        var date = firstDay ?? Start;
        foreach (var day in days)
        {
            context.CurrentDate = date;
            foreach (var symbol in symbols)
            {
                if (day[symbol] is not { } bar)
                    continue;
                context.SetPrice(symbol, bar.Price);
                foreach (var fill in context.FillPending(symbol, bar.Price))
                    strategy.OnOrderFill(fill, context);
                strategy.OnBar(new HistoricalBar(symbol, date, bar.Price, bar.Price, bar.Price, bar.Price, bar.Volume, "test"), context);
            }

            strategy.OnDayEnd(date, context);
            date = date.AddDays(1);
        }

        return context;
    }
}
