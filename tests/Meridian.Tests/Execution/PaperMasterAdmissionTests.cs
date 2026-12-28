using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PaperGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Tests.Execution;

public sealed class PaperMasterAdmissionTests
{
    private readonly ISecurityIdentityQueryService _master = Substitute.For<ISecurityIdentityQueryService>();
    private readonly Guid _id = Guid.NewGuid();
    private readonly LiveMarketDataCache _feed = new();

    private PaperGateway Gateway() => new(NullLogger<PaperGateway>.Instance,
        securityMaster: (ISecurityTradingParametersQueryService?)null, liveFeed: _feed, securityIdentity: _master);

    private void Register(string asset, decimal multiplier, string currency = "USD")
    {
        var detail = new SecurityDetailDto(_id, asset, SecurityStatusDto.Active, "Test", currency,
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { multiplier, contractSize = multiplier }),
            [], [], 1, DateTimeOffset.UtcNow, null);
        _master.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "TEST", null,
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(detail);
    }

    private static OrderRequest Buy(decimal quantity, decimal price) => new()
    {
        ClientOrderId = "paper-order",
        Symbol = "TEST",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = quantity,
        LimitPrice = price,
        Metadata = new Dictionary<string, string> { ["runId"] = "run-test" }
    };

    [Theory]
    [InlineData("Future", 50, 1, 5000, 250000)]
    [InlineData("Bond", 1, 100000, 98, 98000)]
    [InlineData("Commodity", 1000, 1, 75, 75000)]
    [InlineData("Equity", 1, 100, 50, 5000)]
    [InlineData("Option", 100, 2, 5, 1000)]
    [InlineData(null, 1, 100, 50, 5000)]
    public async Task LimitAndRiskUseIdenticalMasterEvidence(string? asset, int multiplier, int quantity, int price, int expected)
    {
        if (asset is not null)
            Register(asset, multiplier);
        await using var gateway = Gateway();
        var configuration = new BrokerageConfiguration { MaxOrderNotional = 100000m, BrokerFlows = { ["paper"] = new() { PaperOrderFlowEnabled = true } } };
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance, configuration);
        var request = Buy(quantity, price);
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        Assert.Null(admission.Refusal);
        var resolved = Assert.IsType<GatewayResolvedOrder>(admission.ResolvedOrder);
        Assert.Equal(asset is null ? (Guid?)null : _id, resolved.Request.SecurityId);
        Assert.Equal(expected, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(resolved));
        var snapshot = new PortfolioExposureSnapshot(0m, 0m, 1000000m, new Dictionary<string, SymbolExposure>(), DateTimeOffset.UtcNow);
        Assert.Equal(expected, OrderNotionalResolver.Resolve(resolved.ToRiskRequest(), snapshot));
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: configuration);
        await oms.StartAsync();
        var result = await oms.PlaceOrderAsync(request);
        if (expected > 100000)
        {
            Assert.False(result.Success);
            Assert.Contains("notional", result.ErrorMessage);
            return;
        }
        Assert.True(result.Success, result.ErrorMessage);
        var working = Assert.IsType<OrderState>(oms.GetOrder("paper-order"));
        Assert.Equal(multiplier, working.ContractMultiplier);
        Assert.Equal(asset == "Bond", working.UsesFaceValuePercentageOfPar);
        var aggregate = Substitute.For<IAggregatePortfolioService>();
        aggregate.GetAggregatedPositions(null).Returns([]);
        var reserved = new AggregatePortfolioExposureProvider(aggregate.AsExposurePositionSource(), orderManagerAccessor: () => oms).GetSnapshot();
        Assert.Equal(expected, reserved.GrossExposure);
        Assert.Equal(price, reserved.GetSymbolExposure("TEST").ReferencePrice);
        Assert.Equal(expected, OrderNotionalResolver.Resolve(resolved.ToRiskRequest(), reserved));
        Assert.Equal(expected, reserved.GetSymbolExposure("TEST").NetNotional);
    }

    [Theory]
    [InlineData("Future", 50)]
    [InlineData("Commodity", 1000)]
    public async Task LimitRiskScalesTheConservativePriceWhenQuotesDiverge(string asset, decimal multiplier)
    {
        Register(asset, multiplier);
        await using var gateway = Gateway();
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var snapshot = new PortfolioExposureSnapshot(0m, 0m, 1000000m, new Dictionary<string, SymbolExposure>
        {
            ["TEST"] = new("TEST", 0m, 0m, 1000m)
        }, DateTimeOffset.UtcNow);
        foreach (var side in new[] { OrderSide.Sell, OrderSide.Buy })
        {
            var request = Buy(1, 5000) with { Side = side };
            var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
            var resolved = Assert.IsType<GatewayResolvedOrder>(admission.ResolvedOrder);
            Assert.Equal(5000m * multiplier, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(resolved));
            var risk = resolved.ToRiskRequest();
            Assert.Equal(5000m * multiplier, OrderNotionalResolver.Resolve(risk, snapshot));
            Assert.Equal(5000m * multiplier, OrderNotionalResolver.Resolve(risk, snapshot, _ => 1000m));
            Assert.Equal((side == OrderSide.Sell ? 6000m : 5000m) * multiplier,
                OrderNotionalResolver.Resolve(risk, snapshot, _ => 6000m));
        }
    }

    [Fact]
    public async Task PaperPackageCannotReserveOneCheapLegAndFillADifferentFuture()
    {
        Register("Future", 50);
        await using var gateway = Gateway();
        var request = Buy(1, 5000) with
        {
            Legs = [new OrderLeg { Symbol = "CHEAP", Side = OrderSide.Buy, RatioQuantity = 1m }]
        };
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        Assert.Contains("package", admission.Refusal!.Reason);
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.SubmitOrderAsync(request));
        Assert.Contains("package", direct.Message);
    }

    [Fact]
    public async Task OptionOnAnUnderlyingTickerCannotBeAdmittedAsShares()
    {
        Register("Equity", 1);
        await using var gateway = Gateway();
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var request = Buy(10, 5) with { OptionContract = new() { UnderlyingSymbol = "TEST", Multiplier = "100" } };
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        Assert.Contains("contract symbol", admission.Refusal!.Reason);
    }

    [Theory]
    [InlineData(OrderType.Market, OrderSide.Buy)]
    [InlineData(OrderType.Limit, OrderSide.Sell)]
    public async Task ExecutableQuoteCannotBeHiddenByACallerPriceHint(OrderType type, OrderSide side)
    {
        Register("Future", 50);
        _feed.RecordQuote("TEST", new Meridian.Contracts.Domain.Models.BboQuotePayload(
            DateTimeOffset.UtcNow, "TEST", 4999m, 100, 5000m, 100, null, null, 1));
        await using var gateway = Gateway();
        var configuration = new BrokerageConfiguration
        {
            MaxOrderNotional = 100000m,
            BrokerFlows = { ["paper"] = new() { PaperOrderFlowEnabled = true } }
        };
        var request = Buy(1, 1) with { Side = side, Type = type };
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance, configuration);
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        var order = Assert.IsType<GatewayResolvedOrder>(admission.ResolvedOrder);
        var snapshot = new PortfolioExposureSnapshot(0m, 0m, 1000000m,
            new Dictionary<string, SymbolExposure>(), DateTimeOffset.UtcNow);
        var value = side == OrderSide.Buy ? 250000m : 249950m;
        Assert.Equal(value, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(order));
        Assert.Equal(value, OrderNotionalResolver.Resolve(order.ToRiskRequest(), snapshot));
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: configuration);
        await oms.StartAsync();
        var result = await oms.PlaceOrderAsync(request);
        Assert.False(result.Success);
        Assert.Contains("notional", result.ErrorMessage);
    }

    [Fact]
    public async Task WorkingFutureAndAmendmentRetainTheAdmittedMultiplier()
    {
        Register("Future", 50);
        await using var gateway = Gateway();
        var configuration = new BrokerageConfiguration
        {
            MaxOrderNotional = 300000m,
            BrokerFlows = { ["paper"] = new() { PaperOrderFlowEnabled = true } }
        };
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            brokerageConfiguration: configuration);
        await oms.StartAsync();
        var result = await oms.PlaceOrderAsync(Buy(1, 5000));
        Assert.True(result.Success, result.ErrorMessage);
        var aggregate = Substitute.For<IAggregatePortfolioService>();
        aggregate.GetAggregatedPositions(null).Returns([]);
        var exposure = new AggregatePortfolioExposureProvider(aggregate.AsExposurePositionSource(), orderManagerAccessor: () => oms);
        Assert.Equal(250000m, exposure.GetSnapshot().GrossExposure);
        var working = Assert.IsType<OrderState>(oms.GetOrder("paper-order"));
        var amended = OrderRiskSizingPolicy.BuildAmendedRequest(working, new OrderModification { NewQuantity = 2m });
        Assert.Equal(500000m, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(amended));
        Assert.Equal(500000m, OrderNotionalResolver.Resolve(amended, exposure.GetSnapshot()));
    }

    [Fact]
    public async Task UnknownSymbolWithSuppliedIdentityCannotUseTheUnitFallback()
    {
        var request = Buy(1, 5000) with { SecurityId = _id };
        await using var gateway = Gateway();
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var decision = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        Assert.Contains("identity", decision.Refusal?.Reason);
        Assert.Null(decision.ResolvedOrder);
        var direct = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.SubmitOrderAsync(request));
        Assert.Contains("identity", direct.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KnownIdentityWithMissingOrInconsistentTermsCannotFallBackToUnitSizing(bool useNarrowReader)
    {
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(SecurityCanonicalResolution.Resolve(Guid.NewGuid()));
        Register("Equity", 1);
        await using var gateway = new PaperGateway(NullLogger<PaperGateway>.Instance,
            securityMaster: (ISecurityTradingParametersQueryService?)null,
            securityIdentity: useNarrowReader ? _master : null, securityResolver: resolver);
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var decision = await policy.EvaluatePreflightAsync(policy.Prepare(Buy(1, 5000), "paper-order"), default);
        Assert.Contains("resolved security", decision.Refusal?.Reason);
        Assert.Null(decision.ResolvedOrder);
    }

    [Fact]
    public async Task LateGateIdentityCannotEnterPaperRiskWithoutLotTerms()
    {
        await using var gateway = Gateway();
        var gate = Substitute.For<ISecurityMasterGate>();
        gate.CheckAsync("TEST", Arg.Any<CancellationToken>()).Returns(new SecurityMasterGateResult(true) { SecurityId = _id });
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance, securityMasterGate: gate);
        var request = Buy(1, 5000);
        var decision = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        Assert.Contains("identity", decision.Refusal?.Reason);
        Assert.Null(decision.ResolvedOrder);
    }

    [Fact]
    public async Task AdjustedOptionWithOnlyAnOccIdentifier_EnforcedForStrategyAdmissionAndDispatch()
    {
        const string symbol = "XYZ291221C00100000";
        var resolver = Substitute.For<ISecurityResolver>();
        var master = Substitute.For<ISecurityMasterQueryService>();
        var detail = new SecurityDetailDto(_id, "Option", SecurityStatusDto.Active, "Adjusted call", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { multiplier = 10m }),
            [], [], 1, DateTimeOffset.UtcNow, null);
        master.GetByIdAsync(_id, Arg.Any<CancellationToken>()).Returns(detail);
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(
            call => call.Arg<ResolveSecurityRequest>() is
            { IdentifierKind: SecurityIdentifierKind.OccOptionSymbol, IdentifierValue: symbol, ActiveOnly: true }
                ? SecurityCanonicalResolution.Resolve(_id) : SecurityCanonicalResolution.NotFound);
        var gate = new SecurityMasterGate(resolver, NullLogger<SecurityMasterGate>.Instance);
        await using var gateway = new PaperGateway(NullLogger<PaperGateway>.Instance, master, liveFeed: _feed, securityResolver: resolver);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            securityMasterGate: gate);
        await oms.StartAsync();
        var account = Guid.NewGuid();
        var authority = OrderSubmissionAuthority.ForStrategyRun("runtime",
            new ExecutionAccountGrant(account, "runtime", ExecutionAccountGrantSources.StrategyRun, DateTimeOffset.UtcNow),
            "run-test");
        var request = Buy(2, 5) with { Symbol = symbol, FundAccountId = account, StrategyId = "options" };
        var result = await oms.SubmitAsync(new OrderSubmitCommand(request, authority));
        Assert.True(result.Success, result.ErrorMessage);
        var state = Assert.IsType<OrderState>(result.OrderState);
        Assert.Equal(_id, state.AccountingSecurityId);
        Assert.Equal(10m, state.ContractMultiplier);
        Assert.Equal(100m, state.Quantity * state.LimitPrice * state.ContractMultiplier);
        await resolver.DidNotReceive().ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(r => r.IdentifierKind == SecurityIdentifierKind.Ticker), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaperOptionLookupLeavesTheSharedBrokerGateUnchanged(bool observeOnly)
    {
        const string symbol = "XYZ291221C00100000";
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(
            call => call.Arg<ResolveSecurityRequest>().IdentifierKind == SecurityIdentifierKind.OccOptionSymbol
                ? SecurityCanonicalResolution.Resolve(_id) : SecurityCanonicalResolution.NotFound);
        _master.GetByIdentifierAsync(SecurityIdentifierKind.OccOptionSymbol, symbol, null,
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(
                new SecurityDetailDto(_id, "Option", SecurityStatusDto.Active, "Adjusted call", "USD",
                    JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { multiplier = 10m }),
                    [], [], 1, DateTimeOffset.UtcNow, null));
        var shared = new SecurityMasterGate(resolver, NullLogger<SecurityMasterGate>.Instance);
        ISecurityMasterGate gate = observeOnly
            ? new ObserveOnlySecurityMasterGate(shared, NullLogger<ObserveOnlySecurityMasterGate>.Instance) : shared;
        await using var paper = Gateway();
        var policy = new OrderAdmissionPolicy(paper, NullLogger.Instance, securityMasterGate: gate);
        var request = Buy(2, 5) with { Symbol = symbol };
        var decision = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        Assert.Null(decision.Refusal);
        Assert.Equal(_id, decision.AccountingSecurityId);
        await resolver.Received(1).ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(r => r.IdentifierKind == SecurityIdentifierKind.OccOptionSymbol), Arg.Any<CancellationToken>());
        await resolver.DidNotReceive().ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(r => r.IdentifierKind == SecurityIdentifierKind.Ticker), Arg.Any<CancellationToken>());

        // The same singleton can be used by a broker whose order contract is still ticker-only.
        var brokerDecision = await shared.CheckAsync(symbol);
        Assert.False(brokerDecision.IsApproved);
        Assert.Null(brokerDecision.SecurityId);
        await resolver.Received(1).ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(r => r.IdentifierKind == SecurityIdentifierKind.Ticker), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(SecurityResolutionStatus.Inactive)]
    [InlineData(SecurityResolutionStatus.Ambiguous)]
    [InlineData(SecurityResolutionStatus.NotFound)]
    public async Task EnforcingGateFallsBackToTickerOnlyForAnAbsentOccClaim(SecurityResolutionStatus status)
    {
        const string symbol = "XYZ291221C00100000";
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(
            call => call.Arg<ResolveSecurityRequest>().IdentifierKind == SecurityIdentifierKind.OccOptionSymbol
                ? new SecurityCanonicalResolution(status, null, []) : SecurityCanonicalResolution.Resolve(_id));
        var gate = new SecurityMasterGate(resolver, NullLogger<SecurityMasterGate>.Instance).ForPaperOrders();
        var decision = await gate.CheckAsync(symbol);
        var fallback = status == SecurityResolutionStatus.NotFound;
        Assert.Equal(fallback, decision.IsApproved);
        Assert.Equal(fallback ? _id : (Guid?)null, decision.SecurityId);
        await resolver.Received(1).ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(r => r.IdentifierKind == SecurityIdentifierKind.OccOptionSymbol), Arg.Any<CancellationToken>());
        await resolver.Received(fallback ? 1 : 0).ResolveCanonicalAsync(
            Arg.Is<ResolveSecurityRequest>(r => r.IdentifierKind == SecurityIdentifierKind.Ticker), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AdjustedOptionWithOnlyAnOccIdentifier_UsesTheRecordedDeliverableInBothRiskPaths()
    {
        const string symbol = "XYZ291221C00100000";
        var detail = new SecurityDetailDto(_id, "Option", SecurityStatusDto.Active, "Adjusted call", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { multiplier = 10m }),
            [], [], 1, DateTimeOffset.UtcNow, null);
        _master.GetByIdentifierAsync(SecurityIdentifierKind.OccOptionSymbol, symbol, null,
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(detail);
        await using var gateway = Gateway();
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var request = Buy(2m, 5m) with { Symbol = symbol };
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        var order = Assert.IsType<GatewayResolvedOrder>(admission.ResolvedOrder);
        var snapshot = new PortfolioExposureSnapshot(0m, 0m, 100000m,
            new Dictionary<string, SymbolExposure>(), DateTimeOffset.UtcNow);
        Assert.Equal(_id, admission.AccountingSecurityId);
        Assert.Equal(100m, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(order));
        Assert.Equal(100m, OrderNotionalResolver.Resolve(order.ToRiskRequest(), snapshot));
        await _master.DidNotReceive().GetByIdentifierAsync(SecurityIdentifierKind.Ticker, symbol, null,
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task CanonicalResolutionUsesTheSurvivorAndRefusesAmbiguityBeforeRouting()
    {
        var resolver = Substitute.For<ISecurityResolver>();
        var master = Substitute.For<ISecurityMasterQueryService>();
        var detail = new SecurityDetailDto(_id, "Future", SecurityStatusDto.Active, "Test", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { multiplier = 50 }),
            [], [], 1, DateTimeOffset.UtcNow, null);
        master.GetByIdAsync(_id, Arg.Any<CancellationToken>()).Returns(detail);
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityCanonicalResolution(SecurityResolutionStatus.Resolved, _id, [Guid.NewGuid(), _id]),
                new SecurityCanonicalResolution(SecurityResolutionStatus.Ambiguous, null, [Guid.NewGuid(), _id]));
        await using var gateway = new PaperGateway(NullLogger<PaperGateway>.Instance, master, securityResolver: resolver);
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(Buy(1, 5000), "paper-order"), default);
        var order = Assert.IsType<GatewayResolvedOrder>(admission.ResolvedOrder);
        Assert.Equal(_id, order.Request.SecurityId);
        Assert.Equal(250000m, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(order));
        var ambiguous = await policy.EvaluatePreflightAsync(policy.Prepare(Buy(1, 5000), "paper-order"), default);
        Assert.Contains("ambiguous", ambiguous.Refusal!.Reason);
    }

    [Fact]
    public async Task RestingSaleCrossingAboveTheCeiling_IsRejectedBeforeItCanMoveCash()
    {
        Register("Future", 50);
        await using var gateway = Gateway();
        var configuration = new BrokerageConfiguration
        {
            MaxOrderNotional = 100000m,
            BrokerFlows = { ["paper"] = new() { PaperOrderFlowEnabled = true } }
        };
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance, configuration);
        var request = Buy(1, 1000) with { Side = OrderSide.Sell };
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(request, "paper-order"), default);
        var accepted = await gateway.SubmitOrderAsync(admission.ResolvedOrder!.Request);
        Assert.Equal(OrderStatus.Accepted, accepted.OrderStatus);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reports = gateway.StreamExecutionReportsAsync(timeout.Token).GetAsyncEnumerator();
        _feed.RecordQuote("TEST", new Meridian.Contracts.Domain.Models.BboQuotePayload(
            DateTimeOffset.UtcNow, "TEST", 2500m, 100, 2501m, 100, null, null, 1));
        gateway.EvaluateSymbol("TEST");
        Assert.True(await reports.MoveNextAsync());
        Assert.Equal(OrderStatus.Rejected, reports.Current.OrderStatus);
        Assert.Contains("notional limit", reports.Current.RejectReason);
        Assert.Equal(OrderStatus.Rejected, (await gateway.CancelOrderAsync(accepted.OrderId)).OrderStatus);
    }

    [Fact]
    public async Task ChangedContractSizeRejectsTheRestingOrderInsteadOfRepricingItsRisk()
    {
        Register("Commodity", 1000);
        await using var gateway = Gateway();
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance);
        var admission = await policy.EvaluatePreflightAsync(policy.Prepare(Buy(1, 75), "paper-order"), default);
        var accepted = await gateway.SubmitOrderAsync(admission.ResolvedOrder!.Request);
        Assert.Equal(OrderStatus.Accepted, accepted.OrderStatus);
        Register("Commodity", 2000);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reports = gateway.StreamExecutionReportsAsync(timeout.Token).GetAsyncEnumerator();
        _feed.RecordQuote("TEST", new Meridian.Contracts.Domain.Models.BboQuotePayload(
            DateTimeOffset.UtcNow, "TEST", 73m, 100, 74m, 100, null, null, 1));
        gateway.EvaluateSymbol("TEST");
        Assert.True(await reports.MoveNextAsync());
        Assert.Equal(OrderStatus.Rejected, reports.Current.OrderStatus);
        Assert.Contains("changed after admission", reports.Current.RejectReason);
    }

    [Fact]
    public async Task ForeignCurrencyRefusesWithoutConvertingAtPar()
    {
        Register("Equity", 1, "JPY");
        await using var gateway = Gateway();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        var result = await oms.PlaceOrderAsync(Buy(100, 2500));
        Assert.False(result.Success);
        Assert.Contains("currency", result.ErrorMessage);
    }

    [Fact]
    public async Task CommodityMovesContractValueInPaperCash()
    {
        Register("Commodity", 1000);
        _feed.RecordQuote("TEST", new Meridian.Contracts.Domain.Models.BboQuotePayload(
            DateTimeOffset.UtcNow, "TEST", 74m, 100, 75m, 100, null, null, 1));
        await using var gateway = Gateway();
        var fill = await gateway.SubmitOrderAsync(Buy(1, 75));
        Assert.Equal(OrderStatus.Filled, fill.OrderStatus);
        var portfolio = new PaperTradingPortfolio(100000m);
        portfolio.ApplyFill(fill);
        Assert.Equal(25000m - (fill.Commission ?? 0m) - (fill.Fees ?? 0m), portfolio.Cash);
    }

    [Fact]
    public async Task LookupOutageRefusesBeforeDispatch()
    {
        _master.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "TEST", null,
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>()).Returns(Task.FromException<SecurityDetailDto?>(new IOException()));
        await using var gateway = Gateway();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        var result = await oms.PlaceOrderAsync(Buy(1, 5000));
        Assert.False(result.Success);
        Assert.Contains("Security Master", result.ErrorMessage);
    }

    [Fact]
    public async Task MissingSizeProducesTerminalRejectionOnCross()
    {
        Register("Commodity", 0);
        await using var gateway = Gateway();
        var accepted = await gateway.SubmitOrderAsync(Buy(1, 75));
        Assert.Equal(OrderStatus.Accepted, accepted.OrderStatus);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reports = gateway.StreamExecutionReportsAsync(timeout.Token).GetAsyncEnumerator();
        _feed.RecordQuote("TEST", new Meridian.Contracts.Domain.Models.BboQuotePayload(
            DateTimeOffset.UtcNow, "TEST", 73m, 100, 74m, 100, null, null, 1));
        gateway.EvaluateSymbol("TEST");
        Assert.True(await reports.MoveNextAsync());
        Assert.Equal(OrderStatus.Rejected, reports.Current.OrderStatus);
        Assert.Contains("contract size", reports.Current.RejectReason);
    }
}
