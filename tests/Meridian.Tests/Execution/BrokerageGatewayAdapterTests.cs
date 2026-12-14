using FluentAssertions;
using Meridian.Execution.Adapters;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using SdkOrderStatus = Meridian.Execution.Sdk.OrderStatus;
using SdkOrderType = Meridian.Execution.Sdk.OrderType;

namespace Meridian.Tests.Execution;

public sealed class BrokerageGatewayAdapterTests
{
    private static IBrokerageGateway CreateMockGateway(
        BrokerageCapabilities? capabilities = null)
    {
        var gateway = Substitute.For<IBrokerageGateway>();
        gateway.BrokerDisplayName.Returns("Test Broker");
        gateway.GatewayId.Returns("test");
        gateway.IsConnected.Returns(true);
        gateway.BrokerageCapabilities.Returns(capabilities ?? BrokerageCapabilities.UsEquity());
        return gateway;
    }

    private static BrokerageGatewayAdapter CreateAdapter(IBrokerageGateway? gateway = null)
    {
        return new BrokerageGatewayAdapter(
            gateway ?? CreateMockGateway());
    }

    // ── ValidateOrderAsync ─────────────────────────────────────────────

    [Fact]
    public async Task ValidateOrderAsync_RejectsUnsupportedOrderType()
    {
        var caps = BrokerageCapabilities.UsEquity();
        // Remove Market from supported types by creating custom caps
        var limitOnlyCaps = caps with
        {
            SupportedOrderTypes = new HashSet<SdkOrderType> { SdkOrderType.Limit }
        };
        await using var adapter = CreateAdapter(CreateMockGateway(limitOnlyCaps));
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Market,
            Quantity = 10
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("Market");
    }

    [Theory]
    [InlineData(SdkOrderType.MarketOnOpen)]
    [InlineData(SdkOrderType.MarketOnClose)]
    [InlineData(SdkOrderType.LimitOnOpen)]
    [InlineData(SdkOrderType.LimitOnClose)]
    public async Task ValidateOrderAsync_DefaultCapabilitiesRejectSessionScopedOrderTypes(SdkOrderType orderType)
    {
        await using var adapter = CreateAdapter();
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = orderType,
            Quantity = 10,
            LimitPrice = orderType is SdkOrderType.LimitOnOpen or SdkOrderType.LimitOnClose ? 150m : null
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain(orderType.ToString());
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsUnsupportedTimeInForce()
    {
        var dayOnlyCaps = BrokerageCapabilities.UsEquity() with
        {
            SupportedTimeInForce = new HashSet<TimeInForce> { TimeInForce.Day }
        };
        await using var adapter = CreateAdapter(CreateMockGateway(dayOnlyCaps));
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Market,
            Quantity = 10,
            TimeInForce = TimeInForce.GoodTilCancelled
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("GoodTilCancelled");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsZeroQuantity()
    {
        await using var adapter = CreateAdapter();
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Market,
            Quantity = 0
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("quantity");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsLimitOrderWithoutLimitPrice()
    {
        await using var adapter = CreateAdapter();
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Limit,
            Quantity = 10
            // LimitPrice intentionally omitted
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("limit price");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsStopLimitOrderWithoutStopPrice()
    {
        await using var adapter = CreateAdapter();
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.StopLimit,
            Quantity = 10,
            LimitPrice = 150m
            // StopPrice intentionally omitted
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("stop price");
    }

    [Fact]
    public async Task ValidateOrderAsync_AcceptsValidMarketOrder()
    {
        await using var adapter = CreateAdapter();
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Market,
            Quantity = 5
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsOrderAboveConfiguredNotionalLimit()
    {
        var config = new BrokerageConfiguration { MaxOrderNotional = 100m };
        await using var adapter = new BrokerageGatewayAdapter(
            CreateMockGateway(),
            config);
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Limit,
            Quantity = 2m,
            LimitPrice = 75m
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("notional");
    }


    [Fact]
    public async Task ValidateOrderAsync_RejectsOrderWhenNotionalCannotBeEvaluated()
    {
        var config = new BrokerageConfiguration { MaxOrderNotional = 100m };
        await using var adapter = new BrokerageGatewayAdapter(
            CreateMockGateway(),
            config);
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Market,
            Quantity = 2m
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("Unable to evaluate order notional");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsOrderWhenOpenOrderLimitReached()
    {
        var gateway = CreateMockGateway();
        gateway.GetOpenOrdersAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new BrokerOrder
            {
                OrderId = "1",
                Symbol = "AAPL",
                Side = OrderSide.Buy,
                Type = SdkOrderType.Limit,
                Status = SdkOrderStatus.Accepted
            }
        ]);
        var config = new BrokerageConfiguration { MaxOpenOrders = 1 };
        await using var adapter = new BrokerageGatewayAdapter(
            gateway,
            config);
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.Market,
            Quantity = 1m
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("Open order count");
    }

    [Fact]
    public async Task ValidateOrderAsync_RejectsLimitOnCloseWithoutLimitPrice()
    {
        var caps = BrokerageCapabilities.UsEquity() with
        {
            SupportedOrderTypes = new HashSet<SdkOrderType>(BrokerageCapabilities.UsEquity().SupportedOrderTypes)
            {
                SdkOrderType.LimitOnClose
            }
        };
        await using var adapter = CreateAdapter(CreateMockGateway(caps));
        var request = new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = SdkOrderType.LimitOnClose,
            Quantity = 10
        };

        var result = await adapter.ValidateOrderAsync(request);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Contain("limit price");
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static async IAsyncEnumerable<T> AsyncEnumerableOf<T>(params T[] items)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }
}
