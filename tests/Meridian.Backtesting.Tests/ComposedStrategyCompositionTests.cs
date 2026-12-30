using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Tests for composed strategies: groups and per-member series, reusable components,
/// cross-sectional selection, staged trades, parameter rules, and unit checks.
/// </summary>
public sealed class ComposedStrategyCompositionTests
{
    // ------------------------------------------------------------------ //
    //  Groups and components                                               //
    // ------------------------------------------------------------------ //

    [Fact]
    public void ShorthandAndLonghand_ProduceTheSameSeriesAndTheSameOrders()
    {
        var shorthand = Three() with
        {
            Components = [new() { Name = "gap", Parameters = ["x", "days"], Expression = "x.close - mean(x.close, days, days)" }],
            Series =
            [
                new() { Name = "stretch", ForEach = "all", Expression = "gap(member, 2) / member.close" },
                new() { Name = "average", Expression = "cs_mean(all, member.stretch)" }
            ],
            Rules = [Buy("A", "A.stretch > average")]
        };
        var longhand = Three() with
        {
            Groups = null,
            Series =
            [
                new() { Name = "A__stretch", Expression = "(A.close - mean(A.close, 2, 2)) / A.close" },
                new() { Name = "B__stretch", Expression = "(B.close - mean(B.close, 2, 2)) / B.close" },
                new() { Name = "C__stretch", Expression = "(C.close - mean(C.close, 2, 2)) / C.close" },
                new() { Name = "average", Expression = "cs_mean(A__stretch, B__stretch, C__stretch)" }
            ],
            Rules = [Buy("A", "A__stretch > average")]
        };
        decimal?[][] days = [[10m, 20m, 30m], [12m, 20m, 29m], [13m, 21m, 31m], [11m, 22m, 30m]];

        var (first, firstContext) = Run(shorthand, days);
        var (second, secondContext) = Run(longhand, days);

        first.JournalToCsv().Should().Be(second.JournalToCsv());
        firstContext.Orders.Should().NotBeEmpty().And.BeEquivalentTo(secondContext.Orders, options => options.WithStrictOrdering());
        StrategyDefinitionValidator.ExpandedSeries(shorthand).Select(series => series.Name)
            .Should().Equal("A__stretch", "B__stretch", "C__stretch", "average");
    }

    [Fact]
    public void Components_NestAndSubstituteWholeArguments()
    {
        var definition = Three() with
        {
            Components =
            [
                new() { Name = "twice", Parameters = ["x"], Expression = "2 * x" },
                new() { Name = "spread", Parameters = ["left", "right"], Expression = "twice(left.close - right.close)" }
            ],
            Series =
            [
                new() { Name = "sum", Expression = "twice(1 + 2)" },
                new() { Name = "difference", Expression = "10 - spread(B, A)" }
            ]
        };

        var (strategy, _) = Run(definition, [[10m, 13m, 1m]]);

        strategy.Journal[0].Series["sum"].Should().Be(6d, "an argument is one value, not text spliced into the product");
        strategy.Journal[0].Series["difference"].Should().Be(4d);
    }

    public static TheoryData<string, Func<StrategyDefinition, StrategyDefinition>, string, string> InvalidCompositions => new()
    {
        { "unknown group", d => d with { Series = [new() { Name = "s", ForEach = "none", Expression = "member.close" }] }, "series[0].forEach", "Unknown group 'none'" },
        { "bare member series", d => d with { Series = [new() { Name = "s", ForEach = "all", Expression = "member.close" }, new() { Name = "t", Expression = "s" }] }, "series[1].expression", "write member.s or an alias" },
        { "member outside", d => d with { Series = [new() { Name = "t", Expression = "member.close" }] }, "series[0].expression", "only available per member" },
        { "rank outside", d => d with { Series = [new() { Name = "t", Expression = "cs_rank(all, member.close)" }] }, "series[0].expression", "places one member within its group" },
        { "one mistake, one finding", d => d with { Series = [new() { Name = "t", ForEach = "all", Expression = "member.clse" }] }, "series[0].expression", "Unknown field 'clse'" },
        { "field name taken", d => d with { Series = [new() { Name = "volume", ForEach = "all", Expression = "1" }] }, "series[0].name", "already a field" },
        { "recursive component", d => d with { Components = [new() { Name = "f", Parameters = ["x"], Expression = "f(x)" }], Series = [new() { Name = "t", Expression = "f(1)" }] }, "series[0].expression", "used before it is defined" },
        { "component arity", d => d with { Components = [new() { Name = "f", Parameters = ["x"], Expression = "x" }], Series = [new() { Name = "t", Expression = "f(1, 2)" }] }, "series[0].expression", "was given 2 argument(s)" },
        { "component hides function", d => d with { Components = [new() { Name = "mean", Parameters = ["x"], Expression = "x" }] }, "components[0].name", "already a built-in function" },
        { "unknown member", d => d with { Groups = [new() { Name = "all", Members = [new() { Instrument = "Z" }] }] }, "groups[0].members[0].instrument", "Unknown instrument 'Z'" },
        { "backwards dates", d => d with { Groups = [new() { Name = "all", Members = [new() { Instrument = "A", From = new(2020, 1, 2), To = new(2020, 1, 1) }] }] }, "groups[0].members[0].to", "leaves group" },
        { "short not allowed", d => d with { Selections = [new() { Name = "s", Group = "all", Score = "member.close", ShortCount = "1" }] }, "selections[0].shortCount", "sells short" },
        { "two owners", d => d with { Selections = [new() { Name = "s", Group = "all", Score = "member.close" }, new() { Name = "t", Group = "all", Score = "member.close" }] }, "selections[1].group", "same instrument" },
        { "fraction too large", d => d with { Rules = [Buy("A", "true") with { ScaleOuts = [new() { Reason = "r", When = "true", Fraction = "1" }] }] }, "rules[0].scaleOuts[0].fraction", "above 0 and below 1" }
    };

