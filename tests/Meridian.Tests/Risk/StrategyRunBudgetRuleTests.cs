using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Live;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Two strategy runs share one account, and each may use only the budget it was approved with.
/// Usage comes from the runs' real fill journals. Amounts are worked by hand.
/// </summary>
public sealed class StrategyRunBudgetRuleTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-run-budget", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunBudgetRegistry _budgets = new();
    private readonly Orders _orders = new();
    private readonly Prices _prices = new() { ["AAPL"] = 100m };
    private int _fills;

    [Fact]
    public async Task RunThatUsedItsBudget_IsRefused_WhileTheOtherRunTrades_AndCanStillReduce()
    {
        await using var first = await StartAsync("run-1", new(MaxGrossNotional: 1_000m, MaxLoss: 500m));
        await using var second = await StartAsync("run-2", new(MaxGrossNotional: 5_000m, MaxLoss: 500m));
        Fill(first, OrderSide.Buy, 10m, 100m);

        var refused = await CheckAsync("run-1", OrderSide.Buy, 1m);
        refused.IsApproved.Should().BeFalse();
        refused.Code.Should().Be("SLEEVE_BUDGET_EXHAUSTED");
        (refused.ObservedValue, refused.LimitValue).Should().Be((1_100m, 1_000m));

        (await CheckAsync("run-2", OrderSide.Buy, 20m)).IsApproved.Should().BeTrue();
        (await CheckAsync("run-1", OrderSide.Sell, 10m)).IsApproved.Should().BeTrue("closing its own position is always allowed");
        // 10 held, 25 sold: the run would end 15 short, which is 1,500 of new risk.
        (await CheckAsync("run-1", OrderSide.Sell, 25m)).Code.Should().Be("SLEEVE_BUDGET_EXHAUSTED");
    }

    [Fact]
    public async Task LossLimit_CountsRealisedAndUnrealisedLoss_AndLeavesOnlyReducingOrders()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 100_000m, MaxLoss: 100m));
        Fill(run, OrderSide.Buy, 10m, 100m, commission: 1m);
        Fill(run, OrderSide.Sell, 5m, 92m, commission: 1m); // realised: 5 x -8 = -40, and 2 of commission

        _prices["AAPL"] = 89m; // unrealised: 5 x -11 = -55, so 97 lost
        (await CheckAsync("run-1", OrderSide.Buy, 1m)).IsApproved.Should().BeTrue();

        _prices["AAPL"] = 88m; // unrealised: -60, so 102 lost
        var refused = await CheckAsync("run-1", OrderSide.Buy, 1m);
        refused.Code.Should().Be("SLEEVE_LOSS_LIMIT_REACHED");
        refused.ObservedValue.Should().Be(102m);
        (await CheckAsync("run-1", OrderSide.Sell, 5m)).IsApproved.Should().BeTrue();
        (await CheckAsync("run-1", OrderSide.Sell, 6m)).IsApproved.Should().BeFalse("it would open a short");
    }

    [Fact]
    public async Task WorkingOrdersAndFillsNotYetBooked_CountAgainstTheRunThatPlacedThem()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 1_000m, MaxLoss: 500m, MaxCumulativeNotional: 1_500m));
        // Partly filled at the broker, but the run has booked none of it: 4 filled and 4 working.
        _orders.Open.Add(Order("order-a", "run-1", OrderSide.Buy, 8m, filled: 4m, OrderStatus.PartiallyFilled));
        _orders.Completed.Add(_orders.Open[0]);
        // The same fill again, on its way to the portfolio.
        _orders.Open.Add(Order("order-a", "run-1", OrderSide.Buy, 4m, filled: 0m, OrderStatus.Accepted));
        _orders.Open.Add(Order("order-b", "run-2", OrderSide.Buy, 500m, filled: 0m, OrderStatus.Accepted));

        var fits = await CheckAsync("run-1", OrderSide.Buy, 2m);
        fits.IsApproved.Should().BeTrue(fits.RejectReason);
        fits.ObservedValue.Should().Be(1_000m);
        (await CheckAsync("run-1", OrderSide.Buy, 3m)).IsApproved.Should().BeFalse();

        // It completes, and the run books it. The order must not be counted a second time.
        _orders.Open.RemoveAll(static order => order.OrderId == "order-a");
        _orders.Completed[0] = Order("order-a", "run-1", OrderSide.Buy, 8m, filled: 8m, OrderStatus.Filled);
        (await CheckAsync("run-1", OrderSide.Buy, 2m)).ObservedValue.Should().Be(1_000m);
        Fill(run, OrderSide.Buy, 8m, 100m, orderId: "order-a");
        (await CheckAsync("run-1", OrderSide.Buy, 2m)).ObservedValue.Should().Be(1_000m);

        // Two sells that each close the position cannot both be reductions.
        _orders.Open.Add(Order("order-c", "run-1", OrderSide.Sell, 8m, filled: 0m, OrderStatus.Accepted));
        (await CheckAsync("run-1", OrderSide.Sell, 8m)).Code.Should().Be("SLEEVE_BUDGET_EXHAUSTED", "800 bought + 800 working + 800 passes 1,500");
    }

    [Fact]
    public async Task AmendedOrder_ReplacesItself_AndIsStillHeldToItsRunsBudget()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 1_000m, MaxLoss: 500m));
        _orders.Open.Add(Order("order-a", "run-1", OrderSide.Buy, 8m, filled: 0m, OrderStatus.Accepted));

        // An amendment is rebuilt from the tracked order and carries no run id of its own.
        (await Rule().EvaluateAsync(Request(null, OrderSide.Buy, 10m) with { ClientOrderId = "order-a" })).ObservedValue.Should().Be(1_000m);
        (await Rule().EvaluateAsync(Request(null, OrderSide.Buy, 11m) with { ClientOrderId = "order-a" })).IsApproved.Should().BeFalse();
    }

    [Fact]
    public async Task RestartedRun_ContinuesFromWhatItUsed_IncludingAFillItNeverHeardAbout()
    {
        var budget = new StrategyRunBudget(MaxGrossNotional: 1_000m, MaxLoss: 500m, MaxCumulativeNotional: 2_000m);
        await using (var before = await StartAsync("run-1", budget))
        {
            Fill(before, OrderSide.Buy, 6m, 100m);
            await before.FlushAsync();
        }

        await using var after = await StartAsync("run-1", budget, recovered: true);
        _orders.Completed.Add(Order("while-down", "run-1", OrderSide.Buy, 3m, filled: 3m, OrderStatus.Filled));

        (await CheckAsync("run-1", OrderSide.Buy, 1m)).ObservedValue.Should().Be(1_000m, "600 journaled + 300 filled while down + 100");
        (await CheckAsync("run-1", OrderSide.Buy, 2m)).IsApproved.Should().BeFalse();
    }

    [Fact]
    public async Task UsageThatCannotBeMeasured_BlocksNewRisk()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 100_000m, MaxLoss: 500m));
        Fill(run, OrderSide.Buy, 5m, 100m);
        _prices.Remove("AAPL");
        _prices["MSFT"] = 50m;
        (await CheckAsync("run-1", OrderSide.Buy, 1m, "MSFT")).Code.Should().Be("SLEEVE_STATE_UNAVAILABLE", "its loss on AAPL is unknown");
        (await CheckAsync("run-1", OrderSide.Sell, 5m)).IsApproved.Should().BeTrue("a reduction needs no price");

        // Active before, but nothing was recorded.
        await using var unrecorded = await StartAsync("run-3", new(1_000m, 100m), recovered: true);
        (await CheckAsync("run-3", OrderSide.Buy, 1m, "MSFT")).Code.Should().Be("SLEEVE_STATE_UNAVAILABLE");
    }

    [Fact]
    public async Task AnExit_IsAdmitted_WhateverElseCannotBeMeasured()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 1_000m, MaxLoss: 500m));
        Fill(run, OrderSide.Buy, 10m, 100m);
        _orders.Open.Add(Order("halted", "run-1", OrderSide.Buy, 5m, filled: 0m, OrderStatus.Accepted) with { Symbol = "HALT" });

        (await CheckAsync("run-1", OrderSide.Buy, 1m)).Code.Should().Be("SLEEVE_STATE_UNAVAILABLE", "the halted stock has no price");
        (await CheckAsync("run-1", OrderSide.Sell, 10m)).IsApproved.Should().BeTrue();
        (await CheckAsync("run-1", OrderSide.Sell, 11m)).IsApproved.Should().BeFalse("it would open a short");

        // A fill without its figures hides the loss, not the position.
        _budgets.Track("run-2", Tracked(static tracker => tracker.MarkIncomplete("no figures.", "AAPL", 4m, "order-x")));
        (await CheckAsync("run-2", OrderSide.Buy, 1m)).Code.Should().Be("SLEEVE_STATE_UNAVAILABLE");
        (await CheckAsync("run-2", OrderSide.Sell, 4m)).IsApproved.Should().BeTrue();
        (await CheckAsync("run-2", OrderSide.Sell, 5m)).IsApproved.Should().BeFalse();

        // Here the position itself is unknown, so nothing shows that a sale reduces it.
        _budgets.Track("run-3", Tracked(static tracker =>
        {
            tracker.MarkIncomplete("traded before its fills were recorded.");
            tracker.Apply("order-y", "AAPL", 4m, 1m, -400m, 400m);
        }));
        (await CheckAsync("run-3", OrderSide.Sell, 4m)).Code.Should().Be("SLEEVE_STATE_UNAVAILABLE");
    }

    [Fact]
    public async Task AReplacementExit_SaysItWaitsForTheOldOne()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 100_000m, MaxLoss: 100m));
        Fill(run, OrderSide.Buy, 10m, 100m);
        _prices["AAPL"] = 80m; // 200 lost
        _orders.Open.Add(Order("old-exit", "run-1", OrderSide.Sell, 10m, filled: 0m, OrderStatus.Accepted));

        var waiting = await CheckAsync("run-1", OrderSide.Sell, 10m);
        waiting.Code.Should().Be("SLEEVE_LOSS_LIMIT_REACHED");
        waiting.RejectReason.Should().EndWith("Send this again once their cancellation is confirmed.");
        (await CheckAsync("run-1", OrderSide.Buy, 1m)).RejectReason.Should().NotContain("cancellation");

        _orders.Open.Clear();
        (await CheckAsync("run-1", OrderSide.Sell, 10m)).IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task AnOrderInAnotherCurrency_IsNotAddedToTheBudget()
    {
        await using var run = await StartAsync("run-1", new(MaxGrossNotional: 1_000m, MaxLoss: 500m));
        _prices.Currency = "USD";
        Task<Meridian.Execution.RiskValidationResult> In(string currency) => Rule().EvaluateAsync(Request("run-1", OrderSide.Buy, 1m) with
        {
            Metadata = new Dictionary<string, string> { ["runId"] = "run-1", ["currency"] = currency }
        });

        (await In("EUR")).Code.Should().Be("SLEEVE_STATE_UNAVAILABLE");
        (await In("usd")).IsApproved.Should().BeTrue();
    }

    [Fact]
    public async Task OrdersWithoutABudgetedRun_AreNotAffected()
    {
        (await Rule().EvaluateAsync(Request(null, OrderSide.Buy, 1_000_000m))).IsNotApplicable.Should().BeTrue();
        (await CheckAsync("run-without-budget", OrderSide.Buy, 1_000_000m)).IsNotApplicable.Should().BeTrue();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static StrategyRunBudgetTracker Tracked(Action<StrategyRunBudgetTracker> fills)
    {
        var tracker = new StrategyRunBudgetTracker(new(MaxGrossNotional: 1_000m, MaxLoss: 500m));
        fills(tracker);
        tracker.MarkRead();
        return tracker;
    }

    private StrategyRunBudgetRule Rule() => new(_budgets, _prices, () => _orders, NullLogger<StrategyRunBudgetRule>.Instance);

    private Task<Meridian.Execution.RiskValidationResult> CheckAsync(string runId, OrderSide side, decimal quantity, string symbol = "AAPL") =>
        Rule().EvaluateAsync(Request(runId, side, quantity, symbol));

    private static OrderRequest Request(string? runId, OrderSide side, decimal quantity, string symbol = "AAPL") => new()
    {
        Symbol = symbol,
        Side = side,
        Type = OrderType.Market,
        Quantity = quantity,
        ClientOrderId = "new-order",
        Metadata = runId is null ? null : new Dictionary<string, string> { ["runId"] = runId }
    };

    private async Task<LiveRunJournal> StartAsync(string runId, StrategyRunBudget budget, bool recovered = false)
    {
        var tracker = new StrategyRunBudgetTracker(budget);
        _budgets.Track(runId, tracker);
        var journal = await LiveRunJournal.OpenAsync(new FileLedgerJournalLogFactory(_root), runId, "strategy", "account", recovered, tracker);
        journal.PostOpeningCapital(10_000m, Start);
        return journal;
    }

    private void Fill(LiveRunJournal journal, OrderSide side, decimal quantity, decimal price, decimal commission = 0m, string? orderId = null)
    {
        var fill = ++_fills;
        journal.PostFill(new Guid(fill, 0, 0, new byte[8]), orderId: null, new ExecutionReport
        {
            OrderId = orderId ?? $"fill-order-{fill}",
            ClientOrderId = orderId ?? $"fill-order-{fill}",
            ReportType = ExecutionReportType.Fill,
            Symbol = "AAPL",
            Side = side,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Commission = commission,
            Timestamp = Start.AddMinutes(fill)
        }, 1m);
    }

    private static OrderState Order(string id, string runId, OrderSide side, decimal quantity, decimal filled, OrderStatus status) => new()
    {
        OrderId = id,
        RunId = runId,
        Symbol = "AAPL",
        Side = side,
        Type = OrderType.Market,
        Quantity = quantity,
        FilledQuantity = filled,
        AverageFillPrice = filled > 0m ? 100m : null,
        Status = status
    };

    private sealed class Prices : Dictionary<string, decimal>, IPortfolioExposureProvider
    {
        public string? Currency { get; set; }
        public PortfolioExposureSnapshot GetSnapshot() => PortfolioExposureSnapshot.Empty with { Currency = Currency };
        public decimal? TryGetReferencePrice(string symbol) => TryGetValue(symbol, out var price) ? price : null;
    }

    private sealed class Orders : IOrderManager
    {
        public List<OrderState> Open { get; } = [];
        public List<OrderState> Completed { get; } = [];
        public IReadOnlyList<OrderState> GetOpenOrders() => Open;
        public IReadOnlyList<OrderState> GetCompletedOrders(int take = 20) => Completed.Take(take).ToList();
        public OrderState? GetOrder(string orderId) => Open.Concat(Completed).FirstOrDefault(order => order.OrderId == orderId);
        public Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OrderResult> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OrderResult> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<KillSwitchSweepResult> CancelAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
