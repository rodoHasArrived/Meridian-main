using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Pricing;
using Meridian.FSharp.Risk;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.HoldingsScenarioTokens;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Share figures are worked by hand. Option figures come from a separate Python implementation:
/// Black-Scholes over <c>math.erf</c>, and a 2,000-step tree for early exercise.
/// </summary>
public sealed class HoldingsScenarioServiceTests : IDisposable
{
    // The index put expires at 16:00 in New York on 2027-06-18, exactly half a 365-day year after this.
    private static readonly DateTimeOffset Now = new DateTimeOffset(2027, 6, 18, 20, 0, 0, TimeSpan.Zero).AddDays(-182.5);
    private const string IndexPut = "SPX270618P05000000";
    private const decimal IndexPutPrice = 232.34726721451352m;
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-scenario-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Evaluate_BorrowedShares_LoseOnTheWholePosition_AndTheLossSearchInvertsIt()
    {
        // 150,000 of shares financed by 50,000 of borrowing leaves 100,000. A 20% fall takes 30,000: 30% of equity.
        var scenario = await Service().EvaluateAsync(Book(100_000m, Held("AAA", 1_500m, 150_000m)), new(-20m, LossLimitPercent: 30m));

        scenario.Status.Should().Be(Tokens.StatusEvaluated);
        scenario.PortfolioValue.Should().Be(100_000m, "borrowing is not repaid by a fall in prices");
        scenario.Current!.Change.Should().Be(-30_000m);
        scenario.Current.OfPortfolio.Should().Be(-0.30m);
        scenario.Current.PriceEffect.Should().Be(-30_000m);
        (scenario.Current.Interaction, scenario.Current.VolatilityEffect, scenario.Current.TimeEffect).Should().Be((0m, 0m, 0m));
        scenario.LossLimit!.LossAmount.Should().Be(30_000m);
        scenario.LossLimit.Falling.Should().Be(new HoldingsScenarioBreachDto(Tokens.BreachReached, -20m));
        scenario.LossLimit.Rising.Should().Be(new HoldingsScenarioBreachDto(Tokens.BreachNotReached, null), "a long position gains when prices rise");
        scenario.Grid!.VolatilityChangePoints.Should().Equal([0m], "shares do not depend on volatility");
        scenario.Grid.Cells.Select(row => row[0].Change).Should().Equal(-60_000m, -45_000m, -30_000m, -15_000m, 0m, 15_000m, 30_000m);
        scenario.Summary.Should().Be("If prices fell 20%, today's holdings would lose 30,000.00 USD.");
    }

    [Fact]
    public async Task Evaluate_IndexPut_IsRepricedInFull_AndFactorsThatCompoundLeaveAStatedRemainder()
    {
        var scenario = await Service().EvaluateAsync(
            Book(1_000_000m, Option(IndexPut, 1m, IndexPutPrice)) with { ResolveMark = Marks(("SPX", 5_000m)) },
            new(-20m, VolatilityChangePoints: 15m, RateChangeBasisPoints: 100m, DaysLater: 73));

        var row = scenario.Holdings.Single();
        row.Kind.Should().Be(Tokens.KindOption);
        row.Underlying.Should().Be("SPX");
        row.ImpliedVolatility.Should().BeApproximately(0.20m, 1e-6m, "the price was made with 20%");
        row.ScenarioVolatility.Should().BeApproximately(0.35m, 1e-6m);
        row.Expires.Should().Be(new DateOnly(2027, 6, 18));
        var figures = scenario.Current!;
        figures.PriceEffect.Should().BeApproximately(68_978.70m, 0.05m);
        figures.VolatilityEffect.Should().BeApproximately(20_726.60m, 0.05m);
        figures.RateEffect.Should().BeApproximately(-1_136.13m, 0.05m);
        figures.TimeEffect.Should().BeApproximately(-4_377.01m, 0.05m);
        figures.Change.Should().BeApproximately(75_308.49m, 0.05m);
        figures.Interaction.Should().BeApproximately(-8_883.68m, 0.05m);
        figures.StraightLineChange.Should().BeApproximately(41_600.20m, 0.05m, "delta alone misses 27,378 of what the put gains");
    }

