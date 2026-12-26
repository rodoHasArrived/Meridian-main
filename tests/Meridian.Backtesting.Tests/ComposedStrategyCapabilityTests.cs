using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Tests for what a strategy definition can express beyond a single entry/exit rule: custom
/// vocabulary, indicators, rebalances, halts, order styles, cooldowns, short selling, and the
/// diagnostics and catalog a builder UI relies on.
/// </summary>
public sealed class ComposedStrategyCapabilityTests
{
    // ------------------------------------------------------------------ //
    //  Extending the vocabulary                                            //
    // ------------------------------------------------------------------ //

    [Fact]
    public void CustomFunctionFieldAndVariable_AreUsableWithoutChangingTheEngine()
    {
        var extensions = StrategyExtensions.CreateDefault()
            .Register(new ScalarStrategyFunction(
                "bp", "Custom", "Converts a fraction to basis points.", [new("x", "A fraction.")], a => a[0] * 10_000d))
            .Register(new StatefulStrategyFunction(
                "running_total", "Custom", "Sum of every value seen.", [new("value", "Value to add.")], _ => new RunningTotal()))
            .Register(new StrategyInstrumentField("range", "High minus low.", (i, _) => i.CurrentBar is { } bar ? (double)(bar.High - bar.Low) : null))
            .Register(new StrategyVariable("is_january", "1 in January.", c => c.Date.Month == 1 ? 1d : 0d));

        var definition = Base() with
        {
            Series =
            [
                new() { Name = "a", Expression = "bp(0.0025)" },
                new() { Name = "b", Expression = "running_total(X.close)" },
                new() { Name = "c", Expression = "X.range + is_january" }
            ]
        };

        var strategy = new ComposedStrategy(definition, extensions);
        Run(strategy, [10m, 20m, 30m]);

        strategy.Journal[^1].Series.Should().BeEquivalentTo(new Dictionary<string, double?> { ["a"] = 25d, ["b"] = 60d, ["c"] = 3d },
            "bars span close ± 1, so the range is 2, and the run is in January");
        StrategyDefinitionValidator.Validate(definition).Should().Contain(d => d.Message.Contains("Unknown function 'bp'"),
            "the same definition is invalid against the built-in vocabulary alone");
        StrategyBuilderCatalog.Describe(extensions).Functions.Should().Contain(f => f.Name == "running_total" && f.SeriesOnly);
    }

    [Theory]
    [InlineData("if")]
    [InlineData("mean")]
    [InlineData("2fast")]
    public void Register_RejectsReservedDuplicateAndMalformedNames(string name)
    {
        var act = () => StrategyExtensions.CreateDefault().Register(
            new ScalarStrategyFunction(name, "Custom", "", [new("x", "")], a => a[0]));

        act.Should().Throw<ArgumentException>();
    }

    private sealed class RunningTotal : IStatefulStrategyFunctionInstance
    {
        private double _total;

        public double? Advance(ReadOnlySpan<double?> inputs) => inputs[0] is { } value ? _total += value : null;

        public void Reset() => _total = 0d;
    }

    // ------------------------------------------------------------------ //
    //  Built-in indicators                                                 //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Indicators_MatchHandComputedValues()
    {
        decimal[] closes = [10m, 11m, 12m, 11m, 13m];

        Evaluate("pct_change(X.close, 2)", closes).Should().BeApproximately(13d / 12d - 1d, 1e-12);
        Evaluate("change(X.close, 1)", closes).Should().Be(2d);
        Evaluate("percent_rank(X.close, 5)", closes).Should().Be(1d);
        Evaluate("slope(X.close, 3)", closes).Should().BeApproximately(0.5d, 1e-12);
        Evaluate("rsi(X.close, 2)", closes).Should().BeApproximately(100d - 100d / (1d + 1.25d / 0.25d), 1e-9);
        Evaluate("corr(X.close, X.close * 2 + 1, 4)", closes).Should().BeApproximately(1d, 1e-12);
        Evaluate("beta(X.close * 3, X.close, 4)", closes).Should().BeApproximately(3d, 1e-12);
        Evaluate("cross_above(X.close, 12)", closes).Should().Be(1d);
        Evaluate("cross_below(X.close, 12)", closes).Should().Be(0d);
        Evaluate("days_since(X.close == 12)", closes).Should().Be(2d);
        // True ranges are 2, 2, 2, 2, 3 (the last day gaps up from 11 to a 14 high); Wilder-smoothed over 2.
        Evaluate("atr(X.high, X.low, X.close, 2)", closes).Should().BeApproximately(2.5d, 1e-12);
        Evaluate("round(2.5) + round(1.26, 1) + floor(1.9) + ceil(1.1) + sign(-3) + pow(2, 3) + clamp(9, 0, 5)", closes).Should().BeApproximately(19.3d, 1e-12);
    }

