using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

// Disambiguate the two PaperTradingGateway types that exist in this project
using ExecutionGateway = Meridian.Execution.PaperTradingGateway;
using ExecutionPositionModel = Meridian.Execution.Models.ExecutionPosition;

namespace Meridian.Tests.Execution;

/// <summary>
/// Tests for <see cref="OrderManagementSystem"/>, focused on completed-order tracking
/// via <see cref="IOrderManager.GetCompletedOrders"/>.
/// </summary>
public sealed class OrderManagementSystemTests : IDisposable
{
    private static readonly Guid LiveFundAccountId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    /// <summary>Live routing refuses untyped orders; live-path tests submit as a promoted live run.</summary>
    private static readonly LiveRunOrderAuthority LiveRuns = new(LiveFundAccountId);

    private readonly ExecutionGateway _gateway;
    private readonly OrderManagementSystem _oms;

    public OrderManagementSystemTests()
    {
        // These tests exercise OMS behavior over a gateway that fills feed-less market
        // orders, so scaffold pricing is explicitly opted in. Costs are zeroed so cash
        // assertions stay about fill application; cost math is covered by
        // PaperTradingCostModelTests and PaperFillEnvelopeRegressionTests.
        _gateway = new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance,
            options: new Meridian.Execution.Adapters.PaperTradingGatewayOptions { AllowScaffoldMarketFills = true },
            costOptions: new Meridian.Execution.PaperMatching.PaperTradingCostOptions { CommissionRate = 0m });
        _oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance);
        _oms.StartAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _oms.Dispose();
    }

    // ---- GetCompletedOrders — no orders yet ----

    [Fact]
    public void GetCompletedOrders_WhenNoOrdersExist_ReturnsEmpty()
    {
        var completed = _oms.GetCompletedOrders();

        completed.Should().BeEmpty();
    }

    // ---- GetCompletedOrders — open orders are excluded ----

    [Fact]
    public async Task GetCompletedOrders_WhenOnlyOpenOrdersExist_ReturnsEmpty()
    {
        // Limit orders are accepted but NOT immediately filled by PaperTradingGateway,
        // so they remain in the open/accepted state.
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m
        };

        await _oms.PlaceOrderAsync(request);

        var completed = _oms.GetCompletedOrders();

        completed.Should().BeEmpty("an accepted (open) limit order must not appear in the completed feed");
    }

    [Fact]
    public async Task PlaceOrderAsync_RetainsThePositionIntentFromMetadata()
    {
        // An amendment is rechecked from order state, so the routed intent must survive there.
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m,
            Metadata = new Dictionary<string, string> { ["position_intent"] = "buy_to_close" }
        };

        await _oms.PlaceOrderAsync(request);

        _oms.GetOpenOrders().Should().ContainSingle(o => o.Symbol == "AAPL")
            .Which.PositionIntent.Should().Be(PositionIntent.BuyToClose);
    }

    // ---- GetCompletedOrders — filled orders are included ----

    [Fact]
    public async Task GetCompletedOrders_AfterMarketFill_ReturnsFilled()
    {
        // PaperTradingGateway fills market orders immediately.
        var request = new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 5
        };

        var result = await _oms.PlaceOrderAsync(request);
        result.Success.Should().BeTrue();

        var completed = _oms.GetCompletedOrders();
        completed.Should().ContainSingle(o =>
            o.Symbol == "MSFT" && o.Status == OrderStatus.Filled,
            "an immediately-filled market order should appear in the completed feed");

        var open = _oms.GetOpenOrders();
        open.Should().NotContain(o => o.Symbol == "MSFT",
            "a filled order must not remain in the open order list");
    }

    [Fact]
    public async Task PlaceOrderAsync_WithPaperTradingPortfolio_AppliesFillToSharedPortfolio()
    {
        var portfolio = new PaperTradingPortfolio(100_000m);
        var feed = new Meridian.Execution.Adapters.LiveMarketDataCache();
        feed.RecordTrade("MSFT", new Meridian.Contracts.Domain.Models.Trade(DateTimeOffset.UtcNow, "MSFT", 25m, 100, Meridian.Contracts.Domain.Enums.AggressorSide.Buy, 1));
        await using var gateway = new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance, liveFeed: feed,
            costOptions: new Meridian.Execution.PaperMatching.PaperTradingCostOptions { CommissionRate = 0m });
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 4,
            LimitPrice = 25m
        });

        result.Success.Should().BeTrue();
        portfolio.Cash.Should().Be(99_900m);
        portfolio.Positions.Should().ContainKey("MSFT");

        var position = portfolio.Positions["MSFT"].Should().BeOfType<ExecutionPositionModel>().Subject;
        position.Quantity.Should().Be(4);
        position.AverageCostBasis.Should().Be(25m);
    }

    // ---- Broker-native notional metadata is scoped to gateways that route it ----

    [Theory]
    [InlineData("notional", "1")]
    [InlineData("alpaca:notional", "1")]
    [InlineData("Notional", "true")]
    public async Task PlaceOrderAsync_OnGatewayThatRoutesQuantity_RejectsNotionalSizingMetadata(
        string key,
        string value)
    {
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        // The paper gateway routes Quantity. Measuring this as a $1 order while it fills
        // 100,000 shares would consume none of the notional, gross, or concentration limits.
        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 100_000m,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value }
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("notional");
        result.ErrorMessage.Should().Contain("routes order quantity");
    }

    [Fact]
    public async Task PlaceOrderAsync_OnGatewayThatAdvertisesNotionalSizing_AcceptsNotionalMetadata()
    {
        var gateway = new NotionalSizingPaperExecutionGateway("alpaca");
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["notional"] = "2500" }
        });

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenTheGatewayRoutesQuantityForThisAssetClass_RejectsNotionalMetadata()
    {
        // The capability is per order, not per gateway. Alpaca honours notional sizing for
        // equities but clears it and routes face-value quantity for fixed income, so a
        // treasury order carrying notional metadata must be refused even though the same
        // gateway routes it for equities.
        var gateway = new AssetClassAwareNotionalGateway("alpaca");
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "T-BILL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 5_000m,
            LimitPrice = 100m,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["notional"] = "1",
                ["asset_class"] = "treasury"
            }
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("notional");
    }

    /// <summary>Routes notional dollars except for fixed income, mirroring Alpaca.</summary>
    private sealed class AssetClassAwareNotionalGateway(string gatewayId)
        : TypedPaperExecutionGatewayBase(gatewayId), INotionalOrderSizingGateway, IFaceValueOrderSizingGateway
    {
        public bool UsesFaceValuePercentageOfPar(OrderRequest request) =>
            request.Metadata is not null
            && request.Metadata.TryGetValue("asset_class", out var assetClass)
            && assetClass is "treasury" or "corporate";

        public bool RoutesNotionalMetadata(OrderRequest request) =>
            !UsesFaceValuePercentageOfPar(request);
    }

    [Fact]
    public async Task PlaceOrderAsync_OnGatewayThatRoutesQuantity_AllowsOrdersWithoutNotionalMetadata()
    {
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["actor"] = "desk" }
        });

        result.Success.Should().BeTrue();
    }

    // ---- GetCompletedOrders — cancelled orders are included ----

    [Fact]
    public async Task GetCompletedOrders_AfterCancel_ReturnsCancelledOrder()
    {
        var request = new OrderRequest
        {
            Symbol = "TSLA",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 3,
            LimitPrice = 200m
        };

        var placeResult = await _oms.PlaceOrderAsync(request);
        placeResult.Success.Should().BeTrue();

        var cancelResult = await _oms.CancelOrderAsync(placeResult.OrderId);
        cancelResult.Success.Should().BeTrue();

        var completed = _oms.GetCompletedOrders();
        completed.Should().ContainSingle(o =>
            o.OrderId == placeResult.OrderId &&
            o.Status == OrderStatus.Cancelled);
    }

    [Fact]
    public async Task CancelOrderAsync_WhenAuditTrailConfigured_RecordsCancelledOutcome()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: auditTrail);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "TSLA",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 3m,
            LimitPrice = 200m,
            StrategyId = "strategy-live"
        });

        var cancelResult = await oms.CancelOrderAsync(placed.OrderId);

        cancelResult.Success.Should().BeTrue();
        var auditEntries = await auditTrail.GetRecentAsync(10);
        auditEntries.Should().Contain(entry =>
            entry.Action == "OrderCancelled" &&
            entry.Outcome == OrderStatus.Cancelled.ToString() &&
            entry.OrderId == placed.OrderId &&
            entry.Symbol == "TSLA" &&
            entry.Scope == "strategy:strategy-live/symbol:TSLA" &&
            entry.Metadata != null &&
            entry.Metadata["reportType"] == ExecutionReportType.Cancelled.ToString());
    }

    // ---- GetCompletedOrders — take limit is respected ----

    [Fact]
    public async Task GetCompletedOrders_TakeLimit_ReturnsAtMostTake()
    {
        // Place and cancel 5 orders
        for (var i = 0; i < 5; i++)
        {
            var r = await _oms.PlaceOrderAsync(new OrderRequest
            {
                Symbol = $"SYM{i:D2}",
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 1,
                LimitPrice = 100m
            });
            await _oms.CancelOrderAsync(r.OrderId);
        }

        var completed = _oms.GetCompletedOrders(take: 3);

        completed.Should().HaveCount(3);
    }

    // ---- GetCompletedOrders — default take returns no more than 20 ----

    [Fact]
    public async Task GetCompletedOrders_DefaultTake_ReturnsAtMost20()
    {
        for (var i = 0; i < 25; i++)
        {
            var r = await _oms.PlaceOrderAsync(new OrderRequest
            {
                Symbol = $"SYM{i:D2}",
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 1,
                LimitPrice = 50m
            });
            await _oms.CancelOrderAsync(r.OrderId);
        }

        var completed = _oms.GetCompletedOrders();

        completed.Should().HaveCountLessThanOrEqualTo(20);
    }

    // ---- GetCompletedOrders — most recent first ----

    [Fact]
    public async Task GetCompletedOrders_IsOrderedByCompletionTimeDescending()
    {
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var r = await _oms.PlaceOrderAsync(new OrderRequest
            {
                Symbol = $"SYM{i:D2}",
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 1,
                LimitPrice = 100m
            });
            await _oms.CancelOrderAsync(r.OrderId);
            ids.Add(r.OrderId);
        }

        var completed = _oms.GetCompletedOrders();
        var completedIds = completed.Select(o => o.OrderId).ToList();

        // Last cancelled should appear first
        completedIds[0].Should().Be(ids[^1]);
    }

    [Fact]
    public async Task CancelOrderAsync_WhenGatewayRejectsCancel_ReturnsFailureAndKeepsWorkingState()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var request = callInfo.Arg<OrderRequest>();
                return new ExecutionReport
                {
                    OrderId = request.ClientOrderId ?? "ord-1",
                    ClientOrderId = request.ClientOrderId,
                    ReportType = ExecutionReportType.New,
                    Symbol = request.Symbol,
                    Side = request.Side,
                    OrderStatus = OrderStatus.Accepted,
                    OrderQuantity = request.Quantity,
                    Timestamp = DateTimeOffset.UtcNow
                };
            });
        gateway.CancelOrderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionReport
            {
                OrderId = "ord-1",
                ReportType = ExecutionReportType.Rejected,
                Symbol = "AAPL",
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.Rejected,
                RejectReason = "too late to cancel",
                Timestamp = DateTimeOffset.UtcNow
            });

        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: auditTrail);
        await oms.StartAsync();
        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m
        });

        var result = await oms.CancelOrderAsync(placed.OrderId);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("too late to cancel");
        result.OrderState.Should().NotBeNull();
        result.OrderState!.Status.Should().Be(OrderStatus.Accepted);
        oms.GetOrder(placed.OrderId)!.Status.Should().Be(OrderStatus.Accepted);

        var auditEntries = await auditTrail.GetRecentAsync(10);
        auditEntries.Should().Contain(entry =>
            entry.Action == "OrderCancelRejected" &&
            entry.Outcome == OrderStatus.Rejected.ToString() &&
            entry.OrderId == placed.OrderId &&
            entry.Symbol == "AAPL" &&
            entry.Message == "too late to cancel");
    }

    [Fact]
    public async Task ModifyOrderAsync_WhenAuditTrailConfigured_RecordsModificationOutcome()
    {
        var gateway = Substitute.For<IExecutionGateway, IExecutionGatewayModeProvider>();
        ((IExecutionGatewayModeProvider)gateway).ExecutionMode.Returns(ExecutionMode.Paper);
        gateway.GatewayId.Returns("ibkr");
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var request = callInfo.Arg<OrderRequest>();
                return new ExecutionReport
                {
                    OrderId = request.ClientOrderId ?? "ord-1",
                    ClientOrderId = request.ClientOrderId,
                    ReportType = ExecutionReportType.New,
                    Symbol = request.Symbol,
                    Side = request.Side,
                    OrderStatus = OrderStatus.Accepted,
                    OrderQuantity = request.Quantity,
                    Timestamp = DateTimeOffset.UtcNow
                };
            });
        gateway.ModifyOrderAsync(Arg.Any<string>(), Arg.Any<OrderModification>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var orderId = callInfo.ArgAt<string>(0);
                return new ExecutionReport
                {
                    OrderId = orderId,
                    ReportType = ExecutionReportType.Modified,
                    Symbol = "MSFT",
                    Side = OrderSide.Buy,
                    OrderStatus = OrderStatus.Accepted,
                    OrderQuantity = 12m,
                    Timestamp = DateTimeOffset.UtcNow
                };
            });

        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: auditTrail);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m
        });

        placed.Success.Should().BeTrue();
        placed.OrderState!.Status.Should().Be(OrderStatus.Accepted);
        var result = await oms.ModifyOrderAsync(placed.OrderId, new OrderModification
        {
            NewQuantity = 12m,
            NewLimitPrice = 101m
        });

        result.Success.Should().BeTrue();
        var auditEntries = await auditTrail.GetRecentAsync(10);
        auditEntries.Should().Contain(entry =>
            entry.Action == "OrderModified" &&
            entry.BrokerName == "ibkr" &&
            entry.OrderId == placed.OrderId &&
            entry.Symbol == "MSFT" &&
            entry.Metadata != null &&
            entry.Metadata["newQuantity"] == "12" &&
            entry.Metadata["newLimitPrice"] == "101");
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenGatewayStartsDisconnected_DoesNotAutoConnect()
    {
        var connected = false;
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("robinhood");
        gateway.IsConnected.Returns(_ => connected);
        gateway.ConnectAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connected = true;
                return Task.CompletedTask;
            });
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns((_) => Task.FromException<ExecutionReport>(new InvalidOperationException("robinhood is not connected. Call ConnectAsync first.")));

        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: auditTrail,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("robinhood"),
            accountPermissions: LiveRuns,
            strategyRunAuthority: LiveRuns.Source,
            liveOrderReadinessGate: new RecordingLiveOrderReadinessGate(
                LiveOrderReadinessDecision.Approved("audit://live/run-disconnected")));
        await oms.StartAsync();

        var result = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["runId"] = "run-disconnected"
            }
        }, LiveRuns);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not connected");
        result.RequiresOrderReconciliation.Should().BeTrue();
        result.OrderState!.Status.Should().Be(OrderStatus.PendingNew,
            "an exception after invoking the gateway does not prove the broker rejected the order");
        oms.GetOpenOrders().Should().ContainSingle(order =>
            order.OrderId == result.OrderId && order.Quantity - order.FilledQuantity == 1m);
        await gateway.Received(1).SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
        await gateway.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());

        var auditEntries = await auditTrail.GetRecentAsync(10);
        auditEntries.Should().Contain(entry =>
            entry.Action == "OrderSubmissionUncertain" &&
            entry.Outcome == "RecoveryRequired" &&
            entry.Reason == OrderManagementSystem.AmbiguousSubmissionReason &&
            entry.OrderId == result.OrderId &&
            entry.RunId == "run-disconnected" &&
            entry.BrokerName == "robinhood" &&
            entry.Symbol == "AAPL");
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenBrokerRoutingGateRejects_DoesNotSubmitToGateway()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");
        var config = new BrokerageConfiguration
        {
            Gateway = "alpaca",
            LiveExecutionEnabled = true,
            BrokerFlows = new Dictionary<string, BrokerFlowFlags>(StringComparer.OrdinalIgnoreCase)
            {
                ["alpaca"] = new() { ProductionOrderRoutingEnabled = false }
            }
        };

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: config);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Production order routing is disabled");
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaceOrderAsync_WithNonPaperGatewayAndMissingBrokerageConfiguration_RejectsWithoutSubmitting()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Brokerage configuration is required");
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaceOrderAsync_UntypedLiveOrder_IsRefusedBeforeReadinessGate()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");
        var liveReadinessGate = new RecordingLiveOrderReadinessGate(
            LiveOrderReadinessDecision.Approved("audit://live/run-live-001"));

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("alpaca"),
            liveOrderReadinessGate: liveReadinessGate);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("typed order authority");
        liveReadinessGate.Request.Should().BeNull("an untyped live order is refused before the readiness gate is consulted");
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaceOrderAsync_WithLiveBrokerAndNoReadinessGate_RejectsWithoutSubmitting()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("alpaca"),
            accountPermissions: LiveRuns,
            strategyRunAuthority: LiveRuns.Source);
        await oms.StartAsync();

        var result = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["runId"] = "run-live-001"
            }
        }, LiveRuns);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("requires a live order readiness gate");
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenLiveReadinessGateRejects_DoesNotSubmitToGateway()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");
        var liveReadinessGate = new RecordingLiveOrderReadinessGate(
            LiveOrderReadinessDecision.Rejected("W7 live-readiness evidence is incomplete."));

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("alpaca"),
            accountPermissions: LiveRuns,
            strategyRunAuthority: LiveRuns.Source,
            liveOrderReadinessGate: liveReadinessGate);
        await oms.StartAsync();

        var result = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            StrategyId = "strategy-live",
            FundAccountId = LiveFundAccountId,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["runId"] = "run-live-001"
            }
        }, LiveRuns);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("W7 live-readiness evidence is incomplete");
        liveReadinessGate.Request.Should().NotBeNull();
        liveReadinessGate.Request!.RunId.Should().Be("run-live-001");
        liveReadinessGate.Request.StrategyId.Should().Be("strategy-live");
        liveReadinessGate.Request.FundAccountId.Should().Be(LiveFundAccountId);
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenLiveReadinessGateApprovesWithoutEvidence_RejectsWithoutSubmitting()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");
        var liveReadinessGate = new RecordingLiveOrderReadinessGate(new LiveOrderReadinessDecision(true));

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("alpaca"),
            accountPermissions: LiveRuns,
            strategyRunAuthority: LiveRuns.Source,
            liveOrderReadinessGate: liveReadinessGate);
        await oms.StartAsync();

        var result = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            FundAccountId = LiveFundAccountId,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["runId"] = "run-live-001"
            }
        }, LiveRuns);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("without a retained evidence reference");
        liveReadinessGate.Request.Should().NotBeNull();
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PlaceOrderAsync_WithLiveBrokerAndClientOverrideMetadata_DoesNotBypassOperatorControls()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);
        var controls = new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")),
            NullLogger<ExecutionOperatorControlService>.Instance,
            auditTrail);
        var bypassOverride = await controls.CreateManualOverrideAsync(new ManualOverrideRequest(
            Kind: ExecutionManualOverrideKinds.BypassOrderControls,
            Reason: "Operator approved emergency closeout.",
            CreatedBy: "ops",
            Symbol: "AAPL",
            StrategyId: "strategy-live",
            RunId: "run-live-001"));
        await controls.SetCircuitBreakerAsync(
            isOpen: true,
            reason: "Operator halt",
            changedBy: "ops");

        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");
        var liveReadinessGate = new RecordingLiveOrderReadinessGate(
            LiveOrderReadinessDecision.Approved("audit://live/run-live-001"));
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            operatorControls: controls,
            auditTrail: auditTrail,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("alpaca"),
            accountPermissions: LiveRuns,
            strategyRunAuthority: LiveRuns.Source,
            liveOrderReadinessGate: liveReadinessGate);
        await oms.StartAsync();

        var result = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Market,
            Quantity = 1m,
            StrategyId = "strategy-live",
            FundAccountId = LiveFundAccountId,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["actor"] = "ops",
                ["correlationId"] = "act-live-forged-override",
                ["manualOverrideId"] = bypassOverride.OverrideId,
                ["runId"] = "run-live-001"
            }
        }, LiveRuns);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Operator halt");
        liveReadinessGate.Request.Should().NotBeNull();
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());

        var auditEntries = await auditTrail.GetRecentAsync(10);
        auditEntries.Should().Contain(entry =>
            entry.Action == "OrderRejected" &&
            entry.Reason == "CIRCUIT_BREAKER_OPEN" &&
            // Strategy-run authority correlates by run id, as LiveStrategyRunSession always has.
            entry.CorrelationId == "run-live-001" &&
            entry.Metadata != null &&
            entry.Metadata["rejectCode"] == "CIRCUIT_BREAKER_OPEN");
    }

    [Fact]
    public async Task PlaceOrderAsync_WithClientBrokerAccountMetadata_StripsRoutingKeysBeforeGatewaySubmit()
    {
        OrderRequest? submittedRequest = null;
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("alpaca");
        var liveReadinessGate = new RecordingLiveOrderReadinessGate(
            LiveOrderReadinessDecision.Approved("audit://live/run-live-001"));
        gateway.SubmitOrderAsync(Arg.Do<OrderRequest>(request => submittedRequest = request), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var request = callInfo.Arg<OrderRequest>();
                return new ExecutionReport
                {
                    OrderId = request.ClientOrderId ?? "ord-1",
                    ClientOrderId = request.ClientOrderId,
                    ReportType = ExecutionReportType.New,
                    Symbol = request.Symbol,
                    Side = request.Side,
                    OrderStatus = OrderStatus.Accepted,
                    OrderQuantity = request.Quantity,
                    Timestamp = DateTimeOffset.UtcNow
                };
            });

        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("alpaca"),
            accountPermissions: LiveRuns,
            strategyRunAuthority: LiveRuns.Source,
            liveOrderReadinessGate: liveReadinessGate);
        await oms.StartAsync();

        var result = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "912797AB1",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1000m,
            FundAccountId = LiveFundAccountId,
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["asset_class"] = "treasury",
                ["broker_account_id"] = "attacker-broker-account",
                ["account_id"] = "attacker-ledger-account",
                ["manualOverrideId"] = "forged-override",
                ["liveReadinessEvidenceReference"] = "forged-evidence-ref",
                ["runId"] = "run-live-001"
            }
        }, LiveRuns);

        result.Success.Should().BeTrue();
        liveReadinessGate.Request.Should().NotBeNull();
        liveReadinessGate.Request!.RunId.Should().Be("run-live-001");
        liveReadinessGate.Request.FundAccountId.Should().Be(LiveFundAccountId);
        submittedRequest.Should().NotBeNull();
        submittedRequest!.Metadata.Should().NotBeNull();
        submittedRequest.Metadata!.Should().NotContainKey("broker_account_id");
        submittedRequest.Metadata.Should().NotContainKey("account_id");
        submittedRequest.Metadata.Should().NotContainKey("manualOverrideId");
        submittedRequest.Metadata.Should().NotContainKey("liveReadinessEvidenceReference");
        submittedRequest.Metadata["asset_class"].Should().Be("treasury");
    }

    [Fact]
    public async Task PlaceOrderAsync_WithTypedPaperGatewayIdNotNamedPaper_DoesNotRequireLiveReadinessGate()
    {
        var gateway = new TypedPaperExecutionGateway("sandbox-paper");
        var liveReadinessGate = new RecordingLiveOrderReadinessGate(
            LiveOrderReadinessDecision.Rejected("should not be evaluated for typed paper gateways"));
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            liveOrderReadinessGate: liveReadinessGate);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            LimitPrice = 100m
        });

        result.Success.Should().BeTrue();
        liveReadinessGate.Request.Should().BeNull();
    }

    [Fact]
    public async Task CancelAllAsync_WhenManyOpenOrders_RespectsConfiguredConcurrencyCap()
    {
        var gateway = new ConcurrencyObservingCancelGateway();
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            options: new OrderManagementSystemOptions
            {
                CancelAllMaxConcurrency = 2
            });
        await oms.StartAsync();

        for (var i = 0; i < 6; i++)
        {
            await oms.PlaceOrderAsync(new OrderRequest
            {
                Symbol = $"SYM{i}",
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 1m,
                LimitPrice = 10m
            });
        }

        var cancelAllTask = oms.CancelAllAsync();
        try
        {
            await gateway.WaitForSecondCancelStartedAsync();

            gateway.MaxObservedConcurrency.Should().BeLessThanOrEqualTo(2);
        }
        finally
        {
            gateway.ReleaseCancels();
            await cancelAllTask;
        }
    }

    private static BrokerageConfiguration CreateEnabledBrokerageConfiguration(string gatewayId) =>
        new()
        {
            Gateway = gatewayId,
            LiveExecutionEnabled = true,
            ReadOnlyVerificationPassed = true,
            PaperLifecycleTestsPassed = true,
            ReplayEvidencePassed = true,
            ProductionRoutingPhaseEnabled = true,
            ValidationGates = new BrokerValidationGateOptions
            {
                RequireValidationArtifactsForOrderPlacement = false
            },
            BrokerFlows = new Dictionary<string, BrokerFlowFlags>(StringComparer.OrdinalIgnoreCase)
            {
                [gatewayId] = new()
                {
                    ReadOnlyDataEnabled = true,
                    PaperOrderFlowEnabled = true,
                    ProductionOrderRoutingEnabled = true
                }
            }
        };

    private sealed class RecordingLiveOrderReadinessGate(LiveOrderReadinessDecision decision)
        : ILiveOrderReadinessGate
    {
        public LiveOrderReadinessRequest? Request { get; private set; }

        public Task<LiveOrderReadinessDecision> EvaluateAsync(
            LiveOrderReadinessRequest request,
            CancellationToken ct = default)
        {
            Request = request;
            return Task.FromResult(decision);
        }
    }

    /// <summary>
    /// Paper gateway that also advertises broker-native notional sizing, standing in for the
    /// Alpaca adapter in tests that need the notional metadata to be routable.
    /// </summary>
    /// <summary>
    /// An amended request is rebuilt from <see cref="OrderState"/>, so a sizing classification that
    /// is not put back is lost. Broker-native notional sizing means the quantity field carries
    /// dollars and the gateway discards it — dropping that makes every rule reading quantity treat a
    /// dollar amount as a share count, and a price-only amendment does not change how the venue
    /// sizes the order.
    /// </summary>
    [Fact]
    public async Task ModifyOrderAsync_NotionalSizedOrder_KeepsItsDollarClassificationInTheProbe()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            new NotionalSizingPaperExecutionGateway("alpaca"),
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        // Alpaca-style: the quantity field carries dollars and the gateway routes those.
        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 2_500m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-NOTIONAL-AMEND",
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["notional"] = "2500"
            }
        });
        placed.Success.Should().BeTrue();
        placed.OrderState!.Status.Should().Be(OrderStatus.Accepted);

        var probes = new List<OrderRequest>();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                probes.Add(call.Arg<OrderRequest>());
                return Task.FromResult(RiskValidationResult.Approved());
            });

        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewLimitPrice = 101m });

        modified.Success.Should().BeTrue();
        probes.Should().NotBeEmpty("the amendment is revalidated");

        var probe = probes[^1];
        BrokerNotionalMetadata.TryRead(probe.Metadata, probe.Quantity).Should().Be(
            2_500m,
            "the rules must still read this order's quantity as dollars, not as 2,500 shares");

        // The probe is only half of it. The accepted state feeds the exposure provider, which falls
        // back to Quantity x price when there is no routed notional — so dropping it here would
        // reserve the working order at a fraction of the dollars the broker holds and let later
        // orders clear portfolio ceilings against understated exposure.
        oms.GetOrder(placed.OrderId)!.RoutedNotional.Should().Be(
            2_500m,
            "a price-only amendment cannot change the dollars the broker routed");
    }

    /// <summary>
    /// A quantity amendment ends the dollar sizing rather than preserving it.
    /// <c>AlpacaBrokerageGateway.ModifyOrderAsync</c> serializes <c>NewQuantity</c> as <c>qty</c> and
    /// sends no notional field, so the replacement the venue holds is unit-sized. Carrying the old
    /// dollars past that point under-reserves — 100 shares of a $100 symbol is $10,000 at the broker
    /// against a $2,500 reserve — and the retained marker would also make the fat-finger quantity
    /// limb read the new share count as dollars and skip its ceiling on the one amendment that
    /// actually changed the size.
    /// </summary>
    [Fact]
    public async Task ModifyOrderAsync_NotionalSizedOrder_DropsDollarSizingWhenQuantityIsAmended()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            new NotionalSizingPaperExecutionGateway("alpaca"),
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 2_500m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-NOTIONAL-QTY-AMEND",
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["notional"] = "2500"
            }
        });
        placed.Success.Should().BeTrue();
        placed.OrderState!.Status.Should().Be(OrderStatus.Accepted);

        var probes = new List<OrderRequest>();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                probes.Add(call.Arg<OrderRequest>());
                return Task.FromResult(RiskValidationResult.Approved());
            });

        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewQuantity = 100m });

        modified.Success.Should().BeTrue();
        probes.Should().NotBeEmpty();

        BrokerNotionalMetadata.TryRead(probes[^1].Metadata, probes[^1].Quantity).Should().BeNull(
            "the amended order is unit-sized, so the unit rails must apply to it");
        oms.GetOrder(placed.OrderId)!.RoutedNotional.Should().BeNull(
            "keeping the old dollars would reserve $2,500 against $10,000 at the broker");
    }

    private sealed class NotionalSizingPaperExecutionGateway(string gatewayId)
        : TypedPaperExecutionGatewayBase(gatewayId), INotionalOrderSizingGateway
    {
        public bool RoutesNotionalMetadata(OrderRequest request) => true;

        public override async Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            var report = await base.SubmitOrderAsync(request, ct);
            return request.Type is OrderType.Limit
                ? report with
                {
                    ReportType = ExecutionReportType.New,
                    OrderStatus = OrderStatus.Accepted,
                    FilledQuantity = 0m,
                    FillPrice = null
                }
                : report;
        }
    }

    internal sealed class TypedPaperExecutionGateway(string gatewayId)
        : TypedPaperExecutionGatewayBase(gatewayId)
    {
        public OrderRequest? LastSubmitted { get; private set; }

        public override Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            LastSubmitted = request;
            return base.SubmitOrderAsync(request, ct);
        }
    }

    internal abstract class TypedPaperExecutionGatewayBase(string gatewayId) : IExecutionGateway, IExecutionGatewayModeProvider
    {
        public string GatewayId => gatewayId;

        public ExecutionMode ExecutionMode => ExecutionMode.Paper;

        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public virtual Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionReport
            {
                OrderId = request.ClientOrderId ?? "paper-1",
                ClientOrderId = request.ClientOrderId,
                ReportType = ExecutionReportType.Fill,
                Symbol = request.Symbol,
                Side = request.Side,
                OrderStatus = OrderStatus.Filled,
                OrderQuantity = request.Quantity,
                FilledQuantity = request.Quantity,
                FillPrice = request.LimitPrice,
                Timestamp = DateTimeOffset.UtcNow
            });

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionReport
            {
                OrderId = orderId,
                ReportType = ExecutionReportType.Cancelled,
                Symbol = string.Empty,
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.Cancelled,
                Timestamp = DateTimeOffset.UtcNow
            });

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionReport
            {
                OrderId = orderId,
                ReportType = ExecutionReportType.Modified,
                Symbol = string.Empty,
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.Accepted,
                Timestamp = DateTimeOffset.UtcNow
            });

        public async IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class ConcurrencyObservingCancelGateway : IExecutionGateway, IExecutionGatewayModeProvider
    {
        private readonly TaskCompletionSource _secondCancelStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseCancels = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _currentConcurrency;
        private int _startedCancels;
        private int _maxObservedConcurrency;

        public string GatewayId => "paper";

        public ExecutionMode ExecutionMode => ExecutionMode.Paper;

        public bool IsConnected => true;

        public int MaxObservedConcurrency => Volatile.Read(ref _maxObservedConcurrency);

        public Task WaitForSecondCancelStartedAsync() =>
            _secondCancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void ReleaseCancels() =>
            _releaseCancels.TrySetResult();

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionReport
            {
                OrderId = request.ClientOrderId ?? Guid.NewGuid().ToString("N"),
                ClientOrderId = request.ClientOrderId,
                ReportType = ExecutionReportType.New,
                Symbol = request.Symbol,
                Side = request.Side,
                OrderStatus = OrderStatus.Accepted,
                OrderQuantity = request.Quantity,
                Timestamp = DateTimeOffset.UtcNow
            });

        public async Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default)
        {
            var current = Interlocked.Increment(ref _currentConcurrency);
            RecordMaxObservedConcurrency(current);
            if (Interlocked.Increment(ref _startedCancels) == 2)
            {
                _secondCancelStarted.TrySetResult();
            }

            try
            {
                await _releaseCancels.Task.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref _currentConcurrency);
            }

            return new ExecutionReport
            {
                OrderId = orderId,
                ReportType = ExecutionReportType.Cancelled,
                Symbol = string.Empty,
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.Cancelled,
                Timestamp = DateTimeOffset.UtcNow
            };
        }

        private void RecordMaxObservedConcurrency(int current)
        {
            while (true)
            {
                var observed = Volatile.Read(ref _maxObservedConcurrency);
                if (current <= observed)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _maxObservedConcurrency, current, observed) == observed)
                {
                    return;
                }
            }
        }

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionReport
            {
                OrderId = orderId,
                ReportType = ExecutionReportType.Modified,
                Symbol = string.Empty,
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.Accepted,
                Timestamp = DateTimeOffset.UtcNow
            });

        public async IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    // ---- Duplicate client order id guard ----

    [Fact]
    public async Task PlaceOrderAsync_DuplicateClientOrderIdForActiveOrder_RejectsWithoutTouchingOriginal()
    {
        // Limit orders stay accepted (active) in the paper gateway.
        var originalResult = await _oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10,
            LimitPrice = 150m,
            ClientOrderId = "CLIENT-1"
        });
        originalResult.Success.Should().BeTrue();
        var originalState = _oms.GetOrder("CLIENT-1");
        originalState.Should().NotBeNull();

        var duplicateResult = await _oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "TSLA",
            Side = OrderSide.Sell,
            Type = OrderType.Market,
            Quantity = 99,
            ClientOrderId = "CLIENT-1"
        });

        duplicateResult.Success.Should().BeFalse();
        duplicateResult.ErrorMessage.Should().Contain("Duplicate client order id");
        _oms.GetOrder("CLIENT-1").Should().Be(originalState,
            "a duplicate submission must not overwrite the tracked state of the active order");
    }

    [Fact]
    public async Task PlaceOrderAsync_ClientOrderIdReuseAfterTerminalOrder_Succeeds()
    {
        // Market orders fill immediately in the paper gateway, so the first order is terminal.
        var firstResult = await _oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 5,
            ClientOrderId = "CLIENT-2"
        });
        firstResult.Success.Should().BeTrue();
        _oms.GetOrder("CLIENT-2")!.Status.Should().Be(OrderStatus.Filled);

        var secondResult = await _oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "GOOG",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 3,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-2"
        });

        secondResult.Success.Should().BeTrue(
            "a terminal order's client order id may be reclaimed, consistent with retention trimming");
        _oms.GetOrder("CLIENT-2")!.Symbol.Should().Be("GOOG");
    }

    [Fact]
    public async Task AmendmentCannotTurnCoveredSaleIntoShortSale()
    {
        var permissions = Substitute.For<IOrderAccountPermissionSource>();
        var snapshot = new OrderAccountPermissions(DateTimeOffset.UtcNow, true, false, false, null, 10m);
        permissions.GetPermissions(LiveFundAccountId, "AAPL", Arg.Any<string?>()).Returns(snapshot);
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance,
            accountPermissions: permissions);
        await oms.StartAsync();
        var placed = await oms.SubmitLiveRunAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 10000m
        }, LiveRuns);
        placed.Success.Should().BeTrue(placed.ErrorMessage);

        var amended = await oms.ModifyOrderAsync(placed.OrderId, new OrderModification { NewQuantity = 11m });

        amended.Success.Should().BeFalse();
        amended.ErrorMessage.Should().Contain("ShortingEnabled is false");
        oms.GetOrder(placed.OrderId)!.Quantity.Should().Be(1m);
    }

    [Theory]
    [InlineData("approved", true)]
    [InlineData("chained", true)]
    [InlineData("blocked", false)]
    [InlineData("changed-account", false)]
    [InlineData("changed-order", false)]
    [InlineData("unclaimed", false)]
    public async Task PermissionExceptionRequiresClaimedExactOrderAndCurrentSession(string scenario, bool routes)
    {
        var gateway = Substitute.For<IExecutionGateway, IBrokerageConnectionState>();
        gateway.GatewayId.Returns("test");
        gateway.IsConnected.Returns(true);
        var session = (IBrokerageConnectionState)gateway;
        session.ScopeIdentity.Returns("live:broker-A");
        session.VerifiedDispatchAccountId.Returns("broker-A");
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var r = call.Arg<OrderRequest>();
            return new ExecutionReport
            {
                OrderId = r.ClientOrderId!,
                ClientOrderId = r.ClientOrderId,
                ReportType = ExecutionReportType.New,
                Symbol = r.Symbol,
                Side = r.Side,
                OrderStatus = OrderStatus.Accepted,
                OrderQuantity = r.Quantity,
                Timestamp = DateTimeOffset.UtcNow
            };
        });
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        await using var queue = new RiskEscalationQueueService(NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(Path.Combine(root, "queue.json")));
        var source = Substitute.For<IOrderAccountPermissionSource>();
        source.GetOverrideScope(LiveFundAccountId, gateway).Returns(_ =>
            new AccountPermissionOverrideScope("test", session.VerifiedDispatchAccountId!, session.ScopeIdentity!, 1, 1, LiveFundAccountId));
        var snapshot = new OrderAccountPermissions(DateTimeOffset.UtcNow.AddMinutes(-5), false, false, true, 2, 0);
        source.GetPermissions(LiveFundAccountId, "AAPL").Returns(_ => snapshot);
        var risk = RiskValidatorSubstitute.Create();
        var evaluations = 0;
        risk.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var order = call.Arg<OrderRequest>();
            if (scenario == "chained" && ++evaluations == 2)
                return RiskValidationResult.Escalated("Risk review", queue.Park(order, "Risk review", "test rule").EscalationId);
            var consumed = queue.TryConsumeApprovals(order);
            return RiskValidationResult.Approved() with
            {
                ConsumedApprovalId = RiskEscalationQueueService.JoinTokens(consumed.Select(e => e.EscalationId))
            };
        });
        using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: risk,
            brokerageConfiguration: CreateEnabledBrokerageConfiguration("test"),
            liveOrderReadinessGate: new RecordingLiveOrderReadinessGate(LiveOrderReadinessDecision.Approved("audit://ready")),
            strategyRunAuthority: LiveRuns.Source, escalationQueue: queue, accountPermissions: source);
        await oms.StartAsync();
        var command = LiveRuns.Command(new OrderRequest
        {
            ClientOrderId = "permission-exception",
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1,
            LimitPrice = 10
        });
        var result = await oms.SubmitAsync(command);

        result.RequiresApproval.Should().BeTrue(result.ErrorMessage);
        var id = result.EscalationId!;
        var parked = queue.Approve(id, "operator", "verified exception")!;
        if (scenario != "unclaimed")
            queue.TryBeginRelease(id).Should().BeTrue();
        var grant = new ExecutionAccountGrant(LiveFundAccountId, "operator", ExecutionAccountGrantSources.HttpPrincipal, DateTimeOffset.UtcNow);
        var release = OrderSubmissionAuthority.ForEscalationRelease(command.Authority, "operator", "release", grant);
        var metadata = new Dictionary<string, string>(parked.Request.Metadata!) { [RiskEscalationQueueService.ApprovalMetadataKey] = id };
        if (scenario == "blocked")
            snapshot = snapshot with { TradingBlocked = true };
        if (scenario == "changed-account")
            session.VerifiedDispatchAccountId.Returns("broker-B");
        var request = parked.Request with { Metadata = metadata, Quantity = scenario == "changed-order" ? 2 : 1 };

        var outcome = await oms.SubmitAsync(new OrderSubmitCommand(request, release));

        if (scenario == "chained")
        {
            outcome.RequiresApproval.Should().BeTrue(outcome.ErrorMessage);
            var next = queue.Approve(outcome.EscalationId!, "second-operator")!;
            queue.TryBeginRelease(next.EscalationId).Should().BeTrue();
            var nextMetadata = new Dictionary<string, string>(next.Request.Metadata!)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = RiskEscalationQueueService.JoinTokens([id, next.EscalationId])
            };
            var nextAuthority = OrderSubmissionAuthority.ForEscalationRelease(release, "second-operator", "next",
                new ExecutionAccountGrant(LiveFundAccountId, "second-operator", ExecutionAccountGrantSources.HttpPrincipal, DateTimeOffset.UtcNow));
            outcome = await oms.SubmitAsync(new OrderSubmitCommand(next.Request with { Metadata = nextMetadata }, nextAuthority));
        }

        outcome.Success.Should().Be(routes, outcome.ErrorMessage);
        queue.TryGet(id)!.Status.Should().Be(routes ? RiskEscalationStatus.Released : RiskEscalationStatus.Approved);
        await gateway.Received(routes ? 1 : 0).SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OptionLevelZeroRefusesBeforeDispatchAndRetainsAuditEvidence()
    {
        var account = Guid.NewGuid();
        var source = Substitute.For<IOrderAccountPermissionSource>();
        var observed = DateTimeOffset.UtcNow;
        source.GetPermissions(account, "AAPL261218C00100000").Returns(
            new OrderAccountPermissions(observed, true, false, true, 0, 0m));
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        await using var audit = new ExecutionAuditTrailService(new ExecutionAuditTrailOptions(root),
            NullLogger<ExecutionAuditTrailService>.Instance);
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit, accountPermissions: source);
        await oms.StartAsync();
        var request = new OrderRequest
        {
            FundAccountId = account,
            Symbol = "AAPL261218C00100000",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 1m
        };

        var result = await oms.SubmitLiveRunAsync(request, new LiveRunOrderAuthority(account));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("OptionsApprovedLevel 0").And.Contain(observed.ToString("O"));
        oms.GetOpenOrders().Should().BeEmpty();
        var rejection = (await audit.GetRecentAsync(10)).Single(e => e.Action == "OrderRejected");
        rejection.Message.Should().Be(result.ErrorMessage);
    }
}

