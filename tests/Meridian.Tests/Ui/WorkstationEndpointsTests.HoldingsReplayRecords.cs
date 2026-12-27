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
    private const string ReplayRecordsRoute = "/api/portfolio/period-replay/records";

    [Fact]
    public async Task ReplayRecords_OverHttp_KeepReopenCompareAndDelete_WithoutTouchingThePortfolio()
    {
        var root = Directory.CreateTempSubdirectory("meridian-replay-records-http-").FullName;
        try
        {
            // AAPL falls 10% at move 5 and another 5% at move 9: 0.90 x 0.95 = -14.5%.
            await WriteLossBarsAsync(root, "AAPL", (5, -0.10m), (9, -0.05m));
            Task<EndpointTestApp> OpenAsync(IPortfolioState state, decimal bid, decimal ask)
            {
                var quotes = new QuoteCollector(new Meridian.Tests.TestHelpers.TestMarketEventPublisher());
                quotes.OnQuote(Quote("AAPL", bid, ask));
                return CreateAppAsync(services =>
                {
                    RegisterReplayRecords(services, root, state);
                    services.AddSingleton(quotes);
                }, currentUserPermissions: UserPermission.ViewTrades);
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var hundred = new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m));
            await using var before = await OpenAsync(hundred, 199.90m, 200.10m);
            var kept = await before.GetTestClient().PostAsJsonAsync(ReplayRecordsRoute, new HoldingsReplayKeepRequest(new(today.AddDays(-20), today), "Two bad days"), ServerJsonOptions);
            kept.StatusCode.Should().Be(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync());
            var record = (await kept.Content.ReadFromJsonAsync<HoldingsReplayRecordDto>(ServerJsonOptions))!;
            record.Result.Current!.EndChange.Should().Be(-2_900m, "20,000 falls 14.5%");

            // Another host over the same storage, where the account now has 150 shares at 100.
            var more = new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 150, 150m, 0m, 0m));
            await using var after = await OpenAsync(more, 99.90m, 100.10m);
            var client = after.GetTestClient();
            (await client.GetFromJsonAsync<HoldingsReplayRecordListDto>(ReplayRecordsRoute, ServerJsonOptions))!
                .Records.Should().ContainSingle().Which.EndChange.Should().Be(-2_900m);
            (await client.GetFromJsonAsync<HoldingsReplayRecordDto>($"{ReplayRecordsRoute}/{record.RecordId}", ServerJsonOptions))!.Name.Should().Be("Two bad days");

            var compared = await client.PostAsync($"{ReplayRecordsRoute}/{record.RecordId}/since", null);
            compared.StatusCode.Should().Be(HttpStatusCode.OK, await compared.Content.ReadAsStringAsync());
            var since = (await compared.Content.ReadFromJsonAsync<HoldingsReplaySinceDto>(ServerJsonOptions))!;
            since.Reproduced.Should().BeTrue(since.ReproductionNote);
            // 29.00 a share then, 14.50 now. Holdings 50 x -29 = -1,450; market 100 x 14.5 = 1,450; both 50 x 14.5 = 725.
            since.Difference.Should().Be(new HoldingsScenarioDifferenceDto(725m, -1_450m, 1_450m, 725m, 0m));

            (await client.DeleteAsync($"{ReplayRecordsRoute}/{record.RecordId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await client.GetAsync($"{ReplayRecordsRoute}/{record.RecordId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            more.Positions["AAPL"].Quantity.Should().Be(150);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReplayRecords_OverHttp_NeedTradeAccessAndTheRightScope_AndExplainRefusals()
    {
        var root = Directory.CreateTempSubdirectory("meridian-replay-records-http-").FullName;
        try
        {
            void Register(IServiceCollection services) => RegisterReplayRecords(services, root, new LiveMarkTestPortfolioState(new ExecutionPosition("AAPL", 100, 150m, 0m, 0m)));
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var keep = new HoldingsReplayKeepRequest(new(today.AddDays(-20), today), "x");
            var missing = $"{ReplayRecordsRoute}/{Guid.NewGuid():N}";
            var other = $"?fundAccountId={Guid.NewGuid():D}";
            await using var app = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewTrades);
            var client = app.GetTestClient();

            (await client.PostAsJsonAsync(ReplayRecordsRoute, keep with { Name = "" }, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync(ReplayRecordsRoute, keep, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Conflict, "nothing could be replayed");
            (await client.GetAsync(ReplayRecordsRoute + "?fundAccountId=not-an-account")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync(ReplayRecordsRoute + other, keep, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(ReplayRecordsRoute + other)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.DeleteAsync(missing + other)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.GetAsync(missing)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.DeleteAsync(missing)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.PostAsync($"{missing}/since", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            await using var denied = await CreateAppAsync(Register, currentUserPermissions: UserPermission.ViewStrategies);
            var outsider = denied.GetTestClient();
            (await outsider.GetAsync(ReplayRecordsRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.GetAsync(missing)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.DeleteAsync(missing)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.PostAsync($"{missing}/since", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await outsider.PostAsJsonAsync(ReplayRecordsRoute, keep, ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            await using var bare = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
            (await bare.GetTestClient().GetAsync(ReplayRecordsRoute)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void RegisterReplayRecords(IServiceCollection services, string root, IPortfolioState state)
    {
        RegisterRunReadServices(services);
        services.AddSingleton(state);
        services.AddSingleton(new HoldingsReplayRecordService(new HoldingsPeriodReplayService(new StrategyBuilderDiscoveryService(root)), root));
    }
}