    [Fact]
    public void Ema_FollowsItsRecurrence()
    {
        // alpha = 0.5: 10 -> 10.5 -> 11.25 -> 11.125 -> 12.0625
        Evaluate("ema(X.close, 3)", [10m, 11m, 12m, 11m, 13m]).Should().BeApproximately(12.0625d, 1e-12);
        Evaluate("ema(X.close, 3)", [10m, 11m]).Should().BeNull("a full window has not been seen");
    }

    [Fact]
    public void HalfLife_RecoversTheDecayRateOfAMeanRevertingSeries()
    {
        // x halves its distance to 100 every day, so the half-life is exactly one trading day.
        var closes = Enumerable.Range(0, 12).Select(i => 100m + 64m / (decimal)Math.Pow(2, i)).ToArray();

        Evaluate("half_life(X.close, 10)", closes).Should().BeApproximately(1d, 1e-6);
        Evaluate("half_life(X.close, 10)", [.. Enumerable.Range(0, 12).Select(i => 100m + i)]).Should().BeNull("a trend is not mean-reverting");
    }

    [Fact]
    public void Variables_ExposeCalendarAndPortfolioState()
    {
        // The run starts Monday 2016-01-04.
        Evaluate("day_of_week * 100 + month * 10 + trading_day", [10m, 10m, 10m]).Should().Be(313d);
        Evaluate("year", [10m]).Should().Be(2016d);
        Evaluate("portfolio_value - cash", [10m]).Should().Be(0d);
        Evaluate("drawdown", [10m, 10m]).Should().Be(0d);
        Evaluate("daily_return", [10m]).Should().BeNull("there is no previous close on the first day");
    }

    // ------------------------------------------------------------------ //
    //  Rebalances                                                          //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Rebalance_MovesToTargetWeightsAndRespectsItsInterval()
    {
        var definition = new StrategyDefinition
        {
            Name = "60/40",
            Instruments = [new() { Alias = "S", Symbol = "STK" }, new() { Alias = "B", Symbol = "BND" }],
            Rebalances =
            [
                new()
                {
                    Name = "monthly",
                    EveryDays = 5,
                    Targets = [new() { Instrument = "S", Weight = "0.6" }, new() { Instrument = "B", Weight = "0.4" }],
                    Tolerance = 0.02m
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);
        var days = Enumerable.Range(0, 12).Select(i => Day(("STK", i < 6 ? 100m : 150m), ("BND", 50m))).ToList();

        var context = Run(strategy, days, "STK", "BND");

        var rebalanceDays = strategy.Journal
            .Select((row, index) => (index, row.Events))
            .Where(x => x.Events.Any(e => e.Action == ComposedStrategyAction.Rebalance))
            .Select(x => x.index);
        rebalanceDays.Should().Equal([0, 10], "day 5 is inside tolerance, and the stock's jump on day 6 waits for the next allowed day");
        context.Orders.Take(2).Select(o => (o.Symbol, o.Quantity)).Should().Equal(("STK", 150), ("BND", 200));
        context.Orders.Skip(2).Select(o => o.Symbol).Should().Equal(["STK", "BND"], "the sell is placed before the buy it funds");
        var weight = context.Positions["STK"].Quantity * 150m / context.PortfolioValue;
        weight.Should().BeApproximately(0.6m, 0.01m);
    }

    [Fact]
    public void Rebalance_WithConditionalWeights_ExpressesARiskOnRiskOffSwitch()
    {
        var definition = new StrategyDefinition
        {
            Name = "Trend switch",
            Instruments = [new() { Alias = "S", Symbol = "STK" }],
            Series = [new() { Name = "trend", Expression = "S.close > mean(S.close, 3, 3)" }],
            Rebalances = [new() { Name = "switch", Targets = [new() { Instrument = "S", Weight = "if(trend, 0.9, 0)" }] }]
        };
        var strategy = new ComposedStrategy(definition);

        var context = Run(strategy, [10m, 11m, 12m, 12m, 9m, 8m, 7m], "STK");

        context.Orders.Select(o => Math.Sign(o.Quantity)).Should().Equal([1, -1], "it buys once the trend is up and sells when it breaks");
        context.Positions["STK"].Quantity.Should().Be(0);
    }

    // ------------------------------------------------------------------ //
    //  Halts                                                               //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Halt_BlocksEntriesClosesTradesAndResumesAfterItsTerm()
    {
        var definition = Base() with
        {
            Rules =
            [
                new()
                {
                    Name = "always_in",
                    Entry = "true",
                    Notional = "0.9 * portfolio_value",
                    Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "never", When = "false" }]
                }
            ],
            Halts = [new() { Reason = "daily_loss", When = "daily_return < -0.015", ResumeAfterDays = 2, CloseOpenTrades = true }]
        };
        var strategy = new ComposedStrategy(definition);

        Run(strategy, [100m, 100m, 90m, 90m, 90m, 90m]);

        var events = strategy.Journal.SelectMany((row, day) => row.Events.Select(e => (day, e.Action, e.Reason))).ToList();
        events.Should().Equal(
            (0, ComposedStrategyAction.Enter, null),
            (2, ComposedStrategyAction.Halt, "daily_loss"),
            (2, ComposedStrategyAction.Exit, "halt:daily_loss"),
            (2, ComposedStrategyAction.Blocked, "halted:daily_loss"),
            (3, ComposedStrategyAction.Blocked, "halted:daily_loss"),
            (4, ComposedStrategyAction.Resume, "daily_loss"),
            (4, ComposedStrategyAction.Enter, null));
    }