    [Theory]
    [MemberData(nameof(InvalidCompositions))]
    public void InvalidComposition_IsReportedOnceWhereTheAuthorWroteIt(
        string because, Func<StrategyDefinition, StrategyDefinition> change, string path, string message)
    {
        var errors = StrategyDefinitionValidator.Validate(change(Three())).Where(d => d.Severity == StrategyDiagnosticSeverity.Error).ToArray();

        errors.Should().ContainSingle(because).Which.Path.Should().Be(path);
        errors[0].Message.Should().Contain(message);
    }

    // ------------------------------------------------------------------ //
    //  Cross-sections, state and calendar                                  //
    // ------------------------------------------------------------------ //

    [Fact]
    public void CrossSections_UseTheMembersThatHaveAValue()
    {
        var definition = Three() with
        {
            Series =
            [
                new() { Name = "rank", ForEach = "all", Expression = "cs_rank(all, member.close)" },
                new() { Name = "percentile", ForEach = "all", Expression = "cs_percentile(all, member.close)" },
                new() { Name = "z", ForEach = "all", Expression = "cs_zscore(all, member.close)" },
                new() { Name = "middle", Expression = "cs_median(all, member.close)" },
                new() { Name = "present", Expression = "cs_count(all, member.close)" },
                new() { Name = "above", Expression = "cs_sum(all, member.close > 15)" }
            ]
        };

        var (strategy, _) = Run(definition, [[10m, 30m, null], [10m, 30m, 20m]]);

        var partial = strategy.Journal[0].Series;
        partial["A__rank"].Should().Be(2d);
        partial["C__rank"].Should().BeNull("C has not traded yet");
        partial["middle"].Should().Be(20d);
        partial["present"].Should().Be(2d);
        var full = strategy.Journal[1].Series;
        new[] { full["A__rank"], full["B__rank"], full["C__rank"] }.Should().Equal(3d, 1d, 2d);
        full["C__percentile"].Should().Be(0.5d);
        full["B__z"].Should().BeApproximately(1d, 1e-12);
        full["above"].Should().Be(2d);
    }

    [Fact]
    public void Membership_AppliesOnlyBetweenItsDates()
    {
        var start = new DateOnly(2016, 1, 4);
        var definition = Three() with
        {
            Groups = [new() { Name = "all", Members = [new() { Instrument = "A", To = start }, new() { Instrument = "B" }, new() { Instrument = "C", From = start.AddDays(2) }] }],
            Series =
            [
                new() { Name = "present", Expression = "cs_count(all, member.close)" },
                new() { Name = "average", ForEach = "all", Expression = "mean(member.close, 3, 3)" }
            ],
            Selections = [new() { Name = "pick", Group = "all", Score = "member.close", Tolerance = 0m }]
        };

        var (strategy, context) = Run(definition, [[50m, 20m, 90m], [50m, 20m, 90m], [50m, 20m, 90m], [50m, 20m, 90m]]);

        strategy.Journal.Select(day => day.Series["present"]).Should().Equal(2d, 1d, 2d, 2d);
        strategy.Journal[2].Series["C__average"].Should().Be(90d, "its window filled before it joined");
        strategy.Journal.Take(3).Select(day => day.Events[0].Members!.Single(member => member.Status == ComposedSelectionStatus.Added).Instrument)
            .Should().Equal("A", "B", "C");
        context.Positions["AAA"].Quantity.Should().Be(0, "a member that leaves the group is sold");
    }

