using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Execution.Tests;

public sealed class SharedPaperLiquidityTests
{
    private readonly ILiveFeedAdapter _feed = Substitute.For<ILiveFeedAdapter>();
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;
    private static readonly PaperTradingGatewayOptions Options = new() { ShareDisplayedLiquidity = true };

    private PaperTradingGateway Gateway(PaperTradingCostOptions? costs = null) =>
        new(NullLogger<PaperTradingGateway>.Instance, null, Options, _feed, costs);

    private void Quote(int second, long size, decimal ask = 101m, long sequence = 1, bool provider = false)
    {
        var quote = BboQuotePayload.FromUpdate(At.AddSeconds(second), "XYZ", 99, 3, ask, size, sequence)
            with
        { IsProviderSequence = provider };
        _feed.GetSnapshot(Arg.Any<string>()).Returns(new MarketDataSnapshot(quote, null, null));
    }

    private static OrderRequest Buy(string id, decimal quantity) => new()
    {
        Symbol = "XYZ",
        ClientOrderId = id,
        Quantity = quantity,
        Side = OrderSide.Buy,
        Type = OrderType.Market
    };

    [Fact]
    public async Task Repeated_evaluations_share_depth_and_refresh_in_admission_order()
    {
        await using var gateway = Gateway(new PaperTradingCostOptions { FeePerOrder = 2 });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = gateway.StreamExecutionReportsAsync(timeout.Token).GetAsyncEnumerator();
        Quote(1, 4);
        var first = await gateway.SubmitOrderAsync(Buy("first", 6));
        first.OrderStatus.Should().Be(OrderStatus.PartiallyFilled);
        first.ReportType.Should().Be(ExecutionReportType.PartialFill);
        first.FilledQuantity.Should().Be(4);
        first.LastFillQuantity.Should().Be(4);
        first.Commission.Should().Be(1);
        first.Fees.Should().Be(2);
        gateway.EvaluateSymbol("xyz");
        var second = await gateway.SubmitOrderAsync(Buy("second", 5));
        second.OrderStatus.Should().Be(OrderStatus.Accepted);
        Quote(2, 5, 102);
        gateway.EvaluateSymbol("XYZ");
        (await stream.MoveNextAsync()).Should().BeTrue();
        var completion = stream.Current;
        completion.GatewayOrderId.Should().Be(first.GatewayOrderId);
        completion.ExecutionId.Should().NotBe(first.ExecutionId);
        completion.OrderStatus.Should().Be(OrderStatus.Filled);
        completion.FilledQuantity.Should().Be(6);
        completion.LastFillQuantity.Should().Be(2);
        completion.FillPrice.Should().Be(102);
        completion.Commission.Should().Be(0);
        completion.Fees.Should().Be(0);
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.GatewayOrderId.Should().Be(second.GatewayOrderId);
        stream.Current.FilledQuantity.Should().Be(3);
        stream.Current.OrderQuantity.Should().Be(5);
        (await gateway.CancelOrderAsync("second")).FilledQuantity.Should().Be(3);
    }