    [Fact]
    public void Halt_WithoutATerm_LastsForTheRestOfTheRun()
    {
        var definition = Base() with { Halts = [new() { Reason = "stop", When = "trading_day == 2" }] };
        var strategy = new ComposedStrategy(definition);

        Run(strategy, [10m, 10m, 10m, 10m]);

        strategy.HaltReason.Should().Be("stop");
        strategy.Journal.SelectMany(row => row.Events).Should().ContainSingle(e => e.Action == ComposedStrategyAction.Halt)
            .And.NotContain(e => e.Action == ComposedStrategyAction.Resume);
    }

    [Fact]
    public void AlignedV2_AHaltWhoseOrLeftSideIsMissing_DoesNotFire_AndIsJournaledOncePerStretch()
    {
        // avg needs three closes, so it is missing on the first two days.
        var definition = Base() with
        {
            Series = [new() { Name = "avg", Expression = "mean(X.close, 3, 3)" }],
            Halts = [new() { Reason = "stop", When = "avg > 1000 || trading_day <= 2" }]
        };
        var v1 = new ComposedStrategy(definition);
        var v2 = new ComposedStrategy(definition with { ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 });
        var fixedV2 = new ComposedStrategy(definition with
        {
            ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
            Halts = [new() { Reason = "stop", When = "coalesce(avg > 1000, false) || trading_day <= 2" }]
        });

        Run(v1, [10m, 10m, 10m, 10m]);
        Run(v2, [10m, 10m, 10m, 10m]);
        Run(fixedV2, [10m, 10m, 10m, 10m]);

        Events(v1).Should().Equal([(0, ComposedStrategyAction.Halt, "stop")], "builder-v1 decides || on its known right side");
        Events(v2).Should().Equal([(0, ComposedStrategyAction.Unavailable, "halt:stop")],
            "aligned-v2 reads || left to right, so the halt defers, and the deferral is journaled once for the two missing days");
        v2.HaltReason.Should().BeNull();
        Events(fixedV2).Should().Equal([(0, ComposedStrategyAction.Halt, "stop")], "coalesce restores firing on the right side alone");
    }

    [Fact]
    public void AlignedV2_AnUnavailableExit_IsJournaled_AndTheTradeClosesOnceTheExitHasAValue()
    {
        var definition = Base() with
        {
            Series = [new() { Name = "avg", Expression = "mean(X.close, 3, 3)" }],
            Rules = [BuyOnce() with { Exits = [new() { Reason = "time", When = "avg > 1000 || holding_days >= 1" }] }]
        };
        var v1 = new ComposedStrategy(definition);
        var v2 = new ComposedStrategy(definition with { ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 });

        Run(v1, [10m, 10m, 10m, 10m]);
        Run(v2, [10m, 10m, 10m, 10m]);

        Events(v1).Should().Equal((0, ComposedStrategyAction.Enter, null), (1, ComposedStrategyAction.Exit, "time"));
        Events(v2).Should().Equal(
            (0, ComposedStrategyAction.Enter, null),
            (1, ComposedStrategyAction.Unavailable, "exit:time"),
            (2, ComposedStrategyAction.Exit, "time"));
    }