    [Fact]
    public void StateFunctions_RememberWhatHappened()
    {
        var definition = Three() with
        {
            Series =
            [
                new() { Name = "on", Expression = "latch(A.close > 12, A.close < 9)" },
                new() { Name = "run", Expression = "streak(A.close > 10)" },
                new() { Name = "marked", Expression = "value_when(A.close, A.close > 12)" },
                new() { Name = "best", Expression = "highest_since(A.close, B.close == 1)" }
            ]
        };

        var (strategy, _) = Run(definition, [[10m, 2m, 1m], [13m, 1m, 1m], [11m, 2m, 1m], [14m, 2m, 1m], [8m, 2m, 1m]]);

        strategy.Journal.Select(day => day.Series["on"]).Should().Equal(0d, 1d, 1d, 1d, 0d);
        strategy.Journal.Select(day => day.Series["run"]).Should().Equal(0d, 1d, 2d, 3d, 0d);
        strategy.Journal.Select(day => day.Series["marked"]).Should().Equal(null, 13d, 13d, 14d, 14d);
        strategy.Journal.Select(day => day.Series["best"]).Should().Equal(null, 13d, 13d, 14d, 14d);
    }

    [Fact]
    public void CalendarEvents_FireOnTheFirstTradingDayOfThePeriod()
    {
        var definition = Three() with
        {
            Series = [new() { Name = "month_start", Expression = "new_month" }, new() { Name = "week_start", Expression = "new_week" }, new() { Name = "today", Expression = "calendar_date" }]
        };

        // Monday 2016-01-04, one bar a calendar day, so day 7 is the next Monday and day 28 is 1 February.
        var (strategy, _) = Run(definition, [.. Enumerable.Repeat(new decimal?[] { 1m, 1m, 1m }, 30)]);

        strategy.Journal[0].Series["month_start"].Should().BeNull("what came before the data is unknown");
        strategy.Journal.Where(day => day.Series["month_start"] == 1d).Select(day => day.Date).Should().Equal(new DateOnly(2016, 2, 1));
        strategy.Journal.Where(day => day.Series["week_start"] == 1d).Select(day => day.Date.DayOfWeek).Should().HaveCount(4).And.OnlyContain(day => day == DayOfWeek.Monday);
        strategy.Journal[28].Series["today"].Should().Be(20160201d);
    }

    [Fact]
    public void NamesAddedToTheVocabulary_YieldToADefinitionThatAlreadyUsedThem()
    {
        var definition = Three() with { Parameters = new Dictionary<string, double> { ["new_month"] = 7 }, Series = [new() { Name = "calendar_date", Expression = "new_month + 1" }, new() { Name = "s", Expression = "calendar_date" }] };

        var (strategy, _) = Run(definition, [[1m, 1m, 1m]]);

        strategy.Journal[0].Series["s"].Should().Be(8d);
    }

    [Theory]
    [InlineData("levered_carry(0.06, 0.04, 2)", 0.08)]
    [InlineData("levered_carry(0.03, 0.05, 1)", 0.03)]
    [InlineData("yield_to_redemption(25, 1.5, 25, 1461)", 0.06)]  // bought at par, held 16 whole quarters
    [InlineData("yield_to_redemption(100, 0, 121.55062500000003, 365.25 * 2)", 0.0988)] // zero coupon: 1.2155^(1/8) - 1, times 4
    public void FinancingFunctions_MatchIndependentValues(string expression, double expected)
    {
        var (strategy, _) = Run(Three() with { Series = [new() { Name = "s", Expression = expression }] }, [[1m, 1m, 1m]]);

        strategy.Journal[0].Series["s"].Should().BeApproximately(expected, 1e-4);
    }

    // ------------------------------------------------------------------ //
    //  Selection                                                           //
    // ------------------------------------------------------------------ //

    [Theory]
    [InlineData("builder-v1", "1", false)]
    [InlineData("aligned-v2", "1", true)]
    [InlineData("aligned-v2", "1 > 0", false)]
    public void SelectionAndParameterPredicatesRespectTheDefinitionVersion(string version, string predicate, bool invalid)
    {
        var definition = Three() with
        {
            ExpressionSemantics = version,
            Selections = [Pick() with { When = predicate, Eligible = predicate }],
            ParameterConstraints = [new() { Require = predicate, Reason = "positive" }]
        };
        var errors = StrategyDefinitionValidator.Validate(definition)
            .Where(d => d.Severity == StrategyDiagnosticSeverity.Error).Select(d => d.Path).ToArray();
        if (invalid)
            errors.Should().Contain(["parameterConstraints[0].require", "selections[0].when", "selections[0].eligible"]);
        else
            errors.Should().BeEmpty();
    }

