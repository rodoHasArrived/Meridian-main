using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Meridian.Storage.SecurityMaster;
using Meridian.Strategies.Live;
using Microsoft.Extensions.Logging.Abstractions;
using PaperGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Exercises the persisted terms, enforcing identity gate, risk policy and matching engine together.</summary>
[Trait("Category", "Integration")]
public sealed class PaperMasterAdmissionPostgresTests : IClassFixture<SecurityMasterDatabaseFixture>, IAsyncLifetime
{
    private readonly PostgresSecurityMasterStore _store;
    private readonly PostgresSecurityMasterRedirectStore _redirects;
    private readonly SecurityMasterQueryService _queries;
    private readonly SecurityMasterGate _gate;
    private readonly PostgresSecurityMasterConflictService _conflicts;
    private readonly SecurityMasterService _writer;
    private readonly LiveMarketDataCache _feed = new();
    private readonly PaperGateway _gateway;
    private readonly BrokerageConfiguration _configuration = new()
    {
        MaxOrderNotional = 100_000m,
        BrokerFlows = { ["paper"] = new() { PaperOrderFlowEnabled = true } }
    };
    private readonly PaperTradingPortfolio _portfolio = new(100_000m);
    private readonly OrderManagementSystem _manager;

    public PaperMasterAdmissionPostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        var options = fixture.Options;
        _store = new(options);
        _redirects = new(options);
        var events = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshots = new PostgresSecurityMasterSnapshotStore(options);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        _queries = new(events, _store, rebuilder, _redirects);
        var resolver = new SecurityResolver(_store, _redirects);
        _gate = new(resolver, NullLogger<SecurityMasterGate>.Instance);
        _conflicts = new(_store, options, NullLogger<PostgresSecurityMasterConflictService>.Instance);
        _writer = new(events, snapshots, _store, rebuilder, options, NullLogger<SecurityMasterService>.Instance, _conflicts);
        _gateway = new(NullLogger<PaperGateway>.Instance, _queries, liveFeed: _feed, securityIdentity: _queries, securityResolver: resolver);
        _manager = new(_gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: _portfolio, securityMasterGate: _gate, brokerageConfiguration: _configuration);
    }

    public async Task InitializeAsync() => await _manager.StartAsync();

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        await _gateway.DisposeAsync();
        _writer.Dispose();
    }

    [SecurityMasterDatabaseFact]
    public async Task FutureAndBondUseIdenticalTermsForBothRiskChecksAndPlacement()
    {
        var future = Unique("ES");
        var futureId = await CreateAsync(future, "Future", new
        {
            rootSymbol = "ES",
            contractMonth = "2029-12",
            expiry = "2029-12-21",
            multiplier = 50m,
            isRollTarget = false
        });
        await CheckRiskAsync(Buy(future, 1, 5000), futureId, 250_000m);
        var bond = Unique("BD");
        var bondId = await CreateAsync(bond, "Bond", new
        {
            maturity = "2035-06-15",
            issueDate = "2025-06-15",
            couponType = "Fixed",
            couponRate = 5m,
            dayCount = "ACT/360",
            paymentFrequency = "SemiAnnual",
            par = 1_000m,
            issuerName = "Issuer",
            isCallable = false
        });
        await CheckRiskAsync(Buy(bond, 100_000, 98), bondId, 98_000m);
    }

    [SecurityMasterDatabaseFact]
    public async Task ExpiredTickerCannotBookAFutureAtUnitValueUnderTheObservingGate()
    {
        var live = Unique("ES");
        var expired = Unique("OLD");
        var future = await CreateAsync(live, "Future", new
        {
            rootSymbol = "ES",
            contractMonth = "2029-12",
            expiry = "2029-12-21",
            multiplier = 50m,
            isRollTarget = false
        });
        var now = DateTimeOffset.UtcNow;
        await _store.UpsertAliasAsync(new(Guid.NewGuid(), future, "Ticker", expired, null,
            SecurityAliasScope.Collector, "former symbol", "test", now, now.AddDays(-1), now.AddHours(-1), true));
        var observe = new ObserveOnlySecurityMasterGate(_gate, NullLogger<ObserveOnlySecurityMasterGate>.Instance);
        Assert.True((await observe.CheckAsync(expired)).IsApproved);
        var policy = new OrderAdmissionPolicy(_gateway, NullLogger.Instance, _configuration, observe);
        var request = Buy(expired, 1, 5000) with { SecurityId = future };
        var decision = await policy.EvaluatePreflightAsync(policy.Prepare(request, request.ClientOrderId!), default);
        Assert.Contains("identity", decision.Refusal?.Reason);
        Assert.Null(decision.ResolvedOrder);
        Assert.Null(decision.AccountingSecurityId);
        await CheckRiskAsync(Buy(live, 1, 5000) with { SecurityId = future }, future, 250_000m);
    }

    [SecurityMasterDatabaseFact]
    public async Task QueryOnlyGatewayDistinguishesAmbiguousFutureFromAnUnknownTicker()
    {
        var shared = Unique("ES");
        var terms = new
        {
            rootSymbol = "ES",
            contractMonth = "2029-12",
            expiry = "2029-12-21",
            multiplier = 50m,
            isRollTarget = false
        };
        var owner = await CreateAsync(shared, "Future", terms);
        var duplicate = await CreateAsync(Unique("DP"), "Future", terms);
        var now = DateTimeOffset.UtcNow;
        var conflict = new SecurityAliasDto(Guid.NewGuid(), duplicate, "Ticker", shared, null,
            SecurityAliasScope.Collector, "duplicate", "test", now, now.AddHours(-1), null, true);
        await using var gateway = new PaperGateway(NullLogger<PaperGateway>.Instance, _queries);
        var observe = new ObserveOnlySecurityMasterGate(_gate, NullLogger<ObserveOnlySecurityMasterGate>.Instance);
        var policy = new OrderAdmissionPolicy(gateway, NullLogger.Instance, _configuration, observe);
        var order = Buy(shared, 1, 5_000m);
        await _store.UpsertAliasAsync(conflict);
        try
        {
            Assert.True((await observe.CheckAsync(shared)).IsApproved);
            Assert.Null(await _queries.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, shared, null));
            var refused = await policy.EvaluatePreflightAsync(policy.Prepare(order, order.ClientOrderId!), default);
            Assert.Contains("ambiguous", refused.Refusal?.Reason);
            Assert.Null(refused.ResolvedOrder);
        }
        finally
        {
            await _store.UpsertAliasAsync(conflict with { IsEnabled = false });
        }

        var repaired = await policy.EvaluatePreflightAsync(policy.Prepare(order, order.ClientOrderId!), default);
        Assert.Null(repaired.Refusal);
        Assert.Equal(owner, repaired.AccountingSecurityId);
        Assert.Equal(250_000m, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(repaired.ResolvedOrder!));
        var unknown = Buy(Unique("NEW"), 1, 5_000m);
        var fallback = await policy.EvaluatePreflightAsync(policy.Prepare(unknown, unknown.ClientOrderId!), default);
        Assert.Null(fallback.Refusal);
        Assert.Equal(5_000m, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(fallback.ResolvedOrder!));
    }

    [SecurityMasterDatabaseFact]
    public async Task RestingCommodityCrossMovesContractValueInBothBooks()
    {
        var metal = Unique("CM");
        var contractId = await CreateAsync(metal, "Commodity", new
        {
            commodityType = "Metal",
            denomination = "USD/troy oz",
            contractSize = 1_000m
        });
        await CheckRiskAsync(Buy(metal, 1, 75), contractId, 75_000m);
        _feed.RecordQuote(metal, new Meridian.Contracts.Domain.Models.BboQuotePayload(DateTimeOffset.UtcNow, metal, 74m, 100, 75m, 100, null, null, 1));
        _gateway.EvaluateSymbol(metal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ExecutionReport fill;
        do
        {
            fill = await _manager.ExecutionReports.ReadAsync(timeout.Token);
        }
        while (fill.Symbol != metal || fill.OrderStatus == OrderStatus.Accepted);
        Assert.Equal(OrderStatus.Filled, fill.OrderStatus);
        Assert.Equal(contractId, fill.SecurityId);
        Assert.Equal(1_000m, fill.LotMultiplier);
        Assert.Equal(25_000m - (fill.Commission ?? 0m) - (fill.Fees ?? 0m), _portfolio.Cash);
        Assert.Equal(75_000m, _portfolio.GetSingleAccountValuationSnapshot()!.LongMarketValue);

        // Follow the live strategy session's conversion of the OMS fill to its run book.
        var book = new LiveRunBook(100_000m, "acct", "paper");
        var factor = LiveRunMetricsTracker.ValueFactor(fill.UsesFaceValuePercentageOfPar, fill.LotMultiplier ?? 1m);
        book.ApplyFill(new Meridian.Backtesting.Sdk.FillEvent(Guid.NewGuid(), Guid.NewGuid(), fill.Symbol, (long)fill.FilledQuantity,
            fill.FillPrice!.Value, fill.Commission ?? 0m, fill.Timestamp, "acct"), factor);
        Assert.Equal(75_000m, book.Value(_ => null).Accounts["acct"].LongMarketValue);
        Assert.Equal(_portfolio.Cash, book.Cash);
    }

    [SecurityMasterDatabaseFact]
    public async Task CurrencyAndMissingContractSizeRefuseBeforeMatching()
    {
        var stock = new { shareClass = "Common" };
        var jpy = Unique("JPY");
        await CreateAsync(jpy, "Equity", stock, "JPY");
        var foreign = await _manager.PlaceOrderAsync(Buy(jpy, 100, 2500));
        Assert.False(foreign.Success);
        Assert.Contains("currency", foreign.ErrorMessage);
        var noSize = Unique("CU");
        await CreateAsync(noSize, "Commodity", new { commodityType = "Metal", denomination = "USD/troy oz" });
        var unpriced = await _manager.PlaceOrderAsync(Buy(noSize, 1, 75));
        Assert.False(unpriced.Success);
        Assert.Contains("contract size", unpriced.ErrorMessage);
    }

    [SecurityMasterDatabaseFact]
    public async Task TradingResumesOnlyAfterTheClaimsAreRepaired()
    {
        var stock = new { shareClass = "Common" };
        var shared = Unique("SH");
        var duplicate = Unique("DP");
        var owner = await CreateAsync(shared, "Equity", stock);
        var other = await CreateAsync(duplicate, "Equity", stock);
        var correction = DateTimeOffset.UtcNow.AddHours(-1);
        await _writer.AmendTermsAsync(new(other, 1, null, null, [new(SecurityIdentifierKind.Ticker, shared, false, correction)], [],
            correction, "test", "feed", null, "duplicate secondary listing"));
        var conflict = Assert.Single(await _conflicts.GetOpenConflictsAsync(default));
        var refused = await _manager.PlaceOrderAsync(Buy(shared, 100, 10));
        Assert.False(refused.Success);
        Assert.Contains("ambiguous", refused.ErrorMessage);
        await Assert.ThrowsAsync<SecurityMasterWriteRefusedException>(() => _conflicts.ResolveAsync(
            new ResolveConflictRequest(conflict.ConflictId, "AcceptA", "operator"), default));
        var merge = new SecurityMasterMergeService(_writer, _store, _redirects, NullLogger<SecurityMasterMergeService>.Instance);
        await merge.MergeAsync(new(other, owner, 2, "operator", "duplicate listing"));
        Assert.Empty(await _conflicts.GetOpenConflictsAsync(default));
        await CheckRiskAsync(Buy(shared, 100, 10), owner, 1_000m);
        await CheckRiskAsync(Buy(duplicate, 100, 10), owner, 1_000m);
    }

    private static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();

    private async Task<Guid> CreateAsync(string symbol, string assetClass, object terms, string currency = "USD")
    {
        var id = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        await _writer.CreateAsync(new(id, assetClass,
            JsonSerializer.SerializeToElement(new
            {
                displayName = symbol,
                currency,
                countryOfRisk = "US",
                issuerName = symbol,
                exchange = "XCME",
                lotSize = 1,
                tickSize = 0.01m
            }),
            JsonSerializer.SerializeToElement(terms),
            [new(SecurityIdentifierKind.Ticker, symbol, true, start)], start, "test", "feed", null, "register"));
        return id;
    }

    private static OrderRequest Buy(string symbol, decimal quantity, decimal price) => new()
    {
        ClientOrderId = Unique("ord"),
        Symbol = symbol,
        Quantity = quantity,
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        LimitPrice = price,
        Metadata = new Dictionary<string, string> { ["runId"] = "run-test" }
    };

    private async Task CheckRiskAsync(OrderRequest buy, Guid id, decimal expected)
    {
        var policy = new OrderAdmissionPolicy(_gateway, NullLogger.Instance, _configuration, _gate);
        var response = await policy.EvaluatePreflightAsync(policy.Prepare(buy, buy.ClientOrderId!), default);
        Assert.Null(response.Refusal);
        var order = Assert.IsType<GatewayResolvedOrder>(response.ResolvedOrder);
        Assert.Equal(id, order.Request.SecurityId);
        Assert.Equal(id, response.AccountingSecurityId);
        Assert.Equal(expected, OrderRiskSizingPolicy.ResolveBrokerageOrderNotional(order));
        var snapshot = new PortfolioExposureSnapshot(0m, 0m, 1_000_000m, new Dictionary<string, SymbolExposure>(), DateTimeOffset.UtcNow);
        Assert.Equal(expected, OrderNotionalResolver.Resolve(order.ToRiskRequest(), snapshot));
        var result = await _manager.PlaceOrderAsync(buy);
        if (expected > _configuration.MaxOrderNotional)
        {
            Assert.False(result.Success);
            Assert.Contains("notional", result.ErrorMessage);
        }
        else
        {
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(id, _manager.GetOrder(buy.ClientOrderId!)!.SecurityId);
        }
    }
}
