using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Booking-side percent-of-par scaling for fixed-income fills. Pre-trade risk has always
/// measured a face-value order at <c>quantity × price / 100</c>; these tests pin that the
/// paper book and the accounting handoff move the same dollars the risk gate approved —
/// 100,000 face at 101.25 books $101,250, not $10,125,000.
/// </summary>
public sealed class FixedIncomeFillBookingTests
{
    [Fact]
    public void TradeExecutedEvent_FaceValueFill_ScalesGrossValueToParFraction()
    {
        var evt = new TradeExecutedEvent(
            FillId: Guid.NewGuid(),
            OrderId: "bond-1",
            Symbol: "912797AB1",
            Side: OrderSide.Buy,
            FilledQuantity: 100_000m,
            FillPrice: 101.25m,
            Commission: 0m,
            RealizedPnl: 0m,
            NewCash: 0m,
            OccurredAt: DateTimeOffset.UtcNow,
            FinancialAccountId: null,
            UsesFaceValuePercentageOfPar: true);

        evt.GrossValue.Should().Be(101_250m);
    }

    [Fact]
    public void TradeExecutedEvent_WithoutFaceValueMarker_KeepsRawQuantityTimesPrice()
    {
        var evt = new TradeExecutedEvent(
            Guid.NewGuid(), "ord-1", "AAPL", OrderSide.Buy,
            100m, 150m, 0m, 0m, 85_000m, DateTimeOffset.UtcNow);

        evt.UsesFaceValuePercentageOfPar.Should().BeFalse();
        evt.GrossValue.Should().Be(15_000m);
    }

    [Fact]
    public void ApplyFill_FaceValueBuy_BooksParScaledCashAndCostBasis()
    {
        var portfolio = new PaperTradingPortfolio(200_000m);

        portfolio.ApplyFill(
            FillReport("912797AB1", OrderSide.Buy, quantity: 100_000m, price: 101.25m),
            ownerAccountId: null,
            usesFaceValuePercentageOfPar: true);

        portfolio.Cash.Should().Be(200_000m - 101_250m,
            "a bond fill must charge the par-scaled notional, not face × quoted price");
        var position = portfolio.Positions["912797AB1"];
        position.Quantity.Should().Be(100_000L, "position quantity stays in face-value units");
        position.AverageCostBasis.Should().Be(1.0125m,
            "cost basis is held in dollars per unit of face once the clean price is scaled");
    }

    [Fact]
    public void ApplyFill_FaceValueBuy_ExposesAPercentOfParMarkQuotation()
    {
        // The book holds cost per unit of face; readers that value the position at a live quote
        // must know that quote is a percentage of par.
        var portfolio = new PaperTradingPortfolio(200_000m);
        portfolio.ApplyFill(
            FillReport("912797AB1", OrderSide.Buy, quantity: 100_000m, price: 101.25m),
            ownerAccountId: null,
            usesFaceValuePercentageOfPar: true);
        portfolio.ApplyFill(
            FillReport("AAPL", OrderSide.Buy, quantity: 10m, price: 150m),
            ownerAccountId: null);

        var bond = portfolio.Positions["912797AB1"];
        bond.MarkQuotation.Should().Be(PositionPriceQuotation.PercentOfPar);
        PositionPriceQuotations.ToUnitPrice(101.75m, bond.MarkQuotation).Should().Be(1.0175m);
        portfolio.Positions["AAPL"].MarkQuotation.Should().Be(PositionPriceQuotation.PerUnit);
    }

    [Fact]
    public void ApplyFill_FaceValueRoundTrip_RealisesParScaledPnl()
    {
        var portfolio = new PaperTradingPortfolio(200_000m);

        portfolio.ApplyFill(
            FillReport("912797AB1", OrderSide.Buy, quantity: 100_000m, price: 101.25m),
            ownerAccountId: null,
            usesFaceValuePercentageOfPar: true);
        portfolio.ApplyFill(
            FillReport("912797AB1", OrderSide.Sell, quantity: 100_000m, price: 102.25m),
            ownerAccountId: null,
            usesFaceValuePercentageOfPar: true);

        portfolio.RealisedPnl.Should().Be(1_000m,
            "a one-point move on 100,000 face is $1,000, not $100,000");
        portfolio.Cash.Should().Be(201_000m);
    }