    [Fact]
    public void Selection_HoldsTheBestAndSellsWhatFallsOut()
    {
        var definition = Three() with { Selections = [Pick() with { Count = "2", Exposure = "0.8" }] };

        // 25,000 cash. Day 0 ranks C, B, A; day 2 ranks A, C, B.
        var (strategy, context) = Run(definition, [[10m, 20m, 50m], [10m, 20m, 50m], [100m, 20m, 50m], [100m, 20m, 50m]]);

        context.Orders.Take(2).Select(order => (order.Symbol, order.Quantity)).Should().BeEquivalentTo([("BBB", 500L), ("CCC", 200L)], "each gets 40% of 25,000");
        var second = strategy.Journal[2].Events.Single();
        second.Action.Should().Be(ComposedStrategyAction.Select);
        second.Members!.Select(member => (member.Instrument, member.Status, member.Rank)).Should().BeEquivalentTo(
        [
            ("A", ComposedSelectionStatus.Added, (int?)1),
            ("C", ComposedSelectionStatus.Kept, 2),
            ("B", ComposedSelectionStatus.Dropped, 3)
        ]);
        context.Positions["BBB"].Quantity.Should().Be(0);
        context.Positions["AAA"].Quantity.Should().Be(100);
        context.Orders.Should().HaveCount(4, "a selection that changes nothing places nothing");
    }

    [Fact]
    public void KeepWithin_HoldsOnToAMemberThatSlipsALittle()
    {
        decimal?[][] days = [[30m, 20m, 10m], [30m, 20m, 10m], [30m, 31m, 10m], [30m, 31m, 32m], [30m, 31m, 32m]];

        string[] Held(string? keep) => [.. Run(Three() with { Selections = [Pick() with { KeepWithin = keep }] }, days).Strategy.Journal
            .SelectMany(day => day.Events).SelectMany(e => e.Members ?? []).Where(member => member.Status == ComposedSelectionStatus.Added).Select(member => member.Instrument)];

        Held(null).Should().Equal("A", "B", "C");
        Held("2").Should().Equal("A", "C");
    }

    [Fact]
    public void Weights_FollowSizeUpToTheLimitAndLeaveUnfilledSlotsInCash()
    {
        var sized = Pick() with { Count = "3", WeightBy = "member.close", MaxWeight = "0.5", Tolerance = 0m };

        decimal[] Weights(SelectionRule rule, decimal?[] prices) => [.. Run(Three() with { Selections = [rule] }, [prices]).Strategy.Journal[0].Events[0].Members!.Select(member => member.Weight!.Value)];

        // Sizes 60, 30, 10: the first is cut from 0.6 to 0.5 and the rest shares 0.5 as 3 to 1.
        Weights(sized, [60m, 30m, 10m]).Should().Equal(0.5m, 0.375m, 0.125m);
        Weights(sized with { WeightBy = null, MaxWeight = "0.2" }, [60m, 30m, 10m]).Should().Equal(0.2m, 0.2m, 0.2m);
        Weights(sized with { WeightBy = null, MaxWeight = null, Eligible = "member.close > 50" }, [60m, 30m, 10m]).Should().Equal(1m);
        Weights(sized with { WeightBy = null, MaxWeight = null, Eligible = "member.close > 50", Unfilled = UnfilledSlots.Cash }, [60m, 30m, 10m])
            .Single().Should().BeApproximately(1m / 3m, 1e-12m);
    }

    [Fact]
    public void LongShortSelection_TakesBothEndsOfTheRanking()
    {
        var definition = Three() with { AllowShort = true, Selections = [Pick() with { Exposure = "0.5", ShortCount = "1", ShortExposure = "0.4" }] };

        var (strategy, context) = Run(definition, [[10m, 20m, 50m], [10m, 20m, 50m]]);

        context.Positions["CCC"].Quantity.Should().Be(250);
        context.Positions["AAA"].Quantity.Should().Be(-1000);
        context.Positions.Should().NotContainKey("BBB");
        strategy.Journal[0].Events[0].Members!.Single(member => member.Side == TradeLegSide.Sell).Weight.Should().Be(-0.4m);
    }

