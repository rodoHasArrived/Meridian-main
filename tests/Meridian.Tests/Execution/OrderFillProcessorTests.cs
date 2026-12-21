using System.Threading.Channels;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Models;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;
using ExecutionMode = Meridian.Execution.Sdk.ExecutionMode;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed partial class OrderFillProcessorTests
{
    [Fact]
    public async Task ReplayedCumulativeAverage_RetriesTheOriginalDerivedIncrementAfterHandoffFailure()
    {
        var order = CreateOrder("average-replay");
        var average = CreateReport(order.OrderId) with { FillPriceIsCumulativeAverage = true, FillPrice = 165m };
        var derived = average with { FillPriceIsCumulativeAverage = false, FillPrice = 175m };
        var publisher = new RecordingPublisher();
        var processor = CreateProcessor(order, new FailFirstPortfolioRead(), publisher, null, out _);

        await Assert.ThrowsAsync<AccountingHandoffException>(
            () => processor.ProcessAsync(null, derived, 4m, order, average));
        Assert.Equal(6m, Assert.Single(processor.GetExposureReservations()).Quantity);
        await processor.ProcessAsync(null, average, 10m, order);
        await processor.ProcessAsync(null, average, 10m, order);

        var trade = Assert.Single(publisher.Events);
        Assert.Equal(6m, trade.FilledQuantity);
        Assert.Equal(1_050m, trade.GrossValue);
        Assert.Empty(processor.GetIncompleteOrderIds());
    }

    [Fact]
    public void ConcurrentIdenticalAcknowledgementAndStreamReport_ReserveOnceUntilBothRelease()
    {
        var order = CreateOrder("concurrent-fill");
        var processor = CreateProcessor(order, new PaperTradingPortfolio(100_000m), new RecordingPublisher(), null, out _);
        var report = CreateReport(order.OrderId);
        processor.ReservePending(report);
        processor.ReservePending(report with { });
        Assert.Single(processor.GetExposureReservations());
        processor.ReleasePending(report);
        Assert.Single(processor.GetExposureReservations());
        Assert.Contains(order.OrderId, processor.GetIncompleteOrderIds());
        processor.ReleasePending(report);
        Assert.Empty(processor.GetExposureReservations());
        Assert.Empty(processor.GetIncompleteOrderIds());
    }

    [Fact]
    public async Task PortfolioFailure_KeepsPreciseExposureAndOwnershipUntilApplicationSucceeds()
    {
        var order = CreateOrder("partially-applied") with
        {
            Quantity = 7m,
            FilledQuantity = 7m,
            ContractMultiplier = 100m,
            StrategyId = "strategy-a",
            RunId = "run-a"
        };
        var report = CreateReport(order.OrderId);
        var portfolio = new FailFirstPortfolioRead();
        var publisherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublisher = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new RecordingPublisher
        {
            OnPublishAsync = async _ =>
            {
                publisherStarted.TrySetResult();
                await releasePublisher.Task;
            }
        };
        var processor = CreateProcessor(order, portfolio, publisher, null, out _);
        processor.ReservePending(report);
        Assert.Equal(10m, Assert.Single(processor.GetExposureReservations()).Quantity);

        var failure = await Assert.ThrowsAsync<AccountingHandoffException>(
            () => processor.ProcessAsync(null, report, previousFilledQuantity: 3m, acceptedOrder: order));
        Assert.Same(portfolio.Failure, failure.InnerException);
        processor.ReleasePending(report);

        var reservation = Assert.Single(processor.GetExposureReservations());
        Assert.Equal(4m, reservation.Quantity);
        Assert.Equal(order.FundAccountId, reservation.FundAccountId);
        Assert.Equal(order.StrategyId, reservation.StrategyId);
        Assert.Equal(order.RunId, reservation.RunId);
        Assert.Equal(100m, reservation.ContractMultiplier);
        Assert.Contains(order.OrderId, processor.GetIncompleteOrderIds());
        Assert.Empty(publisher.Events);

        // A retry must retain the original fill context if this order ID now refers to a
        // different incarnation.
        var replacement = order with { FundAccountId = Guid.NewGuid(), ContractMultiplier = 1m, StrategyId = "replacement" };
        var retry = processor.ProcessAsync(null, report, previousFilledQuantity: 7m, acceptedOrder: replacement);
        try
        {
            await publisherStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(processor.GetExposureReservations());
            Assert.Contains(order.OrderId, processor.GetIncompleteOrderIds());
            var published = Assert.Single(publisher.Events);
            Assert.Equal(4m, published.FilledQuantity);
            Assert.Equal(60_000m, published.GrossValue);
            Assert.Equal(order.FundAccountId!.Value.ToString("D"), published.FinancialAccountId);
            Assert.Equal("strategy-a", published.StrategyId);
        }
        finally
        {
            releasePublisher.TrySetResult();
            await retry.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Empty(processor.GetIncompleteOrderIds());
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(5, 5)]
    public async Task PublishedFill_CarriesTheCanonicalFillId_WhateverTheAccountOrPriorFilledQuantity(
        int previousFilledQuantity, int incrementQuantity)
    {
        // One broker fill must keep one identity across producer paths and retries: the id is a
        // function of the execution report alone, never of the fund account or of how much of
        // the order had filled before it.
        var report = CreateReport("identity") with
        {
            GatewayOrderId = "gateway-42",
            FilledQuantity = incrementQuantity,
            Timestamp = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero)
        };
        var expected = PaperSessionFillRecord.ComputeCanonicalFillId(report);
        var published = new List<Guid>();

        foreach (var fundAccountId in new[] { Guid.NewGuid(), Guid.NewGuid() })
        {
            var order = CreateOrder("identity") with { FundAccountId = fundAccountId };
            var publisher = new RecordingPublisher();
            var processor = CreateProcessor(order, new PaperTradingPortfolio(100_000m), publisher, null, out _);

            await processor.ProcessAsync(null, report, previousFilledQuantity, order);

            published.Add(Assert.Single(publisher.Events).FillId);
        }

        Assert.All(published, fillId => Assert.Equal(expected, fillId));
    }

    [Fact]
    public async Task OptionFill_StampsTheMultiplierSoReplayRestoresTheSameCash()
    {
        var order = CreateOrder("option-replay") with { Quantity = 2m, FilledQuantity = 2m, ContractMultiplier = 100m };
        var report = CreateReport(order.OrderId) with { OrderQuantity = 2m, FilledQuantity = 2m, FillPrice = 5m };
        var portfolio = new PaperTradingPortfolio(10_000m);
        var store = new RecordingSessionStore();
        await using var persistence = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("option-replay", null, 10_000m));
        var publisher = new RecordingPublisher();
        var processor = CreateProcessor(order, portfolio, publisher, persistence, out _);

        await processor.ProcessAsync(session.SessionId, report, 0m, order);

        await processor.ProcessAsync(session.SessionId, report, 2m, order);

        // 2 contracts x $5 premium x 100 = $1,000 paid.
        Assert.Equal(9_000m, portfolio.Cash);
        Assert.Equal(1_000m, Assert.Single(publisher.Events).GrossValue);
        var stored = Assert.IsType<PaperSessionFillRecord>(store.StoredFill).Fill;
        Assert.Equal(100m, stored.LotMultiplier);
        Assert.Equal(100m, stored.BookedMoneyMultiplier);

        // The stamped report alone must reproduce the economics in a fresh portfolio.
        var replayed = new PaperTradingPortfolio(10_000m);
        replayed.ApplyFill(stored);
        Assert.Equal(portfolio.Cash, replayed.Cash);
    }

    [Fact]
    public async Task FutureFill_IsStampedAsVariationMargin_SoReplayMovesNoNotional()
    {
        var order = CreateOrder("future-open") with { Symbol = "ESZ6", Quantity = 1m, FilledQuantity = 1m };
        var report = CreateReport(order.OrderId) with
        {
            Symbol = "ESZ6",
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 6_000m,
            AssetClass = "Future",
            LotUnitKind = Meridian.Contracts.SecurityMaster.SecurityLotUnitKind.Contracts,
            LotMultiplier = 50m
        };
        var portfolio = new PaperTradingPortfolio(10_000m);
        var store = new RecordingSessionStore();
        await using var persistence = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("future", null, 10_000m));
        var publisher = new RecordingPublisher();
        var processor = CreateProcessor(order, portfolio, publisher, persistence, out _);

        await processor.ProcessAsync(session.SessionId, report, 0m, order);

        Assert.Equal(10_000m, portfolio.Cash);
        var stored = Assert.IsType<PaperSessionFillRecord>(store.StoredFill).Fill;
        Assert.True(stored.BookedVariationMargin);
        Assert.Equal(50m, stored.BookedMoneyMultiplier);
        var trade = Assert.Single(publisher.Events);
        Assert.True(trade.SettlesVariationMargin);
        Assert.Equal(0m, trade.RealizedPnl);

        var replayed = new PaperTradingPortfolio(10_000m);
        replayed.ApplyRecordedFill(stored);
        Assert.Equal(portfolio.Cash, replayed.Cash);
        Assert.True(replayed.GetOpenVariationMargin("ESZ6"));
    }

    [Fact]
    public async Task LegacyFuturePosition_ClosesOnItsNotionalModel_AndIsStampedSo()
    {
        var legacyOpen = CreateReport("legacy-future-open") with
        {
            Symbol = "ESZ6",
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 6_000m,
            AssetClass = "Future",
            LotUnitKind = Meridian.Contracts.SecurityMaster.SecurityLotUnitKind.Contracts,
            LotMultiplier = 50m
        };
        var portfolio = new PaperTradingPortfolio(10_000m);
        portfolio.ApplyRecordedFill(legacyOpen);
        Assert.Equal(4_000m, portfolio.Cash);

        var order = CreateOrder("legacy-future-close") with
        {
            Symbol = "ESZ6",
            Side = OrderSide.Sell,
            Quantity = 1m,
            FilledQuantity = 1m
        };
        var report = legacyOpen with
        {
            OrderId = order.OrderId,
            ClientOrderId = order.OrderId,
            Side = OrderSide.Sell,
            FillPrice = 6_010m
        };
        var store = new RecordingSessionStore();
        await using var persistence = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("legacy-future", null, 10_000m));
        await persistence.RecordFillAsync(session.SessionId, legacyOpen);
        var publisher = new RecordingPublisher();
        var processor = CreateProcessor(order, portfolio, publisher, persistence, out _);

        await processor.ProcessAsync(session.SessionId, report, 0m, order);

        Assert.Equal(10_010m, portfolio.Cash);
        var stored = Assert.IsType<PaperSessionFillRecord>(store.StoredFill).Fill;
        Assert.False(stored.BookedVariationMargin);
        Assert.False(Assert.Single(publisher.Events).SettlesVariationMargin);
    }

    [Fact]
    public async Task ProfitableOptionClose_PublishesGrossValueOnTheSameScaleAsRealizedPnl()
    {
        // Buy 1 contract at $2 (already on the book), then the OMS closes it at $3 on a 100
        // multiplier: $100 realized on $300 proceeds, so the ledger's cost basis is $200. With
        // an unscaled gross value the consumer would compute -$97 and refuse the posting.
        var accountId = Guid.NewGuid();
        var portfolio = new PaperTradingPortfolio(10_000m);
        portfolio.ApplyFill(CreateReport("opening-buy") with
        {
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 2m
        }, ownerAccountId: accountId.ToString("D"), contractMultiplier: 100m);

        var order = CreateOrder("option-close") with
        {
            FundAccountId = accountId,
            Side = OrderSide.Sell,
            Quantity = 1m,
            FilledQuantity = 1m,
            ContractMultiplier = 100m
        };
        var report = CreateReport(order.OrderId) with
        {
            Side = OrderSide.Sell,
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 3m
        };
        var publisher = new RecordingPublisher();
        var processor = CreateProcessor(order, portfolio, publisher, null, out _);

        await processor.ProcessAsync(null, report, previousFilledQuantity: 0m, acceptedOrder: order);

        var trade = Assert.Single(publisher.Events);
        Assert.Equal(100m, trade.ContractMultiplier);
        Assert.Equal(100m, trade.RealizedPnl);
        Assert.Equal(300m, trade.GrossValue);
        Assert.Equal(200m, trade.GrossValue - trade.RealizedPnl);
        var evidence = Assert.IsType<Meridian.Ledger.TradeFillAccountingEvidence>(trade.AccountingEvidence);
        Assert.Equal(200m, evidence.Closing!.CarryingValue);
        Assert.Equal(300m, evidence.Closing.GrossValue);
        Assert.Equal(1m, evidence.Closing.Quantity);
    }

    [Fact]
    public async Task LegacyOneTimesOptionPosition_ClosesAtItsBookedScale_AndReplaysTheSame()
    {
        // A session restored from records written before premiums were scaled holds the
        // option at 1x even though its report carries the Security Master multiplier. The OMS
        // close must continue at that scale rather than be refused as a multiplier mismatch
        // (which would also leave an unreplayable record behind).
        var legacyOpen = CreateReport("legacy-open") with
        {
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 2m,
            AssetClass = "Option",
            LotUnitKind = Meridian.Contracts.SecurityMaster.SecurityLotUnitKind.Contracts,
            LotMultiplier = 100m
        };
        var portfolio = new PaperTradingPortfolio(10_000m);
        portfolio.ApplyRecordedFill(legacyOpen);
        Assert.Equal(9_998m, portfolio.Cash);

        var order = CreateOrder("legacy-close") with
        {
            Side = OrderSide.Sell,
            Quantity = 1m,
            FilledQuantity = 1m,
            ContractMultiplier = 100m
        };
        var report = CreateReport(order.OrderId) with
        {
            Side = OrderSide.Sell,
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 3m
        };
        var store = new RecordingSessionStore();
        await using var persistence = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("legacy", null, 10_000m));
        // The session's durable history holds the legacy open, as a restored session would.
        await persistence.RecordFillAsync(session.SessionId, legacyOpen);
        var publisher = new RecordingPublisher();
        var processor = CreateProcessor(order, portfolio, publisher, persistence, out _);

        await processor.ProcessAsync(session.SessionId, report, 0m, order);

        Assert.Equal(10_001m, portfolio.Cash);
        Assert.Equal(1m, portfolio.RealisedPnl);
        // Flat; the entry can remain listed because the close is attributed to the order's
        // fund while the legacy open had no owner, which is existing attribution behaviour.
        Assert.All(portfolio.Positions.Values, position => Assert.Equal(0m, position.ExactQuantity));
        var stored = Assert.IsType<PaperSessionFillRecord>(store.StoredFill).Fill;
        Assert.Equal(1m, stored.BookedMoneyMultiplier);
        var trade = Assert.Single(publisher.Events);
        Assert.Equal(1m, trade.ContractMultiplier);
        Assert.Equal(3m, trade.GrossValue);

        var replayed = new PaperTradingPortfolio(10_000m);
        replayed.ApplyRecordedFill(legacyOpen);
        replayed.ApplyRecordedFill(stored);
        Assert.Equal(portfolio.Cash, replayed.Cash);

        // Reopening after the close must use the contract scale, not the flat entry's legacy 1x:
        // the entry survives only for the orphaned owner tally and holds nothing.
        var reopenOrder = CreateOrder("legacy-reopen") with
        {
            Quantity = 1m,
            FilledQuantity = 1m,
            ContractMultiplier = 100m
        };
        var reopenReport = CreateReport(reopenOrder.OrderId) with
        {
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 3m
        };
        var reopenProcessor = CreateProcessor(reopenOrder, portfolio, new RecordingPublisher(), persistence, out _);

        await reopenProcessor.ProcessAsync(session.SessionId, reopenReport, 0m, reopenOrder);

        Assert.Equal(10_001m - 300m, portfolio.Cash);
        var reopenStored = Assert.IsType<PaperSessionFillRecord>(store.StoredFill).Fill;
        Assert.Equal(100m, reopenStored.BookedMoneyMultiplier);
        replayed.ApplyRecordedFill(reopenStored);
        Assert.Equal(portfolio.Cash, replayed.Cash);
    }

    [Fact]
    public async Task Retry_AfterSessionAndSubscriberFailures_DoesNotRepeatCompletedStages()
    {
        var order = CreateOrder("staged-retry");
        var report = CreateReport(order.OrderId);
        var portfolio = new PaperTradingPortfolio(10_000m);
        var publisher = new RecordingPublisher();
        var store = new RecordingSessionStore { FailFirstClaim = true };
        await using var persistence = new PaperSessionPersistenceService(
            NullLogger<PaperSessionPersistenceService>.Instance, store);
        var session = await persistence.CreateSessionAsync(new CreatePaperSessionDto("retry", null, 10_000m));
        var processor = CreateProcessor(order, portfolio, publisher, persistence, out var hub);
        await using var subscriber = hub.Subscribe(1, "retry-subscriber",
            (_, _, _) => throw new IOException("Subscriber recovery is unavailable."));
        try
        {
            var occupying = CreateReport("occupying");
            await hub.PublishAsync(occupying, new ExecutionReportHub.DeliveryCheckpoint());
            Assert.True(hub.Observer.TryRead(out _));

            var sessionFailure = await Assert.ThrowsAsync<AccountingHandoffException>(
                () => processor.ProcessAsync(session.SessionId, report, 0m, order));

            Assert.Equal("Session claim is unavailable.", sessionFailure.InnerException!.Message);
            Assert.Equal(8_500m, portfolio.Cash);
            Assert.Single(publisher.Events);
            Assert.Equal(1, store.ClaimAttempts);
            Assert.Equal(0, persistence.GetSession(session.SessionId)!.FillCount);
            Assert.Contains(order.OrderId, processor.GetIncompleteOrderIds());
            Assert.False(hub.Observer.TryRead(out _));

            var deliveryFailure = await Assert.ThrowsAsync<AccountingHandoffException>(
                () => processor.ProcessAsync("replacement-session", report, 10m, order));

            Assert.Equal("Subscriber recovery is unavailable.", deliveryFailure.InnerException!.Message);
            Assert.Equal(8_500m, portfolio.Cash);
            Assert.Single(publisher.Events);
            Assert.Equal(2, store.ClaimAttempts);
            Assert.Equal(1, store.Acknowledgments);
            Assert.Equal(1, persistence.GetSession(session.SessionId)!.FillCount);
            Assert.Contains(order.OrderId, processor.GetIncompleteOrderIds());
            Assert.Empty(processor.GetExposureReservations());
            Assert.False(hub.Observer.TryRead(out _));
            Assert.True(subscriber.Reports.TryRead(out var occupyingDelivery));
            Assert.Same(occupying, occupyingDelivery);

            await processor.ProcessAsync(session.SessionId, report, 10m, order);
            await processor.ProcessAsync(session.SessionId, report, 10m, order);

            Assert.Equal(8_500m, portfolio.Cash);
            var position = Assert.IsType<ExecutionPosition>(Assert.Single(portfolio.Positions).Value);
            Assert.Equal(10m, position.ExactQuantity);
            var account = portfolio.GetAccount(PaperTradingPortfolio.DefaultAccountId)!;
            var accountPosition = Assert.IsType<ExecutionPosition>(Assert.Single(account.Positions).Value);
            Assert.Equal(10m, accountPosition.OwnerQuantities[order.FundAccountId!.Value.ToString("D")]);
            Assert.Single(publisher.Events);
            Assert.Equal(2, store.ClaimAttempts);
            Assert.Equal(1, store.Acknowledgments);
            Assert.Equal(1, persistence.GetSession(session.SessionId)!.FillCount);
            Assert.Empty(processor.GetIncompleteOrderIds());
            Assert.True(subscriber.Reports.TryRead(out var delivery));
            Assert.Equal(report with { AccountingFillId = publisher.Events.Single().FillId }, delivery);
            Assert.False(subscriber.Reports.TryRead(out _));
            Assert.True(hub.Observer.TryRead(out var observation));
            Assert.Same(delivery, observation);
            Assert.False(hub.Observer.TryRead(out _));
        }
        finally
        {
            // A failed assertion must survive cleanup: the deliberately failing recovery
            // handler would otherwise throw again while disposal abandons a buffered report.
            while (subscriber.Reports.TryRead(out _))
            {
            }
        }
    }

    [Fact]
    public async Task RetentionPressure_KeepsIncompleteFilledOrderAndItsOwnershipContext()
    {
        var fundAccountId = Guid.NewGuid();
        var gateway = new FillGateway();
        var publisher = new RecordingPublisher
        {
            OnPublishAsync = fill => fill.OrderId == "incomplete"
                ? Task.FromException(new IOException("Accounting is temporarily unavailable."))
                : Task.CompletedTask
        };
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(100_000m),
            tradeEventPublisher: publisher,
            options: new OrderManagementSystemOptions { MaxRetainedOrders = 1 });
        await oms.StartAsync();

        var incomplete = await oms.PlaceOrderAsync(Request("incomplete", fundAccountId) with
        {
            Quantity = 2m,
            LimitPrice = 5m,
            OptionContract = new OptionContractIdentity { Multiplier = "100" }
        });
        Assert.False(incomplete.Success);
        Assert.NotNull(incomplete.OrderState);
        Assert.Equal(OrderStatus.Filled, incomplete.OrderState.Status);
        var completedOne = await oms.PlaceOrderAsync(Request("completed-one", null) with { Symbol = "MSFT" });
        Assert.True(completedOne.Success, completedOne.ErrorMessage);
        var completedTwo = await oms.PlaceOrderAsync(Request("completed-two", null) with { Symbol = "GOOG" });
        Assert.True(completedTwo.Success, completedTwo.ErrorMessage);

        var retained = Assert.IsType<OrderState>(oms.GetOrder("incomplete"));
        Assert.Equal(OrderStatus.Filled, retained.Status);
        Assert.Equal(fundAccountId, retained.FundAccountId);
        Assert.Equal("retention-strategy", retained.StrategyId);
        Assert.Equal(100m, retained.ContractMultiplier);
        Assert.Null(oms.GetOrder("completed-one"));

        publisher.OnPublishAsync = null;
        await gateway.PublishAsync(gateway.Reports["incomplete"]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ExecutionReport delivered;
        do
        {
            delivered = await oms.ExecutionReports.ReadAsync(timeout.Token);
        }
        while (delivered.OrderId != "incomplete");

        var attempts = publisher.Events.Where(fill => fill.OrderId == "incomplete").ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.Same(attempts[0], attempts[1]);
        Assert.Equal(fundAccountId.ToString("D"), attempts[1].FinancialAccountId);
        Assert.Equal(1_000m, attempts[1].GrossValue);
    }

    [Fact]
    public async Task LateReportForLocallyRejectedOrder_CannotBookToTheRequestedAccount()
    {
        var requestedAccount = Guid.NewGuid();
        var risk = RiskValidatorSubstitute.Create();
        risk.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(RiskValidationResult.Rejected("Synthetic risk refusal"));
        var gateway = new FillGateway();
        var publisher = new RecordingPublisher();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            riskValidator: risk, portfolioState: new PaperTradingPortfolio(10_000m), tradeEventPublisher: publisher);
        await oms.StartAsync();

        var rejected = await oms.PlaceOrderAsync(Request("refused", requestedAccount));
        Assert.False(rejected.Success);
        Assert.Equal(requestedAccount, oms.GetOrder("refused")!.FundAccountId);
        Assert.Empty(gateway.Reports);

        await gateway.PublishAsync(CreateReport("refused"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await oms.ExecutionReports.ReadAsync(timeout.Token);

        Assert.Null(Assert.Single(publisher.Events).FinancialAccountId);
    }

    [Fact]
    public async Task ChildFill_UsesParentAccountSecurityAndMultiplierThroughBrokerAlias()
    {
        var accountId = Guid.NewGuid();
        var securityId = Guid.NewGuid();
        var gateway = new FillGateway
        {
            ChildOrder = new BrokerOrder
            {
                OrderId = "child-broker",
                ClientOrderId = "child-client",
                Symbol = "AAPL",
                Side = OrderSide.Sell,
                Type = OrderType.Limit,
                Quantity = 2m,
                Status = OrderStatus.Accepted
            }
        };
        var portfolio = new PaperTradingPortfolio(10_000m);
        var publisher = new RecordingPublisher();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: portfolio, tradeEventPublisher: publisher);
        await oms.StartAsync();

        var parent = await oms.PlaceOrderAsync(Request("parent", accountId) with
        {
            Quantity = 2m,
            LimitPrice = 5m,
            SecurityId = securityId,
            OptionContract = new OptionContractIdentity { Multiplier = "100" }
        });
        Assert.True(parent.Success, parent.ErrorMessage);
        var child = Assert.IsType<OrderState>(oms.GetOrder("child-client"));
        Assert.Equal(accountId, child.FundAccountId);
        Assert.Equal(securityId, child.SecurityId);
        Assert.Equal(100m, child.ContractMultiplier);

        await gateway.PublishAsync(CreateReport("child-broker") with
        {
            ClientOrderId = null,
            Side = OrderSide.Sell,
            OrderQuantity = 2m,
            FilledQuantity = 2m,
            FillPrice = 6m
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ExecutionReport delivered;
        do
        {
            delivered = await oms.ExecutionReports.ReadAsync(timeout.Token);
        }
        while (delivered.ClientOrderId != "child-client");

        var childFill = Assert.Single(publisher.Events, fill => fill.OrderId == "child-client");
        Assert.Equal(securityId, delivered.SecurityId);
        Assert.Equal(accountId.ToString("D"), childFill.FinancialAccountId);
        Assert.Equal(1_200m, childFill.GrossValue);
        Assert.Equal(200m, childFill.RealizedPnl);
        Assert.Equal(10_200m, portfolio.Cash);
    }

    [Theory]
    [InlineData("912797AB1", true)]
    [InlineData("", true)]
    [InlineData("AAPL", false)]
    public async Task ChildFill_InheritsBondPricingOnlyForTheParentsInstrument(string legSymbol, bool expectedPercentOfPar)
    {
        const string bond = "912797AB1";
        var gateway = new FillGateway
        {
            ChildOrder = new BrokerOrder
            {
                OrderId = "exit-broker",
                ClientOrderId = "exit",
                Symbol = legSymbol,
                Side = OrderSide.Sell,
                Type = OrderType.Limit,
                Quantity = 100_000m,
                Status = OrderStatus.Accepted
            }
        };
        var publisher = new RecordingPublisher();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            tradeEventPublisher: publisher);
        await oms.StartAsync();
        var parent = await oms.PlaceOrderAsync(Request("entry", null) with
        {
            Symbol = bond,
            Quantity = 100_000m,
            LimitPrice = 101.25m,
            Metadata = new Dictionary<string, string> { ["asset_class"] = "treasury" }
        });
        Assert.True(parent.Success, parent.ErrorMessage);

        await gateway.PublishAsync(CreateReport("exit-broker") with
        {
            ClientOrderId = null,
            Symbol = string.IsNullOrEmpty(legSymbol) ? bond : legSymbol,
            Side = OrderSide.Sell,
            OrderQuantity = 100_000m,
            FilledQuantity = 100_000m,
            FillPrice = 101.25m
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ExecutionReport delivered;
        do
        {
            delivered = await oms.ExecutionReports.ReadAsync(timeout.Token);
        }
        while (delivered.ClientOrderId != "exit");

        var fill = Assert.Single(publisher.Events, e => e.OrderId == "exit");
        Assert.Equal(expectedPercentOfPar, delivered.UsesFaceValuePercentageOfPar);
        Assert.Equal(expectedPercentOfPar ? 101_250m : 10_125_000m, fill.GrossValue);
    }

    private static OrderFillProcessor CreateProcessor(
        OrderState order,
        IPortfolioState? portfolio,
        RecordingPublisher? publisher,
        PaperSessionPersistenceService? persistence,
        out ExecutionReportHub hub)
    {
        var context = new OrderFillContext(
            new Dictionary<string, OrderState> { [order.OrderId] = order });
        hub = new ExecutionReportHub(new OrderManagementSystemOptions(), () => "fill-test", null,
            NullLogger.Instance, new ExecutionFailureState(NullLogger.Instance));
        return new OrderFillProcessor(context, portfolio, persistence,
            new AccountingHandoffCoordinator(publisher, null, NullLogger.Instance), hub,
            new OrderExecutionAudit(null, () => "fill-test", NullLogger.Instance), NullLogger.Instance);
    }

    private static OrderState CreateOrder(string orderId) => new()
    {
        OrderId = orderId,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = 10m,
        FilledQuantity = 10m,
        Status = OrderStatus.Filled,
        FundAccountId = Guid.NewGuid(),
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static ExecutionReport CreateReport(string orderId) => new()
    {
        OrderId = orderId,
        ClientOrderId = orderId,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        OrderStatus = OrderStatus.Filled,
        ReportType = ExecutionReportType.Fill,
        OrderQuantity = 10m,
        FilledQuantity = 10m,
        FillPrice = 150m,
        Timestamp = DateTimeOffset.UtcNow
    };

    private static OrderRequest Request(string orderId, Guid? accountId) => new()
    {
        ClientOrderId = orderId,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = 10m,
        FundAccountId = accountId,
        StrategyId = "retention-strategy"
    };

    private sealed class FailFirstPortfolioRead : IPortfolioState
    {
        private int _reads;
        public IOException Failure { get; } = new("Portfolio view is temporarily unavailable.");
        public decimal Cash => ++_reads == 1 ? throw Failure : 10_000m;
        public decimal PortfolioValue => Cash;
        public decimal UnrealisedPnl => 0m;
        public decimal RealisedPnl => 0m;
        public IReadOnlyDictionary<string, IPosition> Positions { get; } = new Dictionary<string, IPosition>();
    }

    private sealed class RecordingPublisher : ITradeEventPublisher
    {
        public List<TradeExecutedEvent> Events { get; } = [];
        public Func<TradeExecutedEvent, Task>? OnPublishAsync { get; set; }
        public void Publish(TradeExecutedEvent tradeEvent) => throw new NotSupportedException();
        public Task PublishAsync(TradeExecutedEvent tradeEvent)
        {
            Events.Add(tradeEvent);
            return OnPublishAsync?.Invoke(tradeEvent) ?? Task.CompletedTask;
        }
    }

    private sealed class FillGateway : IExecutionGateway, IExecutionGatewayModeProvider, IFaceValueOrderSizingGateway
    {
        private readonly Channel<ExecutionReport> _stream = Channel.CreateUnbounded<ExecutionReport>();
        public Dictionary<string, ExecutionReport> Reports { get; } = [];
        public BrokerOrder? ChildOrder { get; init; }
        public bool UsesFaceValuePercentageOfPar(OrderRequest request) => request.Metadata?.GetValueOrDefault("asset_class") == "treasury";
        public string GatewayId => "fill-test";
        public bool IsConnected => true;
        public ExecutionMode ExecutionMode => ExecutionMode.Paper;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            var report = CreateReport(request.ClientOrderId!) with
            {
                Symbol = request.Symbol,
                OrderQuantity = request.Quantity,
                FilledQuantity = request.Quantity,
                FillPrice = request.LimitPrice ?? 150m,
                ChildOrders = ChildOrder is null ? null : [ChildOrder]
            };
            Reports[report.OrderId] = report;
            return Task.FromResult(report);
        }
        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default)
            => _stream.Reader.ReadAllAsync(ct);
        public ValueTask PublishAsync(ExecutionReport report) => _stream.Writer.WriteAsync(report);
    }

    private sealed class RecordingSessionStore : IPaperSessionStore
    {
        public bool FailFirstClaim { get; init; }
        public int ClaimAttempts { get; private set; }
        public int Acknowledgments { get; private set; }
        private PaperSessionFillRecord? _fill;
        public PaperSessionFillRecord? StoredFill => _fill;

        public Task<PaperSessionFillAppendResult> TryAppendFillAsync(
            string sessionId, PaperSessionFillRecord record, CancellationToken ct = default)
        {
            ClaimAttempts++;
            if (FailFirstClaim && ClaimAttempts == 1)
                throw new IOException("Session claim is unavailable.");
            record.Validate();
            _fill = record;
            return Task.FromResult(new PaperSessionFillAppendResult(PaperSessionFillAppendStatus.Added));
        }

        public Task MarkFillAppliedAsync(string sessionId, Guid fillId, string canonicalHash, CancellationToken ct = default)
        {
            Assert.Equal(_fill!.FillId, fillId);
            Assert.Equal(_fill.CanonicalHash, canonicalHash);
            Acknowledgments++;
            return Task.CompletedTask;
        }

        public Task SaveSessionMetadataAsync(PersistedSessionRecord record, CancellationToken ct = default) => Task.CompletedTask;
        public Task AppendFillAsync(string sessionId, ExecutionReport fill, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AppendOrderUpdateAsync(string sessionId, OrderState order, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveLedgerJournalAsync(string sessionId, IReadOnlyList<PersistedJournalEntryDto> entries, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<IReadOnlyList<PersistedSessionRecord>> LoadAllSessionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PersistedSessionRecord>>([]);
        public Task<IReadOnlyList<ExecutionReport>> LoadFillsAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ExecutionReport>>([]);
        public Task<IReadOnlyList<OrderState>> LoadOrderHistoryAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OrderState>>([]);
        public Task<IReadOnlyList<PersistedJournalEntryDto>> LoadLedgerJournalAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PersistedJournalEntryDto>>([]);
    }
}
