using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Tests for strategies described as data: the expression language, the rule engine, and
/// agreement between the preferred-rotation definition and its hand-written counterpart.
/// </summary>
public sealed class ComposedStrategyTests
{
    private const string A = "PCG-PA";
    private const string B = "PCG-PB";
    private const int Warmup = 45;

    // ------------------------------------------------------------------ //
    //  Parity with the hand-written rotation                              //
    // ------------------------------------------------------------------ //

    public static TheoryData<string> ParityScenarios => new()
    {
        "quiet", "into_a", "into_b", "thin_leg", "max_hold", "stop_loss", "zero_volume", "data_gap", "deviation_too_high"
    };

    [Theory]
    [MemberData(nameof(ParityScenarios))]
    public void PreferredRotationDefinition_TradesExactlyLikeTheHandWrittenStrategy(string scenario)
    {
        var days = Scenario(scenario);
        var handWritten = new PreferredPairRotationStrategy();
        var composed = new ComposedStrategy(StrategyDefinitionExamples.PreferredPairRotation());

        var expected = Run(handWritten, days, A, B);
        var actual = Run(composed, days, A, B);

        actual.Orders.Select(order => (order.Symbol, order.Quantity))
            .Should().Equal(expected.Orders.Select(order => (order.Symbol, order.Quantity)), "both must place the same orders in the same sequence");
        actual.Cash.Should().Be(expected.Cash);

        var expectedTrades = handWritten.Journal
            .Where(row => row.Action is PairRotationAction.Enter or PairRotationAction.Exit)
            .Select(row => (row.Date, Action: row.Action.ToString(), row.Action == PairRotationAction.Exit ? row.Reason : null));
        var actualTrades = composed.Journal
            .SelectMany(row => row.Events.Select(e => (row.Date, e)))
            .Where(x => x.e.Action is ComposedStrategyAction.Enter or ComposedStrategyAction.Exit)
            .Select(x => (x.Date, Action: x.e.Action.ToString(), x.e.Reason));
        actualTrades.Should().Equal(expectedTrades);
    }

    [Theory]
    [MemberData(nameof(ParityScenarios))]
    public void PreferredRotationDefinition_UnderAlignedV2_TradesExactlyLikeTheHandWrittenStrategy(string scenario)
    {
        var days = Scenario(scenario);
        var v1 = StrategyDefinitionExamples.PreferredPairRotation();
        // aligned-v2 types conditions apart from numbers, so the one numeric gate is written as a comparison.
        var v2 = v1 with
        {
            ExpressionSemantics = StrategyExpressionSemanticsVersion.AlignedV2,
            Rules = [.. v1.Rules.Select(rule => rule with
            {
                Filters = [.. rule.Filters.Select(filter => filter.Require == "A.traded && B.traded"
                    ? filter with { Require = "A.traded == 1 && B.traded == 1" }
                    : filter)]
            })]
        };
        StrategyDefinitionValidator.Validate(v1 with { ExpressionSemantics = v2.ExpressionSemantics })
            .Should().Contain(item => item.Severity == StrategyDiagnosticSeverity.Error, "the unconverted gate is a number");
        StrategyDefinitionValidator.IsRunnable(StrategyDefinitionValidator.Validate(v2)).Should().BeTrue();

        var handWritten = new PreferredPairRotationStrategy();
        var composed = new ComposedStrategy(v2);
        var expected = Run(handWritten, days, A, B);
        var actual = Run(composed, days, A, B);

        actual.Orders.Select(order => (order.Symbol, order.Quantity))
            .Should().Equal(expected.Orders.Select(order => (order.Symbol, order.Quantity)), "decimal evaluation places the same orders");
        actual.Cash.Should().Be(expected.Cash);
    }

