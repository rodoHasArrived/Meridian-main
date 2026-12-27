using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Collectors;
using Meridian.Execution.Models;
using Meridian.Execution.Services;
using Sdk = Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task FinancialIntegrity_LargeHoldings_KeepLegacyPortfolioAndSummaryDisplaysConsistent()
    {
        await using var app = await CreateAppAsync(
            services => RegisterClosingPortfolio(services), currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);
        var summary = await client.GetFromJsonAsync<WorkstationPortfolioSummaryPayload>(
            UiApiRoutes.WorkstationPortfolioSummary, ServerJsonOptions);

        // This book reports exact amounts but does not declare a currency.
        portfolio!.Positions.Should().HaveCount(2);
        portfolio.Positions.Single(p => p.Symbol == "AAPL").Exposure.Should().Be("1,250,000 · Currency unavailable");
        portfolio.Positions.Single(p => p.Symbol == "MSFT").Exposure.Should().Be("25,000 · Currency unavailable");
        portfolio.Positions.Should().OnlyContain(p => p.UnrealizedPnl == "0 · Currency unavailable");
        var exposure = PortfolioMetric(portfolio, "portfolio-total-exposure");
        exposure.Availability.Should().Be(WorkstationFinancialAvailability.Complete);
        exposure.ObservedAtUtc.Should().Be(IntegrityClose);
        exposure.CoveredCount.Should().Be(2);
        exposure.TotalCount.Should().Be(2);
        PortfolioAmount(exposure).Should().Be(1_275_000m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-net-exposure")).Should().Be(1_275_000m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-unrealized-pnl")).Should().Be(0m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-value")).Should().Be(250_000m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-open-positions")).Should().Be(2m);
        summary!.ConsolidatedCards.Single(c => c.Id == "portfolio-exposure").FinancialValue.Should().Be(exposure);
        summary.ConsolidatedCards.Single(c => c.Id == "portfolio-net-exposure").FinancialValue
            .Should().Be(PortfolioMetric(portfolio, "portfolio-net-exposure"));
        summary!.ConsolidatedCards.Single(c => c.Id == "portfolio-exposure").Value
            .Should().Be(portfolio.Risk.GrossExposure);
        summary.ConsolidatedCards.Single(c => c.Id == "portfolio-cash").FinancialValue!
            .ExactValue.Should().Be("100000");
        summary.Positions.Should().BeEquivalentTo(portfolio.Positions);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "?fundAccountId=unknown")]
    [InlineData(true, "")]
    public async Task FinancialIntegrity_PaperBook_OnlySuppliesExactEvidenceForAnUnscopedSingleAccount(
        bool multipleAccounts, string query)
    {
        var paper = multipleAccounts
            ? new PaperTradingPortfolio([
                new AccountDefinition("default", "Paper", AccountKind.Brokerage, 10000m),
                new AccountDefinition("other", "Other", AccountKind.Brokerage, 25000m)])
            : new PaperTradingPortfolio(10000m);
        paper.ApplyFill(new Sdk.ExecutionReport
        {
            OrderId = "synthetic",
            ReportType = Sdk.ExecutionReportType.Fill,
            Symbol = "AAPL270115C00100000",
            Side = Sdk.OrderSide.Buy,
            OrderStatus = Sdk.OrderStatus.Filled,
            FilledQuantity = 2m,
            FillPrice = 3m,
            Timestamp = new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero)
        }, ownerAccountId: null, contractMultiplier: 100m);
        await using var app = await CreateAppAsync(services => services.AddSingleton<IPortfolioState>(paper),
            currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var summary = await client.GetFromJsonAsync<WorkstationPortfolioSummaryPayload>(
            UiApiRoutes.WorkstationPortfolioSummary + query, ServerJsonOptions);
        var cash = summary!.ConsolidatedCards.Single(c => c.Id == "portfolio-cash").FinancialValue!;
        if (multipleAccounts || query.Length > 0)
        {
            summary.Positions.Should().BeEmpty("an unsupported scope cannot fall back to the entire account population");
            summary.Risk.GrossExposure.Should().Be("—");
            cash.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
            cash.ExactValue.Should().BeNull();
        }
        else
        {
            var row = summary.Positions.Single();
            row.QuantityValue!.ExactValue.Should().Be("2");
            row.ContractMultiplierValue!.ExactValue.Should().Be("100");
            cash.Availability.Should().Be(WorkstationFinancialAvailability.Complete);
        }
    }

    [Fact]
    public async Task FinancialIntegrity_ReplayedFuture_UsesTheBookedMultiplierOnBothScreens()
    {
        var paper = new PaperTradingPortfolio(1_000_000m);
        paper.ApplyRecordedFill(new Sdk.ExecutionReport
        {
            OrderId = "legacy-future",
            ReportType = Sdk.ExecutionReportType.Fill,
            Symbol = "ESZ6",
            Side = Sdk.OrderSide.Buy,
            OrderStatus = Sdk.OrderStatus.Filled,
            OrderQuantity = 1m,
            FilledQuantity = 1m,
            FillPrice = 6_000m,
            AssetClass = "Future",
            LotUnitKind = SecurityLotUnitKind.Contracts,
            LotMultiplier = 50m,
            Timestamp = new DateTimeOffset(2026, 11, 30, 20, 0, 0, TimeSpan.Zero)
        });
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IPortfolioState>(paper);
            services.AddSingleton<TimeProvider>(new IntegrityClock(0));
            services.AddSingleton(ClosingQuotes(("ESZ6", 6_010m)));
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);
        var trading = await client.GetFromJsonAsync<WorkstationTradingPayload>(
            UiApiRoutes.WorkstationTrading, ServerJsonOptions);
        foreach (var position in new[] { portfolio!.Positions.Single(), trading!.Positions.Single() })
        {
            position.ContractMultiplierValue!.ExactValue.Should().Be("1");
            decimal.Parse(position.ExposureExact!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(6_010m);
            decimal.Parse(position.UnrealizedPnlExact!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(10m);
        }
    }

    [Fact]
    public async Task FinancialIntegrity_MissingQuote_PreservesRetainedLossWithoutManufacturingAPrice()
    {
        await using var app = await CreateAppAsync(
            services => RegisterClosingPortfolio(services, includeUnpriced: true),
            currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);

        portfolio!.Positions.Should().HaveCount(3);
        portfolio.Positions.Count(p => p.Exposure != "—").Should().Be(2);
        var unpriced = portfolio.Positions.Single(p => p.Symbol == "NVDA");
        unpriced.MarkPrice.Should().Be("—");
        unpriced.Exposure.Should().Be("—");
        unpriced.QuantityValue!.ExactValue.Should().Be("10.125");
        unpriced.UnrealizedPnl.Should().StartWith("-");
        unpriced.UnrealizedPnlExact.Should().Be("-12500.75");
        unpriced.MarkPriceExact.Should().BeNull();
        unpriced.ExposureExact.Should().BeNull();
        var gross = PortfolioMetric(portfolio, "portfolio-total-exposure");
        gross.Availability.Should().Be(WorkstationFinancialAvailability.Partial);
        gross.CoveredCount.Should().Be(2);
        gross.TotalCount.Should().Be(3);
        PortfolioAmount(gross).Should().Be(1_275_000m, "the missing price cannot be replaced by cost");
        var pnl = PortfolioMetric(portfolio, "portfolio-unrealized-pnl");
        pnl.Availability.Should().Be(WorkstationFinancialAvailability.Complete);
        pnl.CoveredCount.Should().Be(3);
        pnl.TotalCount.Should().Be(3);
        PortfolioAmount(pnl).Should().Be(-12_500.75m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-net-pnl")).Should().Be(-12_500.75m);
        portfolio.Risk.Summary.Should().Contain("unmarked positions at cost");
    }

    [Fact]
    public async Task FinancialIntegrity_Trading_UsesExactFractionalQuantityAndOptionMultiplier()
    {
        const string option = "AAPL270115C00100000";
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(
                new ExecutionPosition("NVDA", 10, 8m, 0m, 0m) { ExactQuantity = 10.125m },
                new ExecutionPosition(option, -2, 2m, -200m, 0m) { ContractMultiplier = 100m }));
            services.AddSingleton<TimeProvider>(new IntegrityClock(0));
            services.AddSingleton(ClosingQuotes(("NVDA", 8m), (option, 3m)));
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        var trading = await client.GetFromJsonAsync<WorkstationTradingPayload>(
            UiApiRoutes.WorkstationTrading, ServerJsonOptions);

        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);
        foreach (var positions in new[] { trading!.Positions, portfolio!.Positions })
        {
            var fractional = positions.Single(p => p.Symbol == "NVDA");
            fractional.QuantityValue!.ExactValue.Should().Be("10.125");
            fractional.ContractMultiplierValue!.ExactValue.Should().Be("1");
            var shortOption = positions.Single(p => p.Symbol == option);
            shortOption.QuantityValue!.ExactValue.Should().Be("-2");
            shortOption.ContractMultiplierValue!.ExactValue.Should().Be("100");
        }

        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-total-exposure")).Should().Be(681m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-net-exposure")).Should().Be(-519m);
        PortfolioAmount(PortfolioMetric(portfolio, "portfolio-unrealized-pnl")).Should().Be(-200m);
        portfolio.Risk.GrossExposure.Should().Be("681 · Currency unavailable");
        portfolio.Risk.NetExposure.Should().Be("-519 · Currency unavailable");
        trading.PositionsAvailable.Should().BeTrue();
        var equity = trading.Positions.Single(p => p.Symbol == "NVDA");
        equity.Quantity.Should().Be("10.125");
        equity.Exposure.Should().Be("81 · Currency unavailable");
        var written = trading.Positions.Single(p => p.Symbol == option);
        written.Side.Should().Be("Short");
        written.Exposure.Should().Be("600 · Currency unavailable");
        written.UnrealizedPnl.Should().Be("-200 · Currency unavailable");
        trading.Risk.GrossExposure.Should().Be("681 · Currency unavailable");
        trading.Risk.NetExposure.Should().Be("-519 · Currency unavailable");
    }

    [Theory]
    [InlineData(false, "—", null, WorkstationFinancialAvailability.Unavailable)]
    [InlineData(true, "0 · Currency unavailable", "100000", WorkstationFinancialAvailability.Complete)]
    public async Task FinancialIntegrity_EmptyHoldings_DistinguishesMissingPortfolioFromVerifiedZero(
        bool portfolioAvailable, string expectedExposure, string? expectedCash, WorkstationFinancialAvailability availability)
    {
        await using var app = await CreateAppAsync(services =>
        {
            if (portfolioAvailable)
                services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState());
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);

        portfolio!.Positions.Should().BeEmpty();
        portfolio.Risk.GrossExposure.Should().Be(expectedExposure);
        var cash = portfolio.Metrics.Single(c => c.Id == "portfolio-cash").FinancialValue;
        cash!.Availability.Should().Be(availability);
        cash.ExactValue.Should().Be(expectedCash);
        cash.Currency.Should().BeNull("the paper portfolio supplies no currency");
        foreach (var id in new[] { "portfolio-open-positions", "portfolio-total-exposure", "portfolio-unrealized-pnl" })
        {
            var metric = PortfolioMetric(portfolio, id);
            metric.Availability.Should().Be(availability);
            metric.ExactValue.Should().Be(portfolioAvailable ? "0" : null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinancialIntegrity_TradingPositions_DistinguishesVerifiedEmptyBookFromMissingBook(bool available)
    {
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
            if (available)
                services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState());
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        using var trading = await ReadJsonAsync(client, UiApiRoutes.WorkstationTrading);

        trading.RootElement.GetProperty("positions").GetArrayLength().Should().Be(0);
        trading.RootElement.GetProperty("positionsAvailable").GetBoolean().Should().Be(available);
    }

    [Theory]
    [InlineData(UiApiRoutes.WorkstationPortfolio)]
    [InlineData(UiApiRoutes.WorkstationPortfolioSummary)]
    public async Task FinancialIntegrity_NoTradePermission_DeniesPopulatedPortfolio(string route)
    {
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(
                new ExecutionPosition("AAPL", 10_000, 125m, 0m, 0m))),
            currentUserPermissions: UserPermission.ViewStrategies);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("AAPL");
    }

    [Theory]
    [InlineData("?fundAccountId=unknown")]
    [InlineData("?fundAccountId=11111111-1111-1111-1111-111111111111")]
    [InlineData("?fundAccountId=all&fundAccountId=unknown")]
    [InlineData("?strategyId=unknown")]
    [InlineData("?entity=unrelated")]
    [InlineData("?asOf=2020-01-01")]
    public async Task FinancialIntegrity_UnsupportedScope_NeverReturnsUnfilteredRowsOrBalances(string query)
    {
        await using var app = await CreateAppAsync(
            services => RegisterClosingPortfolio(services), currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();

        foreach (var route in new[] { UiApiRoutes.WorkstationPortfolio, UiApiRoutes.WorkstationPortfolioSummary })
        {
            using var response = await ReadJsonAsync(client, route + query);
            var data = response.RootElement;
            data.GetProperty("positions").GetArrayLength().Should().Be(0);
            data.GetProperty("risk").GetProperty("grossExposure").GetString().Should().Be("—");
            var cards = data.GetProperty(route == UiApiRoutes.WorkstationPortfolio ? "metrics" : "consolidatedCards");
            foreach (var item in cards.EnumerateArray().Where(m => m.GetProperty("id").GetString() != "portfolio-runs"))
            {
                item.GetProperty("value").GetString().Should().Be("—");
                item.GetProperty("financialValue").GetProperty("availability").GetString().Should().Be("Unavailable");
            }
        }
    }

    [Fact]
    public async Task FinancialIntegrity_WholeBookSummary_RecognizesExplicitReportingScopeAndDeclaredCurrency()
    {
        var ledger = new Meridian.Ledger.Ledger(Meridian.Ledger.LedgerPolicy.Trading("EUR"));
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton<IPortfolioState>(new PaperTradingPortfolio(9_007_199_254_740_993.01m, ledger)),
            currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var summary = await client.GetFromJsonAsync<WorkstationPortfolioSummaryPayload>(
            UiApiRoutes.WorkstationPortfolioSummary + "?fundAccountId=all&strategyId=all&entity=portfolio", ServerJsonOptions);

        var cash = summary!.ConsolidatedCards.Single(c => c.Id == "portfolio-cash");
        cash.FinancialValue!.ExactValue.Should().Be("9007199254740993.01");
        cash.FinancialValue.Currency.Should().Be("EUR");
        cash.Value.Should().NotContain("$");
    }

    [Fact]
    public async Task FinancialIntegrity_StaleMarks_PreserveObservationAndDoNotCertifyCurrentCoverage()
    {
        await using var app = await CreateAppAsync(
            services => RegisterClosingPortfolio(services, daysLater: 10), currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);
        var gross = PortfolioMetric(portfolio!, "portfolio-total-exposure");
        gross.Availability.Should().Be(WorkstationFinancialAvailability.Stale);
        gross.ObservedAtUtc.Should().Be(IntegrityClose);
        PortfolioAmount(gross).Should().Be(1_275_000m);
        var summary = await client.GetFromJsonAsync<WorkstationPortfolioSummaryPayload>(
            UiApiRoutes.WorkstationPortfolioSummary, ServerJsonOptions);
        summary!.Telemetry.IsStale.Should().BeTrue();
        summary.Telemetry.StaleReason.Should().Be("stale-valuation");
        PortfolioMetric(portfolio!, "portfolio-cash").Availability.Should().Be(WorkstationFinancialAvailability.Complete);
    }

    [Theory]
    [InlineData(-86400)]
    [InlineData(-1)]
    public async Task FinancialIntegrity_FutureMarks_DoNotEstablishExposure(int secondsAfterClose)
    {
        await using var app = await CreateAppAsync(
            services => RegisterClosingPortfolio(services, secondsLater: secondsAfterClose),
            currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);
        var gross = PortfolioMetric(portfolio!, "portfolio-total-exposure");
        gross.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
        gross.ExactValue.Should().BeNull();
        gross.CoveredCount.Should().Be(0);
        gross.TotalCount.Should().Be(2);
        portfolio!.Positions.Should().OnlyContain(p => p.MarkPriceExact == null);
    }

    [Fact]
    public async Task FinancialIntegrity_NoMarks_WithholdsExposureAndKeepsRetainedRealizedAndUnrealizedPnl()
    {
        await using var app = await CreateAppAsync(services =>
            services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(
                new ExecutionPosition("AAPL", 10, 125m, -21.25m, 50.50m))),
            currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var portfolio = await client.GetFromJsonAsync<WorkstationPortfolioPayload>(
            UiApiRoutes.WorkstationPortfolio, ServerJsonOptions);
        var gross = PortfolioMetric(portfolio!, "portfolio-total-exposure");
        gross.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
        gross.ExactValue.Should().BeNull();
        gross.CoveredCount.Should().Be(0);
        gross.TotalCount.Should().Be(1);
        PortfolioAmount(PortfolioMetric(portfolio!, "portfolio-realized-pnl")).Should().Be(50.50m);
        PortfolioAmount(PortfolioMetric(portfolio!, "portfolio-unrealized-pnl")).Should().Be(-21.25m);
        PortfolioAmount(PortfolioMetric(portfolio!, "portfolio-net-pnl")).Should().Be(29.25m);
    }

    private static WorkstationFinancialValueDto PortfolioMetric(WorkstationPortfolioPayload payload, string id) =>
        payload.Metrics.Single(c => c.Id == id).FinancialValue!;

    private static decimal PortfolioAmount(WorkstationFinancialValueDto evidence) =>
        decimal.Parse(evidence.ExactValue!, CultureInfo.InvariantCulture);

    private static readonly DateTimeOffset IntegrityClose = new(2026, 11, 30, 21, 0, 0, TimeSpan.Zero);

    private sealed class IntegrityClock(int daysLater, int secondsLater = 0) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => IntegrityClose.AddDays(daysLater).AddSeconds(secondsLater);
    }

    private static void RegisterClosingPortfolio(
        IServiceCollection services, bool includeUnpriced = false, int daysLater = 0, int secondsLater = 0)
    {
        services.AddSingleton<TimeProvider>(new IntegrityClock(daysLater, secondsLater));
        var positions = new List<ExecutionPosition>
        {
            new("AAPL", 10_000, 125m, 0m, 0m),
            new("MSFT", 250, 100m, 0m, 0m)
        };
        if (includeUnpriced)
            positions.Add(new ExecutionPosition("NVDA", 10, 2_000m, -12_500.75m, 0m) { ExactQuantity = 10.125m });

        services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(positions.ToArray()));
        services.AddSingleton(ClosingQuotes(("AAPL", 125m), ("MSFT", 100m)));
    }

    private static QuoteCollector ClosingQuotes(params (string Symbol, decimal Mid)[] quotes)
    {
        var collector = new QuoteCollector(new TestMarketEventPublisher());
        foreach (var (symbol, mid) in quotes)
        {
            collector.OnQuote(new MarketQuoteUpdate(
                IntegrityClose, symbol, mid - 0.01m, 100, mid + 0.01m, 100, Source: "TEST"));
        }

        return collector;
    }
}