    [Fact]
    public void MissingData_NeitherBuysNorSells()
    {
        var definition = Three() with
        {
            Data = new() { MaxStaleDays = 0, ResetWindowsOnGap = false },
            Selections = [Pick() with { Count = "2" }]
        };

        // C (held) stops printing on day 2, when A and B still rank.
        var (strategy, context) = Run(definition, [[10m, 20m, 50m], [10m, 20m, 50m], [30m, 20m, null], [30m, 20m, null]]);

        var members = strategy.Journal[2].Events.Single().Members!;
        members.Single(member => member.Instrument == "C").Should().BeEquivalentTo(new { Status = ComposedSelectionStatus.LeftUnranked, Weight = (decimal?)null });
        members.Should().Contain(member => member.Instrument == "A" && member.Status == ComposedSelectionStatus.Added)
            .And.Contain(member => member.Instrument == "B" && member.Status == ComposedSelectionStatus.Dropped, "C still fills one of the two slots");
        context.Positions["CCC"].Quantity.Should().Be(250);
        context.Cash.Should().BeGreaterThanOrEqualTo(0m, "what C holds is not available to the others");

        // With every score missing there is nothing to decide on, so holdings stay.
        var blind = Three() with { Series = [new() { Name = "seen", ForEach = "all", Expression = "if(trading_day < 3, member.close, 0 / 0)" }], Selections = [Pick() with { Score = "member.seen" }] };
        var (_, after) = Run(blind, [[10m, 20m, 50m], [10m, 20m, 50m], [10m, 20m, 50m], [10m, 20m, 50m]]);
        after.Positions["CCC"].Quantity.Should().Be(500);
    }

    [Fact]
    public void ADroppedMemberWhoseOrderNeverFilled_IsNotBoughtLater()
    {
        var definition = Three() with { Data = new() { MaxStaleDays = 5 }, Selections = [Pick()] };

        // C is chosen on day 0 but prints no bar until day 3; by day 1 A ranks first.
        var (_, context) = Run(definition, [[10m, 20m, 50m], [90m, 20m, null], [90m, 20m, null], [90m, 20m, 50m]]);

        context.Positions.Should().NotContainKey("CCC");
        context.Positions["AAA"].Quantity.Should().BePositive();
    }

    // ------------------------------------------------------------------ //
    //  Staged trades                                                       //
    // ------------------------------------------------------------------ //

    [Fact]
    public void StagedTrade_AddsReducesAndTrails()
    {
        var definition = Three() with
        {
            Rules =
            [
                Buy("A", "trading_day == 1") with
                {
                    ScaleIns = [new() { Reason = "add", When = "trade_return >= 0.1", Notional = "1100" }],
                    ScaleOuts = [new() { Reason = "target", When = "trade_return >= 0.3", Fraction = "0.5" }],
                    Exits = [new() { Reason = "trail", When = "trade_giveback <= -0.2" }]
                }
            ]
        };

        // Fills come at the next day's close: 100 @ 10, then 100 @ 11, then half of 200 @ 16.
        var (strategy, context) = Run(definition, [[10m, 1m, 1m], [10m, 1m, 1m], [11m, 1m, 1m], [11m, 1m, 1m], [15m, 1m, 1m], [16m, 1m, 1m], [11m, 1m, 1m], [11m, 1m, 1m], [11m, 1m, 1m]]);

        context.Orders.Select(order => order.Quantity).Should().Equal(100, 100, -100, -100);
        strategy.Journal.SelectMany(day => day.Events).Select(e => (e.Action, e.Reason)).Should().Equal(
            (ComposedStrategyAction.Enter, null),
            (ComposedStrategyAction.ScaleIn, "add"),
            (ComposedStrategyAction.ScaleOut, "target"),
            (ComposedStrategyAction.Exit, "trail"));
        var trade = strategy.Trades.Single();
        trade.Status.Should().Be(ComposedTradeStatus.Closed);
        trade.Notional.Should().Be(2_100m);
        trade.RelativePnl.Should().Be(1_600m + 1_100m - 2_100m).And.Be(context.Cash - 25_000m, "the ledger and the account agree");
    }