    [Fact]
    public async Task Concurrent_submissions_cannot_reuse_a_quote_or_spend_the_other_side()
    {
        Quote(1, 11);
        await using var gateway = Gateway();
        var reports = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => gateway.SubmitOrderAsync(Buy($"order-{i}", 2) with
            {
                Symbol = i % 2 == 0 ? "xyz" : "XYZ",
                TimeInForce = TimeInForce.ImmediateOrCancel
            }))));
        reports.Sum(r => r.FilledQuantity).Should().Be(11);
        reports.Count(r => r.OrderStatus == OrderStatus.Filled).Should().Be(5);
        reports.Single(r => r.FilledQuantity == 1).OrderStatus.Should().Be(OrderStatus.Cancelled);
        var sale = await gateway.SubmitOrderAsync(Buy("sell", 4) with { Side = OrderSide.Sell });
        sale.FilledQuantity.Should().Be(3);
        sale.FillPrice.Should().Be(99);
    }

    [Fact]
    public async Task Failed_FOK_and_unmarketable_limit_preserve_size_and_replays_do_not_replenish_it()
    {
        await using var gateway = Gateway();
        Quote(2, 5, provider: true);
        var immediate = Buy("fok", 6) with { TimeInForce = TimeInForce.FillOrKill };
        (await gateway.SubmitOrderAsync(immediate)).OrderStatus.Should().Be(OrderStatus.Cancelled);
        var limit = Buy("limit", 5) with { Type = OrderType.Limit, LimitPrice = 100 };
        (await gateway.SubmitOrderAsync(limit)).OrderStatus.Should().Be(OrderStatus.Accepted);
        var five = immediate with { Quantity = 5 };
        (await gateway.SubmitOrderAsync(five)).FilledQuantity.Should().Be(5);
        Quote(1, 20);
        (await gateway.SubmitOrderAsync(five)).FilledQuantity.Should().Be(0);
        Quote(2, 5, provider: true);
        (await gateway.SubmitOrderAsync(five)).FilledQuantity.Should().Be(0);
        Quote(2, 5, sequence: 2, provider: true);
        (await gateway.SubmitOrderAsync(five)).FilledQuantity.Should().Be(5);
    }

    [Fact]
    public async Task Amendments_change_total_and_lose_priority_without_reopening_executed_quantity()
    {
        await using var gateway = Gateway();
        Quote(1, 2);
        await gateway.SubmitOrderAsync(Buy("a", 5));
        await gateway.SubmitOrderAsync(Buy("b", 5));
        var refused = await gateway.ModifyOrderAsync("a", new OrderModification { NewQuantity = 2 });
        refused.OrderStatus.Should().Be(OrderStatus.Rejected);
        var changed = await gateway.ModifyOrderAsync("a", new OrderModification { NewQuantity = 4 });
        changed.FilledQuantity.Should().Be(2);
        Quote(2, 6);
        var newer = await gateway.SubmitOrderAsync(Buy("c", 5));
        newer.FilledQuantity.Should().Be(0);
        (await gateway.CancelOrderAsync("b")).OrderStatus.Should().Be(OrderStatus.Rejected);
        var cancel = await gateway.CancelOrderAsync("a");
        cancel.FilledQuantity.Should().Be(3);
        cancel.OrderQuantity.Should().Be(4);
        cancel.OrderStatus.Should().Be(OrderStatus.Cancelled);
    }

    [Fact]
    public async Task Oms_books_only_the_increment_and_charges_fixed_costs_once()
    {
        var portfolio = new PaperTradingPortfolio(2000m);
        await using var gateway = Gateway(new PaperTradingCostOptions { FeePerOrder = 2 });
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await oms.StartAsync(timeout.Token);
        Quote(1, 2);
        var order = await oms.PlaceOrderAsync(Buy("split", 5), timeout.Token);
        order.Success.Should().BeTrue(order.ErrorMessage);
        order.OrderState!.Status.Should().Be(OrderStatus.PartiallyFilled);
        portfolio.Cash.Should().Be(1795);
        Quote(2, 4, 103);
        gateway.EvaluateSymbol("XYZ");
        while (portfolio.Cash == 1795)
            await Task.Delay(10, timeout.Token);
        portfolio.Cash.Should().Be(1486);
        portfolio.GetPositions().Single().Quantity.Should().Be(5);
        oms.GetOrder("split")!.AverageFillPrice.Should().Be(102.2m);
        var ioc = await oms.PlaceOrderAsync(Buy("ioc", 4) with { TimeInForce = TimeInForce.ImmediateOrCancel }, timeout.Token);
        ioc.OrderState!.Status.Should().Be(OrderStatus.Cancelled);
        ioc.OrderState.FilledQuantity.Should().Be(1);
        portfolio.Cash.Should().Be(1380);
        portfolio.GetPositions().Single().Quantity.Should().Be(6);
    }

    [Fact]
    public async Task Cancel_after_queued_partial_books_the_trade_before_releasing_the_balance()
    {
        var portfolio = new PaperTradingPortfolio(10000m);
        await using var gateway = Gateway();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await oms.StartAsync(timeout.Token);
        for (var i = 0; i < 10; i++)
        {
            Quote(i * 2, 1);
            var order = await oms.PlaceOrderAsync(Buy("reuse", 10), timeout.Token);
            order.Success.Should().BeTrue(order.ErrorMessage);
            Quote(i * 2 + 1, 2, 102);
            // Admission of another ticket enqueues the older order's second
            // slice before returning. The pump may still be processing it.
            await gateway.SubmitOrderAsync(Buy("probe", 1) with { TimeInForce = TimeInForce.ImmediateOrCancel });
            var cancel = await oms.CancelOrderAsync("reuse", timeout.Token).WaitAsync(timeout.Token);
            cancel.Success.Should().BeTrue(cancel.ErrorMessage);
            cancel.OrderState!.Status.Should().Be(OrderStatus.Cancelled);
            cancel.OrderState.FilledQuantity.Should().Be(3);
            portfolio.Cash.Should().Be(10000m - (i + 1) * 306m);
        }
    }

    [Fact]
    public async Task Triggered_stop_limit_keeps_trigger_across_partial_fills()
    {
        await using var gateway = Gateway();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = gateway.StreamExecutionReportsAsync(timeout.Token).GetAsyncEnumerator();
        Quote(1, 2, 104);
        var stop = Buy("stop", 5) with { Type = OrderType.StopLimit, StopPrice = 103, LimitPrice = 102 };
        (await gateway.SubmitOrderAsync(stop)).OrderStatus.Should().Be(OrderStatus.Accepted);
        Quote(2, 2, 101);
        gateway.EvaluateSymbol("XYZ");
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.LastFillQuantity.Should().Be(2);
        Quote(3, 6, 100);
        gateway.EvaluateSymbol("XYZ");
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.OrderStatus.Should().Be(OrderStatus.Filled);
        stream.Current.LastFillQuantity.Should().Be(3);
    }

    [Fact]
    public async Task Missing_size_never_uses_scaffold_and_session_declares_shared_matching()
    {
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance,
            null, new PaperTradingGatewayOptions { ShareDisplayedLiquidity = true, AllowScaffoldMarketFills = true }, _feed);
        gateway.Capabilities.SupportsPartialFills.Should().BeTrue();
        gateway.AllowsScaffoldMarketFills.Should().BeFalse();
        Quote(1, 0);
        (await gateway.SubmitOrderAsync(Buy("no-size", 1))).OrderStatus.Should().Be(OrderStatus.Rejected);
        await using var sessions = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance,
            gatewayOptions: Options);
        var session = await sessions.CreateSessionAsync(new("paper", "Shared depth"));
        session.MatchingModelVersion.Should().Be(gateway.Capabilities.ProviderExtensions!["matchingModel"]);
    }
}
