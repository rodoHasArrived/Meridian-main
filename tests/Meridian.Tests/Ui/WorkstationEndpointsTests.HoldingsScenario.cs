using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Collectors;
using Meridian.Execution.Models;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string ScenarioRoute = "/api/portfolio/scenario";

    [Fact]
    public async Task Scenario_OverHttp_RepricesTheHoldingsAndMarksThePortfolioPageShows_WithoutChangingThem()
    {
        var root = Directory.CreateTempSubdirectory("meridian-scenario-http-").FullName;
        try
        {
            // Two years out, struck at 200 with the share at 200. Any price between 0 and 200 has a volatility.
            var call = $"AAPL{DateTime.UtcNow.AddYears(2):yyMMdd}C00200000";
            var quotes = new QuoteCollector(new Meridian.Tests.TestHelpers.TestMarketEventPublisher());
            quotes.OnQuote(Quote("AAPL", 199.90m, 200.10m));
            quotes.OnQuote(Quote("TSLA", 249.00m, 251.00m));
            quotes.OnQuote(Quote(call, 29.90m, 30.10m));
            var state = new LiveMarkTestPortfolioState(
                new ExecutionPosition("AAPL", 100, 150m, 0m, 0m), new ExecutionPosition("TSLA", -40, 300m, 0m, 0m),
                new ExecutionPosition(call, -1, 20m, 0m, 0m) { ContractMultiplier = 100m });
            await using var app = await CreateAppAsync(services =>
            {
                RegisterRunReadServices(services);
                services.AddSingleton<IPortfolioState>(state);
                services.AddSingleton(quotes);
                services.AddSingleton(new HoldingsScenarioService(new StrategyBuilderDiscoveryService(root)));
            }, currentUserPermissions: UserPermission.ViewTrades);

            var response = await app.GetTestClient().PostAsJsonAsync(ScenarioRoute,
                new HoldingsScenarioRequest(-20m, LossLimitPercent: 1m, Trades: [new("AAPL", -100m)]), ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var scenario = (await response.Content.ReadFromJsonAsync<HoldingsScenarioDto>(ServerJsonOptions))!;
            scenario.Status.Should().Be(HoldingsScenarioTokens.StatusEvaluated);
            scenario.Holdings.Select(row => row.MarketValue).Should().Equal(20_000m, -10_000m, -3_000m);
            scenario.Holdings[0].Change.Should().Be(-4_000m, "100 shares at 200 fall 20%");
            scenario.Holdings[1].Change.Should().Be(2_000m, "a short gains");
            scenario.Holdings[2].UnderlyingPrice.Should().Be(200m);
            scenario.Holdings[2].Change.Should().BeInRange(1_000m, 3_000m, "a sold call gains when the share falls, by no more than its price");
            scenario.PricesFrom.Should().NotBeNull();
            // Selling the shares takes their 4,000 loss away and leaves the call uncovered.
            (scenario.Proposed!.Change - scenario.Current!.Change).Should().Be(4_000m);
            scenario.LossLimit!.LossAmount.Should().Be(2_500m, "1% of the book's 250,000");
            scenario.LossLimit.ProposedRising!.Status.Should().Be(HoldingsScenarioTokens.BreachReached, "both shorts lose when prices rise");
            state.Positions["AAPL"].Quantity.Should().Be(100, "a tried trade is not an order");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Scenario_OverHttp_NeedsTradeAccess_RefusesUnknownScopes_AndExplainsWhatIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("meridian-scenario-http-").FullName;
        try
        {
            void Register(IServiceCollection services)
            {
                RegisterRunReadServices(services);
                services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m)));
                services.AddSingleton(new HoldingsScenarioService(new StrategyBuilderDiscoveryService(root)));
            }

            await using var app = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewTrades);
            var client = app.GetTestClient();
            async Task<HttpResponseMessage> PostAsync(string query, HoldingsScenarioRequest request) =>
                await client.PostAsJsonAsync(ScenarioRoute + query, request, ServerJsonOptions);

            (await PostAsync("", new(-100m))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await PostAsync("?fundAccountId=not-an-account", new())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            // The book belongs to no fund account, so another account's id must not return it.
            (await PostAsync($"?fundAccountId={Guid.NewGuid():D}", new())).StatusCode.Should().Be(HttpStatusCode.Conflict);

            var unmarked = await PostAsync("", new());
            unmarked.StatusCode.Should().Be(HttpStatusCode.OK);
            var scenario = (await unmarked.Content.ReadFromJsonAsync<HoldingsScenarioDto>(ServerJsonOptions))!;
            scenario.Status.Should().Be(HoldingsScenarioTokens.StatusUnavailable);
            scenario.Current.Should().BeNull("a holding without a price is not one that cannot lose");
            scenario.Holdings.Single().Excluded.Should().Contain("no current price");

            await using var denied = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewStrategies);
            (await denied.GetTestClient().PostAsJsonAsync(ScenarioRoute, new HoldingsScenarioRequest(), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

            await using var bare = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
            (await bare.GetTestClient().PostAsJsonAsync(ScenarioRoute, new HoldingsScenarioRequest(), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
