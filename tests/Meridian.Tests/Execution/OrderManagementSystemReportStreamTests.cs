using System.Collections.Concurrent;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// Tests for <see cref="OrderManagementSystem"/> consumption of the gateway's
/// asynchronous execution report stream: order state must reflect reports that
/// arrive after the synchronous submit ack, and fills replayed on both the ack
/// and the stream must not be double-applied. It also guards venue-replay and
/// subscriber-saturation failure modes in the fill-to-accounting handoff.
/// </summary>
public sealed class OrderManagementSystemReportStreamTests
{
    private const string HandoffPostingScope = "book-a/period-open";

    [Theory]
    [InlineData("symbol")]
    [InlineData("side")]
    [InlineData("client")]
    [InlineData("late-client")]
    [InlineData("missing")]
    [InlineData("zero")]
    [InlineData("negative")]
    public async Task InvalidExecutionInAcknowledgement_RequiresReconciliationBeforeAdvancing(string defect)
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, 4m, 150m, orderQuantity: 10m),
            TransformAck = ack => defect switch
            {
                "symbol" => ack with { Symbol = "MSFT" },
                "side" => ack with { Side = OrderSide.Sell },
                "client" or "late-client" => ack with { ClientOrderId = "other" },
                "missing" => ack with { FillPrice = null },
                "zero" => ack with { FillPrice = 0m },
                "negative" => ack with { FillPrice = -1m },
                _ => throw new ArgumentOutOfRangeException(nameof(defect))
            }
        };
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, portfolioState: portfolio);
        await oms.StartAsync();
        if (defect == "late-client")
        {
            gateway.BeforeSubmitAck = async ack =>
            {
                await gateway.PublishAsync(BuildReport(ack.OrderId, OrderStatus.Cancelled, ExecutionReportType.Cancelled,
                    0m, null, orderQuantity: 10m));
                await WaitUntilAsync(() => oms.GetOrder(ack.OrderId)?.Status == OrderStatus.Cancelled,
                    "the cancellation must precede the late acknowledgement");
            };
        }
        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m
        });

        result.Success.Should().BeFalse();
        result.RequiresOrderReconciliation.Should().BeTrue();
        oms.GetOrder(result.OrderId)!.FilledQuantity.Should().Be(0m);
        portfolio.Cash.Should().Be(100_000m);
        portfolio.Positions.Should().BeEmpty();
        oms.ExecutionReports.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task SubmitExecution_ReservesExposureBetweenOrderUpdateAndPortfolioApplication()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, 4m, 150m, orderQuantity: 10m)
        };
        var logger = new PauseAfterTerminalUpdateLogger("Order reserve-ack submitted");
        using var oms = new OrderManagementSystem(gateway, logger, portfolioState: portfolio);
        await oms.StartAsync();
        var placement = Task.Run(() => oms.PlaceOrderAsync(new OrderRequest
        {
            ClientOrderId = "reserve-ack",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m
        }));
        try
        {
            await logger.ChildRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            portfolio.Cash.Should().Be(100_000m);
            oms.GetExposureReservingOrders().Sum(order => order.Quantity - order.FilledQuantity).Should().Be(10m);
        }
        finally
        {
            logger.ResumeFill.TrySetResult();
            await placement;
        }

        (await placement).Success.Should().BeTrue();
        oms.GetExposureReservingOrders().Should().ContainSingle().Which.FilledQuantity.Should().Be(4m);
        portfolio.Cash.Should().Be(99_400m);
    }

    [Fact]
    public async Task CumulativeAverageOnSubmitAfterStreamFill_UsesOnlyUnbookedEconomics()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Filled, ExecutionReportType.Fill, 10m, 165m)
                with
            { FillPriceIsCumulativeAverage = true }
        };
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, portfolioState: portfolio);
        await oms.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        gateway.BeforeSubmitAck = async ack =>
        {
            await gateway.PublishAsync(BuildReport(ack.OrderId, OrderStatus.PartiallyFilled,
                ExecutionReportType.PartialFill, 4m, 150m, orderQuantity: 10m));
            await oms.ExecutionReports.ReadAsync(timeout.Token);
        };

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m
        });

        result.Success.Should().BeTrue();
        var final = await oms.ExecutionReports.ReadAsync(timeout.Token);
        final.FilledQuantity.Should().Be(6m);
        final.FillPrice.Should().Be(175m);
        final.FillPriceIsCumulativeAverage.Should().BeFalse();
        oms.GetOrder(result.OrderId)!.AverageFillPrice.Should().Be(165m);
        portfolio.Cash.Should().Be(98_350m);
    }

    [Fact]
    public async Task AcceptedSubmitWithExecution_BooksOnlyTheAdvanceAcrossAckReplayAndFinalFill()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, 4m, 150m, orderQuantity: 10m)
        };
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, portfolioState: portfolio);
        await oms.StartAsync();
        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m
        });

        result.Success.Should().BeTrue();
        oms.GetOrder(result.OrderId)!.FilledQuantity.Should().Be(4m);
        portfolio.Cash.Should().Be(99_400m, "the priced execution in the acknowledgement must reach the portfolio");
        await gateway.PublishAsync(BuildReport(result.OrderId, OrderStatus.PartiallyFilled,
            ExecutionReportType.PartialFill, 4m, 150m, orderQuantity: 10m));
        await gateway.PublishAsync(BuildReport(result.OrderId, OrderStatus.Filled,
            ExecutionReportType.Fill, 10m, 165m) with
        { FillPriceIsCumulativeAverage = true });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fills = await ReadReportsAsync(oms.ExecutionReports, 2, timeout.Token);
        fills.Select(fill => fill.FilledQuantity).Should().Equal(4m, 6m);
        fills.Select(fill => fill.FillPrice).Should().Equal(150m, 175m);
        portfolio.Positions["AAPL"].Quantity.Should().Be(10L);
        portfolio.Cash.Should().Be(98_350m);
        oms.GetOrder(result.OrderId)!.AverageFillPrice.Should().Be(165m);
    }

    [Fact]
    public async Task AsyncFillReport_UpdatesOrderState_AndPublishesFill()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
        };
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();
        oms.GetOrder(result.OrderId)!.Status.Should().Be(OrderStatus.Accepted);

        // A fill arrives later on the asynchronous report stream only.
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 150m));

        await WaitUntilAsync(() => oms.GetOrder(result.OrderId)!.Status == OrderStatus.Filled,
            "the OMS must apply execution reports received via the gateway stream");

        var order = oms.GetOrder(result.OrderId)!;
        order.FilledQuantity.Should().Be(10m);
        order.AverageFillPrice.Should().Be(150m);

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var published = await oms.ExecutionReports.ReadAsync(readCts.Token);
        published.OrderId.Should().Be(result.OrderId,
            because: "stream fills must be forwarded to ExecutionReports consumers");
    }

    [Fact]
    public async Task FillReplayedOnAckAndStream_IsAppliedToPortfolioOnlyOnce()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 150m),
            PublishAckOnStream = true
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10
        });
        result.Success.Should().BeTrue();

        // Publish a distinct marker fill after the replayed ack: once the marker is
        // observed, the pump has necessarily already processed the replayed ack.
        await gateway.PublishAsync(
            BuildReport("external-1", OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 1m, fillPrice: 10m, symbol: "ZZZ"));

        var seen = new List<ExecutionReport>();
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var report = await oms.ExecutionReports.ReadAsync(readCts.Token);
            seen.Add(report);
            if (report.OrderId == "external-1")
                break;
        }

        seen.Should().HaveCount(2,
            because: "the ack replayed on the stream must be deduplicated, not re-published");
        portfolio.Positions["AAPL"].Quantity.Should().Be(10,
            because: "the fill must be applied to the portfolio exactly once");
        portfolio.Positions.Should().NotContainKey("ZZZ",
            because: "fills for orders this OMS never placed must not mutate the paper portfolio");
        portfolio.Cash.Should().Be(100_000m - 1_500m);
    }

    [Fact]
    public async Task LateAcknowledgement_DoesNotRegressPartiallyFilledStatus()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
        };
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 5m, fillPrice: 150m, orderQuantity: 10m));
        await WaitUntilAsync(() => oms.GetOrder(result.OrderId)!.FilledQuantity == 5m,
            "the partial fill must reach tracked order state");

        // The broker's "New" acknowledgement arrives after the first fill. Its timestamp is the
        // barrier that proves the report was applied to tracked state.
        var lateAckAt = DateTimeOffset.UtcNow.AddSeconds(1);
        var lateAck = BuildReport(
            result.OrderId, OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null, orderQuantity: 10m);
        await gateway.PublishAsync(lateAck with { Timestamp = lateAckAt });
        await WaitUntilAsync(() => oms.GetOrder(result.OrderId)!.LastUpdatedAt == lateAckAt,
            "the late acknowledgement must be applied to tracked order state");

        var order = oms.GetOrder(result.OrderId)!;
        order.FilledQuantity.Should().Be(5m);
        order.Status.Should().Be(OrderStatus.PartiallyFilled,
            "an order holding fills must not be presented as untouched because its acknowledgement arrived late");
    }

    [Fact]
    public async Task CumulativePartialFills_ApplyOnlyTheIncrementToPortfolio()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();

        // Gateways report cumulative filled quantities: 5 filled, then 10 filled in total.
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 5m, fillPrice: 150m));
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 150m));

        await WaitUntilAsync(() => oms.GetOrder(result.OrderId)!.Status == OrderStatus.Filled,
            "the completion report must reach tracked order state");

        // Reading both published fills is the portfolio barrier: each increment is applied before
        // its report is published, so observing the second one means both have landed. Order
        // status is not a barrier - see WaitForPublishedFillAsync.
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await oms.ExecutionReports.ReadAsync(readCts.Token);
        var second = await oms.ExecutionReports.ReadAsync(readCts.Token);
        first.FilledQuantity.Should().Be(5m);
        second.FilledQuantity.Should().Be(5m,
            because: "published fills must carry the increment, not the cumulative quantity");

        portfolio.Positions["AAPL"].Quantity.Should().Be(10,
            because: "cumulative reports must apply as increments (5 + 5), never summed (5 + 10)");
        portfolio.Cash.Should().Be(100_000m - 1_500m);
    }

    // OrderManagementSystem.SubscribeOrderStateChanges, the OMS order-state broadcast: snapshots
    // are captured when the OMS writes them, cover non-fill transitions, coalesce to each order's
    // latest state for a slow reader, and survive retention eviction. Statuses are the OMS's own
    // (Meridian.Execution.Sdk.OrderStatus); nothing is translated on the way out.

    private static async Task<List<OrderState>> ReadUpdatesUntilAsync(
        IAsyncEnumerator<OrderState> updates,
        Func<OrderState, bool> done)
    {
        var seen = new List<OrderState>();
        while (true)
        {
            (await updates.MoveNextAsync()).Should().BeTrue("the expected order state must be published");
            seen.Add(updates.Current);
            if (done(updates.Current))
                return seen;
        }
    }

    private static OrderManagementSystem CreateStreamOms(StreamingGateway gateway, OrderManagementSystemOptions? options = null) =>
        new(gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(1_000_000m),
            options: options);

    private static StreamingGateway CreateStreamGateway() => new()
    {
        SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
    };

    private static OrderRequest StreamLimit(string clientOrderId, decimal quantity = 10m, decimal limit = 130m) => new()
    {
        ClientOrderId = clientOrderId,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = quantity,
        LimitPrice = limit
    };

    [Fact]
    public async Task OrderStateChanges_ReportsCumulativeFillTotalsAndAveragePrice()
    {
        // 4 @ 100 then 6 @ 110 is 10 filled at an average of 106; snapshots never go backwards.
        var gateway = CreateStreamGateway();
        using var oms = CreateStreamOms(gateway);
        await oms.StartAsync();
        await using var subscription = oms.SubscribeOrderStateChanges();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var updates = subscription.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var pending = updates.MoveNextAsync();

        var result = await oms.PlaceOrderAsync(StreamLimit("cumulative", limit: 120m));
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 4m, fillPrice: 100m));
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 110m));

        (await pending).Should().BeTrue();
        var seen = new List<OrderState> { updates.Current };
        if (updates.Current.Status != OrderStatus.Filled)
            seen.AddRange(await ReadUpdatesUntilAsync(updates, update => update.Status == OrderStatus.Filled));

        seen.Select(update => update.FilledQuantity).Should().BeInAscendingOrder();
        seen[^1].FilledQuantity.Should().Be(10m);
        seen[^1].AverageFillPrice.Should().Be(106m);
    }

    [Fact]
    public async Task OrderStateChanges_ReportsNonFillTransitions()
    {
        // Acceptance and a broker cancellation carry no fill; both still reach the stream.
        var gateway = CreateStreamGateway();
        using var oms = CreateStreamOms(gateway);
        await oms.StartAsync();
        await using var subscription = oms.SubscribeOrderStateChanges();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var updates = subscription.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var pending = updates.MoveNextAsync();

        var result = await oms.PlaceOrderAsync(StreamLimit("non-fill"));
        (await pending).Should().BeTrue();
        var seen = new List<OrderState> { updates.Current };
        if (updates.Current.Status != OrderStatus.Accepted)
            seen.AddRange(await ReadUpdatesUntilAsync(updates, update => update.Status == OrderStatus.Accepted));

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Cancelled, ExecutionReportType.Cancelled, filledQty: 0m, fillPrice: null));
        seen.AddRange(await ReadUpdatesUntilAsync(updates, update => update.Status == OrderStatus.Cancelled));

        seen.Should().Contain(update => update.OrderId == result.OrderId
            && update.Status == OrderStatus.Accepted && update.FilledQuantity == 0m);
        seen[^1].OrderId.Should().Be(result.OrderId);
        seen[^1].FilledQuantity.Should().Be(0m);
    }

    [Fact]
    public async Task OrderStateChanges_ReusedClientOrderIdIsReportedAsANewOrder()
    {
        var gateway = CreateStreamGateway();
        using var oms = CreateStreamOms(gateway);
        await oms.StartAsync();
        await using var subscription = oms.SubscribeOrderStateChanges();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var updates = subscription.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        // Start reading before the first order so the stream is subscribed, then await that read
        // before calling MoveNextAsync again: an async iterator must not run two moves at once.
        var first = updates.MoveNextAsync();

        var original = await oms.PlaceOrderAsync(StreamLimit("reused-id", 10m, 100m));
        (await first).Should().BeTrue();
        var seen = new List<OrderState> { updates.Current };
        await gateway.PublishAsync(
            BuildReport(original.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 100m));
        await WaitUntilAsync(() => oms.GetOrder(original.OrderId)!.Status == OrderStatus.Filled,
            "the original order must be terminal before its id is reused");

        var replacement = await oms.PlaceOrderAsync(StreamLimit("reused-id", 5m, 200m));
        replacement.Success.Should().BeTrue();
        replacement.OrderId.Should().Be(original.OrderId);
        await gateway.PublishAsync(
            BuildReport(replacement.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 5m, fillPrice: 200m));

        seen.AddRange(await ReadUpdatesUntilAsync(updates,
            update => update.Status == OrderStatus.Filled && update.FilledQuantity == 5m));
        seen[^1].AverageFillPrice.Should().Be(200m);
        seen.Should().NotContain(update => update.FilledQuantity > 10m,
            "the replacement order must not inherit the previous order's fills");
    }

    [Fact]
    public async Task OrderStateChanges_SlowReaderStillReceivesEveryOrdersFinalState()
    {
        // The reader does not consume while A and B fill: intermediate states coalesce, but each
        // order's final state is delivered and nothing is reported short or double-counted.
        var gateway = CreateStreamGateway();
        using var oms = CreateStreamOms(gateway);
        await oms.StartAsync();
        await using var subscription = oms.SubscribeOrderStateChanges();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var updates = subscription.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var first = updates.MoveNextAsync();

        var orderA = await oms.PlaceOrderAsync(StreamLimit("slow-a"));
        (await first).Should().BeTrue();
        var orderB = await oms.PlaceOrderAsync(StreamLimit("slow-b"));
        await gateway.PublishAsync(
            BuildReport(orderA.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 4m, fillPrice: 100m));
        await gateway.PublishAsync(
            BuildReport(orderA.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 7m, fillPrice: 110m));
        await gateway.PublishAsync(
            BuildReport(orderB.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 120m));
        await gateway.PublishAsync(
            BuildReport(orderA.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 120m));
        await WaitUntilAsync(() => oms.GetOrder(orderA.OrderId)!.Status == OrderStatus.Filled
                && oms.GetOrder(orderB.OrderId)!.Status == OrderStatus.Filled,
            "both orders must fill in the OMS while the reader is idle");

        var finals = new Dictionary<string, OrderState>();
        while (finals.Count < 2)
        {
            (await updates.MoveNextAsync()).Should().BeTrue();
            if (updates.Current.Status == OrderStatus.Filled)
                finals[updates.Current.OrderId] = updates.Current;
        }

        finals[orderA.OrderId].FilledQuantity.Should().Be(10m);
        finals[orderA.OrderId].AverageFillPrice.Should().Be(oms.GetOrder(orderA.OrderId)!.AverageFillPrice);
        finals[orderB.OrderId].FilledQuantity.Should().Be(10m);
        finals[orderB.OrderId].AverageFillPrice.Should().Be(120m);
    }

    [Fact]
    public async Task OrderStateChanges_FinalStateSurvivesRetentionEviction()
    {
        // With one retained order, A's terminal state is evicted when B is submitted. The
        // snapshot was captured at write time, so the idle reader still receives A's final state.
        var gateway = CreateStreamGateway();
        using var oms = CreateStreamOms(gateway, new OrderManagementSystemOptions { MaxRetainedOrders = 1 });
        await oms.StartAsync();
        await using var subscription = oms.SubscribeOrderStateChanges();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var updates = subscription.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var first = updates.MoveNextAsync();

        var orderA = await oms.PlaceOrderAsync(StreamLimit("evicted-a"));
        (await first).Should().BeTrue();
        await gateway.PublishAsync(
            BuildReport(orderA.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 100m));
        await WaitUntilAsync(() => oms.GetOrder(orderA.OrderId)?.Status == OrderStatus.Filled,
            "order A must fill before it can be evicted");
        await oms.PlaceOrderAsync(StreamLimit("evicting-b"));
        await WaitUntilAsync(() => oms.GetOrder(orderA.OrderId) is null,
            "retention must evict terminal order A once B is retained");

        var seen = await ReadUpdatesUntilAsync(updates,
            update => update.OrderId == orderA.OrderId && update.Status == OrderStatus.Filled);
        seen[^1].FilledQuantity.Should().Be(10m);
        seen[^1].AverageFillPrice.Should().Be(100m);
    }

    [Fact]
    public async Task OutOfOrderCumulativeFill_DoesNotRegressStateOrRepublishToAccounting()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var publisher = new RecordingTradeEventPublisher();
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio,
            tradeEventPublisher: publisher);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();

        // Broker reconnect replay can deliver a stale lower cumulative quantity after a newer
        // one already landed: 7 filled, then a late replay of 3 filled, then the completion.
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 7m, fillPrice: 150m));
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, filledQty: 3m, fillPrice: 149m));
        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 150m));
        await gateway.PublishAsync(
            BuildReport("external-3", OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 1m, fillPrice: 10m, symbol: "ZZZ"));

        var increments = new List<ExecutionReport>();
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var report = await oms.ExecutionReports.ReadAsync(readCts.Token);
            if (report.OrderId == "external-3")
                break;
            increments.Add(report);
        }

        increments.Select(static report => report.FilledQuantity).Should().Equal(new[] { 7m, 3m },
            "the stale lower cumulative report publishes no increment, and the completion publishes only the remainder");
        publisher.AcceptedEvents.Select(static tradeEvent => tradeEvent.FilledQuantity).Should().Equal(new[] { 7m, 3m },
            "the accounting handoff must receive exactly one event per genuine increment, never a duplicate or negative one");

        var order = oms.GetOrder(result.OrderId)!;
        order.Status.Should().Be(OrderStatus.Filled);
        order.FilledQuantity.Should().Be(10m,
            because: "tracked fill quantity is monotonic under out-of-order delivery");
        portfolio.Positions["AAPL"].Quantity.Should().Be(10L);
        portfolio.Cash.Should().Be(100_000m - 1_500m);
    }

    [Fact]
    public async Task OversizedStreamedFill_IsCappedToRemainingOrderQuantity()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 1_000m, fillPrice: 150m));

        await WaitUntilAsync(() => oms.GetOrder(result.OrderId)!.Status == OrderStatus.Filled,
            "the oversized completion report still reaches tracked order state");

        var order = oms.GetOrder(result.OrderId)!;
        order.FilledQuantity.Should().Be(10m,
            because: "streamed cumulative fill quantities must be capped to the original order quantity");

        // The published fill is the portfolio barrier - see WaitForPublishedFillAsync.
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var published = await oms.ExecutionReports.ReadAsync(readCts.Token);
        published.FilledQuantity.Should().Be(10m,
            because: "downstream consumers must receive the validated fill delta, not the oversized broker value");

        portfolio.Positions["AAPL"].Quantity.Should().Be(10L,
            because: "portfolio side effects may only apply the remaining authorized quantity");
        portfolio.Cash.Should().Be(100_000m - 1_500m);
    }

    [Fact]
    public async Task AcceptedQuantityIncrease_AllowsStreamedFillUpToAmendedQuantity()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null),
            ModifyAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.Modified, filledQty: 0m, fillPrice: null, orderQuantity: 30m)
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 25m,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();

        var modification = await oms.ModifyOrderAsync(result.OrderId, new OrderModification { NewQuantity = 30m });
        modification.Success.Should().BeTrue();
        modification.OrderState!.Quantity.Should().Be(30m,
            because: "the accepted broker amendment establishes the authorized order quantity");

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 30m, fillPrice: 150m, orderQuantity: 30m));

        // The tracked status flips before the fill reaches the portfolio, so wait on the
        // effect this test asserts rather than racing the accounting handoff.
        await WaitUntilAsync(
            () => oms.GetOrder(result.OrderId)!.Status == OrderStatus.Filled &&
                portfolio.Positions.ContainsKey("AAPL"),
            "the streamed completion report must reach the amended tracked order and the portfolio");

        var order = oms.GetOrder(result.OrderId)!;
        order.Quantity.Should().Be(30m);
        order.FilledQuantity.Should().Be(30m,
            because: "fills must be capped to the broker-accepted amended quantity, not the original request");

        // The published fill is the portfolio barrier - see WaitForPublishedFillAsync.
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var published = await oms.ExecutionReports.ReadAsync(readCts.Token);
        published.FilledQuantity.Should().Be(30m,
            because: "downstream consumers must receive the full authorized amended fill increment");

        portfolio.Positions["AAPL"].Quantity.Should().Be(30L);
        portfolio.Cash.Should().Be(100_000m - 4_500m);
    }

    [Fact]
    public async Task UnsolicitedAcceptedModification_CannotIncreaseAuthorizedQuantity()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Accepted, ExecutionReportType.New, filledQty: 0m, fillPrice: null)
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 150m
        });
        result.Success.Should().BeTrue();

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Accepted, ExecutionReportType.Modified, filledQty: 0m, fillPrice: null, orderQuantity: 1_000m));
        await WaitUntilAsync(() => oms.GetOrder(result.OrderId)!.Status == OrderStatus.Accepted,
            "the unsolicited report still reaches the tracked order");

        oms.GetOrder(result.OrderId)!.Quantity.Should().Be(10m,
            because: "a gateway report without a local modification must not authorize a larger order");

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 1_000m, fillPrice: 150m));
        // The tracked status flips before the fill reaches the portfolio, so wait on the
        // effect this test asserts rather than racing the accounting handoff.
        await WaitUntilAsync(
            () => oms.GetOrder(result.OrderId)!.Status == OrderStatus.Filled &&
                portfolio.Positions.ContainsKey("AAPL"),
            "the oversized completion report reaches the tracked order and the portfolio");

        oms.GetOrder(result.OrderId)!.FilledQuantity.Should().Be(10m);

        await WaitForPublishedFillAsync(oms, result.OrderId);

        portfolio.Positions["AAPL"].Quantity.Should().Be(10L,
            because: "the portfolio must only receive the originally authorized fill quantity");
        portfolio.Cash.Should().Be(100_000m - 1_500m);
    }

    [Fact]
    public async Task LateFillAfterTerminalOrder_DoesNotMutatePortfolioOrOrderState()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport("pending", OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 10m, fillPrice: 150m)
        };
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10
        });
        result.Success.Should().BeTrue();

        await gateway.PublishAsync(
            BuildReport(result.OrderId, OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 1_000m, fillPrice: 150m));
        await gateway.PublishAsync(
            BuildReport("external-2", OrderStatus.Filled, ExecutionReportType.Fill, filledQty: 1m, fillPrice: 10m, symbol: "ZZZ"));

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((await oms.ExecutionReports.ReadAsync(readCts.Token)).OrderId != "external-2")
        {
        }

        var order = oms.GetOrder(result.OrderId)!;
        order.Status.Should().Be(OrderStatus.Filled);
        order.FilledQuantity.Should().Be(10m,
            because: "late reports for terminal orders must not resize completed orders");
        portfolio.Positions["AAPL"].Quantity.Should().Be(10L,
            because: "late reports for terminal orders must not apply additional portfolio fills");
        portfolio.Cash.Should().Be(100_000m - 1_500m);
    }

    [Fact]
    public async Task Scenario_BurstFills_MultipleLosslessSubscribersEachReceiveEveryFill()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport(
                "pending",
                OrderStatus.Filled,
                ExecutionReportType.Fill,
                filledQty: 1m,
                fillPrice: 100m)
        };
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        await using var strategySubscriber = oms.SubscribeLosslessExecutionReports(capacity: 2);
        await using var auditSubscriber = oms.SubscribeLosslessExecutionReports(capacity: 2);

        var first = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });
        var second = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var strategyReports = await ReadReportsAsync(strategySubscriber.Reports, count: 2, timeout.Token);
        var auditReports = await ReadReportsAsync(auditSubscriber.Reports, count: 2, timeout.Token);

        strategyReports.Select(static report => report.OrderId).Should().Equal(first.OrderId, second.OrderId);
        auditReports.Select(static report => report.OrderId).Should().Equal(first.OrderId, second.OrderId);
    }

    [Fact]
    public async Task Scenario_SaturatedSubscriber_IsAccountedWithoutBlockingHealthySubscriber()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport(
                "pending",
                OrderStatus.Filled,
                ExecutionReportType.Fill,
                filledQty: 1m,
                fillPrice: 100m)
        };
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        var accounted = new ConcurrentQueue<ExecutionReport>();
        await using var saturatedSubscriber = oms.SubscribeLosslessExecutionReports(
            capacity: 1,
            subscriberName: "saturated-test",
            undeliverableHandler: (report, _, _) =>
            {
                accounted.Enqueue(report);
                return ValueTask.CompletedTask;
            });
        await using var healthySubscriber = oms.SubscribeLosslessExecutionReports(capacity: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var first = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });
        var healthyFirst = await healthySubscriber.Reports.ReadAsync(timeout.Token);
        healthyFirst.OrderId.Should().Be(first.OrderId);

        var second = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        }).WaitAsync(timeout.Token);

        var healthySecond = await healthySubscriber.Reports.ReadAsync(timeout.Token);
        healthySecond.OrderId.Should().Be(second.OrderId,
            "one saturated subscriber must not block delivery to every remaining subscriber");
        accounted.Should().ContainSingle(report => report.OrderId == second.OrderId,
            "the full subscriber must route the rejected admission through its explicit recovery seam");

        await saturatedSubscriber.DisposeAsync();
        accounted.Should().Contain(report => report.OrderId == first.OrderId,
            "disposing an abandoned subscriber must account for reports it accepted but never drained");
    }

    [Fact]
    public async Task HandlerSubscription_UsesConfiguredOmsCapacity()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport(
                "pending",
                OrderStatus.Accepted,
                ExecutionReportType.New,
                filledQty: 0m,
                fillPrice: null)
        };
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            options: new OrderManagementSystemOptions { ExecutionChannelCapacity = 2 });
        await oms.StartAsync();
        var accounted = new ConcurrentQueue<ExecutionReport>();
        var overflowObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var subscriber = oms.SubscribeLosslessExecutionReports(
            subscriberName: "configured-capacity-test",
            undeliverableHandler: (report, _, _) =>
            {
                accounted.Enqueue(report);
                if (report.OrderId == "configured-capacity-overflow")
                {
                    overflowObserved.TrySetResult();
                }

                return ValueTask.CompletedTask;
            });
        var first = BuildReport(
            "configured-capacity-1",
            OrderStatus.Filled,
            ExecutionReportType.Fill,
            filledQty: 1m,
            fillPrice: 100m);
        var second = BuildReport(
            "configured-capacity-2",
            OrderStatus.Filled,
            ExecutionReportType.Fill,
            filledQty: 1m,
            fillPrice: 101m);
        var overflow = BuildReport(
            "configured-capacity-overflow",
            OrderStatus.Filled,
            ExecutionReportType.Fill,
            filledQty: 1m,
            fillPrice: 102m);

        await gateway.PublishAsync(first);
        await gateway.PublishAsync(second);
        await gateway.PublishAsync(overflow);
        await overflowObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var admitted = await ReadReportsAsync(subscriber.Reports, count: 2, timeout.Token);
        admitted.Select(static report => report.OrderId).Should().Equal(
            new[] { first.OrderId, second.OrderId },
            "the handler overload must use the OMS-wide configured capacity");
        accounted.Should().ContainSingle().Which.OrderId.Should().Be(overflow.OrderId,
            "only the report beyond the configured capacity should require recovery");
    }

    [Fact]
    public async Task Scenario_UnrecoverableSubscriberDelivery_StopsPumpAndClosesOrderAdmission()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport(
                "pending",
                OrderStatus.Accepted,
                ExecutionReportType.New,
                filledQty: 0m,
                fillPrice: null)
        };
        var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        await using var subscriber = oms.SubscribeLosslessExecutionReports(capacity: 1);
        var first = BuildReport(
            "unrecoverable-1",
            OrderStatus.Filled,
            ExecutionReportType.Fill,
            filledQty: 1m,
            fillPrice: 100m);
        var second = BuildReport(
            "unrecoverable-2",
            OrderStatus.Filled,
            ExecutionReportType.Fill,
            filledQty: 1m,
            fillPrice: 101m);

        Exception? shutdownFailure = null;
        try
        {
            await gateway.PublishAsync(first);
            await WaitForPublishedFillAsync(oms, first.OrderId);
            await gateway.PublishAsync(second);

            InvalidOperationException? admissionFailure = null;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (admissionFailure is null && DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    await oms.GetAccountingHandoffFailuresAsync();
                }
                catch (InvalidOperationException ex)
                    when (ex.InnerException is OrderManagementSystem.ExecutionReportDeliveryException)
                {
                    admissionFailure = ex;
                }

                if (admissionFailure is null)
                {
                    await Task.Delay(25);
                }
            }

            admissionFailure.Should().NotBeNull(
                "an async broker fill with neither subscriber delivery nor durable recovery must stop new OMS work");
            (await subscriber.Reports.ReadAsync()).OrderId.Should().Be(first.OrderId);
        }
        finally
        {
            while (subscriber.Reports.TryRead(out _))
            {
            }

            try
            {
                await oms.DisposeAsync();
            }
            catch (Exception ex)
            {
                shutdownFailure = ex;
            }
        }

        shutdownFailure.Should().BeOfType<OrderManagementSystem.ExecutionReportDeliveryException>();
    }

    [Fact]
    public async Task StreamedTerminalFill_RetainsOriginalPaperSessionWhenClientOrderIdIsReused()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new JsonlFilePaperSessionStore(directory.FullName, NullLogger<JsonlFilePaperSessionStore>.Instance);
            await using var persistence = new PaperSessionPersistenceService(
                NullLogger<PaperSessionPersistenceService>.Instance, store);
            var original = await persistence.CreateSessionAsync(new CreatePaperSessionDto("original", null, 10_000m), ct);
            var replacement = await persistence.CreateSessionAsync(new CreatePaperSessionDto("replacement", null, 10_000m), ct);
            const string orderId = "reused-paper-order";
            var gateway = new StreamingGateway
            {
                SubmitAck = BuildReport(orderId, OrderStatus.Accepted, ExecutionReportType.New, 0m, null, orderQuantity: 1m)
            };
            var logger = new PauseAfterTerminalUpdateLogger();
            await using var oms = new OrderManagementSystem(gateway, logger, sessionPersistence: persistence);
            await oms.StartAsync(ct);
            var request = new OrderRequest
            {
                Symbol = "AAPL",
                Side = OrderSide.Buy,
                Type = OrderType.Market,
                Quantity = 1m,
                ClientOrderId = orderId,
                Metadata = new Dictionary<string, string> { ["sessionId"] = original.SessionId }
            };
            (await oms.PlaceOrderAsync(request, ct)).Success.Should().BeTrue();

            try
            {
                await gateway.PublishAsync(BuildReport(orderId, OrderStatus.Filled, ExecutionReportType.Fill, 1m, 100m) with
                {
                    ChildOrders =
                    [
                        new BrokerOrder
                        {
                            OrderId = "original-child",
                            Symbol = request.Symbol,
                            Side = OrderSide.Sell,
                            Type = OrderType.Limit,
                            Quantity = 1m,
                            LimitPrice = 110m,
                            Status = OrderStatus.Accepted
                        }
                    ]
                });
                await logger.ChildRegistered.Task.WaitAsync(ct);
                oms.GetOrder(orderId)!.Status.Should().Be(OrderStatus.Filled);

                var next = await oms.PlaceOrderAsync(request with
                {
                    Metadata = new Dictionary<string, string> { ["sessionId"] = replacement.SessionId }
                }, ct);
                next.Success.Should().BeTrue();
                next.OrderState!.Status.Should().Be(OrderStatus.Accepted);
            }
            finally
            {
                logger.ResumeFill.TrySetResult();
            }

            await WaitUntilAsync(() => persistence.GetSession(original.SessionId)!.OrderHistory!
                .Any(order => order.OrderId == orderId && order.Status == OrderStatus.Filled),
                "the original session must retain the terminal order after ID reuse");
            (await store.LoadFillRecordsAsync(original.SessionId, ct)).Should().ContainSingle();
            (await store.LoadFillRecordsAsync(replacement.SessionId, ct)).Should().BeEmpty();
            (await store.LoadOrderHistoryAsync(original.SessionId, ct))
                .Should().Contain(order => order.OrderId == orderId && order.Status == OrderStatus.Filled);
            (await store.LoadOrderHistoryAsync(replacement.SessionId, ct))
                .Should().ContainSingle().Which.Status.Should().Be(OrderStatus.Accepted);
            persistence.GetSession(replacement.SessionId)!.OrderHistory!
                .Should().OnlyContain(order => order.Status == OrderStatus.Accepted);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PaperSessionClaimFailure_DoesNotAcknowledgeFillAndReplayCompletesIt()
    {
        var store = new FailFirstFillClaimStore();
        await using var persistence = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance,
            store);
        var session = await persistence.CreateSessionAsync(
            new CreatePaperSessionDto("session-retry-strategy", null, 10_000m));
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport(
                "session-retry-order",
                OrderStatus.Filled,
                ExecutionReportType.Fill,
                filledQty: 1m,
                fillPrice: 100m)
        };
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            sessionPersistence: persistence);
        await oms.StartAsync();
        await using var subscriber = oms.SubscribeLosslessExecutionReports(capacity: 1);
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            ClientOrderId = "session-retry-order",
            Metadata = new Dictionary<string, string> { ["sessionId"] = session.SessionId }
        };

        var firstAttempt = await oms.PlaceOrderAsync(request);

        firstAttempt.Success.Should().BeFalse(
            "the broker filled the order but the durable paper-session claim failed");
        firstAttempt.OrderState!.Status.Should().Be(OrderStatus.Filled);
        store.ClaimAttempts.Should().Be(1);
        subscriber.Reports.TryRead(out _).Should().BeFalse(
            "subscriber publication must remain behind the durable session claim");

        var replay = gateway.SubmitAck with
        {
            OrderId = request.ClientOrderId!,
            ClientOrderId = request.ClientOrderId,
            Symbol = request.Symbol
        };
        await gateway.PublishAsync(replay);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        (await subscriber.Reports.ReadAsync(timeout.Token)).OrderId.Should().Be(request.ClientOrderId);
        store.ClaimAttempts.Should().Be(2,
            "an unacknowledged FillProcessingProgress must retry the durable claim on provider replay");
        persistence.GetSession(session.SessionId)!.FillCount.Should().Be(1);
    }

    [Fact]
    public async Task DisposeAsync_InFlightFill_DrainsToRealSubscriptionBeforeCompletingIt()
    {
        var gateway = new BlockingSubmitFillGateway();
        var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        await using var subscription = oms.SubscribeLosslessExecutionReports(capacity: 1);

        var placement = oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });
        await gateway.SubmitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var shutdown = oms.DisposeAsync().AsTask();
        shutdown.IsCompleted.Should().BeFalse(
            "shutdown must await the broker operation admitted before order admission closed");
        var reportRead = subscription.Reports.ReadAsync().AsTask();

        gateway.Release();

        var result = await placement.WaitAsync(TimeSpan.FromSeconds(5));
        var report = await reportRead.WaitAsync(TimeSpan.FromSeconds(5));
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));

        report.OrderId.Should().Be(result.OrderId,
            "subscriber completion must follow publication of the admitted in-flight fill");
        await subscription.Reports.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Scenario_UnreadCompatibilityObserver_DropsOldestWithoutBlockingFillPath()
    {
        var gateway = new StreamingGateway
        {
            SubmitAck = BuildReport(
                "pending",
                OrderStatus.Filled,
                ExecutionReportType.Fill,
                filledQty: 1m,
                fillPrice: 100m)
        };
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            options: new OrderManagementSystemOptions { ExecutionChannelCapacity = 1 });
        await oms.StartAsync();

        var first = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });
        var second = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue("the compatibility observer is never authoritative backpressure");
        oms.DroppedExecutionReports.Should().Be(1);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var retainedObserverReport = await oms.ExecutionReports.ReadAsync(timeout.Token);
        retainedObserverReport.OrderId.Should().Be(second.OrderId);
    }

    [Fact]
    public void Dispose_SingleThreadSynchronizationContext_CompletesWithoutDeadlock()
    {
        using var completed = new ManualResetEventSlim();
        Exception? disposalFailure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());
            try
            {
                var gateway = new StreamingGateway
                {
                    SubmitAck = BuildReport(
                        "pending",
                        OrderStatus.Accepted,
                        ExecutionReportType.New,
                        filledQty: 0m,
                        fillPrice: null)
                };
                var oms = new OrderManagementSystem(
                    gateway,
                    NullLogger<OrderManagementSystem>.Instance);
                oms.StartAsync().GetAwaiter().GetResult();
                oms.Dispose();
            }
            catch (Exception ex)
            {
                disposalFailure = ex;
            }
            finally
            {
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = "oms-sync-context-disposal-test"
        };

        thread.Start();

        completed.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue(
            "the synchronous compatibility bridge must not wait on a continuation posted to the blocked caller context");
        disposalFailure.Should().BeNull();
        thread.Join(TimeSpan.FromSeconds(1)).Should().BeTrue();
    }

    private static ExecutionReport BuildReport(
        string orderId,
        OrderStatus status,
        ExecutionReportType reportType,
        decimal filledQty,
        decimal? fillPrice,
        string symbol = "AAPL",
        decimal? orderQuantity = null) =>
        new()
        {
            OrderId = orderId,
            ClientOrderId = orderId,
            ReportType = reportType,
            Symbol = symbol,
            Side = OrderSide.Buy,
            OrderStatus = status,
            OrderQuantity = orderQuantity ?? filledQty,
            FilledQuantity = filledQty,
            FillPrice = fillPrice,
            Commission = 0m,
            Timestamp = DateTimeOffset.UtcNow,
        };

    private static async Task<IReadOnlyList<ExecutionReport>> ReadReportsAsync(
        ChannelReader<ExecutionReport> reader,
        int count,
        CancellationToken ct)
    {
        var reports = new List<ExecutionReport>(count);
        while (reports.Count < count)
        {
            reports.Add(await reader.ReadAsync(ct));
        }

        return reports;
    }

    /// <summary>
    /// Waits until the OMS has published the fill for <paramref name="orderId"/> on its observer
    /// stream, which is the only barrier these tests have for the portfolio side effect.
    /// <c>ProcessFillReportAsync</c> applies the fill to the portfolio and only then writes to the
    /// execution-report channel, so observing the report happens-after the portfolio mutation.
    /// Order status is not a barrier: the OMS mutates it before calling
    /// <c>ProcessFillReportAsync</c> at all, so a test that waits on <c>Status == Filled</c> and
    /// then reads <c>portfolio.Positions</c> is racing an unfinished fill.
    /// </summary>
    private static async Task WaitForPublishedFillAsync(OrderManagementSystem oms, string orderId)
    {
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var report = await oms.ExecutionReports.ReadAsync(readCts.Token);
            if (report.OrderId == orderId)
                return;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
                return;

            await Task.Delay(10);
        }

        condition().Should().BeTrue(because);
    }

    private static async Task<IReadOnlyList<RetainedTradeFillHandoffFailure>> WaitForHandoffFailuresAsync(
        OrderManagementSystem oms,
        int expected)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var failures = await oms.GetAccountingHandoffFailuresAsync();
            if (failures.Count == expected)
                return failures;
            await Task.Delay(10);
        }

        return await oms.GetAccountingHandoffFailuresAsync();
    }

    private sealed class PauseAfterTerminalUpdateLogger(string prefix = "Registered broker child order original-child")
        : ILogger<OrderManagementSystem>
    {
        public TaskCompletionSource ChildRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeFill { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information ||
                !formatter(state, exception).StartsWith(prefix, StringComparison.Ordinal))
                return;

            // Submission and child registration log after the order update and before the fill handoff.
            ChildRegistered.TrySetResult();
            ResumeFill.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Gateway double whose asynchronous report stream is driven by the test. Optionally
    /// replays the submit ack on the stream, mirroring <c>BaseBrokerageGateway</c>.
    /// </summary>
    private sealed class StreamingGateway : IExecutionGateway, IExecutionGatewayModeProvider
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();

        public required ExecutionReport SubmitAck { get; set; }
        public Func<ExecutionReport, ExecutionReport>? TransformAck { get; init; }
        public Func<ExecutionReport, Task>? BeforeSubmitAck { get; set; }
        public ExecutionReport? ModifyAck { get; set; }
        public bool PublishAckOnStream { get; set; }

        public string GatewayId => "stream-test";
        public bool IsConnected => true;
        public ExecutionMode ExecutionMode => ExecutionMode.Paper;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            var ack = SubmitAck with
            {
                OrderId = request.ClientOrderId ?? SubmitAck.OrderId,
                ClientOrderId = request.ClientOrderId ?? SubmitAck.ClientOrderId,
                Symbol = request.Symbol
            };

            ack = TransformAck?.Invoke(ack) ?? ack;
            if (BeforeSubmitAck is not null)
                await BeforeSubmitAck(ack);
            if (PublishAckOnStream)
                await _reports.Writer.WriteAsync(ack, ct);

            return ack;
        }

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default)
        {
            if (ModifyAck is null)
                throw new NotSupportedException();

            return Task.FromResult(ModifyAck with
            {
                OrderId = orderId,
                ClientOrderId = orderId
            });
        }

        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) =>
            _reports.Reader.ReadAllAsync(ct);

        public ValueTask PublishAsync(ExecutionReport report) => _reports.Writer.WriteAsync(report);
    }

    private sealed class BlockingSubmitFillGateway : IExecutionGateway, IExecutionGatewayModeProvider
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SubmitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string GatewayId => "blocking-submit-test";
        public bool IsConnected => true;
        public ExecutionMode ExecutionMode => ExecutionMode.Paper;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            SubmitStarted.TrySetResult();
            await _release.Task.WaitAsync(ct);
            var orderId = request.ClientOrderId ?? "blocking-submit";
            return BuildReport(
                orderId,
                OrderStatus.Filled,
                ExecutionReportType.Fill,
                filledQty: request.Quantity,
                fillPrice: 150m,
                symbol: request.Symbol);
        }

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ExecutionReport> ModifyOrderAsync(
            string orderId,
            OrderModification modification,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) =>
            _reports.Reader.ReadAllAsync(ct);

        public void Release() => _release.TrySetResult();
    }

    private sealed class FailFirstFillClaimStore : IPaperSessionStore
    {
        private readonly ConcurrentDictionary<string, PersistedSessionRecord> _sessions =
            new(StringComparer.Ordinal);
        private readonly object _fillSync = new();
        private PaperSessionFillRecord? _fill;
        private int _claimAttempts;

        public int ClaimAttempts => Volatile.Read(ref _claimAttempts);

        public Task SaveSessionMetadataAsync(
            PersistedSessionRecord record,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _sessions[record.SessionId] = record;
            return Task.CompletedTask;
        }

        public Task AppendFillAsync(
            string sessionId,
            ExecutionReport fill,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<PaperSessionFillAppendResult> TryAppendFillAsync(
            string sessionId,
            PaperSessionFillRecord record,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _claimAttempts) == 1)
            {
                return Task.FromException<PaperSessionFillAppendResult>(
                    new IOException("simulated durable fill-claim outage"));
            }

            record.Validate();
            lock (_fillSync)
            {
                if (_fill is null)
                {
                    _fill = record;
                    return Task.FromResult(
                        new PaperSessionFillAppendResult(PaperSessionFillAppendStatus.Added));
                }

                return Task.FromResult(new PaperSessionFillAppendResult(
                    _fill.FillId == record.FillId
                    && string.Equals(_fill.CanonicalHash, record.CanonicalHash, StringComparison.Ordinal)
                        ? PaperSessionFillAppendStatus.ExistingSame
                        : PaperSessionFillAppendStatus.Conflict,
                    _fill.CanonicalHash));
            }
        }

        public Task MarkFillAppliedAsync(
            string sessionId,
            Guid fillId,
            string canonicalHash,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_fillSync)
            {
                if (_fill is null
                    || _fill.FillId != fillId
                    || !string.Equals(_fill.CanonicalHash, canonicalHash, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Cannot acknowledge an unknown test fill.");
                }

                _fill = _fill with { IsApplied = true };
            }

            return Task.CompletedTask;
        }

        public Task AppendOrderUpdateAsync(
            string sessionId,
            OrderState order,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task SaveLedgerJournalAsync(
            string sessionId,
            IReadOnlyList<PersistedJournalEntryDto> entries,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<PersistedSessionRecord>> LoadAllSessionsAsync(
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PersistedSessionRecord>>(_sessions.Values.ToArray());

        public Task<IReadOnlyList<ExecutionReport>> LoadFillsAsync(
            string sessionId,
            CancellationToken ct = default)
        {
            lock (_fillSync)
            {
                return Task.FromResult<IReadOnlyList<ExecutionReport>>(
                    _fill is null ? [] : [_fill.Fill]);
            }
        }

        public Task<IReadOnlyList<PaperSessionFillRecord>> LoadFillRecordsAsync(
            string sessionId,
            CancellationToken ct = default)
        {
            lock (_fillSync)
            {
                return Task.FromResult<IReadOnlyList<PaperSessionFillRecord>>(
                    _fill is null ? [] : [_fill]);
            }
        }

        public Task<IReadOnlyList<OrderState>> LoadOrderHistoryAsync(
            string sessionId,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OrderState>>([]);

        public Task<IReadOnlyList<PersistedJournalEntryDto>> LoadLedgerJournalAsync(
            string sessionId,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PersistedJournalEntryDto>>([]);
    }

    private class RecordingTradeEventPublisher : ITradeEventPublisher
    {
        public ConcurrentQueue<TradeExecutedEvent> AcceptedEvents { get; } = new();

        public virtual void Publish(TradeExecutedEvent tradeEvent) => AcceptedEvents.Enqueue(tradeEvent);
    }

    private sealed class FailOnceTradeEventPublisher : RecordingTradeEventPublisher
    {
        private int _publishAttempts;

        public int PublishAttempts => Volatile.Read(ref _publishAttempts);

        public override void Publish(TradeExecutedEvent tradeEvent)
        {
            if (Interlocked.Increment(ref _publishAttempts) == 1)
                throw new InvalidOperationException("simulated durable handoff outage");

            base.Publish(tradeEvent);
        }
    }

    private sealed class AlwaysFailTradeEventPublisher : IScopedTradeEventPublisher
    {
        public string PostingScope => HandoffPostingScope;

        public void Publish(TradeExecutedEvent tradeEvent)
            => throw new IOException("primary accounting persistence unavailable");
    }

    private sealed class BlockingFailingTradeEventPublisher : IScopedTradeEventPublisher
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource PublishStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string PostingScope => HandoffPostingScope;

        public void Publish(TradeExecutedEvent tradeEvent)
        {
            PublishStarted.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
            throw new IOException("primary accounting persistence unavailable during shutdown");
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Intentionally do not execute posted continuations. A sync-over-async disposal
            // bridge that captures this context will deadlock and fail the bounded test above.
        }
    }
}
