using Meridian.Storage.Archival;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Unit tests for <see cref="AlpacaBrokerageGateway"/>, including fixed income (bond/treasury) support.
/// All tests use a stub HTTP handler — no real network calls are made.
/// </summary>
public sealed partial class AlpacaBrokerageGatewayTests
{
    private const string PaperBaseUrl = "https://paper-api.alpaca.markets";

    // ── Helpers ──────────────────────────────────────────────────────────

    private static AlpacaBrokerageGateway CreateSut(
        HttpMessageHandler handler,
        bool useSandbox = true,
        AlpacaTradeUpdatesClient? tradeUpdates = null)
    {
        var options = new AlpacaOptions(KeyId: "test-key", SecretKey: "test-secret", UseSandbox: useSandbox);
        return new AlpacaBrokerageGateway(
            new StubHttpClientFactory(handler),
            options,
            NullLogger<AlpacaBrokerageGateway>.Instance,
            tradeUpdates: tradeUpdates);
    }

    private static StringContent BuildAccountResponse(string status = "active") =>
        BuildJson(new
        {
            account_number = "TEST123",
            equity = "100000.00",
            cash = "50000.00",
            buying_power = "90000.00",
            multiplier = "2",
            regt_buying_power = "85000.00",
            initial_margin = "12500.00",
            maintenance_margin = "10000.00",
            last_maintenance_margin = "9750.00",
            sma = "2500.00",
            long_market_value = "50000.00",
            short_market_value = "0.00",
            non_marginable_buying_power = "40000.00",
            trading_blocked = false,
            transfers_blocked = false,
            account_blocked = false,
            shorting_enabled = true,
            options_approved_level = 2,
            options_trading_level = 2,
            currency = "USD",
            status
        });

    [Theory]
    [InlineData("{}", null, null, null)]
    [InlineData("{\"trading_blocked\":false,\"shorting_enabled\":false,\"options_approved_level\":0}", false, false, 0)]
    public async Task AccountPermissionsPreserveExplicitDenialAndOmission(string json, bool? blocked,
        bool? shorting, int? level)
    {
        await using var gateway = CreateSut(new ConstantStubHandler(HttpStatusCode.OK,
            new StringContent(json, Encoding.UTF8, "application/json")));
        var account = await gateway.GetAccountInfoAsync();
        account.TradingBlocked.Should().Be(blocked);
        account.ShortingEnabled.Should().Be(shorting);
        account.OptionsApprovedLevel.Should().Be(level);
    }

    private static StringContent BuildOrderResponse(
        string id = "order-001",
        string status = "accepted",
        string symbol = "AAPL",
        string clientOrderId = "client-1",
        string qty = "1",
        string filledQty = "0",
        string? filledAvgPrice = null,
        string? replaces = null,
        string? replacedBy = null,
        string? limitPrice = null,
        string? stopPrice = null) =>
        BuildJson(new
        {
            id,
            client_order_id = clientOrderId,
            symbol,
            side = "buy",
            type = "market",
            qty,
            filled_qty = filledQty,
            filled_avg_price = filledAvgPrice,
            replaces,
            replaced_by = replacedBy,
            limit_price = limitPrice,
            stop_price = stopPrice,
            status,
            created_at = "2024-01-15T10:00:00Z",
            updated_at = "2024-01-15T10:01:00Z",
            filled_at = status == "filled" ? "2024-01-15T10:01:00Z" : null
        });

    private static StringContent BuildPositionsResponse(object[] positions) =>
        BuildJson(positions);

    private static object BuildActivityResponse(string? id, DateTimeOffset occurredAt) =>
        new
        {
            id,
            activity_type = "DIV",
            transaction_time = occurredAt,
            net_amount = "1.00",
            currency = "USD"
        };

    private static StringContent BuildJson(object obj) =>
        new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json");

