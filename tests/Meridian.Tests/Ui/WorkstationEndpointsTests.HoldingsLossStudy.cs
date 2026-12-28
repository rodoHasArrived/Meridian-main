using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Execution.Models;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string LossStudyRoute = "/api/portfolio/loss-study";

    [Fact]
    public async Task LossStudy_OverHttp_ReplaysStoredMovesOnTheHoldingsAndMarksThePortfolioPageShows()
    {
        var root = Directory.CreateTempSubdirectory("meridian-loss-study-http-").FullName;
        try
        {
            // 20 moves, all zero but two. At 90% the tail is those two sessions.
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
                services.AddSingleton(new HoldingsLossStudyService(new StrategyBuilderDiscoveryService(root)));
            }, currentUserPermissions: UserPermission.ViewTrades);
            var client = app.GetTestClient();

            var response = await client.PostAsJsonAsync(LossStudyRoute,
                new HoldingsLossStudyRequest(20, 0.90m, Trades: [new("AAPL", -100m)]), ServerJsonOptions);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var study = (await response.Content.ReadFromJsonAsync<HoldingsLossStudyDto>(ServerJsonOptions))!;
            // Marked at 200 and 250, as on the portfolio page: AAPL +20,000 and TSLA -10,000.
            // Move 5: -2,000 + 400 = -1,600. Move 9: -1,000 - 200 = -1,200.
            study.Holdings.Select(row => row.MarketValue).Should().Equal(20_000m, -10_000m);
            study.Current!.ExpectedShortfall.Should().BeApproximately(1_400d, 0.01);
            study.Current.ExpectedShortfallOfPortfolio.Should().BeApproximately(1_400d / 250_000d, 1e-7);
            study.Currency.Should().BeNull("this book does not state one");
            study.Distribution!.Current.MeanLoss.Value.Should().BeApproximately(140, 1e-8);
            study.Distribution.Proposed!.MeanLoss.Value.Should().BeApproximately(-10, 1e-8);
            study.Distribution.Sessions.Should().Be(20);
            study.Distribution.Change.Should().BeNull();
            study.Distribution.ComparisonUnavailable.Should().Be("Currency unknown");
            // Without AAPL only the short is left: +400, then -200. The worst two sessions are -200 and 0.
            study.Proposed!.ExpectedShortfall.Should().BeApproximately(100d, 0.01);
            state.Positions["AAPL"].Quantity.Should().Be(100, "a tried trade is not an order");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LossStudy_OverHttp_NeedsTradeAccess_RefusesUnknownScopes_AndExplainsWhatIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("meridian-loss-study-http-").FullName;
        try
        {
            void Register(IServiceCollection services)
            {
                RegisterRunReadServices(services);
                services.AddSingleton<IPortfolioState>(new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m)));
                services.AddSingleton(new HoldingsLossStudyService(new StrategyBuilderDiscoveryService(root)));
            }

            await using var app = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewTrades);
            var client = app.GetTestClient();
            async Task<HttpResponseMessage> PostAsync(string query, HoldingsLossStudyRequest request) =>
                await client.PostAsJsonAsync(LossStudyRoute + query, request, ServerJsonOptions);

            (await PostAsync("", new(5))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await PostAsync("?fundAccountId=not-an-account", new())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            // The book belongs to no fund account, so another account's id must not return it.
            (await PostAsync($"?fundAccountId={Guid.NewGuid():D}", new())).StatusCode.Should().Be(HttpStatusCode.Conflict);

            var empty = await PostAsync("", new());
            empty.StatusCode.Should().Be(HttpStatusCode.OK);
            var study = (await empty.Content.ReadFromJsonAsync<HoldingsLossStudyDto>(ServerJsonOptions))!;
            study.Status.Should().Be(HoldingsLossStudyTokens.StatusUnavailable);
            study.Current.Should().BeNull("no stored history is not the same as no loss");
            study.Holdings.Single().Excluded.Should().Contain("No daily bars are stored");

            await using var denied = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewStrategies);
            (await denied.GetTestClient().PostAsJsonAsync(LossStudyRoute, new HoldingsLossStudyRequest(), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

            await using var bare = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
            (await bare.GetTestClient().PostAsJsonAsync(LossStudyRoute, new HoldingsLossStudyRequest(), ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WriteLossBarsAsync(string root, string symbol, params (int Move, decimal Return)[] named)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var price = 100m;
        var lines = new List<string>();
        for (var i = 0; i <= 20; i++)
        {
            price = Math.Round(price * (1m + named.Where(item => item.Move == i).Sum(item => item.Return)), 12);
            var bar = new HistoricalBar(symbol, today.AddDays(i - 20), price, price, price, price, 1_000, "alpha", i + 1,
                PriceBasis: HistoricalPriceBasis.FullyAdjusted);
            lines.Add(JsonSerializer.Serialize(
                MarketEvent.HistoricalBar(bar.ToTimestampUtc(), symbol, bar, "alpha", bar.SequenceNumber), MarketDataJsonContext.HighPerformanceOptions));
        }

        var directory = Path.Combine(root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        await File.WriteAllLinesAsync(Path.Combine(directory, "alpha.jsonl"), lines);
    }
}