// ---------------------------------------------------------------------------
// Security Master gate tests (separate fixture to keep constructor clean)
// ---------------------------------------------------------------------------

public sealed class OrderManagementSystemGateTests : IDisposable
{
    private readonly ExecutionGateway _gateway;

    public OrderManagementSystemGateTests()
    {
        _gateway = new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance,
            options: new Meridian.Execution.Adapters.PaperTradingGatewayOptions { AllowScaffoldMarketFills = true });
    }

    public void Dispose() { }

    [Fact]
    public async Task PlaceOrderAsync_WhenGateApproves_OrderIsAccepted()
    {
        var gate = new ApproveAllGate();
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance,
            securityMasterGate: gate);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 5
        });

        result.Success.Should().BeTrue("the gate approved the symbol");
        gate.CheckCount.Should().Be(1);
    }

    [Fact]
    public async Task PlaceOrderAsync_CallerFaceValueSizingMarker_IsStrippedBeforeRisk()
    {
        OrderRequest? validatedRequest = null;
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                validatedRequest = callInfo.Arg<OrderRequest>();
                return RiskValidationResult.Approved();
            });
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            Metadata = new Dictionary<string, string>
            {
                [OrderSizingMetadata.FaceValuePercentageOfParKey] = "true"
            }
        });

        result.Success.Should().BeTrue();
        validatedRequest.Should().NotBeNull();
        OrderSizingMetadata.UsesFaceValuePercentageOfPar(validatedRequest!.Metadata).Should().BeFalse(
            "only the active gateway may choose face-value sizing semantics");
        result.OrderState!.UsesFaceValuePercentageOfPar.Should().BeFalse();
    }
    [Fact]
    public async Task PlaceOrderAsync_WhenGateRejects_ReturnsFailureWithoutSubmittingToGateway()
    {
        const string reason = "UNKNWN is not in Security Master\r\nFORGED";
        var gate = new RejectAllGate(reason);
        var logger = new RecordingLogger<OrderManagementSystem>();
        var root = Path.Combine(Path.GetTempPath(), "meridian-rejected-log-" + Guid.NewGuid().ToString("N"));
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(root), NullLogger<ExecutionAuditTrailService>.Instance);
        using var oms = new OrderManagementSystem(_gateway, logger,
            securityMasterGate: gate, auditTrail: auditTrail);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "UNKNWN",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10
        });

        result.Success.Should().BeFalse("the gate rejected the symbol");
        result.ErrorMessage.Should().Be(reason);
        oms.GetOpenOrders().Should().BeEmpty("rejected orders must not be tracked");
        var audit = (await auditTrail.GetRecentAsync(10)).Single(entry => entry.Action == "OrderRejected");
        audit.Message.Should().Be(reason);
        logger.Entries.Should().Contain(entry => entry.Message.Contains(Sha256Digest.ComputeUtf8(reason), StringComparison.Ordinal));
        logger.Entries.Should().OnlyContain(entry => !entry.Message.Contains("FORGED", StringComparison.Ordinal)
            && !entry.Message.Contains('\r') && !entry.Message.Contains('\n'));
    }

    [Fact]
    public async Task PlaceOrderAsync_WithNoGateWired_AcceptsAnySymbol()
    {
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "ANYTHING",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1
        });

        // Gateway fills market orders immediately, so no rejection from missing gate
        result.Success.Should().BeTrue("no gate means any symbol is accepted");
    }

    [Fact]
    public async Task PlaceOrderAsync_GateRejectedReuseOfTerminalOrderId_PreservesTerminalState()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var firstResult = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 5,
            ClientOrderId = "CLIENT-3"
        });
        firstResult.Success.Should().BeTrue();
        var filledState = oms.GetOrder("CLIENT-3");
        filledState!.Status.Should().Be(OrderStatus.Filled);

        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("limit breach"));

        var rejectedResult = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "TSLA",
            Side = OrderSide.Sell,
            Type = OrderType.Market,
            Quantity = 99,
            ClientOrderId = "CLIENT-3"
        });

        rejectedResult.Success.Should().BeFalse();
        oms.GetOrder("CLIENT-3").Should().Be(filledState,
            "a gate-rejected submission reusing a terminal order's id must not overwrite the filled order's state");
    }

    [Fact]
    public async Task PlaceOrderAsync_GateRejectionWithFreshId_StillRecordsRejectedState()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("limit breach"));
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1,
            ClientOrderId = "CLIENT-4"
        });

        result.Success.Should().BeFalse();
        oms.GetOrder("CLIENT-4")!.Status.Should().Be(OrderStatus.Rejected,
            "a gate rejection under a previously unused id must still be visible in the order table");
    }

    [Fact]
    public async Task PlaceOrderAsync_RiskEscalation_ReturnsTypedParkedOutcome()
    {
        await using var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => RiskValidationResult.Escalated("above band",
                queue.Park(call.Arg<OrderRequest>(), "above band").EscalationId));
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1,
            ClientOrderId = "CLIENT-PARKED"
        });

        result.Success.Should().BeFalse("a parked order does not route");
        result.RequiresApproval.Should().BeTrue("an escalation awaits governed approval instead of hard-rejecting");
        result.EscalationId.Should().Be(queue.GetPending().Single().EscalationId);
        result.OrderState!.Status.Should().Be(OrderStatus.AwaitingApproval);
        oms.GetOrder("CLIENT-PARKED").Should().Be(result.OrderState);
        // Neither input to the live portfolio fingerprint may change just because a cover parked.
        oms.GetAllRetainedOrderStates().Should().BeEmpty();
        oms.GetExposureReservingOrders().Should().BeEmpty();
        oms.GetOpenOrders().Should().BeEmpty();
        oms.GetCompletedOrders().Should().BeEmpty();
    }

    [Fact]
    public async Task PlaceOrderAsync_RiskRejectionWithWarnings_CarriesWarningsOnResult()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("limit breach") with
            {
                Warnings = ["concentration-watch: approaching cap"]
            });
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1,
            ClientOrderId = "CLIENT-WARNED"
        });

        result.Success.Should().BeFalse();
        result.RequiresApproval.Should().BeFalse();
        result.RiskWarnings.Should().ContainSingle(warning => warning.Contains("approaching cap"),
            "non-blocking flags accumulated before the rejection must survive on the result");
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenGatewayFaultsAfterDispatch_RetiresTheConsumedGovernedApproval()
    {
        // A validator that approves while reporting it consumed a one-shot approval.
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var order = new OrderRequest { Symbol = "AAPL", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1 };
        var parked = queue.Park(order, "above band");
        queue.Approve(parked.EscalationId, actor: "risk-desk");
        var releaseRequest = order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = parked.EscalationId
            }
        };
        queue.TryConsumeApproval(releaseRequest).Should().NotBeNull();

        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved() with { ConsumedApprovalId = parked.EscalationId });

        // "paper" keeps the brokerage placement gate in simulated mode so the order
        // reaches the gateway, where submission then faults.
        var faultingGateway = Substitute.For<IExecutionGateway>();
        faultingGateway.GatewayId.Returns("paper");
        faultingGateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<ExecutionReport>>(_ => throw new InvalidOperationException("gateway unreachable"));

        using var oms = new OrderManagementSystem(
            faultingGateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(order with { ClientOrderId = "CLIENT-FAULT" });

        result.Success.Should().BeFalse();
        queue.TryGet(parked.EscalationId)!.Status.Should().Be(
            RiskEscalationStatus.Released,
            "a fault after dispatch is ambiguous, so the one-shot approval cannot authorize a retry");
        queue.TryConsumeApproval(releaseRequest).Should().BeNull(
            "an ambiguous submission may still execute and the consumed approval must not be replayed");
    }

    [Fact]
    public async Task ModifyOrderAsync_RiskIncreasingAmendment_IsRevalidated()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-AMEND"
        });
        placed.Success.Should().BeTrue();

        // The rails now refuse the larger order: amending up must not bypass them.
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("Order notional limit exceeded"));

        var modified = await oms.ModifyOrderAsync(placed.OrderId, new OrderModification { NewQuantity = 10_000m });

        modified.Success.Should().BeFalse("a risk-increasing amendment is a new risk decision");
        modified.ErrorMessage.Should().Contain("Order notional limit");
        oms.GetOrder(placed.OrderId)!.Quantity.Should().Be(10m, "the refused amendment leaves the original order intact");
    }

    [Theory]
    [InlineData(OrderType.Limit, OrderSide.Sell)]
    [InlineData(OrderType.StopMarket, OrderSide.Buy)]
    public async Task ModifyOrderAsync_DangerousPriceDecrease_IsRevalidated(
        OrderType orderType,
        OrderSide side)
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = side,
            Type = orderType,
            Quantity = 10m,
            LimitPrice = orderType is OrderType.Limit ? 100m : null,
            StopPrice = orderType is OrderType.StopMarket ? 110m : null,
            ClientOrderId = $"CLIENT-PRICE-AMEND-{orderType}"
        });
        placed.Success.Should().BeTrue();

        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("Fat-finger price control rejected the amendment"));

        var modification = orderType is OrderType.Limit
            ? new OrderModification { NewLimitPrice = 1m }
            : new OrderModification { NewStopPrice = 1m };
        var modified = await oms.ModifyOrderAsync(placed.OrderId, modification);

        modified.Success.Should().BeFalse("every supplied routed price needs a fresh risk decision");
        modified.ErrorMessage.Should().Contain("Fat-finger price control");
        oms.GetOrder(placed.OrderId)!.LimitPrice.Should().Be(placed.OrderState!.LimitPrice);
        oms.GetOrder(placed.OrderId)!.StopPrice.Should().Be(placed.OrderState.StopPrice);
    }

    /// <summary>
    /// The caller's metadata dictionary is read at several points in placement — sizing capability,
    /// risk validation, retained state, gateway submission — with awaits between them. An in-process
    /// caller holding a mutable dictionary could otherwise change it mid-flight and have risk
    /// measure a different order from the one routed, so placement snapshots it once.
    /// </summary>
    [Fact]
    public async Task PlaceOrderAsync_WhenCallerMutatesMetadataMidFlight_ValidatesAndRoutesOneOrder()
    {
        var callerMetadata = new Dictionary<string, string>
        {
            ["runId"] = "RUN-1",
            ["asset_class"] = "us_treasury"
        };

        IReadOnlyDictionary<string, string>? seenByRisk = null;
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seenByRisk = call.Arg<OrderRequest>().Metadata;
                // The caller flips the class while validation is in flight.
                callerMetadata["asset_class"] = "us_equity";
                return Task.FromResult(RiskValidationResult.Approved());
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-METADATA-RACE",
            Metadata = callerMetadata
        });

        placed.Success.Should().BeTrue();
        seenByRisk.Should().NotBeNull();
        seenByRisk!["asset_class"].Should().Be(
            "us_treasury",
            "risk must measure the order as submitted, not as the caller later rewrote it");

        // The snapshot is a copy, so the caller's later write is visible on their own dictionary
        // and nowhere else — that separation is the whole property.
        callerMetadata["asset_class"].Should().Be("us_equity");
        seenByRisk.Should().NotBeSameAs(callerMetadata);
    }

    /// <summary>
    /// Metadata is not the only caller-owned collection on a request. <c>Legs</c> is a list the
    /// caller may still hold, and the fat-finger quantity limb multiplies by the largest leg ratio,
    /// so a ratio raised while validation is awaiting would route more contracts than the ceiling
    /// approved. Snapshotting one collection and not the other only moves the race.
    /// </summary>
    [Fact]
    public async Task PlaceOrderAsync_WhenCallerMutatesLegsMidFlight_ValidatesAndRoutesOneOrder()
    {
        var callerLegs = new List<OrderLeg>
        {
            new() { Symbol = "AAPL_C1", Side = OrderSide.Buy, RatioQuantity = 1m }
        };

        IReadOnlyList<OrderLeg>? seenByRisk = null;
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seenByRisk = call.Arg<OrderRequest>().Legs;
                // The caller inflates the ratio while validation is in flight.
                callerLegs[0] = new OrderLeg { Symbol = "AAPL_C1", Side = OrderSide.Buy, RatioQuantity = 1_000m };
                return Task.FromResult(RiskValidationResult.Approved());
            });

        // Exercise the OMS collection snapshot with a gateway that accepts legs.
        // The single-symbol paper matcher refuses all packages before risk.
        var gateway = new OrderManagementSystemTests.TypedPaperExecutionGateway("package-test");
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-LEGS-RACE",
            Legs = callerLegs
        });

        placed.Success.Should().BeTrue();
        seenByRisk.Should().NotBeNull();
        seenByRisk![0].RatioQuantity.Should().Be(
            1m,
            "risk must measure the legs as submitted, not as the caller later rewrote them");
        seenByRisk.Should().NotBeSameAs(callerLegs);
        gateway.LastSubmitted!.Legs!.Single().RatioQuantity.Should().Be(1m);
    }

    /// <summary>
    /// An amendment that does not raise exposure must not be projected on top of the reservation it
    /// replaces. The snapshot still holds the working order at its original size, so handing the
    /// rules the full amended order reads an unchanged $1,000 sell as $2,000 and a $1,000 buy cut
    /// to $900 as $1,900 — a gross ceiling between the two then refuses the amendment and, at
    /// Critical severity, trips the breaker over an amendment that lowered exposure or changed
    /// none of it. Harmless while only increases were revalidated; not once every supplied price
    /// is, which is when unchanged and reducing amendments started coming down this path.
    /// <para>
    /// Every side is covered because the first fix was scoped to buy limits and left sells and
    /// stops double-counted — including the explicitly-unchanged price the gate deliberately
    /// revalidates, which is the case guaranteed to occur.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData(OrderSide.Buy, OrderType.Limit, 90.0, "reducing a buy limit adds nothing")]
    [InlineData(OrderSide.Buy, OrderType.Limit, 100.0, "an unchanged buy limit adds nothing")]
    [InlineData(OrderSide.Sell, OrderType.Limit, 90.0, "reducing a sell limit adds nothing")]
    [InlineData(OrderSide.Sell, OrderType.Limit, 100.0, "an unchanged sell limit adds nothing")]
    // An uncapped order repriced *upward* at the same quantity is still the same shares against the
    // same mark, so it adds no exposure either — the entered price is not what a sell receives.
    [InlineData(OrderSide.Sell, OrderType.Limit, 110.0, "repricing a sell upward adds no exposure")]
    public async Task ModifyOrderAsync_NonIncreasingAmendment_DoesNotDoubleCountTheWorkingOrder(
        OrderSide side,
        OrderType orderType,
        double amendedPrice,
        string because)
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = side,
            Type = orderType,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = $"CLIENT-NONINCREASING-{side}-{amendedPrice}"
        });
        placed.Success.Should().BeTrue();

        var probes = new List<OrderRequest>();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                probes.Add(call.Arg<OrderRequest>());
                return Task.FromResult(RiskValidationResult.Approved());
            });

        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewLimitPrice = (decimal)amendedPrice });

        modified.Success.Should().BeTrue();
        probes.Should().NotBeEmpty("the amendment is revalidated");

        var probe = probes[^1];
        probe.Metadata.Should().ContainKey(
            RiskEscalationQueueService.IncrementalNotionalMetadataKey,
            "a non-increasing amendment states its increment rather than falling through to the full order");
        probe.Metadata![RiskEscalationQueueService.IncrementalNotionalMetadataKey]
            .Should().Be("0", because);
    }

    /// <summary>
    /// A composite rejection headlines its highest-severity rule and keeps the rest in
    /// <c>Violations</c>. Recording only the modification fields therefore loses a fat-finger breach
    /// sitting behind a gross-exposure headline entirely — and the rule then reports Healthy while
    /// actively rejecting amendments, because rule status is projected from the audit trail. The
    /// placement path already carries these; the amendment path makes the same claim about the same
    /// rules and needs the same evidence.
    /// </summary>
    [Fact]
    public async Task ModifyOrderAsync_RiskRefusal_RecordsTheViolationsBehindTheHeadline()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        var tempRoot = Path.Combine(Path.GetTempPath(), "meridian-amend-violations-" + Guid.NewGuid().ToString("N"));
        await using var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            auditTrail: auditTrail);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-AMEND-VIOLATIONS"
        });
        placed.Success.Should().BeTrue();

        // Headline from the higher-severity rule; the fat-finger breach survives only in Violations.
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("Gross exposure ceiling breached.") with
            {
                Violations =
                [
                    new RiskViolation(
                        "GrossExposure",
                        RiskRuleSeverity.Critical,
                        "GROSS_EXPOSURE_EXCEEDED",
                        "Gross exposure ceiling breached."),
                    new RiskViolation(
                        "FatFinger",
                        RiskRuleSeverity.Error,
                        "FAT_FINGER_PRICE_DEVIATION_EXCEEDED",
                        "Fat-finger price band breached.")
                ]
            });

        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewQuantity = 10_000m });

        modified.Success.Should().BeFalse();

        var entries = await auditTrail.GetRecentAsync(50);
        var rejection = entries.LastOrDefault(entry => entry.Action == "OrderModifyRejected");
        rejection.Should().NotBeNull("the refusal is audited");
        rejection!.Metadata.Should().NotBeNull();
        rejection.Metadata!.Values.Should().Contain(
            value => value.Contains("FatFinger"),
            "a breach behind the headline has to reach the trail or rule status cannot see it");
    }

    /// <summary>
    /// On an uncapped order the measured value understates, so measured value and real exposure can
    /// move in opposite directions: a sell amended from 10 shares at $100 to 100 at $1 measures
    /// 1,000 down to 100 while exposure at a $100 mark grows tenfold. Treating "measured value did
    /// not rise" as "adds no exposure" would stamp a zero increment and let the portfolio rules
    /// approve a tenfold increase against the original reservation — under-reserving, which admits
    /// a breach rather than refusing one. The mark is common to both sides, so quantity is what
    /// proves the uncapped case.
    /// </summary>
    [Fact]
    public async Task ModifyOrderAsync_UncappedQuantityIncreaseWithLowerPrice_IsNotTreatedAsZeroExposure()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-UNCAPPED-QTY-UP"
        });
        placed.Success.Should().BeTrue();

        var probes = new List<OrderRequest>();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                probes.Add(call.Arg<OrderRequest>());
                return Task.FromResult(RiskValidationResult.Approved());
            });

        // Measured value falls 1,000 -> 100; real exposure rises tenfold.
        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewQuantity = 100m, NewLimitPrice = 1m });

        modified.Success.Should().BeTrue();
        probes.Should().NotBeEmpty();

        var probe = probes[^1];
        probe.Metadata.Should().NotContainKey(
            RiskEscalationQueueService.IncrementalNotionalMetadataKey,
            "a quantity increase on an uncapped order must be valued at the mark, not zeroed");
        probe.Quantity.Should().Be(100m);
    }

    /// <summary>
    /// The zero case must not swallow a genuine increase on a market-executed order. A sell's own
    /// limit is not what it pays, so the increment cannot be computed from the order's fields — the
    /// whole amended order goes to the rules to be priced at the mark, over-reserving in the one
    /// direction where over-reserving can only refuse and never admit.
    /// </summary>
    [Fact]
    public async Task ModifyOrderAsync_SellQuantityIncrease_StillCarriesTheFullAmendedOrder()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-SELL-INCREASE"
        });
        placed.Success.Should().BeTrue();

        var probes = new List<OrderRequest>();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                probes.Add(call.Arg<OrderRequest>());
                return Task.FromResult(RiskValidationResult.Approved());
            });

        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewQuantity = 100m, NewLimitPrice = 100m });

        modified.Success.Should().BeTrue();
        probes.Should().NotBeEmpty();

        var probe = probes[^1];
        probe.Metadata.Should().NotContainKey(
            RiskEscalationQueueService.IncrementalNotionalMetadataKey,
            "a sell's own limit understates what it pays, so the rules price the whole order at the mark");
        probe.Quantity.Should().Be(100m);
    }

    [Fact]
    public async Task ModifyOrderAsync_ExplicitUnchangedPrice_IsRevalidated()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-UNCHANGED-PRICE-AMEND"
        });
        placed.Success.Should().BeTrue();

        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewLimitPrice = 100m });

        modified.Success.Should().BeTrue();
        await riskValidator.Received(2).ValidateOrderAsync(
            Arg.Any<OrderRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ModifyOrderAsync_FaceValueSizing_PreservesGatewayResolvedSemantics()
    {
        var gateway = Substitute.For<IExecutionGateway, IFaceValueOrderSizingGateway>();
        gateway.GatewayId.Returns("paper");
        ((IFaceValueOrderSizingGateway)gateway)
            .UsesFaceValuePercentageOfPar(Arg.Any<OrderRequest>())
            .Returns(callInfo =>
            {
                var metadata = callInfo.Arg<OrderRequest>().Metadata;
                return metadata is not null
                    && metadata.TryGetValue("asset_class", out var assetClass)
                    && assetClass == "treasury";
            });

        OrderRequest? submittedRequest = null;
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                submittedRequest = callInfo.Arg<OrderRequest>();
                return new ExecutionReport
                {
                    OrderId = submittedRequest.ClientOrderId ?? "FACE-VALUE-1",
                    ClientOrderId = submittedRequest.ClientOrderId,
                    ReportType = ExecutionReportType.New,
                    Symbol = submittedRequest.Symbol,
                    Side = submittedRequest.Side,
                    OrderStatus = OrderStatus.Accepted,
                    OrderQuantity = submittedRequest.Quantity,
                    Timestamp = DateTimeOffset.UtcNow
                };
            });
        gateway.ModifyOrderAsync(
                Arg.Any<string>(),
                Arg.Any<OrderModification>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => new ExecutionReport
            {
                OrderId = callInfo.ArgAt<string>(0),
                ReportType = ExecutionReportType.Modified,
                Symbol = "912797AB1",
                Side = OrderSide.Buy,
                OrderStatus = OrderStatus.Accepted,
                Timestamp = DateTimeOffset.UtcNow
            });

        var validatedRequests = new List<OrderRequest>();
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(
                Arg.Do<OrderRequest>(validatedRequests.Add),
                Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "912797AB1",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 100_000m,
            LimitPrice = 101.25m,
            ClientOrderId = "FACE-VALUE-1",
            Metadata = new Dictionary<string, string> { ["asset_class"] = "treasury" }
        });
        var modified = await oms.ModifyOrderAsync(
            placed.OrderId,
            new OrderModification { NewLimitPrice = 101m });

        placed.Success.Should().BeTrue();
        modified.Success.Should().BeTrue();
        submittedRequest.Should().NotBeNull();
        submittedRequest!.Metadata.Should().NotContainKey(
            OrderSizingMetadata.FaceValuePercentageOfParKey,
            "the server-only risk marker must not be sent to the broker");
        validatedRequests.Should().HaveCount(2);
        validatedRequests.Should().OnlyContain(request =>
            OrderSizingMetadata.UsesFaceValuePercentageOfPar(request.Metadata));
        var tracked = oms.GetOrder(placed.OrderId)!;
        tracked.UsesFaceValuePercentageOfPar.Should().BeTrue();
        tracked.LimitPrice.Should().Be(101m);
    }

    [Fact]
    public async Task ModifyOrderAsync_ApprovedAmendment_CarriesRiskWarningsToTheCaller()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-AMEND-WARN"
        });
        placed.Success.Should().BeTrue();

        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.ApprovedWithWarnings("GrossExposure at 82% of limit"));

        var modified = await oms.ModifyOrderAsync(placed.OrderId, new OrderModification { NewQuantity = 100m });

        modified.Success.Should().BeTrue();
        modified.RiskWarnings.Should().ContainSingle(w => w.StartsWith("GrossExposure", StringComparison.Ordinal))
            .Which.Should().Contain("82%", "warnings describe the exposure the caller now holds, not only refusals");
    }

    [Fact]
    public async Task ModifyOrderAsync_WhenTheOrderChangesUnderTheGate_RefusesInsteadOfRoutingUnreserved()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-AMEND-RACE"
        });
        placed.Success.Should().BeTrue();

        // Mutate the tracked order from inside the amendment's own validation, exactly as a
        // concurrent lifecycle event would: the state the reservation is written against is
        // stale by the time it is installed, so the amended size can never be published.
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await oms.CancelOrderAsync(placed.OrderId);
                return RiskValidationResult.Approved();
            });

        var modified = await oms.ModifyOrderAsync(placed.OrderId, new OrderModification { NewQuantity = 500m });

        modified.Success.Should().BeFalse("the larger size was never published to concurrent placements");
        modified.ErrorMessage.Should().Contain("being reserved")
            .And.Contain("changed", "the caller is told the amendment lost a race, not that risk refused it");
        oms.GetOrder(placed.OrderId)!.Quantity.Should().Be(10m, "the unreserved amendment never took effect");
    }

    [Fact]
    public async Task ModifyOrderAsync_RiskReducingAmendment_SkipsRevalidation()
    {
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 100m,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-REDUCE"
        });
        placed.Success.Should().BeTrue();

        // Even with the rails now refusing everything, shrinking the order still works:
        // reducing exposure is never gated.
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("would reject anything"));

        var modified = await oms.ModifyOrderAsync(placed.OrderId, new OrderModification { NewQuantity = 10m });

        modified.Success.Should().BeTrue("a risk-reducing amendment does not need re-approval");
    }

    [Fact]
    public async Task PlaceOrderAsync_WhenGatewayFaultsAfterDispatch_RetiresEveryConsumedApproval()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var order = new OrderRequest { Symbol = "AAPL", Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1 };
        var first = queue.Park(order, "rule A", ruleName: "OrderNotional");
        var second = queue.Park(order, "rule B", ruleName: "DeskReview");
        queue.Approve(first.EscalationId, actor: "risk-desk");
        queue.Approve(second.EscalationId, actor: "risk-desk");
        var tokens = RiskEscalationQueueService.JoinTokens([first.EscalationId, second.EscalationId]);
        queue.TryConsumeApprovals(order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = tokens
            }
        }).Should().HaveCount(2);

        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved() with { ConsumedApprovalId = tokens });

        var faultingGateway = Substitute.For<IExecutionGateway>();
        faultingGateway.GatewayId.Returns("paper");
        faultingGateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<ExecutionReport>>(_ => throw new InvalidOperationException("gateway unreachable"));

        using var oms = new OrderManagementSystem(
            faultingGateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        await oms.PlaceOrderAsync(order with { ClientOrderId = "CLIENT-MULTI-FAULT" });

        // Every decision in the joined token set stays retired after ambiguous dispatch.
        queue.TryGet(first.EscalationId)!.Status.Should().Be(RiskEscalationStatus.Released);
        queue.TryGet(second.EscalationId)!.Status.Should().Be(RiskEscalationStatus.Released);
        queue.TryConsumeApprovals(order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = tokens
            }
        }).Should().BeEmpty(
            "an ambiguous submission may still execute and none of its one-shot approvals may be replayed");
    }

    [Fact]
    public async Task PlaceOrderAsync_WithoutClientOrderId_ParksTheRequestUnderTheGeneratedId()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                // Park exactly what the OMS handed the validator, as the composite does.
                var seen = call.Arg<OrderRequest>();
                var parked = queue.Park(seen, "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1
            // No ClientOrderId: the OMS generates one.
        });

        result.RequiresApproval.Should().BeTrue();
        queue.TryGet(result.EscalationId!)!.Request.ClientOrderId.Should().Be(
            result.OrderId,
            "releasing the retained request must route under the id the submitter already knows");
    }

    [Fact]
    public async Task FractionalFundFill_DoesNotInventAnOpposingResidualContribution()
    {
        var portfolio = new PaperTradingPortfolio(1_000_000m);
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var fundAccountId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        (await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 0.5m,
            LimitPrice = 100m,
            FundAccountId = fundAccountId
        })).Success.Should().BeTrue();

        var registry = new PortfolioRegistry();
        registry.Register("run-1", portfolio);
        var aggregate = new Meridian.Strategies.Services.AggregatePortfolioService(registry);

        var aapl = aggregate.GetAggregatedPositions(null).Single(static p => p.Symbol == "AAPL");

        // IPosition.Quantity is whole shares, so deriving the unattributed remainder from
        // it turned a 0.5-share fund holding into +0.5 owned and -0.5 unowned: zero net
        // exposure and double gross, straight into the portfolio rails.
        aapl.Contributions.Should().ContainSingle("a wholly attributed fractional fill leaves no remainder");
        aapl.Contributions[0].Quantity.Should().Be(0.5m);
        aapl.TotalQuantity.Should().Be(0.5m);
        aapl.ShortQuantity.Should().Be(0m, "no phantom opposing side is invented");
    }

    [Fact]
    public async Task ParkedOrder_RetainsItsFundScopeForAuthorizationChecks()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var parked = queue.Park(call.Arg<OrderRequest>(), "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var fundAccountId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1,
            ClientOrderId = "parked-scoped-1",
            FundAccountId = fundAccountId
        });

        placed.RequiresApproval.Should().BeTrue();

        // Cancelling a parked order withdraws its governed approval, and the cancel endpoint
        // authorizes that against the tracked state's fund scope. If the parked state drops
        // the field, that check has nothing to compare and silently permits a cross-fund
        // withdrawal — so the scope must survive the park, not just the submission.
        oms.GetOrder("parked-scoped-1")!.FundAccountId.Should().Be(
            fundAccountId,
            "the parked state is what the cancel authorization reads");
    }

    [Fact]
    public async Task ParkedOrder_SurvivesTerminalOrderRetentionTrimming()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var seen = call.Arg<OrderRequest>();
                if (seen.Symbol != "PARKED")
                {
                    return RiskValidationResult.Approved();
                }

                var parked = queue.Park(seen, "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        // A tiny retention budget so ordinary traffic immediately pressures the table.
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue,
            options: new OrderManagementSystemOptions { MaxRetainedOrders = 2 });
        await oms.StartAsync();

        var parkedResult = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "PARKED",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1,
            ClientOrderId = "parked-order-1"
        });

        parkedResult.RequiresApproval.Should().BeTrue();

        // Fill enough ordinary orders to pressure the OMS retention budget. The durable
        // escalation remains the source for the order's parked state and scope.
        for (var i = 0; i < 6; i++)
        {
            (await oms.PlaceOrderAsync(new OrderRequest
            {
                Symbol = "MSFT",
                Side = OrderSide.Buy,
                Type = OrderType.Market,
                Quantity = 1,
                LimitPrice = 10m,
                ClientOrderId = $"ordinary-{i}"
            })).Success.Should().BeTrue();
        }

        // The escalation is still live, so the submitter must still be able to withdraw it.
        oms.GetOrder("parked-order-1").Should().NotBeNull(
            "a parked order is not finished history while its approval can still route");

        var cancelled = await oms.CancelOrderAsync("parked-order-1");

        cancelled.Success.Should().BeTrue("the parked order must stay cancellable");
        queue.TryGet(parkedResult.EscalationId!)!.Status.Should().Be(RiskEscalationStatus.Denied);
    }

    [Fact]
    public async Task WasRiskApprovalDeclined_TracksTheParkedOrderUntilTheEscalationResolves()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var parked = queue.Park(call.Arg<OrderRequest>(), "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var parkedResult = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1,
            ClientOrderId = "CLIENT-DECLINE"
        });

        parkedResult.RequiresApproval.Should().BeTrue();
        oms.WasRiskApprovalDeclined(parkedResult.OrderId).Should().BeFalse(
            "an approval still pending may yet release the order, so its tracking must survive");

        queue.Deny(parkedResult.EscalationId!, actor: "risk-officer", reason: "Breaches the fund mandate.");

        oms.WasRiskApprovalDeclined(parkedResult.OrderId).Should().BeTrue(
            "a declined escalation never routes, so no execution report will ever retire the order");
        oms.WasRiskApprovalDeclined("CLIENT-NEVER-PARKED").Should().BeFalse(
            "an order that was never parked has nothing to retire");
    }

    [Fact]
    public async Task WasRiskApprovalDeclined_AfterTheApprovedOrderRoutes_IsFalse()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-RELEASE"
        };

        var riskValidator = RiskValidatorSubstitute.Create();
        var parkOnFirstCall = true;
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (!parkOnFirstCall)
                {
                    return RiskValidationResult.Approved();
                }

                parkOnFirstCall = false;
                var parked = queue.Park(call.Arg<OrderRequest>(), "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var parkedResult = await oms.PlaceOrderAsync(order);
        parkedResult.RequiresApproval.Should().BeTrue();
        queue.Approve(parkedResult.EscalationId!, actor: "risk-desk", reason: "cleared");

        // The release re-places under the same client order id, so the report stream owns
        // the order from here — the run's mapping must stay alive to receive the fill.
        var released = await oms.PlaceOrderAsync(order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = parkedResult.EscalationId!
            }
        });

        released.Success.Should().BeTrue();
        oms.WasRiskApprovalDeclined(order.ClientOrderId!).Should().BeFalse(
            "the order routed, so nothing about it was declined");
    }

    [Fact]
    public async Task Construction_ReReservesClientOrderIdsHeldByEscalationsThatOutlivedTheHost()
    {
        var options = new RiskEscalationQueueOptions(
            Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json"));
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: options);
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-SURVIVES-RESTART"
        };

        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var parked = queue.Park(call.Arg<OrderRequest>(), "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using (var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue))
        {
            await oms.StartAsync();
            (await oms.PlaceOrderAsync(order)).RequiresApproval.Should().BeTrue();
        }

        // A restarted host: the queue reloads from its snapshot, but the OMS order table
        // and its id reservations start empty. Without rehydration a retry under the
        // parked id would route now and the escalation could route again later, putting
        // two executions under one order id.
        var restartedQueue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: options);
        var approveEverything = RiskValidatorSubstitute.Create();
        approveEverything.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Approved());

        using var restarted = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: approveEverything,
            escalationQueue: restartedQueue);
        await restarted.StartAsync();

        var retry = await restarted.PlaceOrderAsync(order);

        retry.Success.Should().BeFalse("the client order id is still reserved by the live escalation");

        // The escalation's own release still reclaims it.
        var escalationId = restartedQueue.GetPending().Single().EscalationId;
        restartedQueue.Approve(escalationId, actor: "risk-desk", reason: "cleared");
        var released = await restarted.PlaceOrderAsync(order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = escalationId
            }
        });

        released.Success.Should().BeTrue();
    }

    [Fact]
    public async Task PlaceOrderAsync_ResubmittingAParkedOrderWithItsOwnEscalationId_IsRefusedUntilApproved()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-PENDING-REPLAY"
        };

        var riskValidator = RiskValidatorSubstitute.Create();
        var parkNext = true;
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (!parkNext)
                {
                    // The threshold moved: the rule no longer escalates this order at all.
                    return RiskValidationResult.Approved();
                }

                parkNext = false;
                var parked = queue.Park(call.Arg<OrderRequest>(), "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var parkedResult = await oms.PlaceOrderAsync(order);
        parkedResult.RequiresApproval.Should().BeTrue();

        // The escalation id came back in the submitter's own parked response. It is not an
        // approval, so replaying it must not route the order while the desk has not decided.
        var replay = await oms.PlaceOrderAsync(order with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = parkedResult.EscalationId!
            }
        });

        replay.Success.Should().BeFalse("a pending escalation is not a governed approval");
        queue.TryGet(parkedResult.EscalationId!)!.Status.Should().Be(RiskEscalationStatus.PendingApproval);
    }

    [Fact]
    public async Task CancelOrderAsync_WhenTheEscalationCannotBeWithdrawn_DoesNotReportSuccess()
    {
        var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(
                Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json")));
        var riskValidator = RiskValidatorSubstitute.Create();
        riskValidator
            .ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var parked = queue.Park(call.Arg<OrderRequest>(), "above band", ruleName: "OrderNotional");
                return RiskValidationResult.Escalated("parked", parked.EscalationId);
            });

        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            riskValidator: riskValidator,
            escalationQueue: queue);
        await oms.StartAsync();

        var parked = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1,
            LimitPrice = 100m,
            ClientOrderId = "CLIENT-CANCEL-APPROVED"
        });
        parked.RequiresApproval.Should().BeTrue();

        queue.Approve(parked.EscalationId!, actor: "risk-desk", reason: "cleared");
        queue.TryBeginRelease(parked.EscalationId!).Should().BeTrue();

        var refused = await oms.CancelOrderAsync(parked.OrderId);
        refused.Success.Should().BeFalse();
        refused.OrderState!.Status.Should().Be(OrderStatus.AwaitingApproval);
        queue.TryGet(parked.EscalationId!)!.Status.Should().Be(RiskEscalationStatus.Approved);

        queue.EndRelease(parked.EscalationId!);

        var cancelled = await oms.CancelOrderAsync(parked.OrderId);

        cancelled.Success.Should().BeTrue();
        queue.TryGet(parked.EscalationId!)!.Status.Should().Be(
            RiskEscalationStatus.Denied,
            "an approved-but-unreleased escalation must be withdrawn when its order is cancelled");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartedParkedOrder_CanBeWithdrawnByClientIdOrCancelAll(bool sweep)
    {
        var options = new RiskEscalationQueueOptions(
            Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json"));
        var scope = Guid.NewGuid();
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 2m,
            LimitPrice = 100m,
            ClientOrderId = "PARKED-ON-DISK",
            FundAccountId = scope
        };
        RiskEscalationEntry entry;
        await using (var originalQueue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance, options: options))
        {
            entry = originalQueue.Park(request, "above band", runId: "reviewed-run");
            originalQueue.Approve(entry.EscalationId, "risk-desk").Should().NotBeNull();
        }

        await using var restartedQueue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance, options: options);
        using var restarted = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance,
            escalationQueue: restartedQueue);
        await restarted.StartAsync();

        var parked = restarted.GetOrder("parked-on-disk");
        parked!.Status.Should().Be(OrderStatus.AwaitingApproval);
        parked.FundAccountId.Should().Be(scope);
        parked.RunId.Should().Be("reviewed-run");
        parked.CreatedAt.Should().Be(entry.ParkedAt);
        restarted.GetOpenOrders().Should().BeEmpty();

        var refused = await restarted.CancelObservedOrderAsync(parked with { FundAccountId = Guid.NewGuid() });
        refused.Success.Should().BeFalse();
        restartedQueue.TryGet(entry.EscalationId)!.Status.Should().Be(RiskEscalationStatus.Approved);

        if (sweep)
        {
            var result = await restarted.CancelAllAsync();
            result.StillWorking.Should().BeEmpty();
        }
        else
        {
            var result = await restarted.CancelOrderAsync("parked-on-disk");
            result.Success.Should().BeTrue();
            result.OrderState!.Status.Should().Be(OrderStatus.Cancelled);
            result.OrderState.FundAccountId.Should().Be(scope);
        }

        await using var reopened = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance, options: options);
        reopened.TryGet(entry.EscalationId)!.Status.Should().Be(RiskEscalationStatus.Denied);
        reopened.TryBeginRelease(entry.EscalationId).Should().BeFalse();
    }

    [Fact]
    public async Task CancelParkedOrder_WhenWithdrawalCannotPersist_KeepsApprovalAndReservation()
    {
        var options = new RiskEscalationQueueOptions(
            Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json"));
        await using var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance, options: options);
        var order = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 100m,
            ClientOrderId = "PARKED-WRITE-FAILED"
        };
        var parked = queue.Park(order, "above band");
        using var oms = new OrderManagementSystem(_gateway, NullLogger<OrderManagementSystem>.Instance,
            escalationQueue: queue);
        await oms.StartAsync();

        var backup = $"{options.SnapshotPath}.backup";
        File.Move(options.SnapshotPath, backup);
        Directory.CreateDirectory(options.SnapshotPath);
        try
        {
            var refused = await oms.CancelOrderAsync(order.ClientOrderId);

            refused.Success.Should().BeFalse();
            refused.OrderState!.Status.Should().Be(OrderStatus.AwaitingApproval);
            queue.TryGet(parked.EscalationId)!.Status.Should().Be(RiskEscalationStatus.PendingApproval);
            (await oms.PlaceOrderAsync(order)).Success.Should().BeFalse("a failed withdrawal keeps the client id reserved");
        }
        finally
        {
            Directory.Delete(options.SnapshotPath);
            File.Move(backup, options.SnapshotPath);
        }
    }

    [Fact]
    public async Task Fills_CarryTheOwningFundAndContractMultiplierIntoThePortfolio()
    {
        var fundAccountId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        var portfolio = new PaperTradingPortfolio(1_000_000m);
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m,
            ClientOrderId = "CLIENT-FUND-ATTRIBUTION",
            FundAccountId = fundAccountId
        });

        placed.Success.Should().BeTrue();

        // The shared execution account holds every fund's flow, so without the fill
        // carrying its owner the position names a book rather than an owner — and every
        // consumer that scopes or nets by fund is left guessing.
        var position = portfolio.Accounts
            .SelectMany(static account => account.Positions.Values)
            .Single(static p => p.Symbol == "AAPL");

        position.OwnerQuantities.Should().ContainKey(fundAccountId.ToString("D"));
        position.OwnerQuantities[fundAccountId.ToString("D")].Should().Be(10m);

        // ...but it must never reach the wire. /api/execution/positions and /portfolio
        // serialize this record with no fund-account scope check, so an emitted map would
        // disclose other funds' ids and exact holdings to any authenticated reader.
        var serialized = System.Text.Json.JsonSerializer.Serialize(
            (Meridian.Execution.Models.ExecutionPosition)position);

        serialized.Should().NotContainEquivalentOf("ownerQuantities");
        serialized.Should().NotContain(fundAccountId.ToString("D"));
    }

    [Fact]
    public async Task OptionFills_CarryTheContractMultiplierIntoThePortfolio()
    {
        var portfolio = new PaperTradingPortfolio(1_000_000m);
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m,
            ClientOrderId = "CLIENT-OPTION-MULTIPLIER",
            OptionContract = new OptionContractIdentity
            {
                UnderlyingSymbol = "AAPL",
                ExpirationDate = new DateOnly(2026, 12, 18),
                StrikePrice = 250m,
                Right = "C"
            }
        });

        placed.Success.Should().BeTrue();

        // No adapter-stamped multiplier: equity options are 100x, and assuming 1 would let
        // every exposure check after this fill run against a hundredth of the real position.
        var position = portfolio.Accounts
            .SelectMany(static account => account.Positions.Values)
            .Single(static p => p.Symbol == "AAPL");

        position.ContractMultiplier.Should().Be(100m);

        // The premium is paid at quote x contracts x multiplier, the same scale the risk
        // layer sizes the order at; commissions, if any, only take more cash.
        var paper = portfolio.Accounts.Single().Positions["AAPL"];
        paper.AverageCostBasis.Should().BePositive();
        portfolio.Cash.Should().BeLessThanOrEqualTo(1_000_000m - 10m * paper.AverageCostBasis * 100m);
    }

    [Fact]
    public async Task OffsettingFundBooks_InAFlatSharedAccount_StillReportExposure()
    {
        var fundA = Guid.Parse("aaaaaaaa-1111-1111-1111-aaaaaaaaaaaa");
        var fundB = Guid.Parse("bbbbbbbb-2222-2222-2222-bbbbbbbbbbbb");
        var portfolio = new PaperTradingPortfolio(1_000_000m);
        using var oms = new OrderManagementSystem(
            _gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio);
        await oms.StartAsync();

        (await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 100m,
            ClientOrderId = "CLIENT-FUND-A-LONG",
            FundAccountId = fundA
        })).Success.Should().BeTrue();

        (await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Market,
            Quantity = 100m,
            ClientOrderId = "CLIENT-FUND-B-SHORT",
            FundAccountId = fundB
        })).Success.Should().BeTrue();

        // The shared execution account nets to zero, but two funds hold real opposing
        // books. Dropping the position here would erase both from every gross limit.
        var position = portfolio.Accounts
            .SelectMany(static account => account.Positions.Values)
            .SingleOrDefault(static p => p.Symbol == "AAPL");

        position.Should().NotBeNull("a net-flat shared book is not a flat book");
        position!.Quantity.Should().Be(0);
        position.OwnerQuantities[fundA.ToString("D")].Should().Be(100m);
        position.OwnerQuantities[fundB.ToString("D")].Should().Be(-100m);
    }

    // ---- Stubs ----

    private sealed class ApproveAllGate : ISecurityMasterGate
    {
        public int CheckCount { get; private set; }

        public Task<SecurityMasterGateResult> CheckAsync(string symbol, CancellationToken ct = default)
        {
            CheckCount++;
            return Task.FromResult(new SecurityMasterGateResult(true));
        }
    }

    private sealed class RejectAllGate : ISecurityMasterGate
    {
        private readonly string _reason;

        public RejectAllGate(string reason) => _reason = reason;

        public Task<SecurityMasterGateResult> CheckAsync(string symbol, CancellationToken ct = default)
            => Task.FromResult(new SecurityMasterGateResult(false, _reason));
    }
}