    [Fact]
    public void ReducingARotation_RestoresTheSameShareOfWhatItSold()
    {
        var definition = Three() with
        {
            BaseAllocations = [new() { Instrument = "A", Weight = 0.8m }],
            Rules =
            [
                Buy("B", "trading_day == 3") with
                {
                    Notional = "4000",
                    Legs = [new() { Instrument = "A", Side = TradeLegSide.Sell }, new() { Instrument = "B", Side = TradeLegSide.Buy }],
                    ScaleOuts = [new() { Reason = "half", When = "holding_days >= 2", Fraction = "0.5" }],
                    Exits = [new() { Reason = "done", When = "holding_days >= 4" }]
                }
            ]
        };

        var (strategy, context) = Run(definition, [.. Enumerable.Repeat(new decimal?[] { 10m, 20m, 1m }, 9)]);

        context.Orders.Select(order => (order.Symbol, order.Quantity)).Should().BeEquivalentTo(
            [("AAA", 2000L), ("AAA", -400L), ("BBB", 200L), ("BBB", -100L), ("AAA", 200L), ("BBB", -100L), ("AAA", 200L)],
            "flat prices bring the portfolio back to exactly where it began");
        context.Positions["AAA"].Quantity.Should().Be(2000);
        context.Positions["BBB"].Quantity.Should().Be(0);
        strategy.Trades.Single().RelativePnl.Should().Be(0m);
    }

    [Fact]
    public void AHalt_StopsAdditionsButNotReductions()
    {
        var definition = Three() with
        {
            Halts = [new() { Reason = "stop_buying", When = "trading_day == 3" }],
            Rules =
            [
                Buy("A", "trading_day == 1") with
                {
                    ScaleIns = [new() { Reason = "add", When = "holding_days == 2", Notional = "1000" }],
                    ScaleOuts = [new() { Reason = "trim", When = "holding_days == 3", Fraction = "0.25" }]
                }
            ]
        };

        var (strategy, context) = Run(definition, [.. Enumerable.Repeat(new decimal?[] { 10m, 1m, 1m }, 6)]);

        context.Orders.Select(order => order.Quantity).Should().Equal(100, -25);
        strategy.Journal.SelectMany(day => day.Events).Should().Contain(e => e.Action == ComposedStrategyAction.Blocked && e.Reason == "add:halted:stop_buying");
    }

    // ------------------------------------------------------------------ //
    //  Parameters and units                                                //
    // ------------------------------------------------------------------ //

    [Fact]
    public void ParameterRules_RejectValuesOutsideWhatTheAuthorAllowed()
    {
        var definition = StrategyDefinitionExamples.StagedBreakout("XYZ");
        IReadOnlyList<StrategyDefinitionDiagnostic> With(string name, double value) => StrategyDefinitionValidator.Validate(
            definition with { Parameters = new Dictionary<string, double>(definition.Parameters) { [name] = value } });

        With("breakout_days", 55).Should().BeEmpty();
        With("breakout_days", 55.5).Should().Contain(d => d.Path == "parameters.breakout_days" && d.Message.Contains("must be a whole number"));
        With("stage_size", 0.5).Should().ContainSingle().Which.Path.Should().Be("parameters.stage_size");
        With("exit_days", 60).Should().ContainSingle().Which.Message.Should().Contain("the exit channel is shorter");
        StrategyDefinitionValidator.Validate(definition with { ParameterConstraints = [new() { Reason = "r", Require = "X.close > 1" }] })
            .Should().Contain(d => d.Path == "parameterConstraints[0].require" && d.Severity == StrategyDiagnosticSeverity.Error, "a constraint cannot depend on the market");
    }

