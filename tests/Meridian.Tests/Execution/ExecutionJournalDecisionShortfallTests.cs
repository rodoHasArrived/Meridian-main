using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Tests.Execution;

/// <summary>
/// Where a strategy run retained the price it was acting on, an order's fills are also measured
/// from that price and split into the move to the dispatch quote and the fills against that quote.
/// Expected figures are worked by hand in the comments from the prices each test writes.
/// </summary>
public sealed class ExecutionJournalDecisionShortfallTests
{
    private const string Scope = "paper";
    private static readonly Guid Account = Guid.Parse("8c6b0029-9422-4961-ad61-a0ab6cbb242d");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-10T15:00:00Z");
    private static string Root() => Path.Combine(Path.GetTempPath(), "Meridian.Tests", "decision-shortfall", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Buy_DecidedBelowItsDispatchQuote_SplitsItsCostIntoTheMoveToDispatchAndTheFills()
    {
        await using var journal = new ExecutionJournal(Root());
        // Decided at 100.00, twelve seconds before a dispatch quote of 100.20; filled at 100.50.
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, reference: 100.20m, decision: 100.00m, decisionAgeSeconds: 12);
        await FillAsync(journal, "buy", OrderSide.Buy, 10m, 100.50m, seconds: 1);

        var order = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Orders.Should().ContainSingle().Subject;

        // Fills against the dispatch quote, unchanged by this work: (100.50 - 100.20) x 10 = 3.00.
        order.PriceShortfall.Should().Be(3.00m);
        order.DecisionCoverage.Should().Be(JournalDecisionCoverage.Measured);
        // Decision value 100.00 x 10 = 1,000.
        // Move to dispatch: (100.20 - 100.00) x 10 = 2.00, or 20 bp of 1,000.
        // Fills against the decision: (100.50 - 100.00) x 10 = 5.00 = 2.00 + 3.00, or 50 bp.
        order.Decision.Should().Be(new JournalDecisionShortfall(
            100.00m, At.AddSeconds(-12), OrderDecisionReferenceSources.Trade, 12d, 1_000m, 2.00m, 20m, 5.00m, 50m));
    }

    [Fact]
    public async Task Sell_WhoseQuoteFellBeforeDispatch_PaysForTheMoveEvenWhenItsFillsBeatTheQuote()
    {
        await using var journal = new ExecutionJournal(Root());
        // Decided at 50.00; the dispatch bid was 49.80; filled at 49.90.
        await DispatchAsync(journal, "sell", OrderSide.Sell, 20m, reference: 49.80m, decision: 50.00m, decisionAgeSeconds: 3,
            decisionSource: OrderDecisionReferenceSources.QuoteMidpoint);
        await FillAsync(journal, "sell", OrderSide.Sell, 20m, 49.90m, seconds: 1);

        var order = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Orders.Should().ContainSingle().Subject;

        // Against the dispatch bid the sell did better: -(49.90 - 49.80) x 20 = -2.00.
        order.PriceShortfall.Should().Be(-2.00m);
        // Decision value 50.00 x 20 = 1,000.
        // Move to dispatch: -(49.80 - 50.00) x 20 = 4.00, or 40 bp.
        // Against the decision: -(49.90 - 50.00) x 20 = 2.00 = 4.00 - 2.00, or 20 bp.
        order.Decision.Should().Be(new JournalDecisionShortfall(
            50.00m, At.AddSeconds(-3), OrderDecisionReferenceSources.QuoteMidpoint, 3d, 1_000m, 4.00m, 40m, 2.00m, 20m));
    }

    [Fact]
    public async Task JournalOrder_KeepsItsSizingExplanationAcrossAReload_AndLeavesOthersWithout()
    {
        var root = Root();
        var sizing = new OrderSizingExplanation(OrderSizingRules.PercentAum, 19.76m, OrderSizingRounding.Floor, 19m)
        {
            SizingValue = 0.02m,
            Price = 101.2m,
            PriceSource = "designer-window-last",
            Equity = 100_000m,
            CapsApplied = [new("max-shares", "synthetic-cap", 20m, 19m) { Limit = 19m }]
        };
        await using (var journal = new ExecutionJournal(root))
        {
            await journal.AppendAsync(new(1, "dispatch:sized", Scope, Account, "sized", "Dispatch", At,
                Request: new() { ClientOrderId = "sized", FundAccountId = Account, Symbol = "SPY", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 19m, SizingExplanation = sizing }));
            await DispatchAsync(journal, "ticket", OrderSide.Buy, 1m, reference: null, decision: null);
        }

        await using var reopened = new ExecutionJournal(root);
        var orders = await reopened.OrdersAsync(Account);
        orders.Single(order => order.OrderId == "sized").SizingExplanation.Should().BeEquivalentTo(sizing);
        orders.Single(order => order.OrderId == "ticket").SizingExplanation.Should().BeNull();
    }

