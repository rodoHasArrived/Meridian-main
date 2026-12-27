using System.Collections.Concurrent;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// An order whose terms the broker's gateway declares it does not accept is refused at admission,
/// before risk capacity is reserved and before anything reaches the gateway. Without the check the
/// gateway refuses the order itself after dispatch has been flagged, and an order that was never
/// sent is retained as an uncertain submission awaiting recovery.
/// </summary>
public sealed class BrokerOrderTermsAdmissionTests
{
    private static readonly Guid AccountId = Guid.Parse("bbbbbbbb-1111-4222-8333-444444444444");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-10T15:00:00Z");

    // The four basic order types and four times in force; no short sales, fractions or extended hours.
    private static BrokerageCapabilities CashEquityOnly =>
        BrokerageCapabilities.UsEquity(shortSelling: false, fractional: false, extendedHours: false);

    private static OrderRequest Request(string id) => new()
    {
        ClientOrderId = id,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 10m,
        LimitPrice = 1m,
        FundAccountId = AccountId,
        Metadata = new Dictionary<string, string> { ["runId"] = "run-terms" }
    };

    [Fact]
    public async Task Submit_OrderTypeTheGatewayDoesNotDeclare_IsRefusedBeforeAnyBrokerCall()
    {
        await using var fixture = new Fixture(CashEquityOnly);

        var result = await fixture.SubmitAsync(Request("trailing") with
        {
            Type = OrderType.TrailingStop,
            LimitPrice = null,
            TrailPercent = 2m
        });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be(
            "Terms Test Broker does not accept order type TrailingStop. Accepted: Market, Limit, StopMarket, StopLimit.");
        result.RequiresOrderReconciliation.Should().BeFalse("nothing was sent, so there is no outcome to recover");
        fixture.Broker.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Submit_SameOrderOnAGatewayThatDeclaresNothing_ReachesTheGatewayAndIsLeftUncertain()
    {
        // The hazard the admission check removes: a gateway-side refusal arrives after dispatch
        // was flagged, so the OMS cannot tell it from a lost acknowledgement.
        var undeclared = new BrokerageCapabilities
        {
            SupportedOrderTypes = new HashSet<OrderType>(),
            SupportedTimeInForce = new HashSet<TimeInForce>()
        };
        await using var fixture = new Fixture(undeclared);

        var result = await fixture.SubmitAsync(Request("trailing-undeclared") with
        {
            Type = OrderType.TrailingStop,
            LimitPrice = null,
            TrailPercent = 2m
        });

        result.Success.Should().BeFalse();
        result.RequiresOrderReconciliation.Should().BeTrue();
        fixture.Broker.Submissions.Should().ContainSingle();
        fixture.Oms.GetOrder("trailing-undeclared")!.Status.Should().Be(OrderStatus.PendingNew,
            "the order manager cannot tell the adapter's refusal from a lost acknowledgement");
    }

    [Fact]
    public async Task Submit_ExtendedHoursIntentOnAGatewayWithoutAnExtendedSession_IsRefused()
    {
        await using var fixture = new Fixture(CashEquityOnly);

        var result = await fixture.SubmitAsync(Request("extended") with { SessionIntent = OrderSessionIntent.ExtendedHours });

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Terms Test Broker does not accept extended-hours orders through this connection.");
        fixture.Broker.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Submit_OnAGatewayWhoseDeclarationIsMissing_IsNotRefusedOnTerms()
    {
        await using var fixture = new Fixture(null!);

        var result = await fixture.SubmitAsync(Request("no-declaration"));

        result.Success.Should().BeTrue();
        fixture.Broker.Submissions.Should().ContainSingle();
    }

    [Fact]
    public async Task Submit_OrderWithinEveryDeclaredTerm_IsDispatchedUnchanged()
    {
        await using var fixture = new Fixture(CashEquityOnly);

        var result = await fixture.SubmitAsync(Request("plain") with { TimeInForce = TimeInForce.GoodTilCancelled });

        result.Success.Should().BeTrue();
        fixture.Broker.Submissions.Should().ContainSingle()
            .Which.Should().Match<OrderRequest>(sent =>
                sent.Type == OrderType.Limit && sent.TimeInForce == TimeInForce.GoodTilCancelled && sent.Quantity == 10m);
    }

    [Fact]
    public async Task Preview_ListsEveryTermTheGatewayDoesNotAccept_AndCannotBeSubmitted()
    {
        var service = PreviewService(CashEquityOnly, knownShareInstrument: true);

        var preview = await service.PreviewAsync(Request("preview-refused") with
        {
            Type = OrderType.MarketOnClose,
            LimitPrice = null,
            Quantity = 0.5m,
            SessionIntent = OrderSessionIntent.ExtendedHours
        });

        preview.CanSubmit.Should().BeFalse();
        preview.Checks.Where(check => check.Status == "blocked" && check.Code.StartsWith("BROKER_", StringComparison.Ordinal))
            .Select(check => check.Code)
            .Should().Equal(
                BrokerOrderTerms.OrderTypeCode,
                BrokerOrderTerms.ExtendedHoursCode,
                BrokerOrderTerms.FractionalQuantityCode);
        preview.Checks.Should().NotContain(check => check.Code == "BROKER_ORDER_TERMS_CHECKED");
    }

    [Fact]
    public async Task Preview_TermThatCannotBeChecked_IsAWarningAndDoesNotBlockByItself()
    {
        // Security Master has not classified the instrument, so 0.5 may or may not be a share quantity.
        var service = PreviewService(CashEquityOnly, knownShareInstrument: false);

        var preview = await service.PreviewAsync(Request("preview-unknown") with { Quantity = 0.5m });

        preview.Checks.Should().ContainSingle(check => check.Code == BrokerOrderTerms.FractionalQuantityCode)
            .Which.Status.Should().Be("warning");
        preview.Checks.Should().NotContain(check => check.Status == "blocked" && check.Code.StartsWith("BROKER_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preview_OrderThatStatesItsOwnInstrumentClass_IsNotClassifiedByItsTicker()
    {
        // Security Master holds a US equity under this ticker, but the order says it is something else.
        var service = PreviewService(CashEquityOnly, knownShareInstrument: true);

        var preview = await service.PreviewAsync(Request("preview-stated-class") with
        {
            Quantity = 0.25m,
            Metadata = new Dictionary<string, string> { ["runId"] = "run-terms", ["sec_type"] = "CRYPTO" }
        });

        preview.Checks.Should().ContainSingle(check => check.Code == BrokerOrderTerms.FractionalQuantityCode)
            .Which.Status.Should().Be("warning");
    }

    [Theory]
    [InlineData(OrderCheck.OvernightSession, false, false)]
    [InlineData(OrderCheck.OvernightSession, true, true)]
    [InlineData("SESSION_CHECKED", false, true)] // other extended hours do not need the overnight declaration
    public async Task Submit_OvernightOrder_ReachesOnlyABrokerThatDeclaresOvernightTrading(
        string session, bool declaresOvernight, bool sent)
    {
        var capabilities = BrokerageCapabilities.UsEquity(extendedHours: true) with { SupportsOvernightTrading = declaresOvernight };
        await using var fixture = new Fixture(capabilities, Session(session));

        var result = await fixture.SubmitAsync(Request("overnight") with { SessionIntent = OrderSessionIntent.ExtendedHours });

        result.Success.Should().Be(sent, result.ErrorMessage);
        fixture.Broker.Submissions.Should().HaveCount(sent ? 1 : 0);
        if (!sent)
        {
            result.ErrorMessage.Should().Be(
                "Terms Test Broker does not accept overnight orders through this connection. Extended hours resume at 4:00 AM ET.");
            result.RequiresOrderReconciliation.Should().BeFalse("nothing was sent, so there is no outcome to recover");
        }
    }

    [Theory]
    [InlineData(OrderCheck.EarlyCloseLateSession, false, false)]
    [InlineData(OrderCheck.EarlyCloseLateSession, true, true)]
    [InlineData("SESSION_CHECKED", false, true)] // a full day's after-hours needs only extended hours
    public async Task Submit_EarlyCloseLateSession_ReachesOnlyABrokerThatDeclaresIt(
        string session, bool declaresLateSession, bool sent)
    {
        var capabilities = BrokerageCapabilities.UsEquity(extendedHours: true) with
        {
            SupportsOvernightTrading = true, // overnight support does not imply this session
            SupportsEarlyCloseLateSession = declaresLateSession
        };
        await using var fixture = new Fixture(capabilities, Session(session));

        var result = await fixture.SubmitAsync(Request("early-close") with { SessionIntent = OrderSessionIntent.ExtendedHours });

        result.Success.Should().Be(sent, result.ErrorMessage);
        fixture.Broker.Submissions.Should().HaveCount(sent ? 1 : 0);
        if (!sent)
        {
            result.ErrorMessage.Should().Contain("not confirmed that Terms Test Broker trades from 1:00 PM to 5:00 PM ET");
            result.RequiresOrderReconciliation.Should().BeFalse("nothing was sent, so there is no outcome to recover");
        }
    }

    [Fact]
    public async Task Submit_OvernightOpensBetweenAdmissionAndDispatch_IsStillRefused()
    {
        var policy = Substitute.For<IOrderSessionPolicy>();
        policy.EvaluateAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(
            new OrderCheck("SESSION_CHECKED", "passed", "open"),
            new OrderCheck(OrderCheck.OvernightSession, "passed", "overnight"));
        await using var fixture = new Fixture(BrokerageCapabilities.UsEquity(extendedHours: true), policy);

        var result = await fixture.SubmitAsync(Request("overnight-race") with { SessionIntent = OrderSessionIntent.ExtendedHours });

        result.Success.Should().BeFalse();
        fixture.Broker.Submissions.Should().BeEmpty();
    }

    private static IOrderSessionPolicy Session(string code)
    {
        var policy = Substitute.For<IOrderSessionPolicy>();
        policy.EvaluateAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(new OrderCheck(code, "passed", "Session open."));
        return policy;
    }

    [Fact]
    public async Task Preview_OrderWithinDeclaredTerms_RecordsThatTheTermsWereChecked()
    {
        var service = PreviewService(CashEquityOnly, knownShareInstrument: true);

        var preview = await service.PreviewAsync(Request("preview-accepted"));

        preview.Checks.Should().ContainSingle(check => check.Code == "BROKER_ORDER_TERMS_CHECKED")
            .Which.Status.Should().Be("passed");
        preview.Checks.Should().NotContain(check => check.Code.EndsWith("_NOT_ACCEPTED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preview_GatewayThatIsNotABrokerage_AddsNoBrokerTermRows()
    {
        var service = new OrderPreviewService(Substitute.For<IExecutionGateway>(), Substitute.For<IOrderManager>(),
            Substitute.For<IRiskValidator>(), Prices(), NullLogger<OrderPreviewService>.Instance, clock: new FrozenClock(At));

        var preview = await service.PreviewAsync(Request("preview-simulator") with { Type = OrderType.TrailingStop, TrailPercent = 1m });

        preview.Checks.Should().NotContain(check => check.Code.StartsWith("BROKER_", StringComparison.Ordinal));
    }

    private static OrderPreviewService PreviewService(BrokerageCapabilities capabilities, bool knownShareInstrument)
    {
        var coverage = Substitute.For<IOrderInstrumentCoverageSource>();
        coverage.IsUsdEquityAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(knownShareInstrument);
        return new OrderPreviewService(new RecordingBroker(capabilities), Substitute.For<IOrderManager>(),
            Substitute.For<IRiskValidator>(), Prices(), NullLogger<OrderPreviewService>.Instance,
            clock: new FrozenClock(At), coverage: coverage);
    }

    private static IOrderMarketReferenceSource Prices()
    {
        var prices = Substitute.For<IOrderMarketReferenceSource>();
        prices.GetReference("AAPL", Arg.Any<OrderSide>()).Returns(new OrderMarketReference(1m, At, "test quote"));
        return prices;
    }

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Reports the account as tradable; the account-permission check is not under test.</summary>
    private sealed class Permissions : IOrderAccountPermissionSource
    {
        public OrderAccountPermissions? GetPermissions(Guid fundAccountId, string symbol, string? excludingOrderId = null) =>
            fundAccountId == AccountId ? new(DateTimeOffset.UtcNow, true, false, true, 2, null) : null;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly LiveRunOrderAuthority LiveRuns = new(AccountId);
        private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "broker-order-terms", Guid.NewGuid().ToString("N"));
        private readonly ServiceProvider _provider;
        public RecordingBroker Broker { get; }
        public IOrderManager Oms { get; }

        public Task<OrderResult> SubmitAsync(OrderRequest order) => Oms.SubmitLiveRunAsync(order, LiveRuns);

        public Fixture(BrokerageCapabilities capabilities, IOrderSessionPolicy? sessions = null)
        {
            Broker = new RecordingBroker(capabilities);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddBrokerageGateway(Broker.GatewayId, _ => Broker);
            services.AddSingleton<ILiveOrderReadinessGate>(new ApprovedReadinessGate());
            services.AddSingleton(LiveRuns.Source);
            if (sessions is not null)
                services.AddSingleton(sessions);
            services.AddSingleton<IOrderAccountPermissionSource>(new Permissions());
            services.AddSingleton(new FileBrokerageOrderRecoveryStore(Path.Combine(_root, "orders.json"), Broker.GatewayId));
            services.AddBrokerageExecution(config =>
            {
                config.Gateway = Broker.GatewayId;
                config.LiveExecutionEnabled = true;
                config.ProductionRoutingPhaseEnabled = true;
                config.ReadOnlyVerificationPassed = true;
                config.PaperLifecycleTestsPassed = true;
                config.ReplayEvidencePassed = true;
                config.ValidationGates.RequireValidationArtifactsForOrderPlacement = false;
                config.BrokerFlows[Broker.GatewayId] = new BrokerFlowFlags { ProductionOrderRoutingEnabled = true };
            });
            _provider = services.BuildServiceProvider();
            Oms = _provider.GetRequiredService<IOrderManager>();
            ((IOrderManagementLifecycle)Oms).StartAsync().GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class ApprovedReadinessGate : ILiveOrderReadinessGate
    {
        public Task<LiveOrderReadinessDecision> EvaluateAsync(LiveOrderReadinessRequest request, CancellationToken ct = default) =>
            Task.FromResult(LiveOrderReadinessDecision.Approved("retained/readiness/terms"));
    }

    /// <summary>
    /// Maps only the four basic order types, as the Interactive Brokers and Robinhood adapters do,
    /// and throws for anything else from inside the submit call.
    /// </summary>
    private sealed class RecordingBroker(BrokerageCapabilities capabilities)
        : IBrokerageGateway, IExecutionGatewayModeProvider, IBrokerageConnectionState
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();
        public ConcurrentQueue<OrderRequest> Submissions { get; } = new();
        public string GatewayId => "alpaca";
        public string BrokerDisplayName => "Terms Test Broker";
        public BrokerageCapabilities BrokerageCapabilities { get; } = capabilities;
        public bool IsConnected => true;
        public ExecutionMode ExecutionMode => ExecutionMode.Live;
        public long ConnectionGeneration => 1;
        public bool IsExecutionStreamHealthy => true;
        public string ScopeIdentity => "alpaca|live|account-terms";

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            Submissions.Enqueue(request);
            if (request.Type is not (OrderType.Market or OrderType.Limit or OrderType.StopMarket or OrderType.StopLimit))
                throw new NotSupportedException($"Order mapping does not support {request.Type}.");
            return Task.FromResult(new ExecutionReport
            {
                OrderId = $"broker-{request.ClientOrderId}",
                GatewayOrderId = $"broker-{request.ClientOrderId}",
                ClientOrderId = request.ClientOrderId,
                Symbol = request.Symbol,
                Side = request.Side,
                ReportType = ExecutionReportType.New,
                OrderStatus = OrderStatus.Accepted,
                OrderQuantity = request.Quantity
            });
        }

        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) => _reports.Reader.ReadAllAsync(ct);
        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AccountInfo> GetAccountInfoAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BrokerPosition>> GetPositionsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BrokerOrder>> GetOpenOrdersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BrokerOrder>>([]);
        public Task<BrokerHealthStatus> CheckHealthAsync(CancellationToken ct = default) => Task.FromResult(BrokerHealthStatus.Healthy());
    }
}