    [Theory]
    [InlineData("A.close > A.volume", "compares a price per share with a number of shares")]
    [InlineData("portfolio_value + A.close", "adds an amount of money with a price per share")]
    [InlineData("cross_above(A.close, A.dollar_volume)", "'cross_above' combines")]
    [InlineData("if(A.traded, A.close, cash)", "chooses between")]
    public void MixedUnits_AreWarnedAboutAndRefusedWhenStrict(string expression, string message)
    {
        var definition = Three() with { Series = [new() { Name = "s", Expression = expression }], Rules = [Buy("A", "true")] };

        StrategyDefinitionValidator.Validate(definition).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Severity = StrategyDiagnosticSeverity.Warning, Path = "series[0].expression" });
        var strict = StrategyDefinitionValidator.Validate(definition with { StrictUnits = true });
        strict.Should().ContainSingle().Which.Severity.Should().Be(StrategyDiagnosticSeverity.Error);
        strict[0].Message.Should().Contain(message);
    }

    [Fact]
    public void TradeSizes_MustBeMoneyAndWeightsMustBeRatios()
    {
        StrategyDefinition Sized(string notional, bool strict = false) => Three() with { StrictUnits = strict, Rules = [Buy("A", "true") with { Notional = notional }] };

        StrategyDefinitionValidator.Validate(Sized("A.weight")).Should().ContainSingle().Which.Message.Should().Contain("trade size should be an amount of money");
        StrategyDefinitionValidator.Validate(Sized("100 * A.close")).Should().BeEmpty("100 may be a number of shares");
        StrategyDefinitionValidator.Validate(Sized("100 * A.close", strict: true)).Should().ContainSingle();
        StrategyDefinitionValidator.Validate(Sized("A.close * mean_volume", strict: true) with { Series = [new() { Name = "mean_volume", Expression = "mean(A.volume, 5)" }] }).Should().BeEmpty();
        StrategyDefinitionValidator.Validate(Three() with { Rules = [Buy("A", "A.close")] }).Should().ContainSingle().Which.Message.Should().Contain("should be true or false");
    }

    [Fact]
    public void EveryExample_IsRunnableAndUsesUnitsConsistently()
    {
        StrategyDefinition[] examples =
        [
            StrategyDefinitionExamples.PreferredPairRotation(), StrategyDefinitionExamples.PreferredPairRotationFromReferenceData(),
            StrategyDefinitionExamples.MeanReversionDip(), StrategyDefinitionExamples.TrendAllocation(),
            StrategyDefinitionExamples.SectorMomentumRotation(), StrategyDefinitionExamples.StagedBreakout(), StrategyDefinitionExamples.FinancedIncomeSelection()
        ];

        foreach (var example in examples)
        {
            StrategyDefinitionValidator.Validate(example).Where(d => !d.Message.Contains("reference data")).Should().BeEmpty(example.Name);
            var function = StrategyExtensions.CreateDefault().Functions.ToDictionary(f => f.Name);
            foreach (var series in StrategyDefinitionValidator.ExpandedSeries(example))
                StrategyUnitAnalysis.Analyze(series.Expression, _ => null, function.GetValueOrDefault, strict: true).Understood.Should().BeTrue(series.Expression);
        }
    }

    [Fact]
    public void LargestGroup_IsPracticalToRun()
    {
        // 200 members ranked daily for about a year. The bound is far above what it needs, to catch only a change of order.
        var definition = new StrategyDefinition
        {
            Name = "Wide",
            Instruments = [.. Enumerable.Range(0, InstrumentGroup.MaxMembers).Select(i => new InstrumentDefinition { Alias = $"I{i}", Symbol = $"SYM{i}" })],
            Groups = [new() { Name = "all", Members = [.. Enumerable.Range(0, InstrumentGroup.MaxMembers).Select(i => new GroupMember { Instrument = $"I{i}" })] }],
            Series =
            [
                new() { Name = "momentum", ForEach = "all", Expression = "pct_change(member.close, 20)" },
                new() { Name = "place", ForEach = "all", Expression = "cs_percentile(all, member.momentum)" }
            ],
            Selections = [new() { Name = "top", Group = "all", EveryDays = 5, Score = "member.place", Count = "20" }]
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var strategy = new ComposedStrategy(definition);
        var context = new ScriptedBacktestContext(1_000_000m, [.. strategy.Symbols]);
        var date = new DateOnly(2016, 1, 4);
        for (var day = 0; day < 250; day++, date = date.AddDays(1))
        {
            context.CurrentDate = date;
            for (var i = 0; i < strategy.Symbols.Count; i++)
            {
                var price = 50m + (i * 7 + day * (i % 13)) % 40;
                context.SetPrice(strategy.Symbols[i], price);
                foreach (var fill in context.FillPending(strategy.Symbols[i], price))
                    strategy.OnOrderFill(fill, context);
                strategy.OnBar(new HistoricalBar(strategy.Symbols[i], date, price, price, price, price, 1_000, "test"), context);
            }

            strategy.OnDayEnd(date, context);
        }

        strategy.Journal.SelectMany(day => day.Events).Should().Contain(e => e.Members != null && e.Members.Count(member => member.Status != ComposedSelectionStatus.Dropped) == 20);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
    }

    // ------------------------------------------------------------------ //
    //  Serialization                                                       //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Json_RoundTripsCompositionAndLeavesOlderDefinitionsAsTheyWere()
    {
        var composed = StrategyDefinitionExamples.SectorMomentumRotation() with { Rules = StrategyDefinitionExamples.StagedBreakout("SPY").Rules };
        var text = StrategyDefinitionJson.Serialize(composed);

        StrategyDefinitionJson.Serialize(StrategyDefinitionJson.Parse(text)).Should().Be(text);

        // Revisions are hashes of this text, so a new property may not appear in it unasked.
        var older = StrategyDefinitionJson.Serialize(StrategyDefinitionExamples.TrendAllocation());
        foreach (var name in new[] { "groups", "components", "selections", "parameterSpecifications", "parameterConstraints", "strictUnits", "forEach", "scaleIns", "scaleOuts" })
            older.Should().NotContain($"\"{name}\"");
    }

    /// <summary>
    /// The browser form reads this file in its own tests, so what a person builds there and what
    /// code writes here stay one format. To accept a deliberate change, set
    /// <c>UPDATE_STRATEGY_FIXTURE=1</c> and rerun.
    /// </summary>
    [Fact]
    public void SharedFixture_IsWhatTheEngineWrites()
    {
        var rotation = StrategyDefinitionExamples.SectorMomentumRotation("SPY", "XLK", "XLF", "XLE");
        var breakout = StrategyDefinitionExamples.StagedBreakout("QQQ");
        var definition = rotation with
        {
            Name = "Composition fixture",
            AllowShort = true,
            Instruments = [.. rotation.Instruments, .. breakout.Instruments],
            Parameters = new Dictionary<string, double>(rotation.Parameters.Concat(breakout.Parameters)),
            ParameterSpecifications = new Dictionary<string, ParameterSpecification>(rotation.ParameterSpecifications!.Concat(breakout.ParameterSpecifications!)),
            ParameterConstraints = [.. rotation.ParameterConstraints!, .. breakout.ParameterConstraints!],
            Series = [.. rotation.Series, .. breakout.Series],
            Rules = breakout.Rules,
            Groups = [rotation.Groups![0] with { Members = [new() { Instrument = "S1", To = new(2024, 6, 28) }, new() { Instrument = "S2" }, new() { Instrument = "S3", From = new(2019, 1, 2) }] }],
            Selections = [rotation.Selections![0] with { ShortCount = "1", ShortExposure = "invested / 4" }]
        };
        StrategyDefinitionValidator.Validate(definition).Should().BeEmpty();

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Meridian.sln")))
            root = root.Parent;
        var path = Path.Combine(root!.FullName, "tests", "Meridian.Backtesting.Tests", "Fixtures", "composed-strategy.definition.json");
        var written = StrategyDefinitionJson.Serialize(definition).ReplaceLineEndings("\n") + "\n";
        if (Environment.GetEnvironmentVariable("UPDATE_STRATEGY_FIXTURE") == "1")
            File.WriteAllText(path, written);

        written.Should().Be(File.ReadAllText(path).ReplaceLineEndings("\n"));
    }

    // ------------------------------------------------------------------ //
    //  Plumbing                                                            //
    // ------------------------------------------------------------------ //

    private static readonly string[] Symbols = ["AAA", "BBB", "CCC"];

    private static StrategyDefinition Three() => new()
    {
        Name = "Test",
        Instruments = [new() { Alias = "A", Symbol = "AAA" }, new() { Alias = "B", Symbol = "BBB" }, new() { Alias = "C", Symbol = "CCC" }],
        Groups = [new() { Name = "all", Members = [new() { Instrument = "A" }, new() { Instrument = "B" }, new() { Instrument = "C" }] }]
    };

    private static SelectionRule Pick() => new() { Name = "pick", Group = "all", Score = "member.close" };

    private static TradeRule Buy(string instrument, string entry) => new()
    {
        Name = "buy",
        Entry = entry,
        Notional = "1000",
        Legs = [new() { Instrument = instrument, Side = TradeLegSide.Buy }],
        Exits = [new() { Reason = "never", When = "false" }]
    };

    /// <summary>
    /// Drives a definition one calendar day at a time from Monday 2016-01-04. An order fills in
    /// full at the close of the next day its instrument prints a bar; <c>null</c> is a day without one.
    /// </summary>
    private static (ComposedStrategy Strategy, ScriptedBacktestContext Context) Run(StrategyDefinition definition, decimal?[][] days)
    {
        var strategy = new ComposedStrategy(definition);
        var context = new ScriptedBacktestContext(25_000m, Symbols);
        var date = new DateOnly(2016, 1, 4);
        foreach (var day in days)
        {
            context.CurrentDate = date;
            for (var i = 0; i < Symbols.Length; i++)
            {
                if (day[i] is not { } price)
                    continue;
                context.SetPrice(Symbols[i], price);
                foreach (var fill in context.FillPending(Symbols[i], price))
                    strategy.OnOrderFill(fill, context);
                strategy.OnBar(new HistoricalBar(Symbols[i], date, price, price, price, price, 1_000, "test"), context);
            }

            strategy.OnDayEnd(date, context);
            date = date.AddDays(1);
        }

        return (strategy, context);
    }
}
