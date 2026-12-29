using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class IBBrokerageGatewayTests
{
    private static IBOptions DefaultOptions(bool paper = true)
        => new(Host: "127.0.0.1", Port: paper ? 7497 : 7496, ClientId: 1, UsePaperTrading: paper);

    private static IBBrokerageGateway CreateSut(FakeIbBrokerageClient client, bool paper = true)
        => new(DefaultOptions(paper), NullLogger<IBBrokerageGateway>.Instance, client,
            recoveryAccountId: paper ? "DU123456" : "U123456");

    [Fact]
    public void Gateway_Metadata_DeclaresIbAndFixedIncomeSupport()
    {
        var sut = CreateSut(new FakeIbBrokerageClient());

        sut.GatewayId.Should().Be("ibkr");
        sut.BrokerDisplayName.Should().Contain("Interactive Brokers");
        sut.BrokerageCapabilities.SupportedAssetClasses.Should().Contain(["equity", "bond"]);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().NotContain(OrderType.MarketOnOpen);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().NotContain(OrderType.MarketOnClose);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().NotContain(OrderType.LimitOnOpen);
        sut.BrokerageCapabilities.SupportedOrderTypes.Should().NotContain(OrderType.LimitOnClose);
        sut.BrokerageCapabilities.Extensions["supportsFixedIncome"].Should().Be("true");
        sut.BrokerageCapabilities.SupportsOvernightTrading.Should().BeFalse();
        sut.BrokerageCapabilities.SupportsEarlyCloseLateSession.Should().BeTrue();
    }

    [Fact]
    public async Task SubmitOrderAsync_RejectsMarketOnCloseWithoutSendingToClient()
    {
        var placeOrderCalled = false;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(1200),
            OnPlaceOrder = (_, _, _) => placeOrderCalled = true
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var act = () => sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.MarketOnClose,
            Quantity = 1m,
            ClientOrderId = "moc-reject"
        });

        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*MarketOnClose*session timing qualifier*");
        placeOrderCalled.Should().BeFalse();
    }

    [Fact]
    public async Task ConnectAsync_WithNativeClient_PrimesNextValidId()
    {
        var nextValidIdRequests = 0;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c =>
            {
                nextValidIdRequests++;
                c.RaiseNextValidId(1100 + nextValidIdRequests);
            }
        };

        await using var sut = CreateSut(client);

        await sut.ConnectAsync();

        sut.IsConnected.Should().BeTrue();
        client.IsConnected.Should().BeTrue();
        nextValidIdRequests.Should().Be(1);
    }

    [Fact]
    public async Task ConnectAsync_AfterReconnect_RehydratesSessionAndAllowsOrderLifecycleToContinue()
    {
        var nextValidId = 8999;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(Interlocked.Increment(ref nextValidId)),
            OnPlaceOrder = (c, orderId, request) =>
            {
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    orderId, request.Symbol, "STK", request.Side == OrderSide.Buy ? "BUY" : "SELL", "LMT",
                    request.Quantity, 0m, request.LimitPrice is decimal limit ? (double)limit : null,
                    null, "Submitted", request.ClientOrderId, "DU123456", null, null, request.Metadata, DateTimeOffset.UtcNow));
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();
        await sut.DisconnectAsync();
        await sut.ConnectAsync();

        var report = await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 3m,
            LimitPrice = 190m,
            ClientOrderId = "reconnect-order"
        });

        report.OrderId.Should().Be("reconnect-order");
        report.OrderStatus.Should().Be(OrderStatus.Accepted);
        report.GatewayOrderId.Should().Be("9001");
    }

#if !IBAPI
    [Fact]
    public async Task ConnectAsync_WithoutVendorRuntime_ThrowsGuidanceException()
    {
        await using var sut = new IBBrokerageGateway(DefaultOptions(), NullLogger<IBBrokerageGateway>.Instance);

        var act = () => sut.ConnectAsync();

        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("*EnableIbApiVendor=true*")
            .WithMessage("*provider-onboarding-interactive-brokers.md*");
    }
