using FluentAssertions;
using Meridian.Execution.Models;
using Meridian.Execution.Services;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Tradier;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Scenario coverage for Tradier-style option fills and broker failover, guarding against broker status drift producing incorrect reconciliation posture.
/// </summary>
public sealed class TradierExecutionReconciliationTests
{
    [Fact]
    public async Task Scenario_TradierOptionPartialFillLifecycle_MappedStatusesPreserveDivergenceUntilFinalFill()
    {
        const string symbol = "AAPL  260620C00210000";
        var portfolio = new PaperTradingPortfolio([
            new AccountDefinition("tradier-main", "Tradier Main", AccountKind.Brokerage, 50_000m)
        ]);

        var registry = new PortfolioRegistry();
        registry.Register("run-tradier", portfolio);

        var sync = new StubPositionSync(_ =>
            Task.FromResult<IReadOnlyList<StubPosition>>([new(symbol, 2m, 4.20m)]), registry);
        var sut = CreateService([("Tradier", (IBrokeragePortfolioSync)sync)], registry);

        var partialTransition = TradierCanonicalMappers.MapOrderTransition(
            new TradierOrderStatusPayload("open", OrderQuantity: 2m, FilledQuantity: 1m));

        partialTransition.Status.Should().Be(Meridian.Execution.Sdk.OrderStatus.PartiallyFilled);
        partialTransition.ReportType.Should().Be(ExecutionReportType.PartialFill);
        portfolio.ApplyFill("tradier-main", BuildTradierReport(
            "tradier-opt-1",
            symbol,
            partialTransition,
            filledQuantity: 1m,
            fillPrice: 4.25m,
            timestamp: DateTimeOffset.Parse("2026-05-19T14:31:00Z")));

        var firstPass = await sut.ReconcileAsync();
        firstPass.Should().ContainSingle();
        firstPass[0].ProviderName.Should().Be("Tradier");
        firstPass[0].DivergentSymbols.Should().ContainSingle(symbol);

        var filledTransition = TradierCanonicalMappers.MapOrderTransition(
            new TradierOrderStatusPayload("filled", OrderQuantity: 2m, FilledQuantity: 2m));

        filledTransition.Status.Should().Be(Meridian.Execution.Sdk.OrderStatus.Filled);
        filledTransition.ReportType.Should().Be(ExecutionReportType.Fill);
        portfolio.ApplyFill("tradier-main", BuildTradierReport(
            "tradier-opt-1",
            symbol,
            filledTransition,
            filledQuantity: 1m,
            fillPrice: 4.15m,
            timestamp: DateTimeOffset.Parse("2026-05-19T14:33:00Z")));

        var secondPass = await sut.ReconcileAsync();
        secondPass.Should().ContainSingle();
        secondPass[0].MatchedSymbols.Should().ContainSingle(symbol);
        secondPass[0].IsClean.Should().BeTrue();
    }

    [Fact]
    public async Task ReconcileAsync_TradierAccountPositionSync_TracksPartialFillDivergenceAndReconciliation()
    {
        var portfolio = new PaperTradingPortfolio([
            new AccountDefinition("tradier-main", "Tradier Main", AccountKind.Brokerage, 50_000m)
        ]);

        // Local account reflects a partially filled options order (1/2 contracts filled).
        portfolio.ApplyFill("tradier-main", new ExecutionReport
        {
            OrderId = "opt-1",
            Symbol = "AAPL  260620C00210000",
            Side = OrderSide.Buy,
            ReportType = ExecutionReportType.PartialFill,
            FilledQuantity = 1m,
            FillPrice = 4.25m,
            OrderStatus = Meridian.Execution.Sdk.OrderStatus.PartiallyFilled,
            Timestamp = DateTimeOffset.UtcNow
        });

        var registry = new PortfolioRegistry();
        registry.Register("run-tradier", portfolio);

        var sync = new StubPositionSync(accountId =>
            Task.FromResult<IReadOnlyList<StubPosition>>([
                new("AAPL  260620C00210000", 2m, 4.20m)
            ]), registry);

        var sut = CreateService([("Tradier", (IBrokeragePortfolioSync)sync)], registry);

        var firstPass = await sut.ReconcileAsync();
        firstPass.Should().ContainSingle();
        firstPass[0].ProviderName.Should().Be("Tradier");
        firstPass[0].DivergentSymbols.Should().ContainSingle("AAPL  260620C00210000");

        // Execution reconciliation after remaining contract fill arrives.
        portfolio.ApplyFill("tradier-main", new ExecutionReport
        {
            OrderId = "opt-1",
            Symbol = "AAPL  260620C00210000",
            Side = OrderSide.Buy,
            ReportType = ExecutionReportType.Fill,
            FilledQuantity = 1m,
            FillPrice = 4.15m,
            OrderStatus = Meridian.Execution.Sdk.OrderStatus.Filled,
            Timestamp = DateTimeOffset.UtcNow
        });

        var secondPass = await sut.ReconcileAsync();
        secondPass.Should().ContainSingle();
        secondPass[0].MatchedSymbols.Should().ContainSingle("AAPL  260620C00210000");
        secondPass[0].IsClean.Should().BeTrue();
    }