    [Fact]
    public void AlignedV2_AnUnavailableRebalanceGate_IsJournaled_AndBuilderV1StaysQuiet()
    {
        var definition = Base() with
        {
            Series = [new() { Name = "avg", Expression = "mean(X.close, 3, 3)" }],
            Rebalances = [new() { Name = "hold", When = "avg > 0", Targets = [new() { Instrument = "X", Weight = "0.5" }] }]
        };
        var v1 = new ComposedStrategy(definition);
        var v2 = new ComposedStrategy(definition with { ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2 });

        Run(v1, [10m, 10m, 10m, 10m]);
        Run(v2, [10m, 10m, 10m, 10m]);

        v1.Journal.SelectMany(row => row.Events).Should().NotContain(e => e.Action == ComposedStrategyAction.Unavailable);
        Events(v2).Should().StartWith([(0, ComposedStrategyAction.Unavailable, "when")])
            .And.ContainSingle(e => e.Action == ComposedStrategyAction.Unavailable);
        Events(v2).Should().Contain(e => e.Day == 2 && e.Action == ComposedStrategyAction.Rebalance);
        Events(v2).Where(e => e.Action == ComposedStrategyAction.Rebalance)
            .Should().Equal(Events(v1).Where(e => e.Action == ComposedStrategyAction.Rebalance), "only the journal note differs");
    }

    private static List<(int Day, ComposedStrategyAction Action, string? Reason)> Events(ComposedStrategy strategy) =>
        [.. strategy.Journal.SelectMany((row, day) => row.Events.Select(e => (day, e.Action, e.Reason)))];

    // ------------------------------------------------------------------ //
    //  Order styles, cooldown, short selling                              //
    // ------------------------------------------------------------------ //