    [Fact]
    public async Task Evaluate_ShareOptions_AllowEarlyExercise()
    {
        // An American put on a 36 share struck at 40, one year out at 6% and 20% volatility.
        var clock = new DateTimeOffset(2027, 12, 17, 21, 0, 0, TimeSpan.Zero).AddDays(-365);
        var book = Book(10_000m, Option("ABC271217P00040000", 1m, 4.486687m), Held("ABC", 100m, 3_600m));

        var scenario = await Service(now: clock).EvaluateAsync(book, new(-50m, OptionRatePercent: 6m));

        var put = scenario.Holdings.Single(row => row.Kind == Tokens.KindOption);
        put.UnderlyingPrice.Should().Be(36m, "the held shares' own mark prices their options");
        put.ImpliedVolatility.Should().BeApproximately(0.20m, 0.001m);
        // At 18 it is worth 40 - 18 = 22 exercised at once. Held to expiry it would be worth about 19.67.
        put.Change.Should().BeApproximately(100m * (22m - 4.486687m), 0.01m);
        scenario.Current!.Change.Should().BeApproximately(1_751.33m - 1_800m, 0.01m);
    }

    [Fact]
    public async Task Evaluate_TryingAHedge_ShowsBothOutcomes_AndNeverMovesHoldingsNow()
    {
        var book = Book(500_000m, Held("SPX", 100m, 500_000m)) with { ResolveMark = Marks((IndexPut, IndexPutPrice)) };
        var alone = await Service().EvaluateAsync(book, new(-20m, LossLimitPercent: 10m));
        var hedged = await Service().EvaluateAsync(book, new(-20m, LossLimitPercent: 10m, Trades: [new("spx   270618p05000000", 1m)]));

        hedged.Current.Should().Be(alone.Current);
        hedged.LossLimit!.Falling.Should().Be(alone.LossLimit!.Falling).And.Be(new HoldingsScenarioBreachDto(Tokens.BreachReached, -10m));
        hedged.Proposed!.Change.Should().BeApproximately(-100_000m + 68_978.70m, 0.05m);
        hedged.LossLimit.ProposedFalling!.Status.Should().Be(Tokens.BreachNotReached, "one put covers the 100 units held, so the loss stops near the premium");
        var put = hedged.Holdings.Single(row => row.Symbol == IndexPut);
        (put.Quantity, put.MarketValue, put.ProposedQuantity, put.Change).Should().Be((0m, 0m, 1m, 0m));
        hedged.Limitations.Should().Contain(text => text.Contains("taken to cover 100 units"));
        book.Positions.Single().Quantity.Should().Be(100m);
    }

    [Fact]
    public async Task Evaluate_ShortStraddle_LosesBothWays_AndCanReachTheLossBeforePricesMove()
    {
        // Put-call parity: call = put + 5000 - 5000 exp(-0.04 * 0.5).
        var call = IndexPutPrice + 5_000m - 5_000m * (decimal)Math.Exp(-0.02);
        var book = Book(200_000m, Option(IndexPut, -1m, IndexPutPrice), Option("SPXW270618C05000000", -1m, call)) with { ResolveMark = Marks(("SPX", 5_000m)) };

        var calm = await Service().EvaluateAsync(book, new(0m, LossLimitPercent: 20m));
        calm.LossLimit!.Falling.PriceChangePercent.Should().BeInRange(-25m, -10m);
        calm.LossLimit.Rising.PriceChangePercent.Should().BeInRange(10m, 25m);
        foreach (var found in new[] { calm.LossLimit.Falling, calm.LossLimit.Rising })
        {
            var spot = 5_000d * (1d + (double)found.PriceChangePercent!.Value / 100d);
            var worth = Reference(false, spot, 0.20) + Reference(true, spot, 0.20) - (double)(IndexPutPrice + call);
            (100d * worth).Should().BeApproximately(40_000d, 40d, "a price move of 0.01% is worth less than that");
        }

        var panicked = await Service().EvaluateAsync(book, new(0m, VolatilityChangePoints: 30m, LossLimitPercent: 20m));
        panicked.Current!.PriceEffect.Should().Be(0m);
        panicked.LossLimit!.Falling.Status.Should().Be(Tokens.BreachAlready);
    }

