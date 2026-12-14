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

        // The exact exposure is 1,275,000. Neither the rounded headline nor the two
        // abbreviated display strings are valid inputs to a client-side calculation.
        portfolio!.Positions.Should().HaveCount(2);
        portfolio.Positions.Single(p => p.Symbol == "AAPL").Exposure.Should().Be("+$1.25M");
        portfolio.Positions.Single(p => p.Symbol == "MSFT").Exposure.Should().Be("+$25K");
        portfolio.Positions.Should().OnlyContain(p => p.UnrealizedPnl == "+$0");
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
        var row = summary!.Positions.Single();
        var cash = summary.ConsolidatedCards.Single(c => c.Id == "portfolio-cash").FinancialValue!;
        if (multipleAccounts || query.Length > 0)
        {
            row.QuantityValue.Should().BeNull();
            row.ContractMultiplierValue.Should().BeNull();
            cash.Availability.Should().Be(WorkstationFinancialAvailability.Unavailable);
            cash.ExactValue.Should().BeNull();
        }
        else
        {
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

        portfolio.Risk.GrossExposure.Should().Be("+$681");
        portfolio.Risk.NetExposure.Should().Be("-$519");
        var equity = trading.Positions.Single(p => p.Symbol == "NVDA");
        equity.Quantity.Should().Be("10.125");
        equity.Exposure.Should().Be("+$81");
        var written = trading.Positions.Single(p => p.Symbol == option);
        written.Side.Should().Be("Short");
        written.Exposure.Should().Be("+$600");
        written.UnrealizedPnl.Should().Be("-$200");
        trading.Risk.GrossExposure.Should().Be("+$681");
        trading.Risk.NetExposure.Should().Be("-$519");
    }

    [Theory]
    [InlineData(false, "—", null, WorkstationFinancialAvailability.Unavailable)]
    [InlineData(true, "+$0", "100000", WorkstationFinancialAvailability.Complete)]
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

    private static void RegisterClosingPortfolio(IServiceCollection services, bool includeUnpriced = false)
    {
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
        var close = new DateTimeOffset(2026, 11, 30, 21, 0, 0, TimeSpan.Zero);
        foreach (var (symbol, mid) in quotes)
        {
            collector.OnQuote(new MarketQuoteUpdate(
                close, symbol, mid - 0.01m, 100, mid + 0.01m, 100, Source: "TEST"));
        }

        return collector;
    }
}