    [Fact]
    public void LimitOrderStyle_RestsOnThePatientSideOfTheClose()
    {
        var definition = Base() with
        {
            Rules =
            [
                BuyOnce() with
                {
                    EntryOrder = new() { Type = StrategyOrderType.Limit, LimitOffsetBps = 50m },
                    ExitOrder = new() { Type = StrategyOrderType.Limit, LimitOffsetBps = 50m },
                    Exits = [new() { Reason = "time", When = "holding_days >= 1" }]
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);

        var context = Run(strategy, [200m, 200m, 200m]);

        context.Orders[0].Should().BeEquivalentTo(new { Type = OrderType.Limit, LimitPrice = 199m, Quantity = 5L });
        context.Orders[1].Should().BeEquivalentTo(new { Type = OrderType.Limit, LimitPrice = 201m, Quantity = -5L });
    }

    [Fact]
    public void Cooldown_DelaysReentryAfterAnExit()
    {
        var definition = Base() with
        {
            Rules = [BuyOnce() with { Entry = "true", CooldownDays = 2, Exits = [new() { Reason = "time", When = "holding_days >= 1" }] }]
        };
        var strategy = new ComposedStrategy(definition);

        Run(strategy, [10m, 10m, 10m, 10m, 10m]);

        strategy.Journal.Select(row => row.Events.Single()).Select(e => (e.Action, e.Reason)).Should().Equal(
            (ComposedStrategyAction.Enter, null),
            (ComposedStrategyAction.Exit, "time"),
            (ComposedStrategyAction.Blocked, "cooldown"),
            (ComposedStrategyAction.Blocked, "cooldown"),
            (ComposedStrategyAction.Enter, null));
    }

    [Fact]
    public void SellLeg_IsCappedAtHoldingsUnlessShortSellingIsAllowed()
    {
        StrategyDefinition Definition(bool allowShort) => new()
        {
            Name = "Pair",
            AllowShort = allowShort,
            Instruments = [new() { Alias = "L", Symbol = "LNG" }, new() { Alias = "S", Symbol = "SHT" }],
            Rules =
            [
                new()
                {
                    Name = "pair",
                    Entry = "trading_day == 1",
                    Notional = "5000",
                    Legs = [new() { Instrument = "L", Side = TradeLegSide.Buy }, new() { Instrument = "S", Side = TradeLegSide.Sell }],
                    Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
                }
            ]
        };
        var days = Enumerable.Range(0, 5).Select(_ => Day(("LNG", 50m), ("SHT", 25m))).ToList();

        var longOnly = new ComposedStrategy(Definition(allowShort: false));
        Run(longOnly, days, "LNG", "SHT");
        longOnly.Journal[0].Events.Single().Should().BeEquivalentTo(
            new ComposedStrategyEvent("pair", ComposedStrategyAction.Blocked, "size_too_small"), "there is nothing held to sell");

        var shortable = new ComposedStrategy(Definition(allowShort: true));
        var context = Run(shortable, days, "LNG", "SHT");
        context.Orders.Select(o => (o.Symbol, o.Quantity)).Should().Equal(
            ("SHT", -200), ("LNG", 100),    // open: short 200, long 100
            ("LNG", -100), ("SHT", 200));   // close: reverse share for share
        context.Positions["SHT"].Quantity.Should().Be(0);
        context.Positions["LNG"].Quantity.Should().Be(0);
    }

    // ------------------------------------------------------------------ //
    //  Diagnostics, catalog, journal export                               //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Validate_ReportsEveryProblemWithItsLocation()
    {
        var definition = Base() with
        {
            Name = "",
            Series = [new() { Name = "ok", Expression = "X.close" }, new() { Name = "bad", Expression = "X.close +" }],
            Rules = [BuyOnce() with { Entry = "bad > nope", Exits = [new() { Reason = "", When = "holding_days >" }] }]
        };

        var diagnostics = StrategyDefinitionValidator.Validate(definition);

        diagnostics.Where(d => d.Severity == StrategyDiagnosticSeverity.Error).Select(d => d.Path).Should().Equal(
            "name", "series[1].expression", "rules[0].entry", "rules[0].exits[0].reason", "rules[0].exits[0].when");
        diagnostics.Should().NotContain(d => d.Message.Contains("'bad'"), "a series that failed to compile still owns its name");
        StrategyDefinitionValidator.IsRunnable(diagnostics).Should().BeFalse();

        var act = () => new ComposedStrategy(definition);
        act.Should().Throw<StrategyDefinitionException>().Which.Diagnostics.Should().BeEquivalentTo(diagnostics);
    }

    [Fact]
    public void Validate_WarnsWithoutBlocking()
    {
        var definition = Base() with { Parameters = new Dictionary<string, double> { ["unused"] = 1 } };

        var diagnostics = StrategyDefinitionValidator.Validate(definition);

        diagnostics.Should().BeEquivalentTo(
        [
            new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Warning, "parameters.unused", "Parameter 'unused' is never used."),
            new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Warning, "", "The strategy has no base allocation, rules, or rebalances, so it will never trade.")
        ]);
        StrategyDefinitionValidator.IsRunnable(diagnostics).Should().BeTrue();
        new ComposedStrategy(definition).Diagnostics.Should().HaveCount(2);
    }

    [Fact]
    public void Catalog_DescribesTheWholeVocabulary()
    {
        var catalog = StrategyBuilderCatalog.Describe();

        catalog.Functions.Select(f => f.Name).Should().Contain(["zscore", "ema", "half_life", "if", "min"]).And.BeEquivalentTo(
            catalog.Functions.Select(f => f.Name).Distinct(), "every function is listed once");
        catalog.Functions.Single(f => f.Name == "zscore").Should().BeEquivalentTo(new
        {
            Category = "Rolling",
            Signature = "zscore(value, window, [min_observations])",
            SeriesOnly = true
        });
        catalog.Functions.Single(f => f.Name == "min").Signature.Should().Be("min(a, b, ...)");
        catalog.Fields.Select(f => f.Name).Should().Contain(["close", "dollar_volume", "position_value", "weight"]);
        catalog.Variables.Single(v => v.Name == "holding_days").Description.Should().EndWith("Exit conditions only.");
        catalog.Functions.Should().OnlyContain(f => f.Description.Length > 0);

        var json = StrategyDefinitionJson.Serialize(catalog);
        json.Should().Contain("\"seriesOnly\": true").And.Contain("\"operators\"");
    }