    [Fact]
    public async Task Evaluate_SymbolMove_AppliesToTheSharesAndTheirOptions_AndSaysWhenItDidNothing()
    {
        var scenario = await Service().EvaluateAsync(
            Book(1_000_000m, Held("SPX", 1m, 5_000m), Option(IndexPut, 1m, IndexPutPrice), Held("AAA", 10m, 1_000m)),
            new(-10m, SymbolMoves: [new("spx", -20m), new("ZZZ", -50m)]));

        scenario.Holdings.Select(row => row.PriceChangePercent).Should().Equal(-20m, -20m, -10m);
        scenario.Current!.Change.Should().BeApproximately(-1_000m + 68_978.70m - 100m, 0.05m);
        scenario.Checks.Should().Contain(text => text.StartsWith("The price change for ZZZ had no effect"));
        scenario.Summary.Should().Contain("prices fell 10% (SPX -20%, ZZZ -50%)");
    }

    [Fact]
    public async Task Evaluate_WhatCannotBeRepriced_IsNamedAndNeverCountedAsNoChange()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        var scenario = await Service(master).EvaluateAsync(Book(100_000m,
            Held("AAA", 100m, 10_000m), Held("EURO", 1m, 1_000m), Held("NONE", 5m, null),
            new HoldingsScenarioPosition("NOTE", 10_000m, 0.01m, 9_900m),
            Option("ORPH270618P00050000", 1m, 2m), Option("VIX270618C00020000", 1m, 2m), Option("AAA1270618C00100000", 1m, 5m),
            Option("AAA270618C00050000", 1m, 40m), Option("AAA261211C00100000", 1m, 1m)), new(-20m));