    [Fact]
    public async Task JournalOrder_KeepsItsStrategyDecisionAcrossAReload_AndLeavesOthersUnattributed()
    {
        var root = Root();
        var decision = StrategyDecision.Create("run-1", Guid.NewGuid(), 3, StrategyDecisionTriggers.Quote, At) with
        {
            TriggerSymbol = "SPY",
            Data = new StrategyDecisionData("synthetic", 41, new string('a', 64))
        };
        await using (var journal = new ExecutionJournal(root))
        {
            await journal.AppendAsync(new(1, "dispatch:decided", Scope, Account, "decided", "Dispatch", At,
                Request: new() { ClientOrderId = "decided", FundAccountId = Account, Symbol = "SPY", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1m, StrategyDecision = decision }));
            await DispatchAsync(journal, "ticket", OrderSide.Buy, 1m, reference: null, decision: null);
        }

        await using var reopened = new ExecutionJournal(root);
        var orders = await reopened.OrdersAsync(Account);
        orders.Single(order => order.OrderId == "decided").StrategyDecision.Should().Be(decision);
        orders.Single(order => order.OrderId == "ticket").StrategyDecision.Should().BeNull();
    }

    [Fact]
    public async Task PartialFillThenCancel_MeasuresOnlyTheFilledQuantityFromTheDecision()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "partial", OrderSide.Buy, 10m, reference: 100.10m, decision: 100.00m, decisionAgeSeconds: 1);
        await FillAsync(journal, "partial", OrderSide.Buy, 4m, 100.30m, seconds: 1, final: false);
        await journal.AppendAsync(new(1, "cancel:partial", Scope, Account, "partial", "Cancelled", At.AddSeconds(3), Report: new()
        {
            OrderId = "partial",
            Symbol = "SPY",
            Side = OrderSide.Buy,
            FilledQuantity = 4m,
            OrderStatus = OrderStatus.Cancelled,
            ReportType = ExecutionReportType.Cancelled,
            Timestamp = At.AddSeconds(3)
        }));

        var order = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Orders.Should().ContainSingle().Subject;

        order.UnfilledQuantity.Should().Be(6m);
        // Four filled shares only. Decision value 100.00 x 4 = 400.
        // Move: (100.10 - 100.00) x 4 = 0.40 (10 bp). Fills: (100.30 - 100.10) x 4 = 0.80.
        // Against the decision: (100.30 - 100.00) x 4 = 1.20 (30 bp). The six cancelled shares are not priced.
        order.Decision.Should().BeEquivalentTo(new
        {
            DecisionValue = 400m,
            DecisionToDispatchCost = 0.40m,
            DecisionToDispatchBasisPoints = 10m,
            DecisionShortfall = 1.20m,
            DecisionShortfallBasisPoints = 30m
        });
    }

    [Fact]
    public async Task OrdersWithoutAUsableDecisionPrice_SayWhyAndStayOutOfTheDecisionTotals()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "decided", OrderSide.Buy, 10m, reference: 100.20m, decision: 100.00m, decisionAgeSeconds: 5, strategy: "trend");
        await FillAsync(journal, "decided", OrderSide.Buy, 10m, 100.50m, seconds: 1);
        // An operator ticket: measured at dispatch, with no decision price.
        await DispatchAsync(journal, "ticket", OrderSide.Buy, 10m, reference: 200m, decision: null, strategy: "trend", seconds: 10);
        await FillAsync(journal, "ticket", OrderSide.Buy, 10m, 200.40m, seconds: 11);
        // The decision is timed five seconds after the dispatch record.
        await DispatchAsync(journal, "skewed", OrderSide.Buy, 10m, reference: 300m, decision: 250m, decisionAgeSeconds: -5, strategy: "trend", seconds: 20);
        await FillAsync(journal, "skewed", OrderSide.Buy, 10m, 300m, seconds: 21);
        // No dispatch quote, so the order is not measured at dispatch at all.
        await DispatchAsync(journal, "unquoted", OrderSide.Buy, 10m, reference: null, decision: 400m, decisionAgeSeconds: 1, strategy: "trend", seconds: 30);
        await FillAsync(journal, "unquoted", OrderSide.Buy, 10m, 450m, seconds: 31);
        await DispatchAsync(journal, "working", OrderSide.Buy, 10m, reference: 100m, decision: 100m, decisionAgeSeconds: 1, strategy: "trend", seconds: 40);

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope);

        quality.Orders.ToDictionary(order => order.OrderId, order => order.DecisionCoverage).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["decided"] = JournalDecisionCoverage.Measured,
            ["ticket"] = JournalDecisionCoverage.NoDecisionPrice,
            ["skewed"] = JournalDecisionCoverage.DecisionAfterDispatch,
            ["unquoted"] = JournalDecisionCoverage.DispatchUnmeasured,
            ["working"] = null
        });
        quality.Orders.Where(order => order.OrderId != "decided").Should().OnlyContain(order => order.Decision == null);
        // Three orders are measured at dispatch: 3.00 + 4.00 + 0.00 = 7.00.
        quality.Total.PriceShortfall.Should().Be(7.00m);
        quality.Total.MeasuredOrders.Should().Be(3);
        // Only "decided" is measured from its decision: value 1,000, move 2.00, fills 3.00,
        // together 5.00 or 50 bp. The 250 and 400 decision prices must not reach the total.
        var expected = new JournalDecisionShortfallGroup(1, 1_000m, 2.00m, 3.00m, 5.00m, 50m);
        quality.Total.Decision.Should().Be(expected);
        quality.ByStrategy.Should().ContainSingle().Which.Decision.Should().Be(expected);
        quality.Method.Should().Contain("An order without a retained decision price, and quantity left unfilled, are not priced from the decision");
    }

    [Fact]
    public async Task Groups_AddMoneyAcrossOrdersAndWeightBasisPointsByDecisionValue()
    {
        await using var journal = new ExecutionJournal(Root());
        // Buy 10: decided 100.00, quoted 100.20, filled 100.50. Move 2.00, fills 3.00, total 5.00 on 1,000.
        await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, reference: 100.20m, decision: 100.00m, decisionAgeSeconds: 2, strategy: "trend");
        await FillAsync(journal, "buy", OrderSide.Buy, 10m, 100.50m, seconds: 1);
        // Sell 40 QQQ: decided 50.00, quoted 50.05, filled 50.10. Move -(50.05 - 50.00) x 40 = -2.00,
        // fills -(50.10 - 50.05) x 40 = -2.00, total -4.00 on 2,000.
        await DispatchAsync(journal, "sell", OrderSide.Sell, 40m, reference: 50.05m, decision: 50.00m, decisionAgeSeconds: 2, strategy: "trend", symbol: "QQQ", seconds: 10);
        await FillAsync(journal, "sell", OrderSide.Sell, 40m, 50.10m, seconds: 11, symbol: "QQQ");
        await DispatchAsync(journal, "other", OrderSide.Buy, 10m, reference: 10.00m, decision: 10.00m, decisionAgeSeconds: 2, strategy: "carry", symbol: "XLF", seconds: 20);
        await FillAsync(journal, "other", OrderSide.Buy, 10m, 10.03m, seconds: 21, symbol: "XLF");

        var quality = await journal.ExecutionQualityAsync(Account, scope: Scope);

        // trend: value 1,000 + 2,000 = 3,000; move 2.00 - 2.00 = 0.00; fills 3.00 - 2.00 = 1.00;
        // total 5.00 - 4.00 = 1.00; 1.00 / 3,000 = 3.33 bp.
        quality.ByStrategy.Single(group => group.Key == "trend").Decision.Should().Be(
            new JournalDecisionShortfallGroup(2, 3_000m, 0.00m, 1.00m, 1.00m, 3.33m));
        // carry: value 100; no move; fills (10.03 - 10.00) x 10 = 0.30; 30 bp.
        quality.ByStrategy.Single(group => group.Key == "carry").Decision.Should().Be(
            new JournalDecisionShortfallGroup(1, 100m, 0.00m, 0.30m, 0.30m, 30m));
        // All three: value 3,100; total 1.30; 1.30 / 3,100 = 4.19 bp.
        quality.Total.Decision.Should().Be(new JournalDecisionShortfallGroup(3, 3_100m, 0.00m, 1.30m, 1.30m, 4.19m));
        foreach (var group in quality.ByStrategy.Append(quality.Total).Concat(quality.BySymbol))
            group.Decision!.DecisionShortfall.Should().Be(group.Decision.DecisionToDispatchCost + group.Decision.DispatchToFillCost);
    }

    [Fact]
    public async Task SlippageChargedAsSeparateCash_IsTotalledBesideThePriceFiguresOnlyWhenEveryOrderReportsIt()
    {
        await using var journal = new ExecutionJournal(Root());
        await DispatchAsync(journal, "a", OrderSide.Buy, 10m, reference: 100.10m, decision: 100.00m, decisionAgeSeconds: 1);
        await FillAsync(journal, "a", OrderSide.Buy, 10m, 100.10m, seconds: 1, slippage: 2.50m);
        await DispatchAsync(journal, "b", OrderSide.Buy, 10m, reference: 100.10m, decision: 100.00m, decisionAgeSeconds: 1, seconds: 10);
        await FillAsync(journal, "b", OrderSide.Buy, 10m, 100.10m, seconds: 11, slippage: 1.50m);

        var both = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Total.Decision!;

        // Price only: (100.10 - 100.00) x 10 = 1.00 each, 2.00 on 2,000 or 10 bp. The 4.00 of charges stays separate.
        both.DecisionShortfall.Should().Be(2.00m);
        both.DecisionShortfallBasisPoints.Should().Be(10m);
        both.ExplicitSlippageCost.Should().Be(4.00m);

        await DispatchAsync(journal, "c", OrderSide.Buy, 10m, reference: 100.10m, decision: 100.00m, decisionAgeSeconds: 1, seconds: 20);
        await FillAsync(journal, "c", OrderSide.Buy, 10m, 100.10m, seconds: 21);

        var withUnreported = (await journal.ExecutionQualityAsync(Account, scope: Scope)).Total.Decision!;

        withUnreported.MeasuredOrders.Should().Be(3);
        withUnreported.ExplicitSlippageCost.Should().BeNull("an order that reports no charge is not an order charged nothing");
    }

    [Fact]
    public async Task DecisionPrice_SurvivesReopeningTheJournalFromDisk()
    {
        var root = Root();
        await using (var journal = new ExecutionJournal(root))
        {
            await DispatchAsync(journal, "buy", OrderSide.Buy, 10m, reference: 100.20m, decision: 100.00m, decisionAgeSeconds: 12);
            await FillAsync(journal, "buy", OrderSide.Buy, 10m, 100.50m, seconds: 1);
        }

        await using var reopened = new ExecutionJournal(root);
        var order = (await reopened.ExecutionQualityAsync(Account, scope: Scope)).Orders.Should().ContainSingle().Subject;

        order.Decision.Should().BeEquivalentTo(new { Price = 100.00m, ObservedAt = At.AddSeconds(-12), DecisionShortfall = 5.00m });
    }

    private static Task DispatchAsync(ExecutionJournal journal, string id, OrderSide side, decimal quantity, decimal? reference,
        decimal? decision, int decisionAgeSeconds = 0, string? strategy = "trend", string symbol = "SPY", int seconds = 0,
        string decisionSource = OrderDecisionReferenceSources.Trade) =>
        journal.AppendAsync(new(1, $"dispatch:{id}", Scope, Account, id, "Dispatch", At.AddSeconds(seconds),
            Request: new()
            {
                ClientOrderId = id,
                FundAccountId = Account,
                Symbol = symbol,
                Side = side,
                Type = OrderType.Market,
                Quantity = quantity,
                StrategyId = strategy,
                DecisionReference = decision is { } price ? new(price, At.AddSeconds(seconds - decisionAgeSeconds), decisionSource) : null
            },
            Reference: reference is { } quote ? new(quote, At.AddSeconds(seconds), "test quote") : null,
            ReportingAssetClass: "USD_US_EQUITY"));

    private static Task FillAsync(ExecutionJournal journal, string id, OrderSide side, decimal cumulative, decimal price,
        int seconds, bool final = true, string symbol = "SPY", decimal? slippage = null) =>
        journal.AppendAsync(new(1, $"fill:{id}:{cumulative}", Scope, Account, id, "Fill", At.AddSeconds(seconds), Report: new()
        {
            OrderId = id,
            Symbol = symbol,
            Side = side,
            FilledQuantity = cumulative,
            FillPrice = price,
            Commission = 0m,
            Fees = 0m,
            SlippageCost = slippage,
            OrderStatus = final ? OrderStatus.Filled : OrderStatus.PartiallyFilled,
            ReportType = final ? ExecutionReportType.Fill : ExecutionReportType.PartialFill,
            Timestamp = At.AddSeconds(seconds)
        }));
}