    [Fact]
    public void EveryCataloguedName_CompilesInADefinition()
    {
        var catalog = StrategyBuilderCatalog.Describe();
        var series = catalog.Fields.Select(f => $"X.{f.Name}")
            .Concat(catalog.Variables.Where(v => !v.Description.EndsWith("Exit conditions only.")).Select(v => v.Name))
            .Select((expression, i) => new SeriesDefinition { Name = $"s{i}", Expression = expression })
            .ToList();

        var diagnostics = StrategyDefinitionValidator.Validate(Base() with { Series = series });

        diagnostics.Should().NotContain(d => d.Severity == StrategyDiagnosticSeverity.Error);
    }

    [Fact]
    public void JournalToCsv_WritesOneRowPerDayWithSeriesAndEvents()
    {
        var strategy = new ComposedStrategy(Base() with
        {
            Series = [new() { Name = "m", Expression = "mean(X.close, 2, 2)" }],
            Rules = [BuyOnce()]
        });

        Run(strategy, [10m, 20m]);

        strategy.JournalToCsv().Should().Be(
            "date,m,events\n" +
            "2016-01-04,,buy_once:Enter:\n" +
            "2016-01-05,15,\n");
    }

    [Fact]
    public void Json_RoundTripsEveryKindOfElement()
    {
        var definition = Base() with
        {
            Description = "Everything at once",
            AllowShort = true,
            Rules = [BuyOnce() with { CooldownDays = 3, EntryOrder = new() { Type = StrategyOrderType.Limit, LimitOffsetBps = 12.5m } }],
            Rebalances = [new() { Name = "r", When = "day_of_week == 1", EveryDays = 5, Targets = [new() { Instrument = "X", Weight = "0.5" }] }],
            Halts = [new() { Reason = "dd", When = "drawdown < -0.2", ResumeAfterDays = 10, CloseOpenTrades = true }]
        };

        var parsed = StrategyDefinitionJson.Parse(StrategyDefinitionJson.Serialize(definition));

        StrategyDefinitionJson.Serialize(parsed).Should().Be(StrategyDefinitionJson.Serialize(definition));
        parsed.Rules[0].EntryOrder.Should().Be(new OrderStyle { Type = StrategyOrderType.Limit, LimitOffsetBps = 12.5m });
        parsed.Halts[0].CloseOpenTrades.Should().BeTrue();
        StrategyDefinitionValidator.IsRunnable(StrategyDefinitionValidator.Validate(parsed)).Should().BeTrue();
    }

    // ------------------------------------------------------------------ //
    //  Plumbing                                                            //
    // ------------------------------------------------------------------ //

    private static StrategyDefinition Base() => new()
    {
        Name = "Test",
        Instruments = [new() { Alias = "X", Symbol = "XYZ" }]
    };

    private static TradeRule BuyOnce() => new()
    {
        Name = "buy_once",
        Entry = "trading_day == 1",
        Notional = "1000",
        Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
        Exits = [new() { Reason = "never", When = "false" }]
    };

    private static double? Evaluate(string expression, decimal[] closes)
    {
        var strategy = new ComposedStrategy(Base() with { Series = [new() { Name = "value", Expression = expression }] });
        Run(strategy, closes);
        return strategy.Journal[^1].Series["value"];
    }

    private static IReadOnlyDictionary<string, decimal> Day(params (string Symbol, decimal Price)[] prices) =>
        prices.ToDictionary(price => price.Symbol, price => price.Price);

    private static ScriptedBacktestContext Run(ComposedStrategy strategy, decimal[] closes, string symbol = "XYZ") =>
        Run(strategy, [.. closes.Select(close => Day((symbol, close)))], symbol);

    /// <summary>
    /// Drives a strategy day by day: orders placed at one day end fill in full at the next
    /// day's close before that day's bars are delivered. Each bar spans close ± 1.
    /// </summary>
    private static ScriptedBacktestContext Run(
        ComposedStrategy strategy, IReadOnlyList<IReadOnlyDictionary<string, decimal>> days, params string[] symbols)
    {
        var context = new ScriptedBacktestContext(25_000m, symbols);
        var date = new DateOnly(2016, 1, 4);
        foreach (var day in days)
        {
            context.CurrentDate = date;
            foreach (var symbol in symbols)
            {
                var price = day[symbol];
                context.SetPrice(symbol, price);
                foreach (var fill in context.FillPending(symbol, price))
                    strategy.OnOrderFill(fill, context);
                strategy.OnBar(new HistoricalBar(symbol, date, price, price + 1m, price - 1m, price, 1_000, "test"), context);
            }

            strategy.OnDayEnd(date, context);
            date = date.AddDays(1);
        }

        return context;
    }
}
