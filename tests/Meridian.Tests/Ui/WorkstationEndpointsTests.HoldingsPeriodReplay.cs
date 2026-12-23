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
    private const string PeriodReplayRoute = "/api/portfolio/period-replay";

    [Fact]
    public async Task PeriodReplay_OverHttp_MovesTheHoldingsThePortfolioPageShows_WithoutChangingThem()
    {
        var root = Directory.CreateTempSubdirectory("meridian-replay-http-").FullName;
        try
        {
            // AAPL falls 10% at move 5 and another 5% at move 9; TSLA falls 4%, then gains 2%.
            await WriteLossBarsAsync(root, "AAPL", (5, -0.10m), (9, -0.05m));
            await WriteLossBarsAsync(root, "TSLA", (5, -0.04m), (9, 0.02m));
            var quotes = new QuoteCollector(new Meridian.Tests.TestHelpers.TestMarketEventPublisher());
            quotes.OnQuote(Quote("AAPL", 199.90m, 200.10m));
            quotes.OnQuote(Quote("TSLA", 249.00m, 251.00m));
            var state = new LiveMarkTestPortfolioState(
                new ExecutionPosition("AAPL", 100, 150m, 0m, 0m), new ExecutionPosition("TSLA", -40, 300m, 0m, 0m));
            await using var app = await CreateAppAsync(services =>
            {
                RegisterRunReadServices(services);
                services.AddSingleton<IPortfolioState>(state);
                services.AddSingleton(quotes);
                services.AddSingleton(new HoldingsPeriodReplayService(new StrategyBuilderDiscoveryService(root)));
            }, currentUserPermissions: UserPermission.ViewTrades);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            var response = await app.GetTestClient().PostAsJsonAsync(PeriodReplayRoute,
                new HoldingsPeriodReplayRequest(today.AddDays(-20), today, Trades: [new("AAPL", -100m)]), ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var replay = (await response.Content.ReadFromJsonAsync<HoldingsPeriodReplayDto>(ServerJsonOptions))!;
            // Marked at 200 and 250, as on the portfolio page: AAPL +20,000 and TSLA -10,000.
            // AAPL: 0.90 x 0.95 = -14.5%, so -2,900. TSLA: 0.96 x 1.02 = -2.08%, so +208.
            replay.Holdings.Select(row => row.MarketValue).Should().Equal(20_000m, -10_000m);
            replay.Holdings.Select(row => row.Change).Should().Equal(-2_900m, 208m);
            replay.Current!.EndChange.Should().Be(-2_692m);
            replay.Current.EndOfPortfolio.Should().BeApproximately(-2_692m / 250_000m, 1e-6m);
            replay.Proposed!.EndChange.Should().Be(208m, "only the short is left");
            state.Positions["AAPL"].Quantity.Should().Be(100, "a tried trade is not an order");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PeriodReplay_OverHttp_NeedsTradeAccess_RefusesUnknownScopes_AndExplainsWhatIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("meridian-replay-http-").FullName;
        try
        {
            void Register(IServiceCollection services)
            {
                RegisterRunReadServices(services);
                var quotes = new QuoteCollector(new Meridian.Tests.TestHelpers.TestMarketEventPublisher());
                quotes.OnQuote(Quote("AAPL", 199.90m, 200.10m));
                services.AddSingleton(quotes);
                services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m)));
                services.AddSingleton(new HoldingsPeriodReplayService(new StrategyBuilderDiscoveryService(root)));
            }

            var search = new HoldingsPeriodReplayRequest(StretchSessions: 21);
            await using var app = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewTrades);
            var client = app.GetTestClient();
            async Task<HttpResponseMessage> PostAsync(string query, HoldingsPeriodReplayRequest request) =>
                await client.PostAsJsonAsync(PeriodReplayRoute + query, request, ServerJsonOptions);

            (await PostAsync("", new())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await PostAsync("?fundAccountId=not-an-account", search)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            // The book belongs to no fund account, so another account's id must not return it.
            (await PostAsync($"?fundAccountId={Guid.NewGuid():D}", search)).StatusCode.Should().Be(HttpStatusCode.Conflict);

            var empty = await PostAsync("", search);
            empty.StatusCode.Should().Be(HttpStatusCode.OK);
            var replay = (await empty.Content.ReadFromJsonAsync<HoldingsPeriodReplayDto>(ServerJsonOptions))!;
            replay.Status.Should().Be(HoldingsPeriodReplayTokens.StatusUnavailable);
            replay.Current.Should().BeNull("no stored history is not the same as no loss");
            replay.Holdings.Single().LeftOut.Should().Be(HoldingsPeriodReplayTokens.LeftOutHistory);
            replay.Holdings.Single().Excluded.Should().Contain("No daily bars are stored");

            await using var denied = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewStrategies);
            (await denied.GetTestClient().PostAsJsonAsync(PeriodReplayRoute, search, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            await using var bare = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
            (await bare.GetTestClient().PostAsJsonAsync(PeriodReplayRoute, search, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