    [Fact]
    public async Task PlaceOrderAsync_FaceValueOrder_PublishesParScaledAccountingEvent()
    {
        var portfolio = new PaperTradingPortfolio(200_000m);
        var publisher = new RecordingTradeEventPublisher();
        using var oms = new OrderManagementSystem(
            new FaceValuePaperGateway(),
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio,
            tradeEventPublisher: publisher);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "912797AB1",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 100_000m,
            LimitPrice = 101.25m,
            ClientOrderId = "FACE-VALUE-FILL-1",
            Metadata = new Dictionary<string, string> { ["asset_class"] = "treasury" }
        });

        result.Success.Should().BeTrue();
        portfolio.Cash.Should().Be(200_000m - 101_250m,
            "the paper book must move the notional the pre-trade rails measured");

        var tradeEvent = publisher.AcceptedEvents.Should().ContainSingle().Subject;
        tradeEvent.UsesFaceValuePercentageOfPar.Should().BeTrue(
            "the gateway-resolved sizing semantics must reach accounting consumers");
        tradeEvent.GrossValue.Should().Be(101_250m);
        tradeEvent.NewCash.Should().Be(200_000m - 101_250m);
    }

    [Fact]
    public async Task PlaceOrderAsync_EquityOrderOnFaceValueGateway_KeepsRawBooking()
    {
        var portfolio = new PaperTradingPortfolio(200_000m);
        var publisher = new RecordingTradeEventPublisher();
        using var oms = new OrderManagementSystem(
            new FaceValuePaperGateway(),
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio,
            tradeEventPublisher: publisher);
        await oms.StartAsync();

        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            LimitPrice = 150m,
            ClientOrderId = "EQUITY-FILL-1"
        });

        result.Success.Should().BeTrue();
        portfolio.Cash.Should().Be(198_500m);
        var tradeEvent = publisher.AcceptedEvents.Should().ContainSingle().Subject;
        tradeEvent.UsesFaceValuePercentageOfPar.Should().BeFalse();
        tradeEvent.GrossValue.Should().Be(1_500m);
    }

    [Fact]
    public async Task ReusedTerminalClientOrderId_UsesOnlyTheNewOrdersEconomics()
    {
        var accountId = Guid.NewGuid();
        var portfolio = new PaperTradingPortfolio(200_000m);
        var publisher = new RecordingTradeEventPublisher();
        await using var oms = new OrderManagementSystem(new FaceValuePaperGateway(),
            NullLogger<OrderManagementSystem>.Instance, portfolioState: portfolio, tradeEventPublisher: publisher);
        await oms.StartAsync();

        var bond = new OrderRequest
        {
            Symbol = "912797AB1",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 100_000m,
            LimitPrice = 101.25m,
            ClientOrderId = "reuse",
            FundAccountId = accountId,
            Metadata = new Dictionary<string, string> { ["asset_class"] = "treasury" }
        };
        (await oms.PlaceOrderAsync(bond)).Success.Should().BeTrue();
        (await oms.PlaceOrderAsync(bond with
        {
            Symbol = "AAPL",
            Quantity = 10m,
            LimitPrice = 150m,
            FundAccountId = null,
            Metadata = null
        })).Success.Should().BeTrue();

        var events = publisher.AcceptedEvents.ToArray();
        events.Should().HaveCount(2);
        events[0].FinancialAccountId.Should().Be(accountId.ToString("D"));
        events[0].GrossValue.Should().Be(101_250m);
        events[1].FinancialAccountId.Should().BeNull();
        events[1].UsesFaceValuePercentageOfPar.Should().BeFalse();
        events[1].GrossValue.Should().Be(1_500m);
        portfolio.Cash.Should().Be(97_250m);
    }

    [Fact]
    public async Task OptionRoundTrip_PublishesGrossValueInTheSameMoneyTermsAsRealizedPnl()
    {
        // The portfolio books option cash and realized P&L with the contract multiplier, so the
        // accounting handoff must too: otherwise a profitable sale publishes $50 realized P&L
        // against $3 gross proceeds and the ledger derives a negative cost basis.
        var portfolio = new PaperTradingPortfolio(10_000m);
        var publisher = new RecordingTradeEventPublisher();
        using var oms = new OrderManagementSystem(
            new FaceValuePaperGateway(),
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio,
            tradeEventPublisher: publisher);
        await oms.StartAsync();
        var contract = new OptionContractIdentity
        {
            UnderlyingSymbol = "AAPL",
            ExpirationDate = new DateOnly(2026, 12, 18),
            StrikePrice = 250m,
            Right = "C"
        };

        (await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 2.50m,
            ClientOrderId = "OPTION-BUY-1",
            OptionContract = contract
        })).Success.Should().BeTrue();
        (await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Sell,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 3.00m,
            ClientOrderId = "OPTION-SELL-1",
            OptionContract = contract
        })).Success.Should().BeTrue();

        var events = publisher.AcceptedEvents.ToArray();
        events.Should().HaveCount(2);
        events[0].ContractMultiplier.Should().Be(100m);
        events[0].GrossValue.Should().Be(250m);
        var sale = events[1];
        sale.ContractMultiplier.Should().Be(100m);
        sale.GrossValue.Should().Be(300m);
        sale.RealizedPnl.Should().Be(50m);
        (sale.GrossValue - sale.RealizedPnl).Should().Be(250m,
            "the ledger derives the relieved cost basis as gross proceeds minus realized P&L");
        portfolio.Cash.Should().Be(10_050m);
    }

    [Fact]
    public async Task OptionFill_WithoutGatewayMultiplier_SessionReplayBooksTheSameCashAsTheLiveBook()
    {
        // The gateway stamps no lot multiplier, so the OMS resolves 100 for the option. Session
        // projection and replay apply the persisted report without the OMS context; the
        // multiplier must therefore be stamped on that report, or replay books $2.50 for a
        // contract the live book charged $250 for.
        var sessions = new PaperSessionPersistenceService(NullLogger<PaperSessionPersistenceService>.Instance);
        var session = await sessions.CreateSessionAsync(new CreatePaperSessionDto("strat-options", null, 10_000m));
        var portfolio = new PaperTradingPortfolio(10_000m);
        using var oms = new OrderManagementSystem(
            new FaceValuePaperGateway(),
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio,
            sessionPersistence: sessions);
        await oms.StartAsync();

        (await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 2.50m,
            ClientOrderId = "OPTION-SESSION-BUY-1",
            OptionContract = new OptionContractIdentity
            {
                UnderlyingSymbol = "AAPL",
                ExpirationDate = new DateOnly(2026, 12, 18),
                StrikePrice = 250m,
                Right = "C"
            },
            Metadata = new Dictionary<string, string> { ["sessionId"] = session.SessionId }
        })).Success.Should().BeTrue();

        portfolio.Cash.Should().Be(9_750m);
        var replay = await sessions.ReplaySessionAsync(session.SessionId);
        replay.Should().NotBeNull();
        replay!.Cash.Should().Be(9_750m, "replay must apply the same multiplier the live fill used");
    }

    [Fact]
    public void TradeExecutedEvent_SerializedBeforeTheMultiplierExisted_ReadsAsOne()
    {
        var legacyJson = """
            {"fillId":"0b6f1c9e-35b1-4d8e-9a42-5b1d7a3b2c11","orderId":"EQ-1","symbol":"AAPL","side":"Buy",
             "filledQuantity":10,"fillPrice":150,"commission":0,"realizedPnl":0,"newCash":0,
             "occurredAt":"2026-11-06T00:00:00+00:00"}
            """;

        var restored = System.Text.Json.JsonSerializer.Deserialize(
            legacyJson,
            Meridian.Execution.Serialization.ExecutionJsonContext.Default.TradeExecutedEvent)!;

        restored.ContractMultiplier.Should().Be(1m);
        restored.GrossValue.Should().Be(1_500m);
    }

    [Fact]
    public void ApplyFill_ReportCarriesTheFaceValueStamp_BooksParScaledWithoutACallerFlag()
    {
        // The replay shape: durable session records rehydrate stamped ExecutionReports and
        // apply them with no caller left to supply the classification. The report's own
        // stamp must be sufficient, or a restart reconstructs the book at 100×.
        var portfolio = new PaperTradingPortfolio(200_000m);

        portfolio.ApplyFill(
            FillReport("912797AB1", OrderSide.Buy, quantity: 100_000m, price: 101.25m)
                with
            { UsesFaceValuePercentageOfPar = true });

        portfolio.Cash.Should().Be(200_000m - 101_250m,
            "a replayed stamped fill must book the same par-scaled cash the live fill did");
    }

    [Fact]
    public void FaceValueStamp_RoundTripsThroughTheDurableFillRecord()
    {
        var stamped = FillReport("912797AB1", OrderSide.Buy, quantity: 100_000m, price: 101.25m)
            with
        { UsesFaceValuePercentageOfPar = true };
        var record = PaperSessionFillRecord.Create(
            PaperSessionFillRecord.ComputeCanonicalFillId(stamped), stamped);

        var json = System.Text.Json.JsonSerializer.Serialize(
            record, Meridian.Execution.Serialization.ExecutionJsonContext.Default.PaperSessionFillRecord);
        var rehydrated = System.Text.Json.JsonSerializer.Deserialize(
            json, Meridian.Execution.Serialization.ExecutionJsonContext.Default.PaperSessionFillRecord)!;

        rehydrated.Validate();
        rehydrated.Fill.UsesFaceValuePercentageOfPar.Should().BeTrue(
            "the sizing convention must survive the durable record or replay books 100×");
    }

    [Fact]
    public void FaceValueStamp_IsOmittedFromSerializedPayloadsWhenFalse()
    {
        // Existing durable fill records were hashed over a serialization without this
        // property; a false stamp must therefore not appear in the payload, or every
        // pre-existing record fails canonical hash validation on recovery.
        var plain = FillReport("AAPL", OrderSide.Buy, quantity: 100m, price: 150m);

        var json = System.Text.Json.JsonSerializer.Serialize(
            plain, Meridian.Execution.Serialization.ExecutionJsonContext.Default.ExecutionReport);

        json.Should().NotContainEquivalentOf("usesFaceValuePercentageOfPar");
    }

    [Fact]
    public void UpdateMarketPrice_OnAFaceValuePosition_NormalizesThePercentOfParQuote()
    {
        var portfolio = new PaperTradingPortfolio(200_000m);
        portfolio.ApplyFill(
            FillReport("912797AB1", OrderSide.Buy, quantity: 100_000m, price: 101.25m),
            ownerAccountId: null,
            usesFaceValuePercentageOfPar: true);

        portfolio.UpdateMarketPrice("912797AB1", 102.25m);

        var position = portfolio.Positions["912797AB1"];
        position.UnrealizedPnl.Should().Be(1_000m,
            "a one-point mark move on 100,000 face is $1,000; storing the raw quote would report $10.2M of value");
    }

    [Theory]
    [InlineData("treasury", true)]
    [InlineData("us_treasury", true)]
    [InlineData("corporate", true)]
    [InlineData("corporate_bond", true)]
    [InlineData("us_equity", false)]
    [InlineData("equity", false)]
    public void ProductionPaperGateway_ResolvesFaceValueSizingFromAssetClassMetadata(
        string assetClass,
        bool expected)
    {
        var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);

        gateway.UsesFaceValuePercentageOfPar(new OrderRequest
        {
            Symbol = "912797AB1",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 100_000m,
            LimitPrice = 101.25m,
            Metadata = new Dictionary<string, string> { ["asset_class"] = assetClass }
        }).Should().Be(expected);

        gateway.UsesFaceValuePercentageOfPar(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m
        }).Should().BeFalse("an order with no asset-class metadata routes as ordinary quantity");
    }

    [Fact]
    public async Task PlaceOrderAsync_TreasuryOrder_OnTheProductionPaperGateway_BooksParScaled()
    {
        // The supported paper path end to end: the real gateway resolves the sizing
        // capability, the OMS stamps the fill, and the paper book moves the par-scaled cash.
        var portfolio = new PaperTradingPortfolio(200_000m);
        var publisher = new RecordingTradeEventPublisher();
        var feed = new Meridian.Execution.Adapters.LiveMarketDataCache();
        feed.RecordTrade("912797AB1", new Meridian.Contracts.Domain.Models.Trade(DateTimeOffset.UtcNow, "912797AB1", 101.25m, 100, Meridian.Contracts.Domain.Enums.AggressorSide.Buy, 1));
        var gateway = new PaperTradingGateway(
            NullLogger<PaperTradingGateway>.Instance,
            liveFeed: feed,
            costOptions: new Meridian.Execution.PaperMatching.PaperTradingCostOptions { CommissionRate = 0m });
        using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio,
            tradeEventPublisher: publisher);
        await oms.StartAsync();

        // The market order uses the synthetic feed observation; its caller price hint
        // supplies no execution-price authority.
        var result = await oms.PlaceOrderAsync(new OrderRequest
        {
            Symbol = "912797AB1",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 100_000m,
            LimitPrice = 101.25m,
            ClientOrderId = "TREASURY-PAPER-1",
            Metadata = new Dictionary<string, string> { ["asset_class"] = "treasury" }
        });

        result.Success.Should().BeTrue();
        portfolio.Cash.Should().Be(200_000m - 101_250m,
            "the production paper gateway must exercise the same sizing semantics the live gateway routes");
        var tradeEvent = publisher.AcceptedEvents.Should().ContainSingle().Subject;
        tradeEvent.UsesFaceValuePercentageOfPar.Should().BeTrue();
        tradeEvent.GrossValue.Should().Be(101_250m);

        await gateway.DisposeAsync();
    }

    private static ExecutionReport FillReport(
        string symbol,
        OrderSide side,
        decimal quantity,
        decimal price) => new()
        {
            OrderId = $"{symbol}-{side}",
            ReportType = ExecutionReportType.Fill,
            Symbol = symbol,
            Side = side,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Timestamp = DateTimeOffset.UtcNow
        };

    /// <summary>
    /// Paper gateway that fills at the limit price and, mirroring Alpaca, routes treasury
    /// and corporate orders as face value priced at a percentage of par.
    /// </summary>
    private sealed class FaceValuePaperGateway
        : IExecutionGateway, IExecutionGatewayModeProvider, IFaceValueOrderSizingGateway
    {
        public string GatewayId => "paper";

        public ExecutionMode ExecutionMode => ExecutionMode.Paper;

        public bool IsConnected => true;

        public bool UsesFaceValuePercentageOfPar(OrderRequest request) =>
            request.Metadata is not null
            && request.Metadata.TryGetValue("asset_class", out var assetClass)
            && assetClass is "treasury" or "corporate";

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default) =>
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

    private sealed class RecordingTradeEventPublisher : ITradeEventPublisher
    {
        public ConcurrentQueue<TradeExecutedEvent> AcceptedEvents { get; } = new();

        public void Publish(TradeExecutedEvent tradeEvent) => AcceptedEvents.Enqueue(tradeEvent);
    }
}