    private static void MarkConnected(AlpacaBrokerageGateway gateway) =>
        typeof(AlpacaBrokerageGateway)
            .GetField("_connected", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(gateway, true);

    // ── Capabilities ─────────────────────────────────────────────────────

    [Fact]
    public void GatewayId_ReturnsAlpaca()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));
        sut.GatewayId.Should().Be("alpaca");
    }

    [Fact]
    public void BrokerDisplayName_ContainsAlpaca()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));
        sut.BrokerDisplayName.Should().Contain("Alpaca");
    }

    [Fact]
    public void BrokerageCapabilities_DeclaresEquityAndFixedIncome()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));

        sut.BrokerageCapabilities.SupportedAssetClasses.Should().Contain("equity");
        sut.BrokerageCapabilities.SupportedAssetClasses.Should().Contain("us_treasury");
        sut.BrokerageCapabilities.SupportedAssetClasses.Should().Contain("bond");
    }

    [Fact]
    public void BrokerageCapabilities_DeclaresOvernightButNotTheEarlyCloseLateSession()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));

        sut.BrokerageCapabilities.SupportsExtendedHours.Should().BeTrue();
        sut.BrokerageCapabilities.SupportsOvernightTrading.Should().BeTrue();
        sut.BrokerageCapabilities.SupportsEarlyCloseLateSession.Should().BeFalse("Alpaca has not confirmed that it runs");
    }

    [Fact]
    public void BrokerageCapabilities_SupportsNotionalOrders()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));

        sut.BrokerageCapabilities.Extensions.Should().ContainKey("supportsNotionalOrders");
        sut.BrokerageCapabilities.Extensions["supportsNotionalOrders"].Should().Be("true");
    }

    [Fact]
    public void BrokerageCapabilities_SupportsFractionalSharesAndModification()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));

        sut.BrokerageCapabilities.SupportsFractionalShares.Should().BeTrue();
        sut.BrokerageCapabilities.SupportsOrderModification.Should().BeTrue();
    }

    [Fact]
    public void BrokerageCapabilities_AdvertisesDocumentedAdvancedOrderTypes()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, new StringContent("{}")));

        sut.BrokerageCapabilities.SupportedOrderTypes.Should().Contain(OrderType.MarketOnOpen);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().Contain(OrderType.MarketOnClose);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().Contain(OrderType.LimitOnOpen);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().Contain(OrderType.LimitOnClose);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().Contain(OrderType.TrailingStop);
        sut.BrokerageCapabilities.Extensions.Should().ContainKey("supportsAdvancedOrderClasses");
    }

    // ── ConnectAsync ──────────────────────────────────────────────────────

    [Fact]
    public async Task ConnectAsync_ValidCredentials_SetsIsConnectedTrue()
    {
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, BuildAccountResponse()));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await sut.ConnectAsync(cts.Token);

        sut.IsConnected.Should().BeTrue();
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task ConnectAsync_MissingCredentials_ThrowsInvalidOperationException()
    {
        using var env = AlpacaEnvScope.Clear();
        var options = new AlpacaOptions(KeyId: "", SecretKey: "");
        var sut = new AlpacaBrokerageGateway(
            new StubHttpClientFactory(new ConstantStubHandler(HttpStatusCode.OK, BuildAccountResponse())),
            options,
            NullLogger<AlpacaBrokerageGateway>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var act = () => sut.ConnectAsync(cts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*KeyId*SecretKey*");
    }

    [Fact]
    public async Task ConnectAsync_DefaultOptions_UsesPaperAccountEndpointAndAlpacaHeaders()
    {
        using var env = AlpacaEnvScope.Clear();
        HttpRequestMessage? capturedRequest = null;
        var sut = new AlpacaBrokerageGateway(
            new StubHttpClientFactory(new CapturingStubHandler(
                request => capturedRequest = request,
                _ => BuildAccountResponse())),
            new AlpacaOptions(KeyId: "paper-key", SecretKey: "paper-secret"),
            NullLogger<AlpacaBrokerageGateway>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await sut.ConnectAsync(cts.Token);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.RequestUri!.ToString().Should().Be($"{PaperBaseUrl}/v2/account");
        capturedRequest.Headers.GetValues("APCA-API-KEY-ID").Should().ContainSingle().Which.Should().Be("paper-key");
        capturedRequest.Headers.GetValues("APCA-API-SECRET-KEY").Should().ContainSingle().Which.Should().Be("paper-secret");
    }

    [Fact]
    public async Task ConnectAsync_LiveEnvironmentVariable_UsesLiveAccountEndpoint()
    {
        using var env = AlpacaEnvScope.Clear();
        Environment.SetEnvironmentVariable(AlpacaCredentialEnvironment.TradingEnvironmentName, "live");
        HttpRequestMessage? capturedRequest = null;
        var sut = new AlpacaBrokerageGateway(
            new StubHttpClientFactory(new CapturingStubHandler(
                request => capturedRequest = request,
                _ => BuildAccountResponse())),
            new AlpacaOptions(KeyId: "live-key", SecretKey: "live-secret"),
            NullLogger<AlpacaBrokerageGateway>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await sut.ConnectAsync(cts.Token);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.RequestUri!.ToString().Should().Be("https://api.alpaca.markets/v2/account");
    }

    // ── SubmitOrderAsync: equity orders ───────────────────────────────────

    [Fact]
    public async Task SubmitOrderAsync_EquityMarketBuy_ReturnsNewReport()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildAccountResponse() },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse("ord-1", "accepted", "AAPL") },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        var report = await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m,
        }, cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.New);
        report.Symbol.Should().Be("AAPL");
        report.Side.Should().Be(OrderSide.Buy);
        report.OrderStatus.Should().Be(OrderStatus.Accepted);
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_MarketOnClose_UsesClosingAuctionTimeInForce()
    {
        string? capturedBody = null;
        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-moc-1", "accepted", "AAPL")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.MarketOnClose,
            Quantity = 10m,
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("type").GetString().Should().Be("market");
        doc.RootElement.GetProperty("time_in_force").GetString().Should().Be("cls");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_ServerError_ReturnsRejectedReport()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildAccountResponse() },
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("bad request") },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        var report = await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
        }, cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Rejected);
        report.OrderStatus.Should().Be(OrderStatus.Rejected);
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_UnhealthyExecutionStream_UsesRestCancellation()
    {
        var stream = new AlpacaTradeUpdatesClient(
            new AlpacaOptions(KeyId: "test-key", SecretKey: "test-secret"),
            NullLogger<AlpacaTradeUpdatesClient>.Instance,
            new AtomicFileWriterAdapter());
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse("ord-1") },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = CreateSut(new SequentialStubHandler(responses), tradeUpdates: stream);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("ord-1", cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Cancelled);
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_ClientOrderId_ResolvesAndDeletesBrokerOrderId()
    {
        var requestedRoutes = new List<(HttpMethod Method, string PathAndQuery)>();
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "accepted", "AAPL")
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "canceled", "AAPL")
            },
        });
        var sut = CreateSut(new SequentialStubHandler(
            responses,
            request => requestedRoutes.Add((request.Method, request.RequestUri!.PathAndQuery))));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await ((IExplicitOrderCancellationGateway)sut).CancelOrderAsync(
            new OrderCancellationIdentifier(
                "client-1",
                OrderCancellationIdentifierKind.ClientOrderId),
            cts.Token);

        report.OrderStatus.Should().Be(OrderStatus.Cancelled);
        report.GatewayOrderId.Should().Be("broker-uuid-1");
        report.ClientOrderId.Should().Be("client-1");
        requestedRoutes.Should().ContainInOrder(
            (HttpMethod.Get, "/v2/orders:by_client_order_id?client_order_id=client-1"),
            (HttpMethod.Delete, "/v2/orders/broker-uuid-1"),
            (HttpMethod.Get, "/v2/orders/broker-uuid-1"));
        requestedRoutes.Should().NotContain((HttpMethod.Get, "/v2/orders/client-1"));
        requestedRoutes.Should().NotContain((HttpMethod.Delete, "/v2/orders/client-1"));
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_UuidShapedClientId_DoesNotProbeBrokerIdNamespace()
    {
        const string clientId = "11111111-1111-1111-1111-111111111111";
        var requestedRoutes = new List<(HttpMethod Method, string PathAndQuery)>();
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse(
                    "broker-target",
                    "accepted",
                    "AAPL",
                    clientOrderId: clientId)
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var sut = CreateSut(new SequentialStubHandler(
            responses,
            request => requestedRoutes.Add((request.Method, request.RequestUri!.PathAndQuery))));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await ((IExplicitOrderCancellationGateway)sut).CancelOrderAsync(
            new OrderCancellationIdentifier(clientId, OrderCancellationIdentifierKind.ClientOrderId),
            cts.Token);

        report.OrderStatus.Should().Be(OrderStatus.Cancelled);
        requestedRoutes.Should().ContainInOrder(
            (HttpMethod.Get, $"/v2/orders:by_client_order_id?client_order_id={clientId}"),
            (HttpMethod.Delete, "/v2/orders/broker-target"),
            (HttpMethod.Get, "/v2/orders/broker-target"));
        requestedRoutes.Should().NotContain((HttpMethod.Get, $"/v2/orders/{clientId}"),
            "identifier shape must never choose Alpaca's broker-ID namespace");
        requestedRoutes.Should().NotContain((HttpMethod.Delete, $"/v2/orders/{clientId}"));
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_DeleteAcceptedButOrderFilled_ReportsVerifiedCumulativeFill()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse(
                    "broker-uuid-1",
                    "accepted",
                    "AAPL",
                    qty: "10",
                    filledQty: "0")
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse(
                    "broker-uuid-1",
                    "filled",
                    "AAPL",
                    qty: "10",
                    filledQty: "10",
                    filledAvgPrice: "151.25")
            },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Fill);
        report.OrderStatus.Should().Be(OrderStatus.Filled);
        report.OrderQuantity.Should().Be(10m);
        report.FilledQuantity.Should().Be(10m);
        report.FillPrice.Should().Be(151.25m);
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_DeleteAcceptedButOrderRejected_ReportsBrokerTerminalState()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "accepted", "AAPL")
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "rejected", "AAPL")
            },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Rejected);
        report.OrderStatus.Should().Be(OrderStatus.Rejected);
        report.GatewayOrderId.Should().Be("broker-uuid-1");
        report.RejectReason.Should().Contain("became terminal as Rejected");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_BrokerLookupUnavailable_DoesNotReportOrderRejected()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Rejected,
            "the cancellation command could not be issued");
        report.OrderStatus.Should().Be(OrderStatus.PendingCancel,
            "an unavailable lookup is not broker evidence that a live order became terminal");
        report.GatewayOrderId.Should().Be("broker-uuid-1");
        report.RejectReason.Should().Contain("could not resolve");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_DeleteRejected_PreservesBrokerOrderWorkingStatus()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "accepted", "AAPL")
            },
            new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("cancel rejected")
            },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Rejected);
        report.OrderStatus.Should().Be(OrderStatus.Accepted,
            "a rejected cancel request is not evidence that the broker order itself was rejected");
        report.RejectReason.Should().Contain("HTTP 422");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_CancelledWithCumulativeFill_PreservesFillEvidence()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse(
                    "broker-uuid-1",
                    "accepted",
                    "AAPL",
                    qty: "10",
                    filledQty: "0")
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse(
                    "broker-uuid-1",
                    "canceled",
                    "AAPL",
                    qty: "10",
                    filledQty: "3",
                    filledAvgPrice: "151.25")
            },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.Cancelled);
        report.OrderStatus.Should().Be(OrderStatus.Cancelled);
        report.FilledQuantity.Should().Be(3m);
        report.FillPrice.Should().Be(151.25m);
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_DeleteAcceptedButOrderStillOpen_DoesNotReportCancelled()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "accepted", "AAPL")
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "pending_cancel", "AAPL")
            },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.OrderStatus.Should().Be(OrderStatus.PendingCancel);
        report.ReportType.Should().Be(ExecutionReportType.Rejected);
        report.RejectReason.Should().Contain("remains PendingCancel");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task CancelOrderAsync_DeleteAcceptedButBrokerStateUnavailable_DoesNotReportCancelled()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildOrderResponse("broker-uuid-1", "accepted", "AAPL")
            },
            new HttpResponseMessage(HttpStatusCode.NoContent),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.CancelOrderAsync("broker-uuid-1", cts.Token);

        report.OrderStatus.Should().Be(OrderStatus.PendingCancel);
        report.ReportType.Should().Be(ExecutionReportType.Rejected);
        report.RejectReason.Should().Contain("verification failed");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task ModifyOrderAsync_UnhealthyExecutionStream_UsesRestModification()
    {
        var stream = new AlpacaTradeUpdatesClient(
            new AlpacaOptions(KeyId: "test-key", SecretKey: "test-secret"),
            NullLogger<AlpacaTradeUpdatesClient>.Instance,
            new AtomicFileWriterAdapter());
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse("ord-1") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse("candidate", "pending_new", replaces: "ord-1") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse("ord-1", "pending_replace") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildOrderResponse("candidate", "pending_new", replaces: "ord-1") },
        });
        var sut = CreateSut(new SequentialStubHandler(responses), tradeUpdates: stream);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MarkConnected(sut);

        var report = await sut.ModifyOrderAsync("ord-1", new OrderModification { NewQuantity = 2m }, cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.ModificationPending);
        report.GatewayOrderId.Should().Be("ord-1");
        report.CandidateGatewayOrderId.Should().Be("candidate");
        await sut.DisposeAsync();
    }

    // ── SubmitOrderAsync: fixed income notional orders ────────────────────

    [Fact]
    public async Task SubmitOrderAsync_FixedIncomeMetadata_UsesFaceValueQtyAndAssetClass()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null)
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-treasury-1", "accepted", "912828YY0")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        var request = new OrderRequest
        {
            Symbol = "912828YY0",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 5000m,           // fixed-income face value
            Metadata = new Dictionary<string, string>
            {
                ["notional"] = "true",
                ["asset_class"] = "treasury",
                ["broker_account_id"] = "broker-account-1",
            },
        };

        sut.UsesFaceValuePercentageOfPar(request).Should().BeTrue();
        var report = await sut.SubmitOrderAsync(request, cts.Token);

        report.ReportType.Should().Be(ExecutionReportType.New);
        capturedBody.Should().Contain("\"qty\"");
        capturedBody.Should().NotContain("\"notional\"");
        capturedBody.Should().NotContain("\"asset_class\"");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_NotionalOrderMetadata_UsesNotionalInsteadOfQty()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-2", "accepted", "CUSIP123")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "CUSIP123",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 2500m,
            Metadata = new Dictionary<string, string> { ["notional"] = "true" },
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.TryGetProperty("qty", out _).Should().BeFalse();
        doc.RootElement.GetProperty("notional").GetString().Should().Be("2500");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_NonNotionalOrder_UsesQtyField()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-3", "accepted", "AAPL")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m,
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.TryGetProperty("qty", out var qtyProp).Should().BeTrue();
        qtyProp.GetString().Should().Be("10");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_ExtendedHoursLimitOrder_SetsExtendedHours()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-ext-1", "accepted", "AAPL")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 180.25m,
            Metadata = new Dictionary<string, string> { ["extended_hours"] = "true" },
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("extended_hours").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("type").GetString().Should().Be("limit");
        doc.RootElement.GetProperty("time_in_force").GetString().Should().Be("day");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_BracketMetadata_SerializesTakeProfitAndStopLoss()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-bracket-1", "accepted", "SPY")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 100m,
            TimeInForce = TimeInForce.GoodTilCancelled,
            Metadata = new Dictionary<string, string>
            {
                ["order_class"] = "bracket",
                ["take_profit.limit_price"] = "301",
                ["stop_loss.stop_price"] = "299",
                ["stop_loss.limit_price"] = "298.5",
            },
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("order_class").GetString().Should().Be("bracket");
        doc.RootElement.GetProperty("take_profit").GetProperty("limit_price").GetString().Should().Be("301");
        doc.RootElement.GetProperty("stop_loss").GetProperty("stop_price").GetString().Should().Be("299");
        doc.RootElement.GetProperty("stop_loss").GetProperty("limit_price").GetString().Should().Be("298.5");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_BracketResponseWithLegs_SurfacesChildOrdersOnTheAck()
    {
        // Alpaca's bracket submit response nests the server-created TP/SL legs, each a full order
        // with its own ids. Dropping them was how bracket children became invisible to the OMS
        // and to the kill-switch sweep.
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildAccountResponse() },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = BuildJson(new
                {
                    id = "parent-1",
                    client_order_id = "client-parent",
                    symbol = "SPY",
                    side = "buy",
                    type = "market",
                    qty = "100",
                    filled_qty = "0",
                    status = "accepted",
                    created_at = "2024-01-15T10:00:00Z",
                    legs = new object[]
                    {
                        new
                        {
                            id = "leg-tp",
                            client_order_id = "client-tp",
                            symbol = "SPY",
                            side = "sell",
                            type = "limit",
                            qty = "100",
                            filled_qty = "0",
                            limit_price = "301",
                            status = "held",
                            created_at = "2024-01-15T10:00:00Z"
                        },
                        new
                        {
                            id = "leg-sl",
                            client_order_id = "client-sl",
                            symbol = "SPY",
                            side = "sell",
                            type = "stop",
                            qty = "100",
                            filled_qty = "0",
                            stop_price = "299",
                            status = "held",
                            created_at = "2024-01-15T10:00:00Z"
                        }
                    }
                })
            },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        var report = await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 100m,
            TimeInForce = TimeInForce.GoodTilCancelled,
            Metadata = new Dictionary<string, string>
            {
                ["order_class"] = "bracket",
                ["take_profit.limit_price"] = "301",
                ["stop_loss.stop_price"] = "299",
            },
        }, cts.Token);

        report.ChildOrders.Should().NotBeNull();
        report.ChildOrders.Should().HaveCount(2);

        var takeProfit = report.ChildOrders![0];
        takeProfit.OrderId.Should().Be("leg-tp");
        takeProfit.ClientOrderId.Should().Be("client-tp");
        takeProfit.Side.Should().Be(OrderSide.Sell);
        takeProfit.LimitPrice.Should().Be(301m);
        takeProfit.Status.Should().Be(
            OrderStatus.PendingNew,
            "a held leg is a working order the sweep must not skip");

        var stopLoss = report.ChildOrders![1];
        stopLoss.OrderId.Should().Be("leg-sl");
        stopLoss.ClientOrderId.Should().Be("client-sl");
        stopLoss.StopPrice.Should().Be(299m);
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task GetOpenOrdersAsync_RequestsNestedOrders_AndFlattensChildLegsIntoTheList()
    {
        string? capturedQuery = null;
        var sut = CreateSut(new CapturingStubHandler(
            req => capturedQuery = req.RequestUri?.PathAndQuery,
            _ => BuildJson(new object[]
            {
                new
                {
                    id = "parent-1",
                    client_order_id = "client-parent",
                    symbol = "SPY",
                    side = "buy",
                    type = "market",
                    qty = "100",
                    filled_qty = "0",
                    status = "accepted",
                    created_at = "2024-01-15T10:00:00Z",
                    legs = new object[]
                    {
                        new
                        {
                            id = "leg-tp",
                            client_order_id = "client-tp",
                            symbol = "SPY",
                            side = "sell",
                            type = "limit",
                            qty = "100",
                            filled_qty = "0",
                            limit_price = "301",
                            status = "held",
                            created_at = "2024-01-15T10:00:00Z"
                        }
                    }
                }
            })));

        var orders = await sut.GetOpenOrdersAsync();

        capturedQuery.Should().Contain("nested=true",
            "the broker book must include bracket children, or the kill-switch sweep never sees them");
        orders.Should().HaveCount(2, "the nested leg is flattened into the open-order list");
        orders.Select(o => o.OrderId).Should().Contain(new[] { "parent-1", "leg-tp" });
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task GetOpenOrdersAsync_FullPage_PaginatesWithBrokerOrderIdCursor()
    {
        var requestedQueries = new List<string>();
        var firstPage = Enumerable.Range(0, 500)
            .Select(index => new
            {
                id = $"order-{index:D3}",
                client_order_id = $"client-{index:D3}",
                symbol = "AAPL",
                side = "buy",
                type = "limit",
                qty = "1",
                filled_qty = "0",
                status = "accepted",
                created_at = "2024-01-15T10:00:00Z"
            })
            .ToArray();
        var sut = CreateSut(new CapturingStubHandler(
            request => requestedQueries.Add(request.RequestUri!.PathAndQuery),
            request => request.RequestUri!.Query.Contains("before_order_id=", StringComparison.Ordinal)
                ? BuildJson(new[]
                {
                    new
                    {
                        id = "order-500",
                        client_order_id = "client-500",
                        symbol = "MSFT",
                        side = "sell",
                        type = "limit",
                        qty = "2",
                        filled_qty = "0",
                        status = "accepted",
                        created_at = "2024-01-15T10:00:00Z"
                    }
                })
                : BuildJson(firstPage)));

        var orders = await sut.GetOpenOrdersAsync();

        orders.Should().HaveCount(501);
        requestedQueries.Should().HaveCount(2);
        requestedQueries.Should().OnlyContain(query => query.Contains("limit=500", StringComparison.Ordinal));
        requestedQueries[1].Should().Contain("before_order_id=order-499");
        orders.Should().ContainSingle(order => order.OrderId == "order-500" && order.Symbol == "MSFT");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_TrailingStop_SerializesTrailPrice()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-trail-1", "accepted", "SPY")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Sell,
            Type = OrderType.TrailingStop,
            Quantity = 100m,
            TrailPrice = 6.15m,
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("type").GetString().Should().Be("trailing_stop");
        doc.RootElement.GetProperty("trail_price").GetString().Should().Be("6.15");
        doc.RootElement.TryGetProperty("trail_percent", out _).Should().BeFalse();
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_FixedIncomeWithStopOrder_ThrowsBeforePostingOrder()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            new HttpResponseMessage(HttpStatusCode.OK) { Content = BuildAccountResponse() },
        });
        var sut = CreateSut(new SequentialStubHandler(responses));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        var act = () => sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "912797MU8",
            Side = OrderSide.Buy,
            Type = OrderType.StopMarket,
            Quantity = 1000m,
            StopPrice = 99m,
            Metadata = new Dictionary<string, string> { ["asset_class"] = "treasury" },
        }, cts.Token);

        (await act.Should().ThrowAsync<BrokerageRequestNotSentException>()
            .WithMessage("*fixed-income*market and limit*")).WithInnerException<NotSupportedException>();
        responses.Should().BeEmpty();
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_OptionOrder_SerializesAssetClassAndPositionIntent()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-opt-1", "accepted", "AAPL260116C00200000")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL260116C00200000",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 2.15m,
            PositionIntent = PositionIntent.BuyToOpen,
            Metadata = new Dictionary<string, string> { ["asset_class"] = "us_option" },
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("asset_class").GetString().Should().Be("us_option");
        doc.RootElement.GetProperty("position_intent").GetString().Should().Be("buy_to_open");
        doc.RootElement.GetProperty("qty").GetString().Should().Be("1");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task SubmitOrderAsync_MultiLegOptionOrder_SerializesMlegPayload()
    {
        string? capturedBody = null;

        var sut = CreateSut(new CapturingStubHandler(
            req =>
            {
                if (req.Content != null && req.RequestUri?.AbsolutePath == "/v2/orders")
                    capturedBody = req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            },
            req => req.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildOrderResponse("ord-mleg-1", "accepted", "AAPL")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.ConnectAsync(cts.Token);

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 1.00m,
            Legs =
            [
                new OrderLeg
                {
                    Symbol = "AAPL260116C00190000",
                    RatioQuantity = 1m,
                    Side = OrderSide.Buy,
                    PositionIntent = PositionIntent.BuyToOpen,
                },
                new OrderLeg
                {
                    Symbol = "AAPL260116C00210000",
                    RatioQuantity = 1m,
                    Side = OrderSide.Sell,
                    PositionIntent = PositionIntent.SellToOpen,
                },
            ],
        }, cts.Token);

        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("order_class").GetString().Should().Be("mleg");
        doc.RootElement.TryGetProperty("symbol", out _).Should().BeFalse();
        var legs = doc.RootElement.GetProperty("legs").EnumerateArray().ToArray();
        legs.Should().HaveCount(2);
        legs[0].GetProperty("ratio_qty").GetString().Should().Be("1");
        legs[0].GetProperty("position_intent").GetString().Should().Be("buy_to_open");
        legs[1].GetProperty("side").GetString().Should().Be("sell");
        await sut.DisposeAsync();
    }

    // ── GetPositionsAsync: fixed income ───────────────────────────────────

    [Fact]
    public async Task GetPositionsAsync_WithTreasuryPosition_MapsAccruedInterest()
    {
        var positionJson = BuildPositionsResponse(new object[]
        {
            new
            {
                symbol = "912828YY0",
                qty = "10",
                avg_entry_price = "98.50",
                current_price = "99.25",
                market_value = "992.50",
                unrealized_pl = "7.50",
                asset_class = "us_treasury",
                accrued_interest = "1.25",
            }
        });
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, positionJson));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var positions = await sut.GetPositionsAsync(cts.Token);

        positions.Should().HaveCount(1);
        var pos = positions[0];
        pos.Symbol.Should().Be("912828YY0");
        pos.AssetClass.Should().Be("us_treasury");
        pos.AccruedInterest.Should().Be(1.25m);
        pos.MarketValue.Should().Be(992.50m);
    }

    [Fact]
    public async Task GetPositionsAsync_WithEquityPosition_HasNullAccruedInterest()
    {
        var positionJson = BuildPositionsResponse(new object[]
        {
            new
            {
                symbol = "AAPL",
                qty = "100",
                avg_entry_price = "175.00",
                current_price = "180.00",
                market_value = "18000.00",
                unrealized_pl = "500.00",
                asset_class = "equity",
            }
        });
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, positionJson));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var positions = await sut.GetPositionsAsync(cts.Token);

        positions.Should().HaveCount(1);
        positions[0].AccruedInterest.Should().BeNull();
        positions[0].AssetClass.Should().Be("equity");
    }

    [Fact]
    public async Task GetPositionsAsync_MixedPortfolio_ReturnsBothAssetClasses()
    {
        var positionJson = BuildPositionsResponse(new object[]
        {
            new
            {
                symbol = "AAPL",
                qty = "50",
                avg_entry_price = "175.00",
                current_price = "180.00",
                market_value = "9000.00",
                unrealized_pl = "250.00",
                asset_class = "equity",
            },
            new
            {
                symbol = "912796TY0",
                qty = "5",
                avg_entry_price = "99.80",
                current_price = "99.90",
                market_value = "499.50",
                unrealized_pl = "0.50",
                asset_class = "us_treasury",
                accrued_interest = "0.75",
            }
        });
        var sut = CreateSut(new ConstantStubHandler(HttpStatusCode.OK, positionJson));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var positions = await sut.GetPositionsAsync(cts.Token);

        positions.Should().HaveCount(2);
        positions.Should().Contain(p => p.AssetClass == "equity" && p.AccruedInterest == null);
        positions.Should().Contain(p => p.AssetClass == "us_treasury" && p.AccruedInterest == 0.75m);
    }

    [Fact]
    public async Task Scenario_MultiAccountAllocation_ReadSideSyncMapsAccountPortfolioOrdersFillsAndCashActivity()
    {
        var capturedPaths = new List<string>();
        var handler = new CapturingStubHandler(
            request => capturedPaths.Add(request.RequestUri?.PathAndQuery ?? string.Empty),
            request =>
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath == "/v2/account")
                {
                    return BuildAccountResponse();
                }

                if (uri.AbsolutePath == "/v2/positions")
                {
                    return BuildPositionsResponse(new object[]
                    {
                        new
                        {
                            symbol = "AAPL",
                            qty = "100",
                            avg_entry_price = "175.00",
                            current_price = "187.50",
                            market_value = "18750.00",
                            unrealized_pl = "1250.00",
                            asset_class = "equity",
                        },
                        new
                        {
                            symbol = "MSFT",
                            qty = "-25",
                            avg_entry_price = "430.00",
                            current_price = "425.00",
                            market_value = "-10625.00",
                            unrealized_pl = "125.00",
                            asset_class = "equity",
                        }
                    });
                }

                if (uri.AbsolutePath == "/v2/orders")
                {
                    return BuildJson(new object[]
                    {
                        new
                        {
                            id = "ord-open-1",
                            client_order_id = "client-open-1",
                            symbol = "AAPL",
                            side = "buy",
                            type = "limit",
                            qty = "25",
                            filled_qty = "0",
                            limit_price = "185.00",
                            status = "accepted",
                            created_at = "2026-04-25T14:30:00Z"
                        }
                    });
                }

                if (uri.AbsolutePath == "/v2/account/activities")
                {
                    return BuildJson(new object[]
                    {
                        new
                        {
                            id = "fill-1",
                            activity_type = "FILL",
                            transaction_time = "2026-04-25T14:35:00Z",
                            symbol = "AAPL",
                            qty = "10",
                            price = "184.25",
                            side = "buy",
                            order_id = "ord-fill-1",
                            commission = "0",
                            exchange = "XNAS"
                        },
                        new
                        {
                            id = "cash-1",
                            activity_type = "DIV",
                            transaction_time = "2026-04-24T20:00:00Z",
                            symbol = "AAPL",
                            net_amount = "42.50",
                            currency = "USD",
                            description = "Dividend"
                        }
                    });
                }

                return BuildJson(new { });
            });
        var sut = CreateSut(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var since = new DateTimeOffset(2026, 4, 24, 0, 0, 0, TimeSpan.Zero);
        var untilExclusive = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

        var accounts = await ((IBrokerageAccountCatalog)sut).GetAccountsAsync(cts.Token);
        var portfolio = await ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("TEST123", cts.Token);
        var activity = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync(
            "TEST123",
            since,
            untilExclusive,
            cts.Token);

        accounts.Should().ContainSingle(account =>
            account.ProviderId == "alpaca" &&
            account.AccountId == "TEST123" &&
            account.Currency == "USD");
        new Conformance.BrokerageAccountSyncConformance("alpaca", "TEST123")
            .Portfolio(portfolio, 50000m, 100000m, 90000m, "USD");
        portfolio.Balance.Equity.Should().Be(100000m);
        portfolio.AccountSnapshot.Should().NotBeNull();
        portfolio.AccountSnapshot!.MarginRegime.Should().Be(BrokerageMarginRegime.RegulationT);
        portfolio.AccountSnapshot.MaintenanceMargin.Should().Be(10000m);
        portfolio.AccountSnapshot.ExcessLiquidity.Should().Be(90000m);
        portfolio.AccountSnapshot.ShortingEnabled.Should().BeTrue();
        portfolio.AccountSnapshot.OptionsApprovedLevel.Should().Be(2);
        portfolio.AccountSnapshot.OptionsTradingLevel.Should().Be(2);
        portfolio.Positions.Should().ContainSingle(position =>
            position.Symbol == "AAPL" &&
            position.Quantity == 100m &&
            position.MarketValue == 18750m);
        portfolio.BorrowPositions.Should().ContainSingle(position =>
            position.AccountId == "TEST123" &&
            position.Symbol == "MSFT" &&
            position.Quantity == -25m &&
            position.Status == BrokerageBorrowStatus.Unknown);
        activity.Orders.Should().ContainSingle(order =>
            order.OrderId == "ord-open-1" &&
            order.Status == OrderStatus.Accepted);
        activity.Fills.Should().ContainSingle(fill =>
            fill.FillId == "fill-1" &&
            fill.OrderId == "ord-fill-1" &&
            fill.Price == 184.25m);
        activity.CashTransactions.Should().ContainSingle(cash =>
            cash.TransactionId == "cash-1" &&
            cash.TransactionType == "DIV" &&
            cash.Amount == 42.50m);
        var richFill = activity.Activities!.Single(row => row.EventId == "fill-1");
        richFill.Currency.Should().Be("USD", "the provider-shaped fill omits currency but its verified account supplies USD");
        richFill.Metadata!["currencySource"].Should().Be("VerifiedAccount");
        var activityPath = capturedPaths.Single(path =>
            path.StartsWith("/v2/account/activities?", StringComparison.Ordinal));
        activityPath.Should().Contain(
            $"after={Uri.EscapeDataString(since.AddTicks(-1).UtcDateTime.ToString("O"))}");
        activityPath.Should().Contain(
            $"until={Uri.EscapeDataString(untilExclusive.UtcDateTime.ToString("O"))}");
    }

    [Theory]
    [InlineData("USD", "us_equity", "USD")]
    [InlineData("USD", "us_option", "USD")]
    [InlineData("EUR", "us_equity", null)]
    [InlineData(null, "us_equity", null)]
    [InlineData("", "us_equity", null)]
    [InlineData("USD", "crypto", null)]
    [InlineData("USD", "unknown", null)]
    [InlineData("USD", null, null)]
    public async Task GetPortfolioSnapshotAsync_DenominatesOnlyProvenTradingApiDollarPositions(
        string? accountCurrency, string? assetClass, string? expectedCurrency)
    {
        var handler = new CapturingStubHandler(
            _ => { },
            request => request.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildJson(new { account_number = "TEST123", currency = accountCurrency })
                : BuildPositionsResponse([new { symbol = "AAPL", qty = "10", avg_entry_price = "180",
                    current_price = "185", market_value = "1850", unrealized_pl = "50", asset_class = assetClass }]));
        var sut = CreateSut(handler);

        var portfolio = await ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("TEST123");

        portfolio.Account.Currency.Should().Be(accountCurrency ?? string.Empty);
        var position = portfolio.Positions.Should().ContainSingle().Subject;
        position.Currency.Should().Be(expectedCurrency);
        position.MarketValue.Should().Be(1850m);
        position.AverageEntryPrice.Should().Be(180m);
        position.ValuationBasis.Should().Be(BrokeragePositionValuationBasis.ProviderReported);
    }

    [Fact]
    public async Task GetPortfolioSnapshotAsync_CredentialAccountMismatch_FailsBeforePositionsFetch()
    {
        var requestedPaths = new List<string>();
        var handler = new CapturingStubHandler(
            request => requestedPaths.Add(request.RequestUri?.AbsolutePath ?? string.Empty),
            request => request.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildPositionsResponse([]));
        var sut = CreateSut(handler);

        var act = () => ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("OTHER-ACCOUNT");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not match*configured credentials*");
        requestedPaths.Should().Equal("/v2/account");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_CredentialAccountMismatch_FailsBeforeActivityFetch()
    {
        var requestedPaths = new List<string>();
        var handler = new CapturingStubHandler(
            request => requestedPaths.Add(request.RequestUri?.AbsolutePath ?? string.Empty),
            request => request.RequestUri?.AbsolutePath == "/v2/account"
                ? BuildAccountResponse()
                : BuildJson(Array.Empty<object>()));
        var sut = CreateSut(handler);

        var act = () => ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync("OTHER-ACCOUNT");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not match*configured credentials*");
        requestedPaths.Should().Equal("/v2/account");
    }

    [Theory]
    [InlineData(null, "DIV")]
    [InlineData("", "DIV")]
    [InlineData(" ", "DIV")]
    [InlineData("EUR", "DIV")]
    [InlineData(null, "CSD")]
    [InlineData(null, "FEE")]
    [InlineData(null, "TRADE_CORRECTION")]
    [InlineData(null, "TRADE_BUST")]
    public async Task GetActivitySnapshotAsync_PreservesActivityCurrencyWithoutInventingAccountDenomination(
        string? sourceCurrency, string activityType)
    {
        var handler = new CapturingStubHandler(
            _ => { },
            request => request.RequestUri?.AbsolutePath switch
            {
                "/v2/account" => BuildAccountResponse(),
                "/v2/account/activities" => BuildJson(new[]
                {
                    new { id = "activity-1", activity_type = activityType, net_amount = "25",
                        date = "2026-06-02", currency = sourceCurrency }
                }),
                _ => BuildJson(Array.Empty<object>())
            });
        var sut = CreateSut(handler);

        var snapshot = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync("TEST123");

        snapshot.CashTransactions.Should().ContainSingle().Which.Currency.Should().Be(sourceCurrency ?? string.Empty);
        snapshot.Activities.Should().ContainSingle().Which.Currency.Should().Be(sourceCurrency ?? string.Empty);
        snapshot.CashTransactions[0].Amount.Should().Be(25m);
        snapshot.Activities[0].NetAmount.Should().Be(25m);
    }

    [Theory]
    [InlineData("USD", null, "USD")]
    [InlineData(" usd ", null, "USD")]
    [InlineData("USD", "", "USD")]
    [InlineData("USD", " ", "USD")]
    [InlineData("USD", "EUR", "EUR")]
    [InlineData("USD", "ZZZ", "ZZZ")]
    [InlineData(null, null, "")]
    [InlineData("", null, "")]
    [InlineData("EUR", null, "")]
    [InlineData("USd", null, "")]
    [InlineData("USD", "GBp", "GBp")]
    public async Task GetActivitySnapshotAsync_RichFillsUseOnlyVerifiedTradingAccountCurrency(
        string? accountCurrency, string? sourceCurrency, string expectedCurrency)
    {
        var handler = new CapturingStubHandler(
            _ => { },
            request => request.RequestUri?.AbsolutePath switch
            {
                "/v2/account" => BuildJson(new { account_number = "TEST123", currency = accountCurrency }),
                "/v2/account/activities" => BuildJson(new[]
                {
                    new { id = "fill-1", activity_type = "FILL", symbol = "AAPL", qty = "10",
                        price = "187.25", side = "buy", transaction_time = "2026-06-02T14:30:00Z",
                        currency = sourceCurrency }
                }),
                _ => BuildJson(Array.Empty<object>())
            });
        var sut = CreateSut(handler);

        var snapshot = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync("TEST123");

        snapshot.Fills.Should().ContainSingle();
        var activity = snapshot.Activities.Should().ContainSingle().Subject;
        activity.Subtype.Should().Be(BrokerageActivitySubtype.TradeFill);
        activity.Currency.Should().Be(expectedCurrency);
        activity.Quantity.Should().Be(10m);
        activity.Price.Should().Be(187.25m);
        if (string.IsNullOrWhiteSpace(sourceCurrency) && expectedCurrency == "USD")
            activity.Metadata!["currencySource"].Should().Be("VerifiedAccount");
        else
            activity.Metadata.Should().NotContainKey("currencySource");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_BoundedWindow_IncludesStartAndExcludesEnd()
    {
        var activityPaths = new List<string>();
        var since = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var untilExclusive = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var handler = new CapturingStubHandler(
            request =>
            {
                if (request.RequestUri?.AbsolutePath == "/v2/account/activities")
                {
                    activityPaths.Add(request.RequestUri.PathAndQuery);
                }
            },
            request =>
            {
                if (request.RequestUri?.AbsolutePath == "/v2/account")
                {
                    return BuildAccountResponse();
                }

                return request.RequestUri?.AbsolutePath == "/v2/account/activities"
                    ? BuildJson(new[]
                    {
                        BuildActivityResponse("before-start", since.AddTicks(-1)),
                        BuildActivityResponse("at-start", since),
                        BuildActivityResponse("inside-window", since.AddDays(1)),
                        BuildActivityResponse("at-end", untilExclusive)
                    })
                    : BuildJson(Array.Empty<object>());
            });
        var sut = CreateSut(handler);

        var activity = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync(
            "TEST123",
            since,
            untilExclusive);

        activity.CashTransactions.Select(transaction => transaction.TransactionId)
            .Should()
            .BeEquivalentTo("at-start", "inside-window");
        activity.Cursor!.SourceRecordCount.Should().Be(4, "retrieval evidence counts the provider rows before the half-open filter");
        activity.Cursor.LastEventId.Should().Be("inside-window");
        activity.Cursor.HighWatermark.Should().Be(since.AddDays(1));
        activityPaths.Should().ContainSingle();
        activityPaths[0].Should().Contain(
            $"after={Uri.EscapeDataString(since.AddTicks(-1).UtcDateTime.ToString("O"))}",
            "the provider's exclusive after bound must be one tick before the inclusive period start");
        activityPaths[0].Should().Contain(
            $"until={Uri.EscapeDataString(untilExclusive.UtcDateTime.ToString("O"))}");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_FullActivityPage_PaginatesWithTerminalId()
    {
        var activityPaths = new List<string>();
        var since = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var untilExclusive = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        // Alpaca's descending pages end at the oldest row, while the resume watermark
        // must identify the newest retained source activity.
        var firstPage = Enumerable.Range(0, 100)
            .Select(index => BuildActivityResponse($"activity-{index:D3}", since.AddMinutes(100 - index)))
            .ToArray();
        var handler = new CapturingStubHandler(
            request =>
            {
                if (request.RequestUri?.AbsolutePath == "/v2/account/activities")
                {
                    activityPaths.Add(request.RequestUri.PathAndQuery);
                }
            },
            request =>
            {
                if (request.RequestUri?.AbsolutePath == "/v2/account")
                {
                    return BuildAccountResponse();
                }

                if (request.RequestUri?.AbsolutePath != "/v2/account/activities")
                {
                    return BuildJson(Array.Empty<object>());
                }

                return request.RequestUri.Query.Contains("page_token=", StringComparison.Ordinal)
                    ? BuildJson(new[]
                    {
                        BuildActivityResponse("activity-100", since)
                    })
                    : BuildJson(firstPage);
            });
        var sut = CreateSut(handler);

        var activity = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync(
            "TEST123",
            since,
            untilExclusive);

        new Conformance.BrokerageAccountSyncConformance("alpaca", "TEST123")
            .Activity(activity, true, new("activity-000", since.AddMinutes(100), 2, 101, true), new(since, untilExclusive));
        activity.CashTransactions.Should().HaveCount(101);
        activity.Cursor.Should().NotBeNull();
        activity.Cursor!.IsComplete.Should().BeTrue();
        activity.Cursor.PageCount.Should().Be(2);
        activity.Cursor.SourceRecordCount.Should().Be(101);
        activity.Cursor.LastEventId.Should().NotBeNullOrWhiteSpace();
        activity.Cursor.LastEventId.Should().Be("activity-000");
        activity.Cursor.HighWatermark.Should().Be(since.AddMinutes(100));
        activityPaths.Should().HaveCount(2);
        activityPaths[1].Should().Contain(
            $"page_token={Uri.EscapeDataString("activity-099")}");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_NullPageDoesNotCertifyCompleteEmptyHistory()
    {
        var handler = new CapturingStubHandler(_ => { }, request => request.RequestUri?.AbsolutePath == "/v2/account"
            ? BuildAccountResponse() : request.RequestUri?.AbsolutePath == "/v2/account/activities"
                ? new StringContent("null", System.Text.Encoding.UTF8, "application/json") : BuildJson(Array.Empty<object>()));
        await using var sut = CreateSut(handler);
        var read = () => sut.GetActivitySnapshotAsync("TEST123", DateTimeOffset.Parse("2026-11-10T00:00:00Z"), DateTimeOffset.Parse("2026-11-11T00:00:00Z"));
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_FullActivityPageWithoutTerminalId_FailsClosed()
    {
        var since = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var page = Enumerable.Range(0, 100)
            .Select(index => BuildActivityResponse(
                index == 99 ? null : $"activity-{index:D3}",
                since.AddMinutes(index)))
            .ToArray();
        var handler = new CapturingStubHandler(
            _ => { },
            request =>
            {
                if (request.RequestUri?.AbsolutePath == "/v2/account")
                {
                    return BuildAccountResponse();
                }

                return request.RequestUri?.AbsolutePath == "/v2/account/activities"
                    ? BuildJson(page)
                    : BuildJson(Array.Empty<object>());
            });
        var sut = CreateSut(handler);

        var act = () => ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync(
            "TEST123",
            since,
            since.AddDays(30));

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*without a terminal activity id*");
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_RepeatedActivityPageToken_FailsClosed()
    {
        var since = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var activityRequestCount = 0;
        var handler = new CapturingStubHandler(
            _ => { },
            request =>
            {
                if (request.RequestUri?.AbsolutePath == "/v2/account")
                {
                    return BuildAccountResponse();
                }

                if (request.RequestUri?.AbsolutePath != "/v2/account/activities")
                {
                    return BuildJson(Array.Empty<object>());
                }

                var pageOffset = activityRequestCount++ * 100;
                var page = Enumerable.Range(0, 100)
                    .Select(index => BuildActivityResponse(
                        index == 99 ? "repeated-token" : $"activity-{pageOffset + index:D3}",
                        since.AddMinutes(pageOffset + index)))
                    .ToArray();
                return BuildJson(page);
            });
        var sut = CreateSut(handler);

        var act = () => ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync(
            "TEST123",
            since,
            since.AddDays(30));

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*repeated a page token*");
        activityRequestCount.Should().Be(2);
    }


    [Fact]
    public async Task GetActivitySnapshotAsync_OptionsLifecycle_MapsPartialFillAndLegRejectStatuses()
    {
        var handler = new CapturingStubHandler(
            _ => { },
            request =>
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath == "/v2/account")
                {
                    return BuildAccountResponse();
                }

                if (uri.AbsolutePath == "/v2/orders")
                {
                    return BuildJson(new object[]
                    {
                        new
                        {
                            id = "ord-mleg-partial",
                            client_order_id = "client-mleg-partial",
                            symbol = "AAPL",
                            side = "buy",
                            type = "limit",
                            qty = "2",
                            filled_qty = "1",
                            limit_price = "1.25",
                            status = "partially_filled",
                            created_at = "2026-04-25T14:30:00Z"
                        },
                        new
                        {
                            id = "ord-mleg-reject",
                            client_order_id = "client-mleg-reject",
                            symbol = "AAPL",
                            side = "buy",
                            type = "limit",
                            qty = "1",
                            filled_qty = "0",
                            limit_price = "0.95",
                            status = "rejected",
                            created_at = "2026-04-25T14:31:00Z"
                        }
                    });
                }

                if (uri.AbsolutePath == "/v2/account/activities")
                {
                    return BuildJson(new object[]
                    {
                        new
                        {
                            id = "fill-partial-leg-1",
                            activity_type = "FILL",
                            transaction_time = "2026-04-25T14:35:00Z",
                            symbol = "AAPL260116C00190000",
                            qty = "1",
                            price = "1.20",
                            side = "buy",
                            order_id = "ord-mleg-partial",
                            commission = "0",
                            exchange = "XNAS"
                        }
                    });
                }

                return BuildJson(new { });
            });

        var sut = CreateSut(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var activity = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync(
            "TEST123",
            new DateTimeOffset(2026, 4, 25, 0, 0, 0, TimeSpan.Zero),
            cts.Token);

        activity.Orders.Should().Contain(order => order.OrderId == "ord-mleg-partial" && order.Status == OrderStatus.PartiallyFilled);
        activity.Orders.Should().Contain(order => order.OrderId == "ord-mleg-reject" && order.Status == OrderStatus.Rejected);
        activity.Fills.Should().ContainSingle(fill =>
            fill.FillId == "fill-partial-leg-1" &&
            fill.OrderId == "ord-mleg-partial" &&
            fill.Symbol == "AAPL260116C00190000" &&
            fill.Quantity == 1m &&
            fill.Price == 1.20m);
    }

    // ── Stub infrastructure ───────────────────────────────────────────────

    private sealed class ConstantStubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly Func<HttpContent> _contentFactory;

        public ConstantStubHandler(HttpStatusCode statusCode, HttpContent singleContent)
            : this(statusCode, () =>
            {
                var raw = singleContent.ReadAsStringAsync().GetAwaiter().GetResult();
                return new StringContent(raw, Encoding.UTF8, "application/json");
            })
        {
        }

        public ConstantStubHandler(HttpStatusCode statusCode, Func<HttpContent> contentFactory)
        {
            _statusCode = statusCode;
            _contentFactory = contentFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(_statusCode) { Content = _contentFactory() });
        }
    }

    private sealed class SequentialStubHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;
        private readonly Action<HttpRequestMessage>? _capture;

        public SequentialStubHandler(
            Queue<HttpResponseMessage> responses,
            Action<HttpRequestMessage>? capture = null)
        {
            _responses = responses;
            _capture = capture;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _capture?.Invoke(request);
            return _responses.Count > 0
                ? Task.FromResult(_responses.Dequeue())
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{}") });
        }
    }

    private sealed class CapturingStubHandler : HttpMessageHandler
    {
        private readonly Action<HttpRequestMessage> _capture;
        private readonly Func<HttpRequestMessage, StringContent> _contentSelector;

        public CapturingStubHandler(
            Action<HttpRequestMessage> capture,
            Func<HttpRequestMessage, StringContent> contentSelector)
        {
            _capture = capture;
            _contentSelector = contentSelector;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _capture(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = _contentSelector(request)
            });
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) =>
            new HttpClient(_handler, disposeHandler: false);
    }

    private sealed class AlpacaEnvScope : IDisposable
    {
        private static readonly string[] Names =
        [
            AlpacaCredentialEnvironment.KeyIdName,
            AlpacaCredentialEnvironment.SecretKeyName,
            AlpacaCredentialEnvironment.TradingEnvironmentName,
            "APCA_API_KEY_ID",
            "APCA_API_SECRET_KEY",
            "ALPACA__KEYID",
            "ALPACA__SECRETKEY"
        ];

        private readonly Dictionary<string, (string? Process, string? User)> _values;

        private AlpacaEnvScope()
        {
            _values = Names.ToDictionary(
                name => name,
                name => (
                    Environment.GetEnvironmentVariable(name),
                    Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)));
        }

        public static AlpacaEnvScope Clear()
        {
            var scope = new AlpacaEnvScope();
            foreach (var name in Names)
            {
                Environment.SetEnvironmentVariable(name, null);
                Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
            }

            return scope;
        }

        public void Dispose()
        {
            foreach (var (name, value) in _values)
            {
                Environment.SetEnvironmentVariable(name, value.Process);
                Environment.SetEnvironmentVariable(name, value.User, EnvironmentVariableTarget.User);
            }
        }
    }
}