    [Fact]
    public async Task ReconcileAsync_RateLimitFailure_FallsBackToSecondaryProviderAndMaintainsCoverage()
    {
        var portfolio = new PaperTradingPortfolio([
            new AccountDefinition("tradier-main", "Tradier Main", AccountKind.Brokerage, 50_000m)
        ]);
        portfolio.ApplyFill("tradier-main", BuildFill("MSFT", qty: 10m, price: 100m));

        var registry = new PortfolioRegistry();
        registry.Register("run-tradier", portfolio);

        var rateLimited = new StubPositionSync(_ => throw new HttpRequestException("429 Too Many Requests from Tradier"));
        var backup = new StubPositionSync(_ =>
            Task.FromResult<IReadOnlyList<StubPosition>>([new("MSFT", 10m, 100m)]), registry);

        var sut = CreateService(
            [("Tradier", (IBrokeragePortfolioSync)rateLimited), ("AlpacaBackup", backup)],
            registry,
            providerPriority: ["Tradier", "AlpacaBackup"]);

        var reports = await sut.ReconcileAsync();

        reports.Should().ContainSingle();
        reports[0].ProviderName.Should().Be("AlpacaBackup");
        reports[0].IsClean.Should().BeTrue();
        sut.GetLastReconciliationReport("tradier-main")?.ProviderName.Should().Be("AlpacaBackup");
    }

    [Fact]
    public async Task ReconcileAsync_TransientBrokerFailuresAcrossProviders_ReturnsNoReport()
    {
        var portfolio = new PaperTradingPortfolio([
            new AccountDefinition("tradier-main", "Tradier Main", AccountKind.Brokerage, 50_000m)
        ]);
        var registry = new PortfolioRegistry();
        registry.Register("run-tradier", portfolio);

        var transientA = new StubPositionSync(_ => throw new TimeoutException("Tradier transient timeout"));
        var transientB = new StubPositionSync(_ => throw new HttpRequestException("503 service unavailable"));

        var sut = CreateService(
            [("Tradier", (IBrokeragePortfolioSync)transientA), ("Failover", transientB)],
            registry);

        var reports = await sut.ReconcileAsync();

        reports.Should().BeEmpty();
        sut.GetLastReconciliationReport("tradier-main").Should().BeNull();
    }

    private static PositionReconciliationService CreateService(
        IEnumerable<(string Name, IBrokeragePortfolioSync Sync)> providers,
        PortfolioRegistry registry,
        IReadOnlyList<string>? providerPriority = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new PositionSyncOptions
        {
            DivergenceTolerance = 0m,
            ProviderPriority = providerPriority ?? []
        });

        return new PositionReconciliationService(
            providers,
            registry,
            options,
            NullLogger<PositionReconciliationService>.Instance);
    }

    private static ExecutionReport BuildFill(string symbol, decimal qty, decimal price) => new()
    {
        OrderId = Guid.NewGuid().ToString("N"),
        Symbol = symbol,
        Side = OrderSide.Buy,
        ReportType = ExecutionReportType.Fill,
        FilledQuantity = qty,
        FillPrice = price,
        OrderStatus = Meridian.Execution.Sdk.OrderStatus.Filled,
        Timestamp = DateTimeOffset.UtcNow
    };

    private static ExecutionReport BuildTradierReport(
        string orderId,
        string symbol,
        TradierOrderTransition transition,
        decimal filledQuantity,
        decimal fillPrice,
        DateTimeOffset timestamp) => new()
        {
            OrderId = orderId,
            Symbol = symbol,
            Side = OrderSide.Buy,
            ReportType = transition.ReportType,
            FilledQuantity = filledQuantity,
            FillPrice = fillPrice,
            OrderStatus = transition.Status,
            Timestamp = timestamp
        };

    private sealed record StubPosition(string Symbol, decimal Quantity, decimal AverageEntryPrice);

    /// <summary>
    /// A broker that agrees with the local book on cash and reports no margin debit, so these
    /// scenarios isolate position divergence and failover.
    /// </summary>
    private sealed class StubPositionSync(
        Func<string, Task<IReadOnlyList<StubPosition>>> getPositions,
        PortfolioRegistry? cashSource = null) : IBrokeragePortfolioSync
    {
        public string ProviderId => "stub";

        public async Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            var positions = await getPositions(externalAccountId).ConfigureAwait(false);
            var cash = cashSource?.GetAll().Values
                .Select(portfolio => portfolio.GetAccount(externalAccountId)?.TakeSnapshot())
                .FirstOrDefault(account => account is not null)?.Cash ?? 0m;
            var asOf = DateTimeOffset.UtcNow;
            return new BrokeragePortfolioSnapshotDto(
                new("stub", externalAccountId, "stub", "active", "USD", asOf),
                new(cash, cash, cash, "USD", MarginBalance: 0m),
                positions.Select(static position => new BrokeragePositionSnapshotDto(
                    position.Symbol, position.Quantity, position.AverageEntryPrice,
                    position.AverageEntryPrice, position.Quantity * position.AverageEntryPrice, 0m, "us_equity")).ToArray(),
                asOf,
                IsComplete: true);
        }
    }
}
