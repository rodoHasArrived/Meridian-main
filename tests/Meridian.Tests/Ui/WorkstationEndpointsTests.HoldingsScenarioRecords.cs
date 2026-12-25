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
using static Meridian.Tests.TestHelpers.SharedEndpointGraph;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string ScenarioRecordsRoute = "/api/portfolio/scenario/records";
    private const string ScenarioChoicesRoute = "/api/portfolio/scenario/choices";

    [Fact]
    public async Task ScenarioRecords_OverHttp_KeepReopenCompareAndTryChoices_WithoutTouchingThePortfolio()
    {
        var root = Directory.CreateTempSubdirectory("meridian-scenario-records-http-").FullName;
        try
        {
            Task<EndpointTestApp> OpenAsync(IPortfolioState state, decimal bid, decimal ask)
            {
                var quotes = new QuoteCollector(new Meridian.Tests.TestHelpers.TestMarketEventPublisher());
                quotes.OnQuote(Quote("AAPL", bid, ask));
                return CreateAppAsync(services =>
                {
                    RegisterScenarioRecords(services, root, state);
                    services.AddSingleton(quotes);
                }, currentUserPermissions: UserPermission.ViewTrades);
            }

            // 100 shares at 200: a 20% fall loses 4,000.
            var hundred = new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m));
            await using var before = await OpenAsync(hundred, 199.90m, 200.10m);
            var kept = await before.GetTestClient().PostAsJsonAsync(ScenarioRecordsRoute, new HoldingsScenarioKeepRequest(new(-20m), "Before earnings"), ServerJsonOptions);
            kept.StatusCode.Should().Be(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync());
            var record = (await kept.Content.ReadFromJsonAsync<HoldingsScenarioRecordDto>(ServerJsonOptions))!;
            record.Result.Current!.Change.Should().Be(-4_000m);
            record.Source.Should().Be(HoldingsScenarioRecordTokens.SourcePaper);
            hundred.Positions["AAPL"].Quantity.Should().Be(100);

            // Another host over the same storage, where the account now has 150 shares at 100: a 20% fall loses 3,000.
            var more = new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 150, 150m, 0m, 0m));
            await using var after = await OpenAsync(more, 99.90m, 100.10m);
            var client = after.GetTestClient();
            var list = (await client.GetFromJsonAsync<HoldingsScenarioRecordListDto>(ScenarioRecordsRoute, ServerJsonOptions))!;
            list.Records.Should().ContainSingle().Which.Name.Should().Be("Before earnings");
            var reopened = (await client.GetFromJsonAsync<HoldingsScenarioRecordDto>($"{ScenarioRecordsRoute}/{record.RecordId}", ServerJsonOptions))!;
            reopened.Result.Current!.Change.Should().Be(-4_000m, "a kept result does not follow the market");

            var compared = await client.PostAsync($"{ScenarioRecordsRoute}/{record.RecordId}/since", null);
            compared.StatusCode.Should().Be(HttpStatusCode.OK, await compared.Content.ReadAsStringAsync());
            var since = (await compared.Content.ReadFromJsonAsync<HoldingsScenarioSinceDto>(ServerJsonOptions))!;
            since.Reproduced.Should().BeTrue();
            // Holdings 50 x -40 = -2,000; market 100 x 20 = 2,000; both 50 x 20 = 1,000.
            since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(1_000m, -2_000m, 2_000m, 1_000m, 0m));

            async Task<HoldingsChoicesDto> ChoicesAsync(string? recordId)
            {
                var response = await client.PostAsJsonAsync(ScenarioChoicesRoute,
                    new HoldingsChoicesRequest([new("Fall", -20m)], [new("Buy more", [new("AAPL", 2_000m)])], RecordId: recordId), ServerJsonOptions);
                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
                return (await response.Content.ReadFromJsonAsync<HoldingsChoicesDto>(ServerJsonOptions))!;
            }

            var today = await ChoicesAsync(null);
            today.DoingNothing!.Changes.Should().Equal(-3_000m);
            today.Choices.Single().Changes.Should().Equal(-43_000m);
            today.Choices.Single().CashAfter.Should().Be(-100_000m, "the test book has 100,000 in cash and 2,000 shares cost 200,000");
            (await ChoicesAsync(record.RecordId)).DoingNothing!.Changes.Should().Equal(-4_000m);

            (await client.DeleteAsync($"{ScenarioRecordsRoute}/{record.RecordId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await client.DeleteAsync($"{ScenarioRecordsRoute}/{record.RecordId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync($"{ScenarioRecordsRoute}/{record.RecordId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            more.Positions["AAPL"].Quantity.Should().Be(150);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ScenarioRecords_OverHttp_NeedTradeAccessAndTheRightScope_AndExplainRefusals()
    {
        var root = Directory.CreateTempSubdirectory("meridian-scenario-records-http-").FullName;
        try
        {
            void Register(IServiceCollection services) => RegisterScenarioRecords(services, root, new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m)));
            await using var app = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewTrades);
            var client = app.GetTestClient();
            var missing = $"{ScenarioRecordsRoute}/{Guid.NewGuid():N}";
            var fall = new HoldingsChoicesRequest([new("Fall", -20m)], []);
            async Task<HttpStatusCode> KeepAsync(string query, HoldingsScenarioKeepRequest request) =>
                (await client.PostAsJsonAsync(ScenarioRecordsRoute + query, request, ServerJsonOptions)).StatusCode;

            (await KeepAsync("", new(new(), ""))).Should().Be(HttpStatusCode.BadRequest);
            (await KeepAsync("", new(new(), "No price"))).Should().Be(HttpStatusCode.Conflict, "nothing could be repriced, so there is nothing to keep");
            (await KeepAsync("?fundAccountId=not-an-account", new(new(), "x"))).Should().Be(HttpStatusCode.BadRequest);
            // The book belongs to no fund account, so another account's id reaches neither it nor its records.
            var other = $"?fundAccountId={Guid.NewGuid():D}";
            (await KeepAsync(other, new(new(), "x"))).Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(ScenarioRecordsRoute + other)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(missing + other)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.PostAsJsonAsync(ScenarioChoicesRoute + other, fall, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.DeleteAsync(missing + other)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(missing)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.PostAsync($"{missing}/since", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.PostAsJsonAsync(ScenarioChoicesRoute, fall with { RecordId = "../x" }, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.PostAsJsonAsync(ScenarioChoicesRoute, fall with { Conditions = [] }, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            var damaged = Path.Combine(root, "risk", "holdings-scenarios", "whole-book");
            Directory.CreateDirectory(damaged);
            await File.WriteAllTextAsync(Path.Combine(damaged, $"{new string('a', 32)}.json"), "{}");
            (await client.GetAsync($"{ScenarioRecordsRoute}/{new string('a', 32)}")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

            await using var denied = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewStrategies);
            var outsider = denied.GetTestClient();
            (await outsider.GetAsync(ScenarioRecordsRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.GetAsync(missing)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.DeleteAsync(missing)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.PostAsync($"{missing}/since", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.PostAsJsonAsync(ScenarioRecordsRoute, new HoldingsScenarioKeepRequest(new(), "x"), ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.PostAsJsonAsync(ScenarioChoicesRoute, fall, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            await using var bare = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
            (await bare.GetTestClient().GetAsync(ScenarioRecordsRoute)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await bare.GetTestClient().PostAsJsonAsync(ScenarioChoicesRoute, fall, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void RegisterScenarioRecords(IServiceCollection services, string root, IPortfolioState state)
    {
        RegisterRunReadServices(services);
        services.AddSingleton(state);
        var scenarios = new HoldingsScenarioService(new StrategyBuilderDiscoveryService(root));
        services.AddSingleton(scenarios);
        services.AddSingleton(new HoldingsScenarioRecordService(scenarios, root));
    }
}