        scenario.Status.Should().Be(Tokens.StatusPartial);
        scenario.Current!.Change.Should().Be(-2_000m);
        scenario.CoveredGrossShare.Should().BeNull("a holding without a price has no share");
        scenario.Summary.Should().Contain("1 of today's 9 holdings would lose 2,000.00 USD");
        string Reason(string symbol) => scenario.Holdings.Single(row => row.Symbol == symbol).Excluded!;
        Reason("EURO").Should().Contain("trades in EUR and the book is in USD");
        Reason("NONE").Should().Contain("no current price");
        Reason("NOTE").Should().Contain("percentage of face value");
        Reason("ORPH270618P00050000").Should().Contain("ORPH has no current price");
        Reason("VIX270618C00020000").Should().Contain("VIX futures");
        Reason("AAA1270618C00100000").Should().Contain("adjusted for a corporate action");
        Reason("AAA270618C00050000").Should().Contain("No volatility explains its price of 40.00 with AAA at 100.00", "it is worth 50 exercised");
        Reason("AAA261211C00100000").Should().Contain("expired on 2026-12-11");
        scenario.Holdings.Where(row => row.Excluded is not null).Should().OnlyContain(row => row.Change == null && row.Kind == null);
    }

    [Fact]
    public async Task Evaluate_TradeThatCannotBePriced_WithholdsTheComparisonAndKeepsHoldingsNow()
    {
        var scenario = await Service().EvaluateAsync(Book(null, Held("AAA", 100m, 10_000m)), new(-20m, LossLimitPercent: 10m, Trades: [new("BBB", 5m)]));

        scenario.Current!.Change.Should().Be(-2_000m);
        scenario.Current.OfPortfolio.Should().BeNull();
        scenario.Proposed.Should().BeNull();
        scenario.ProposalUnavailable.Should().Contain("BBB: It has no current price.");
        scenario.Grid!.Cells[0][0].ProposedChange.Should().BeNull();
        scenario.LossLimit.Should().BeNull();
        scenario.LossLimitUnavailable.Should().Contain("unknown or not positive");
        scenario.Status.Should().Be(Tokens.StatusEvaluated, "every holding is in the figures");
    }

    [Fact]
    public async Task Evaluate_CallOnADividendPayer_NeedsItsYield_AndSaysSoWithoutOne()
    {
        // Worth less than any volatility allows if no dividend is assumed: 100 - 80 exp(-0.04) = 23.14.
        var clock = new DateTimeOffset(2027, 12, 17, 21, 0, 0, TimeSpan.Zero).AddDays(-365);
        var book = Book(100_000m, Option("PAY271217C00080000", -1m, 21.5m), Held("PAY", 100m, 10_000m));

        var without = await Service(now: clock).EvaluateAsync(book, new());
        without.Holdings.Single(row => row.Symbol != "PAY").Excluded.Should().Contain("a 0% dividend yield");
        var with = await Service(now: clock).EvaluateAsync(book, new(OptionDividendYieldPercent: 3m));
        with.Status.Should().Be(Tokens.StatusEvaluated);
        with.Holdings.Single(row => row.Kind == Tokens.KindOption).ImpliedVolatility.Should().BeInRange(0.10m, 0.35m);
    }

    [Fact]
    public async Task Evaluate_BookWithoutACurrency_NeverAddsTwoCurrencies()
    {
        var master = new FakeSecurityMaster();
        master.Add("AAA");
        master.Add("EURO", currency: "EUR");
        var mixed = await Service(master).EvaluateAsync(Book(null, Held("AAA", 1m, 100m), Held("EURO", 1m, 100m)) with { Currency = null }, new());
        mixed.Current.Should().BeNull();
        mixed.Summary.Should().Contain("trade in EUR and USD");
        var single = await Service(master).EvaluateAsync(Book(null, Held("AAA", 1m, 100m)) with { Currency = null }, new());
        single.Current!.Change.Should().Be(-20m);
    }

    [Fact]
    public async Task Evaluate_TradesAlone_SayWhenOneCouldNotBePriced_AndOddDigitsAreNotAnOption()
    {
        var book = Book(null) with { ResolveMark = Marks(("AAA", 100m)) };
        (await Service().EvaluateAsync(book, new(Trades: [new("AAA", 5m)]))).Proposed!.Change.Should().Be(-100m);
        var refused = await Service().EvaluateAsync(book, new(Trades: [new("AAA", 5m), new("SPY270618P٠٠٥٠٠٠٠٠", 1m)]));
        refused.Proposed.Should().BeNull();
        refused.Summary.Should().Contain("could not all be repriced");
    }

    [Fact]
    public async Task Evaluate_NothingToReprice_GivesNoFigure()
    {
        (await Service().EvaluateAsync(Book(100m), new())).Summary.Should().Contain("no holdings");
        var none = await Service().EvaluateAsync(Book(100m, Held("AAA", 1m, null)), new());
        none.Status.Should().Be(Tokens.StatusUnavailable);
        none.Current.Should().BeNull();
        none.Grid.Should().BeNull();
        none.Holdings.Single().Excluded.Should().NotBeNull();
    }

    [Fact]
    public async Task Evaluate_MarksFromDifferentTimes_AreFlagged_AndTheirRangeIsReported()
    {
        var option = Option(IndexPut, 1m, IndexPutPrice) with { ObservedAt = Now.AddMinutes(-5) };
        var book = Book(1_000_000m, option) with { ResolveMark = _ => new ScenarioMark(5_000m, Now.AddHours(-3)) };

        var scenario = await Service().EvaluateAsync(book, new());
        scenario.PricesFrom.Should().Be(Now.AddHours(-3));
        scenario.PricesTo.Should().Be(Now.AddMinutes(-5));
        scenario.Checks.Should().ContainSingle().Which.Should().Contain("more than an hour apart");

        var untimed = await Service().EvaluateAsync(book with { ResolveMark = Marks(("SPX", 5_000m)) }, new());
        untimed.PricesFrom.Should().BeNull();
        untimed.Checks.Should().ContainSingle().Which.Should().Contain("does not say when");
    }

    [Fact]
    public async Task Evaluate_VolatilityCannotFallBelowOnePercent_AndAnExpiredOptionIsWorthItsExerciseValue()
    {
        var book = Book(1_000_000m, Option(IndexPut, 1m, IndexPutPrice)) with { ResolveMark = Marks(("SPX", 5_000m)) };

        var calm = await Service().EvaluateAsync(book, new(0m, VolatilityChangePoints: -50m));
        calm.Holdings.Single().ScenarioVolatility.Should().Be(0.01m);
        calm.Checks.Should().Contain(text => text.StartsWith("The volatility used for SPX270618P05000000 was kept at the lowest"));

        var expired = await Service().EvaluateAsync(book, new(-20m, DaysLater: 183));
        expired.Current!.Change.Should().BeApproximately(100m * (1_000m - IndexPutPrice), 0.01m);
        expired.Checks.Should().Contain(text => text.Contains("would have expired"));
    }

    [Fact]
    public async Task Evaluate_SameInputs_HaveTheSameDigest_AndAnyOtherAssumptionChangesIt()
    {
        async Task<string?> DigestAsync(HoldingsScenarioRequest request, decimal value = 10_000m) =>
            (await Service().EvaluateAsync(Book(100_000m, Held("AAA", 100m, value)), request)).InputDigest;
        var first = await DigestAsync(new(-20m));
        first.Should().HaveLength(64);
        (await DigestAsync(new(-20.00m), 10_000.00m)).Should().Be(first);
        (await DigestAsync(new(-21m))).Should().NotBe(first);
        (await DigestAsync(new(-20m), 10_001m)).Should().NotBe(first);
        (await DigestAsync(new(-20m, Trades: [new("AAA", 1m)]))).Should().NotBe(first);
    }

    [Fact]
    public async Task Evaluate_WhenCancelled_ReturnsNothing()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var run = () => Service().EvaluateAsync(Book(100m, Held("AAA", 1m, 100m)), new(), cancelled.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Validate_RefusesWhatCannotBeEvaluated()
    {
        HoldingsScenarioService.Validate(new()).Should().BeNull();
        HoldingsScenarioService.Validate(new(-100m)).Should().Contain("between -99%");
        HoldingsScenarioService.Validate(new(VolatilityChangePoints: 201m)).Should().Contain("volatility");
        HoldingsScenarioService.Validate(new(RateChangeBasisPoints: -1_001m)).Should().Contain("basis points");
        HoldingsScenarioService.Validate(new(DaysLater: -1)).Should().Contain("days");
        HoldingsScenarioService.Validate(new(OptionRatePercent: 26m)).Should().Contain("interest rate for options");
        HoldingsScenarioService.Validate(new(OptionDividendYieldPercent: -1m)).Should().Contain("dividend yield");
        HoldingsScenarioService.Validate(new(LossLimitPercent: 0m)).Should().Contain("above 0%");
        HoldingsScenarioService.Validate(new(SymbolMoves: [new(IndexPut, -5m)])).Should().Contain("underlying");
        HoldingsScenarioService.Validate(new(SymbolMoves: [new("A", -5m), new("a ", 5m)])).Should().Contain("once");
        HoldingsScenarioService.Validate(new(Trades: [new("A", 0m)])).Should().Contain("other than zero");
        HoldingsScenarioService.Validate(new(Trades: [new("A", 1e28m)])).Should().Contain("too large");
    }

    [Theory]
    [InlineData(OptionKind.Call, 80, 0.0)]
    [InlineData(OptionKind.Call, 120, 0.03)]
    [InlineData(OptionKind.Put, 95, 0.0)]
    [InlineData(OptionKind.Put, 105, 0.03)]
    public void TreeVolatility_ReturnsTheTreesOwnPrice(OptionKind kind, double strike, double yield)
    {
        foreach (var volatility in new[] { 0.12, 0.45, 1.8 })
        {
            var terms = new OptionSpec(kind, 100, strike, 0.04, yield, volatility, 0.75);
            var price = BinomialTree.Price(terms, 128);
            price.Should().Be(BinomialTree.American(terms, 128).Price);
            var solved = BinomialTree.ImpliedVolatility(kind, price, 100, strike, 0.04, yield, 0.75, 128, 1e-9);
            solved.Status.Should().Be(CalibrationStatus.Solved);
            solved.Volatility!.Value.Should().BeApproximately(volatility, 1e-6);
        }

        BinomialTree.ImpliedVolatility(OptionKind.Call, 20, 100, 80, 0.04, 0, 0.75, 128, 1e-9).Status
            .Should().Be(CalibrationStatus.OutsideArbitrageBounds, "exercise value alone says nothing about volatility");
        // Struck far above the share, a quiet put is best exercised now, so its price is exactly that value.
        BinomialTree.ImpliedVolatility(OptionKind.Put, BinomialTree.Price(new OptionSpec(OptionKind.Put, 100, 120, 0.04, 0.03, 0.12, 0.75), 128), 100, 120, 0.04, 0.03, 0.75, 128, 1e-9)
            .Status.Should().Be(CalibrationStatus.OutsideArbitrageBounds);
    }

    [Fact]
    public void FindBreach_FindsTheNearestMove_WhenTheLossRisesAndFallsAgain()
    {
        // Loses most at -10% and recovers by -20%.
        var found = HoldingScenarios.FindBreach(move => -100m + 100m * Math.Min(1m, Math.Abs(move + 0.10m) * 10m), 50m, -0.95m, 0.01m);
        found.Status.Should().Be(BreachStatus.Reached);
        found.PriceReturn!.Value.Should().BeApproximately(-0.05m, 0.00001m);
    }

    // ------------------------------------------------------------------ //

    /// <summary>Black-Scholes for the 5,000 strike with half a year left at 4%, written here so the check is not circular.</summary>
    private static double Reference(bool call, double spot, double volatility)
    {
        const double strike = 5_000d, rate = 0.04, years = 0.5;
        // Trapezoid integration of the discounted payoff over the lognormal distribution.
        var total = 0d;
        const int points = 20_000;
        for (var i = 0; i <= points; i++)
        {
            var z = -10d + 20d * i / points;
            var end = spot * Math.Exp((rate - volatility * volatility / 2d) * years + volatility * Math.Sqrt(years) * z);
            total += (i is 0 or points ? 0.5 : 1d) * Math.Max(0d, call ? end - strike : strike - end) * Math.Exp(-z * z / 2d);
        }

        return Math.Exp(-rate * years) * total * 20d / points / Math.Sqrt(2d * Math.PI);
    }

    private HoldingsScenarioService Service(FakeSecurityMaster? master = null, DateTimeOffset? now = null) =>
        new(new StrategyBuilderDiscoveryService(_root, new StrategyBuilderReferenceService(master)), new FixedClock(now ?? Now));

    private static HoldingsScenarioPosition Held(string symbol, decimal quantity, decimal? value) => new(symbol, quantity, 1m, value);

    private static HoldingsScenarioPosition Option(string symbol, decimal contracts, decimal price) => new(symbol, contracts, 100m, contracts * 100m * price);

    private static HoldingsScenarioBook Book(decimal? value, params HoldingsScenarioPosition[] positions) => new(positions, "USD", value, static _ => null);

    private static Func<string, ScenarioMark?> Marks(params (string Symbol, decimal Price)[] marks) =>
        symbol => marks.Where(mark => mark.Symbol == symbol).Select(mark => (ScenarioMark?)new ScenarioMark(mark.Price, null)).FirstOrDefault();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