#endif

    [Fact]
    public async Task SubmitOrderAsync_MapsOpenOrderCallbackIntoAcceptedReport()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(2001),
            OnPlaceOrder = (c, orderId, request) =>
            {
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    orderId,
                    request.Symbol,
                    request.Metadata?.GetValueOrDefault("sec_type") ?? "STK",
                    request.Side == OrderSide.Buy ? "BUY" : "SELL",
                    request.Type == OrderType.Limit ? "LMT" : "MKT",
                    request.Quantity,
                    0m,
                    request.LimitPrice is decimal limit ? (double)limit : null,
                    request.StopPrice is decimal stop ? (double)stop : null,
                    "Submitted",
                    request.ClientOrderId,
                    "DU123456",
                    null,
                    null,
                    request.Metadata,
                    DateTimeOffset.UtcNow));
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var report = await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "912828YY0",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10_000m,
            ClientOrderId = "treasury-1",
            Metadata = new Dictionary<string, string> { ["sec_type"] = "GOVT" }
        });

        report.OrderId.Should().Be("treasury-1");
        report.GatewayOrderId.Should().Be("2001");
        report.ReportType.Should().Be(ExecutionReportType.New);
        report.OrderStatus.Should().Be(OrderStatus.Accepted);
        report.Symbol.Should().Be("912828YY0");
    }

    [Fact]
    public async Task ModifyOrderAsync_ReusesGatewayOrderIdAndReturnsModifiedReport()
    {
        var placeCalls = 0;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(3001),
            OnPlaceOrder = (c, orderId, request) =>
            {
                placeCalls++;
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    orderId,
                    request.Symbol,
                    "STK",
                    request.Side == OrderSide.Buy ? "BUY" : "SELL",
                    "LMT",
                    request.Quantity,
                    0m,
                    request.LimitPrice is decimal limit ? (double)limit : null,
                    null,
                    "Submitted",
                    request.ClientOrderId,
                    "DU123456",
                    null,
                    null,
                    request.Metadata,
                    DateTimeOffset.UtcNow));
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 25m,
            LimitPrice = 185.25m,
            ClientOrderId = "eq-1",
        });

        var report = await sut.ModifyOrderAsync("eq-1", new OrderModification
        {
            NewQuantity = 30m,
            NewLimitPrice = 184.75m
        });

        placeCalls.Should().Be(2);
        report.ReportType.Should().Be(ExecutionReportType.Modified);
        report.GatewayOrderId.Should().Be("3001");
        report.OrderQuantity.Should().Be(30m);
    }

    [Fact]
    public async Task CancelOrderAsync_MapsOrderStatusCancelledCallback()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(4001),
            OnPlaceOrder = (c, orderId, request) =>
            {
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    orderId, request.Symbol, "STK", "BUY", "MKT", request.Quantity, 0m,
                    null, null, "Submitted", request.ClientOrderId, "DU123456", null, null, request.Metadata, DateTimeOffset.UtcNow));
            },
            OnCancelOrder = (c, orderId) =>
            {
                c.RaiseOrderStatus(new IBOrderStatusUpdate(
                    orderId, "Cancelled", 0m, 1m, 0d, 0d, 0L, 1, null, null, DateTimeOffset.UtcNow));
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();
        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "MSFT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            ClientOrderId = "cancel-me"
        });

        var report = await sut.CancelOrderAsync("cancel-me");

        report.ReportType.Should().Be(ExecutionReportType.Cancelled);
        report.OrderStatus.Should().Be(OrderStatus.Cancelled);
        report.OrderId.Should().Be("cancel-me");
    }

    [Fact]
    public async Task StreamExecutionReportsAsync_EmitsFillFromExecDetails()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(5001),
            OnPlaceOrder = (c, orderId, request) =>
            {
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    orderId, request.Symbol, "STK", "BUY", "MKT", request.Quantity, 0m,
                    null, null, "Submitted", request.ClientOrderId, "DU123456", null, null, request.Metadata, DateTimeOffset.UtcNow));
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sut.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m,
            ClientOrderId = "fill-me"
        }, cts.Token);

        client.RaiseExecution(new IBExecutionUpdate(
            5001, "SPY", "BOT", 10m, 511.25d, 10m, 511.25d, "0001", "DU123456", "SMART", 42L, null, DateTimeOffset.UtcNow));

        var report = await ReadUntilAsync(sut.StreamExecutionReportsAsync(cts.Token), r => r.ReportType == ExecutionReportType.Fill, cts.Token);

        report.OrderId.Should().Be("fill-me");
        report.OrderStatus.Should().Be(OrderStatus.Filled);
        report.FillPrice.Should().Be(511.25m);
        report.FilledQuantity.Should().Be(10m);
    }

    [Fact]
    public async Task GetPositionsAsync_MapsPositionCallbacks()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(6001),
            OnRequestPositions = c =>
            {
                c.RaisePosition(new IBPositionUpdate(
                    "DU123456", "IEF", "BOND", 5m, 99.875d, "USD", "SMART",
                    new Dictionary<string, string> { ["accrued_interest"] = "12.50" },
                    DateTimeOffset.UtcNow));
                c.RaisePositionsCompleted();
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var positions = await sut.GetPositionsAsync();

        positions.Should().ContainSingle();
        positions[0].Symbol.Should().Be("IEF");
        positions[0].AssetClass.Should().Be("bond");
        positions[0].AccruedInterest.Should().Be(12.50m);
        positions[0].ValuationBasis.Should().Be(BrokeragePositionValuationBasis.CostDerived);
    }

    [Fact]
    public async Task GetOpenOrdersAsync_MapsOpenOrderSnapshotCallbacks()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(7001),
            OnRequestOpenOrders = c =>
            {
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    7001, "AAPL", "STK", "SELL", "LMT", 12m, 2m,
                    205.50d, null, "Submitted", "open-1", "DU123456", null, null, null, DateTimeOffset.UtcNow));
                c.RaiseOpenOrdersCompleted();
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var openOrders = await sut.GetOpenOrdersAsync();

        openOrders.Should().ContainSingle();
        openOrders[0].OrderId.Should().Be("7001");
        openOrders[0].ClientOrderId.Should().Be("open-1");
        openOrders[0].Side.Should().Be(OrderSide.Sell);
        openOrders[0].LimitPrice.Should().Be(205.50m);
    }

    [Fact]
    public async Task GetActivitySnapshotAsync_OnlyReturnsOpenOrdersForRequestedAccount()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(7101),
            OnRequestOpenOrders = c =>
            {
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    7101, "AAPL", "STK", "BUY", "LMT", 10m, 0m,
                    200d, null, "Submitted", "account-a-order", "DU111111", null, null, null, DateTimeOffset.UtcNow));
                c.RaiseOpenOrder(new IBOpenOrderUpdate(
                    7102, "TSLA", "STK", "SELL", "LMT", 5m, 0m,
                    250d, null, "Submitted", "account-b-order", "DU222222", null, null, null, DateTimeOffset.UtcNow));
                c.RaiseOpenOrdersCompleted();
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var activity = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync("DU111111");

        activity.Orders.Should().ContainSingle(order => order.OrderId == "7101");
        activity.Orders.Should().NotContain(order => order.OrderId == "7102");
    }

    [Fact]
    public async Task GetAccountInfoAsync_MapsAccountSummaryCallbacks()
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(8001),
            OnRequestAccountSummary = (c, requestId) =>
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(25);
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(requestId, "DU123456", "NetLiquidation", "125000.50", "USD", DateTimeOffset.UtcNow));
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(requestId, "DU123456", "TotalCashValue", "25000.25", "USD", DateTimeOffset.UtcNow));
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(requestId, "DU123456", "BuyingPower", "50000.75", "USD", DateTimeOffset.UtcNow));
                    c.RaiseAccountSummaryCompleted(requestId);
                });
            }
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var account = await sut.GetAccountInfoAsync();

        account.AccountId.Should().Be("DU123456");
        account.Equity.Should().Be(125000.50m);
        account.Cash.Should().Be(25000.25m);
        account.BuyingPower.Should().Be(50000.75m);
        account.Status.Should().Be("paper");
    }

    [Fact]
    public async Task PortfolioSnapshot_FullAccountSummary_CarriesAccountEvidenceAndLeavesUnreportedPermissionsNull()
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                foreach (var (tag, value) in new[]
                {
                    ("NetLiquidation", "250000"), ("TotalCashValue", "-12500.50"), ("SettledCash", "-12500.50"),
                    ("BuyingPower", "400000"), ("InitMarginReq", "75000"), ("MaintMarginReq", "60000"), ("ExcessLiquidity", "190000"), ("SMA", "31000")
                })
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", tag, value, "USD", now));
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c => c.RaisePositionsCompleted()
        };
        await using var sut = CreateSut(client, paper: false);
        await sut.ConnectAsync();

        var portfolio = await ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("U100");

        var account = portfolio.AccountSnapshot!;
        account.AccountId.Should().Be("U100");
        account.AsOf.Should().Be(now);
        account.Currency.Should().Be("USD");
        account.MarginRegime.Should().Be(BrokerageMarginRegime.Unknown, "the account summary carries no margin type");
        account.Status.Should().BeEmpty("paper or live is this gateway's setting, not the broker's statement");
        account.Cash.Should().Be(-12500.50m);
        account.Equity.Should().Be(250000m);
        account.BuyingPower.Should().Be(400000m);
        account.SettledCash.Should().Be(-12500.50m);
        account.InitialMargin.Should().Be(75000m);
        account.MaintenanceMargin.Should().Be(60000m);
        account.ExcessLiquidity.Should().Be(190000m);
        account.SpecialMemorandumAccount.Should().Be(31000m);
        account.MarginLoan.Should().Be(12500.50m, "a debit cash balance is the amount borrowed");
        // The account summary carries none of these; absent is not "no".
        account.TradingBlocked.Should().BeNull();
        account.ShortingEnabled.Should().BeNull();
        account.OptionsApprovedLevel.Should().BeNull();
        account.OptionsTradingLevel.Should().BeNull();
        account.SourceAttributes!["blocksReported"].Should().Be("false");
        portfolio.Balance.MarginBalance.Should().Be(12500.50m, "a net base-currency cash debit is borrowed money, not a zero loan");
        portfolio.IsComplete.Should().BeFalse();
        portfolio.CompletenessIssues.Should().Equal("Interactive Brokers does not certify this read as a complete portfolio.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-12,34")]
    public async Task PortfolioSnapshot_SummaryWithoutCashOrBuyingPower_NamesThemAndWithholdsAccountEvidence(
        string? malformedCash)
    {
        var now = DateTimeOffset.UtcNow;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", "NetLiquidation", "250000", "USD", now));
                if (malformedCash is not null)
                {
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", "TotalCashValue", "-50", "USD", now));
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", "TotalCashValue", malformedCash, "USD", now));
                }
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c =>
            {
                c.RaisePosition(new IBPositionUpdate("U100", "IEF", "BOND", 5m, 99.5d, "USD", "SMART", null, now));
                c.RaisePositionsCompleted();
            }
        };
        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var portfolio = await ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("U100");

        portfolio.AccountSnapshot.Should().BeNull("the IB gateway requires all headline figures before creating account evidence");
        portfolio.Balance.Gaps.Should().Be(BrokerageBalanceGaps.Cash | BrokerageBalanceGaps.BuyingPower);
        portfolio.Balance.ReportedCash.Should().BeNull();
        portfolio.Balance.ReportedBuyingPower.Should().BeNull();
        portfolio.Balance.ReportedEquity.Should().Be(250000m);
        portfolio.IsComplete.Should().BeFalse();
        portfolio.CompletenessIssues.Should().Equal(
            "Broker cash (TotalCashValue) was not reported; the cash figure is a placeholder, not a balance.",
            "Broker buying power was not reported; the buying-power figure is a placeholder, not a balance.",
            "Positions are valued at average cost; Interactive Brokers position callbacks carry no market price.");
        portfolio.Balance.Equity.Should().Be(250000m);
        portfolio.Balance.MarginBalance.Should().BeNull("with no reported cash the debit is unknown, not zero");
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("USD", "EUR")]
    public async Task PortfolioSnapshot_TwoSummaries_PreservesExplicitZeroAndWithholdsUndenominatedDebit(
        string cashCurrency, string equityCurrency)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var now = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", "TotalCashValue", "0", "CAD", now));
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", "NetLiquidation", "invalid", "CAD", now));
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U200", "TotalCashValue", "-129.53", cashCurrency, now));
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U200", "NetLiquidation", "12500.42", equityCurrency, now));
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U200", "BuyingPower", "25000", equityCurrency, now));
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c => c.RaisePositionsCompleted()
        };
        await using var sut = CreateSut(client);
        await sut.ConnectAsync(timeout.Token);

        var first = await sut.GetPortfolioSnapshotAsync("U100", timeout.Token);
        var second = await sut.GetPortfolioSnapshotAsync("U200", timeout.Token);

        first.Balance.ReportedCurrency.Should().Be("CAD");
        first.Balance.ReportedCash.Should().Be(0m);
        first.Balance.ReportedEquity.Should().BeNull();
        first.Balance.MarginBalance.Should().BeNull("zero base cash does not rule out a foreign debit");
        second.Balance.ReportedCurrency.Should().BeNull();
        second.Account.Currency.Should().BeEmpty();
        second.Balance.ReportedCash.Should().BeNull("an assumed currency cannot establish a USD balance");
        second.Balance.MarginBalance.Should().BeNull();
        second.Balance.Gaps.Should().Be(BrokerageBalanceGaps.Currency);
    }

    // One net cash figure in base currency: a net credit can hide a debit in another currency.
    [Fact]
    public async Task PortfolioSnapshot_NetCreditCash_DoesNotClaimThereIsNoLoan()
    {
        var now = DateTimeOffset.UtcNow;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                foreach (var (tag, value) in new[] { ("NetLiquidation", "250000"), ("TotalCashValue", "40000"), ("BuyingPower", "400000") })
                    c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "U100", tag, value, "USD", now));
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c => c.RaisePositionsCompleted()
        };
        await using var sut = CreateSut(client);
        await sut.ConnectAsync();

        var portfolio = await ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("U100");

        portfolio.AccountSnapshot!.Cash.Should().Be(40000m);
        portfolio.AccountSnapshot.MarginLoan.Should().BeNull();
    }

    [Fact]
    public async Task ReadSideSync_MapsAccountPortfolioAndSessionExecutionEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, requestId) =>
            {
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(requestId, "DU123456", "NetLiquidation", "125000", "USD", now));
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(requestId, "DU123456", "TotalCashValue", "25000", "USD", now));
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(requestId, "DU123456", "BuyingPower", "50000", "USD", now));
                c.RaiseAccountSummaryCompleted(requestId);
            },
            OnRequestPositions = c =>
            {
                c.RaisePosition(new IBPositionUpdate("DU123456", "IEF", "BOND", 5m, 99.5d, "USD", "SMART", null, now));
                // The same security on a case-distinct account must never overwrite this position.
                c.RaisePosition(new IBPositionUpdate("du123456", "IEF", "BOND", 40m, 99.5d, "USD", "SMART", null, now));
                c.RaisePositionsCompleted();
            },
            OnRequestOpenOrders = c => c.RaiseOpenOrdersCompleted()
        };

        await using var sut = CreateSut(client);
        await sut.ConnectAsync();
        client.RaiseExecution(new IBExecutionUpdate(
            9001, "IEF", "BOT", 5m, 99.5d, 5m, 99.5d, "exec-9001", "DU123456", "SMART", 17L,
            new Dictionary<string, string> { ["conId"] = "1234" }, now));

        var accounts = await ((IBrokerageAccountCatalog)sut).GetAccountsAsync();
        var portfolio = await ((IBrokeragePortfolioSync)sut).GetPortfolioSnapshotAsync("DU123456");
        var activity = await ((IBrokerageActivitySync)sut).GetActivitySnapshotAsync("DU123456", now.AddMinutes(-1));

        var kit = new Conformance.BrokerageAccountSyncConformance("ibkr", "DU123456");
        kit.Portfolio(portfolio, 25000m, 125000m, 50000m, "USD");
        kit.Activity(activity, false, null, null);
        accounts.Should().ContainSingle(account => account.ProviderId == "ibkr" && account.AccountId == "DU123456");
        portfolio.Positions.Should().ContainSingle(position => position.Symbol == "IEF" && position.AssetClass == "bond");
        activity.Fills.Should().ContainSingle(fill =>
            fill.FillId == "exec-9001" && fill.OrderId == "9001" && fill.Venue == "SMART");
        activity.CashTransactionsSupported.Should().BeFalse();
        activity.CashTransactions.Should().BeEmpty("cash, fee, dividend, and FX evidence is supplied by the controlled Flex backstop");
    }

    [Theory]
    [InlineData(true, "DU100,DU200", "DU200", "paper", "paper")]
    [InlineData(false, "U100", "U100", "live", "live")]
    [InlineData(false, null, "U100", "", "")]
    [InlineData(true, "U100", "U100", "", "")]
    [InlineData(true, "DU100,U200", "DU100", "", "")]
    [InlineData(true, "DU100", "DU200", "paper", "")]
    [InlineData(true, "DU100", "du100", "paper", "")]
    public async Task ReadSideSync_ReportsEnvironmentOnlyForManagedAccountsInTheConfiguredEnvironment(
        bool paper, string? managed, string accountId, string expectedSession, string expectedRow)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = new FakeIbBrokerageClient
        {
            ManagedAccounts = managed,
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, accountId, "NetLiquidation", "15000", "USD", DateTimeOffset.UtcNow));
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c => c.RaisePositionsCompleted()
        };
        await using var sut = CreateSut(client, paper);
        var adapter = (IBrokerageSyncEnvironment)sut;
        adapter.SyncEnvironment.Should().Be(paper ? "paper" : "live");
        sut.ScopeIdentity.Should().BeNull("configuration alone is not a verified login");
        await sut.ConnectAsync(timeout.Token);

        var catalog = await sut.GetAccountsAsync(timeout.Token);
        var portfolio = await sut.GetPortfolioSnapshotAsync(accountId, timeout.Token);

        adapter.SyncEnvironment.Should().Be(expectedSession);
        catalog.Should().ContainSingle().Which.Metadata!["environment"].Should().Be(expectedRow);
        portfolio.Account.Metadata!["environment"].Should().Be(expectedRow);
    }

    [Fact]
    public async Task ReadSideSync_ManagedAccountsChangeDuringPositionsRead_WithholdsEnvironmentFromPriorSummary()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = new FakeIbBrokerageClient
        {
            ManagedAccounts = "DU100",
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                c.RaiseAccountSummary(new IBAccountSummaryUpdate(id, "DU100", "NetLiquidation", "15000", "USD", DateTimeOffset.UtcNow));
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c =>
            {
                c.RaiseManagedAccounts("DU100,DU200");
                c.RaisePositionsCompleted();
            }
        };
        await using var sut = CreateSut(client);
        await sut.ConnectAsync(timeout.Token);

        var portfolio = await sut.GetPortfolioSnapshotAsync("DU100", timeout.Token);

        sut.SyncEnvironment.Should().Be("paper");
        portfolio.Account.Metadata!["environment"].Should().BeEmpty("the login changed while the read was in flight");
    }

    private static async Task<ExecutionReport> ReadUntilAsync(
        IAsyncEnumerable<ExecutionReport> stream,
        Func<ExecutionReport, bool> predicate,
        CancellationToken ct)
    {
        await foreach (var report in stream.WithCancellation(ct))
        {
            if (predicate(report))
                return report;
        }

        throw new InvalidOperationException("Expected execution report was not observed.");
    }

    private sealed class FakeIbBrokerageClient : IIBBrokerageClient
    {
        private int _nextRequestId = 100;

        public string Host { get; init; } = "127.0.0.1";
        public int Port { get; init; } = 7497;
        public int ClientId { get; init; } = 1;
        public bool IsConnected { get; private set; }

        public Action<FakeIbBrokerageClient>? OnRequestNextValidId { get; set; }
        public Action<FakeIbBrokerageClient, int, OrderRequest>? OnPlaceOrder { get; set; }
        public Action<FakeIbBrokerageClient, int>? OnCancelOrder { get; set; }
        public Action<FakeIbBrokerageClient, int>? OnRequestAccountSummary { get; set; }
        public Action<FakeIbBrokerageClient>? OnRequestPositions { get; set; }
        public Action<FakeIbBrokerageClient>? OnRequestOpenOrders { get; set; }

        public event EventHandler<int>? NextValidIdReceived;
        public event EventHandler<IBOrderStatusUpdate>? OrderStatusReceived;
        public event EventHandler<IBOpenOrderUpdate>? OpenOrderReceived;
        public event EventHandler? OpenOrdersCompleted;
        public event EventHandler<IBExecutionUpdate>? ExecutionDetailsReceived;
        public event EventHandler<IBPositionUpdate>? PositionReceived;
        public event EventHandler? PositionsCompleted;
        public event EventHandler<IBAccountSummaryUpdate>? AccountSummaryReceived;
        public event EventHandler<int>? AccountSummaryCompleted;
        public event EventHandler<IBApiError>? ErrorOccurred;
        public event EventHandler<IReadOnlyList<string>>? ManagedAccountsReceived;
        public event EventHandler? ConnectionLost;
        public event EventHandler? ConnectionRestored;

        /// <summary>Accounts reported during the connect handshake, as TWS does; null reports none.</summary>
        public string? ManagedAccounts { get; set; } = "DU123456";

        public Task ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            if (ManagedAccounts is not null)
                RaiseManagedAccounts(ManagedAccounts);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public void RequestNextValidId() => OnRequestNextValidId?.Invoke(this);

        public Task PlaceOrderAsync(int orderId, OrderRequest request, CancellationToken ct = default)
        {
            OnPlaceOrder?.Invoke(this, orderId, request);
            return Task.CompletedTask;
        }

        public Task CancelOrderAsync(int orderId, CancellationToken ct = default)
        {
            OnCancelOrder?.Invoke(this, orderId);
            return Task.CompletedTask;
        }

        public int ReserveAccountSummaryRequestId() => Interlocked.Increment(ref _nextRequestId);

        public void RequestAccountSummary(int requestId) =>
            OnRequestAccountSummary?.Invoke(this, requestId);

        public void CancelAccountSummary(int requestId)
        {
        }

        public void RequestPositions() => OnRequestPositions?.Invoke(this);

        public void CancelPositions()
        {
        }

        public void RequestOpenOrders() => OnRequestOpenOrders?.Invoke(this);

        public void RaiseNextValidId(int orderId) => NextValidIdReceived?.Invoke(this, orderId);
        public void RaiseOrderStatus(IBOrderStatusUpdate update) => OrderStatusReceived?.Invoke(this, update);
        public void RaiseOpenOrder(IBOpenOrderUpdate update) => OpenOrderReceived?.Invoke(this, update);
        public void RaiseExecution(IBExecutionUpdate update) => ExecutionDetailsReceived?.Invoke(this, update);
        public void RaisePosition(IBPositionUpdate update) => PositionReceived?.Invoke(this, update);
        public void RaisePositionsCompleted() => PositionsCompleted?.Invoke(this, EventArgs.Empty);
        public void RaiseOpenOrdersCompleted() => OpenOrdersCompleted?.Invoke(this, EventArgs.Empty);
        public void RaiseAccountSummary(IBAccountSummaryUpdate update) => AccountSummaryReceived?.Invoke(this, update);
        public void RaiseAccountSummaryCompleted(int requestId) => AccountSummaryCompleted?.Invoke(this, requestId);
        public void RaiseError(IBApiError error) => ErrorOccurred?.Invoke(this, error);
        public void RaiseManagedAccounts(string accounts) =>
            ManagedAccountsReceived?.Invoke(this, accounts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        public void RaiseConnectionLost() => ConnectionLost?.Invoke(this, EventArgs.Empty);

        // A loss the client does not restore on its own: the transport is down until reconnected.
        public void DropTransport()
        {
            IsConnected = false;
            RaiseConnectionLost();
        }
        public void RaiseConnectionRestored() => ConnectionRestored?.Invoke(this, EventArgs.Empty);

        public void Dispose()
        {
        }
    }
}