    [Fact]
    public void PreferredRotationDefinition_JournalsSeriesAndBlockingFilter()
    {
        var composed = new ComposedStrategy(StrategyDefinitionExamples.PreferredPairRotation());
        Run(composed, Scenario("deviation_too_high"), A, B);

        var row = composed.Journal[Warmup];
        row.Series.Keys.Should().Contain(["spread", "z", "deviation", "capacity"]);
        row.Series["deviation"].Should().BeGreaterThan(80d);
        row.Events.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ComposedStrategyEvent("into_a", ComposedStrategyAction.Blocked, "deviation_too_high"));
    }

    // ------------------------------------------------------------------ //
    //  A different kind of strategy from the same model                   //
    // ------------------------------------------------------------------ //

    [Fact]
    public void SingleInstrumentDipBuyer_EntersOnOversoldAndExitsOnTime()
    {
        var definition = new StrategyDefinition
        {
            Name = "Dip buyer",
            Instruments = [new() { Alias = "X", Symbol = "XYZ" }],
            Parameters = new Dictionary<string, double> { ["lookback"] = 10 },
            Series =
            [
                new() { Name = "z", Expression = "zscore(X.close, lookback, lookback)" },
                new() { Name = "pullback", Expression = "X.close / highest(X.close, lookback) - 1" }
            ],
            Rules =
            [
                new()
                {
                    Name = "buy_dip",
                    Entry = "z < -2 && pullback < -0.05",
                    Notional = "0.5 * portfolio_value",
                    Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "time", When = "holding_days >= 5" }]
                }
            ]
        };
        var strategy = new ComposedStrategy(definition);
        var days = Enumerable.Range(0, 30)
            .Select(i => (IReadOnlyDictionary<string, (decimal, long)?>)new Dictionary<string, (decimal, long)?>
            {
                ["XYZ"] = (i == 15 ? 90m : 100m + (i % 2), 10_000)
            })
            .ToList();

        var run = Run(strategy, days, "XYZ");

        var events = strategy.Journal.SelectMany((row, index) => row.Events.Select(e => (index, e.Action, e.Reason))).ToList();
        events.Should().Equal(
            (15, ComposedStrategyAction.Enter, null),
            (20, ComposedStrategyAction.Exit, "time"));
        // Half of the $25,000 portfolio at the $90 signal close.
        run.Orders.Select(order => order.Quantity).Should().Equal(138, -138);
        strategy.OpenTrades.Should().BeEmpty();
    }

    // ------------------------------------------------------------------ //
    //  Expression language                                                //
    // ------------------------------------------------------------------ //

    [Theory]
    [InlineData("1 + 2 * 3", 7d)]
    [InlineData("(1 + 2) * 3", 9d)]
    [InlineData("-2 * -3", 6d)]
    [InlineData("10 / 4", 2.5d)]
    [InlineData("3 > 2 && 2 >= 2", 1d)]
    [InlineData("3 < 2 || !(1 == 1)", 0d)]
    [InlineData("1 != 2", 1d)]
    [InlineData("abs(-4) + max(1, 5, 3) - min(2, 9)", 7d)]
    [InlineData("if(X.close > 10, 1, 2)", 1d)]
    [InlineData("coalesce(1 / 0, 42)", 42d)]
    [InlineData("is_null(1 / 0)", 1d)]
    [InlineData("X.close * k", 300d)]
    [InlineData("X.dollar_volume", 100_000d)]
    [InlineData("X.Coupon / X.CLOSE", 0.015d)]
    [InlineData("1e2 + .5", 100.5d)]
    public void Expression_EvaluatesAsExpected(string expression, double expected)
    {
        Evaluate(expression, [100m]).Should().BeApproximately(expected, 1e-12);
    }

    [Theory]
    [InlineData("1 / 0")]
    [InlineData("sqrt(-1)")]
    [InlineData("(1 / 0) > 1")]
    [InlineData("(1 / 0) && 1")]
    [InlineData("lag(X.close, 1)")]
    public void Expression_MissingValuePropagates(string expression)
    {
        Evaluate(expression, [100m]).Should().BeNull();
    }

    [Fact]
    public void Expression_LogicDecidesOnKnownOperandEvenWhenOtherIsMissing()
    {
        Evaluate("(1 / 0) && 0", [100m]).Should().Be(0d);
        Evaluate("(1 / 0) || 1", [100m]).Should().Be(1d);
    }

    [Fact]
    public void RollingFunctions_UseTheLastNTradingDaysIncludingToday()
    {
        decimal[] closes = [10m, 20m, 30m, 40m];

        Evaluate("mean(X.close, 3)", closes).Should().Be(30d);
        Evaluate("sum(X.close, 2)", closes).Should().Be(70d);
        Evaluate("median(X.close, 4)", closes).Should().Be(25d);
        Evaluate("highest(X.close, 3)", closes).Should().Be(40d);
        Evaluate("lowest(X.close, 3)", closes).Should().Be(20d);
        Evaluate("lag(X.close, 2)", closes).Should().Be(20d);
        Evaluate("count(X.close, 3)", closes).Should().Be(3d);
        Evaluate("stdev(X.close, 3)", closes).Should().BeApproximately(10d, 1e-12);
        Evaluate("zscore(X.close, 3)", closes).Should().BeApproximately(1d, 1e-12);
        Evaluate("mean(X.close, 10, 5)", closes).Should().BeNull("only four of the five required observations exist");
    }

    [Fact]
    public void RollingFunction_InsideShortCircuitedBranch_StillAdvancesEveryDay()
    {
        // The rolling mean sits behind a condition that is false until the last day.
        Evaluate("if(X.close > 35, mean(X.close, 4), 0)", [10m, 20m, 30m, 40m]).Should().Be(25d);
    }

    // ------------------------------------------------------------------ //
    //  Definition validation                                              //
    // ------------------------------------------------------------------ //

    public static TheoryData<string, Func<StrategyDefinition, StrategyDefinition>, string> InvalidDefinitions => new()
    {
        { "unknown name", d => d with { Series = [new() { Name = "s", Expression = "X.close + nope" }] }, "Unknown name 'nope'" },
        { "unknown field", d => d with { Series = [new() { Name = "s", Expression = "X.vwap" }] }, "Unknown field 'vwap'" },
        { "unknown instrument", d => d with { Series = [new() { Name = "s", Expression = "Q.close" }] }, "Unknown instrument 'Q'" },
        { "unknown function", d => d with { Series = [new() { Name = "s", Expression = "wavelet(X.close, 3)" }] }, "Unknown function 'wavelet'" },
        { "forward reference", d => d with { Series = [new() { Name = "a", Expression = "b + 1" }, new() { Name = "b", Expression = "X.close" }] }, "used before it is defined" },
        { "non-constant window", d => d with { Series = [new() { Name = "s", Expression = "mean(X.close, X.close)" }] }, "must be a number or a parameter" },
        { "syntax", d => d with { Series = [new() { Name = "s", Expression = "(X.close + " }] }, "The expression ends unexpectedly" },
        { "rolling in rule", d => d with { Rules = [d.Rules[0] with { Entry = "zscore(X.close, 5) > 2" }] }, "it can only be used in a series" },
        { "trade variable in entry", d => d with { Rules = [d.Rules[0] with { Entry = "holding_days > 2" }] }, "only available in exit conditions" },
        { "no exits", d => d with { Rules = [d.Rules[0] with { Exits = [] }] }, "at least one exit" },
        { "unknown leg instrument", d => d with { Rules = [d.Rules[0] with { Legs = [new() { Instrument = "Q" }] }] }, "Unknown instrument 'Q'" },
        { "built-in name", d => d with { Series = [new() { Name = "drawdown", Expression = "X.close" }] }, "already a built-in name" },
        { "bad window", d => d with { Series = [new() { Name = "s", Expression = "zscore(X.close, 1)" }] }, "window must be between 2" },
        { "bad order offset", d => d with { Rules = [d.Rules[0] with { EntryOrder = new() { Type = StrategyOrderType.Limit, LimitOffsetBps = 20_000m } }] }, "LimitOffsetBps" },
        { "duplicate name", d => d with { Parameters = new Dictionary<string, double> { ["X"] = 1 } }, "used more than once" },
        { "base over 100%", d => d with { BaseAllocations = [new() { Instrument = "X", Weight = 1.2m }] }, "between 0 and 1" },
        { "no instruments", d => d with { Instruments = [] }, "at least one instrument" }
    };

    [Theory]
    [MemberData(nameof(InvalidDefinitions))]
    public void InvalidDefinition_IsRejectedWithAMessageNamingTheProblem(
        string because, Func<StrategyDefinition, StrategyDefinition> mutate, string expectedMessagePart)
    {
        var act = () => new ComposedStrategy(mutate(MinimalDefinition()));

        act.Should().Throw<StrategyDefinitionException>(because).WithMessage($"*{expectedMessagePart}*");
    }

    // ------------------------------------------------------------------ //
    //  JSON                                                               //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Json_RoundTripsTheRotationDefinition()
    {
        var original = StrategyDefinitionExamples.PreferredPairRotation();

        var json = StrategyDefinitionJson.Serialize(original);
        var parsed = StrategyDefinitionJson.Parse(json);

        StrategyDefinitionJson.Serialize(parsed).Should().Be(json);
        json.Should().Contain("\"side\": \"Sell\"").And.Contain("\"entry\": \"z \\u003E entry_z\"");
        var act = () => new ComposedStrategy(parsed);
        act.Should().NotThrow();
    }

    [Fact]
    public void Json_AcceptsHandWrittenDocumentWithComments()
    {
        const string json = """
            {
              // buy and hold one instrument, trim it when it runs hot
              "name": "Trim",
              "instruments": [ { "alias": "X", "symbol": "xyz" } ],
              "series": [ { "name": "hot", "expression": "X.close / mean(X.close, 20) - 1" } ],
              "baseAllocations": [ { "instrument": "X", "weight": 0.9 } ],
              "rules": [ {
                "name": "trim",
                "entry": "hot > 0.1",
                "notional": "0.25 * X.position_value",
                "legs": [ { "instrument": "X", "side": "sell" } ],
                "exits": [ { "reason": "cooled", "when": "hot < 0.02" } ],
              } ],
            }
            """;

        var strategy = new ComposedStrategy(StrategyDefinitionJson.Parse(json));

        strategy.Symbols.Should().Equal("XYZ");
        strategy.Definition.MaxOpenTrades.Should().Be(1, "settings left out of the document keep their defaults");
        strategy.Definition.Rules[0].EntryOrderWorkingDays.Should().Be(3);
        strategy.Definition.Data.MaxStaleDays.Should().Be(3);
        strategy.Definition.Rules[0].Legs[0].Side.Should().Be(TradeLegSide.Sell);
    }

    [Theory]
    [InlineData("""{ "name": "x", "instrumnets": [] }""")]
    [InlineData("""{ "name": "x", "rules": [ { "legs": [ { "side": "Short" } ] } ] }""")]
    [InlineData("not json")]
    public void Json_RejectsUnknownPropertiesAndValues(string json)
    {
        var act = () => StrategyDefinitionJson.Parse(json);

        act.Should().Throw<StrategyDefinitionException>();
    }

    // ------------------------------------------------------------------ //
    //  Plumbing                                                            //
    // ------------------------------------------------------------------ //

    private static StrategyDefinition MinimalDefinition() => new()
    {
        Name = "Minimal",
        Instruments = [new() { Alias = "X", Symbol = "XYZ", Constants = new Dictionary<string, double> { ["coupon"] = 1.5 } }],
        Parameters = new Dictionary<string, double> { ["k"] = 3 },
        Rules =
        [
            new()
            {
                Name = "r",
                Entry = "X.close < 0",
                Notional = "1000",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "never", When = "false" }]
            }
        ]
    };

    /// <summary>Value of <paramref name="expression"/> as a series on the last of the given closes.</summary>
    private static double? Evaluate(string expression, decimal[] closes)
    {
        var strategy = new ComposedStrategy(MinimalDefinition() with
        {
            Series = [new() { Name = "value", Expression = expression }]
        });
        var days = closes
            .Select(close => (IReadOnlyDictionary<string, (decimal, long)?>)new Dictionary<string, (decimal, long)?> { ["XYZ"] = (close, 1_000) })
            .ToList();
        Run(strategy, days, "XYZ");
        return strategy.Journal[^1].Series["value"];
    }

    private static decimal Wave(int i) => (decimal)Math.Sin(i * 1.3);

    private static decimal Noisy(int i) => 25m + 1.2m * Wave(i);

    private static List<IReadOnlyDictionary<string, (decimal, long)?>> Scenario(string name)
    {
        (decimal?, long, decimal?, long) Day(int i) => name switch
        {
            "quiet" => (Noisy(i), 5_000, 23m, 5_000),
            "into_a" => (i == Warmup ? 21m : Noisy(i), 5_000, 23m, 5_000),
            "into_b" => (25m, 5_000, i == Warmup ? 20m : 23m + 1.1m * Wave(i), 5_000),
            "thin_leg" => (i == Warmup ? 21m : Noisy(i), 5_000, 23m, 1_000),
            "max_hold" => (i >= Warmup ? 21m : Noisy(i), 5_000, 23m, 5_000),
            "stop_loss" => (i < Warmup ? Noisy(i) : i == Warmup ? 21m : 21m - 0.4m * (i - Warmup), 5_000, 23m, 5_000),
            "zero_volume" => (i == Warmup ? 21m : Noisy(i), 5_000, 23m, i == Warmup ? 0 : 5_000),
            "data_gap" => (i == 56 ? 21m : Noisy(i), 5_000, i is >= 40 and < 46 ? null : 23m, 5_000),
            "deviation_too_high" => (i == Warmup ? 12m : 25m + 6m * Wave(i), 5_000, 23m, 5_000),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

        return Enumerable.Range(0, 80).Select(i =>
        {
            var (priceA, volumeA, priceB, volumeB) = Day(i);
            return (IReadOnlyDictionary<string, (decimal, long)?>)new Dictionary<string, (decimal, long)?>
            {
                [A] = priceA is { } a ? (a, volumeA) : null,
                [B] = priceB is { } b ? (b, volumeB) : null
            };
        }).ToList();
    }

    /// <summary>
    /// Drives a strategy day by day: orders placed at one day end fill in full at the next
    /// day's close before that day's bars are delivered, mirroring next-bar fill timing.
    /// </summary>
    private static ScriptedBacktestContext Run(
        IBacktestStrategy strategy, IReadOnlyList<IReadOnlyDictionary<string, (decimal Price, long Volume)?>> days, params string[] symbols)
    {
        var context = new ScriptedBacktestContext(25_000m, symbols);
        var date = new DateOnly(2016, 1, 4);
        strategy.Initialize(context);

        foreach (var day in days)
        {
            context.CurrentDate = date;
            foreach (var symbol in symbols)
            {
                if (day[symbol] is not { } bar)
                    continue;

                var price = Math.Round(bar.Price, 2);
                context.SetPrice(symbol, price);
                foreach (var fill in context.FillPending(symbol, price))
                    strategy.OnOrderFill(fill, context);
                strategy.OnBar(new HistoricalBar(symbol, date, price, price, price, price, bar.Volume, "test"), context);
            }

            strategy.OnDayEnd(date, context);
            date = date.AddDays(1);
        }

        return context;
    }
}
