using System.Text.Json;
using FluentAssertions;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The MCP portfolio tools read the same server-computed positions, exposure, readiness and cash
/// ladder the Portfolio and Trading workspaces show, through a real operator session against the
/// real endpoints. Figures are relayed as the server computed them, and an unconfigured service is
/// stated rather than presented as an empty book.
/// </summary>
public sealed partial class WorkstationEndpointsTests
{
    private const string McpPortfolioAccount = "7d1e2f3a-4b5c-4d6e-8f9a-0b1c2d3e4f5a";

    [Fact]
    public async Task McpPortfolioTools_RelayServerComputedPositionsExposureAndCashLadder_ThroughTheOperatorSession()
    {
        var aggregator = Substitute.For<IAggregatePortfolioService>();
        aggregator.GetAggregatedPositions(Arg.Any<IReadOnlyList<string>?>()).Returns(
        [
            // Two runs hold opposing quantities of one symbol. The server values each contribution at its
            // own cost basis, so gross is 100 x 150 + 40 x 155 = 21,200 and net is 15,000 - 6,200 = 8,800.
            new AggregatedPosition("ACME", 60m, 100m, -40m, 146.67m, 320m,
            [
                new RunPositionContribution("run-long", McpPortfolioAccount, 100m, 150m, 500m),
                new RunPositionContribution("run-short", McpPortfolioAccount, -40m, 155m, -180m),
            ]),
            new AggregatedPosition("ESZ6", 2m, 2m, 0m, 5_000m, 1_250m,
            [
                new RunPositionContribution("run-futures", McpPortfolioAccount, 2m, 5_000m, 1_250m, ContractMultiplier: 50m),
            ]),
        ]);

        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            configureServices: services => services.AddSingleton(aggregator),
            mapEndpoints: app => app.MapPortfolioCashLadderEndpoints(ServerJsonOptions));
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        var tools = new PortfolioTools(new LedgerApiClient(http, new("alice", McpFixturePassword)));

        using (var positions = JsonDocument.Parse(await tools.GetPortfolioPositionsAsync()))
        {
            var acme = positions.RootElement.EnumerateArray().Single(row => row.GetProperty("symbol").GetString() == "ACME");
            acme.GetProperty("contributions").GetArrayLength().Should().Be(2, "each run's own contribution is relayed, not only the netted row");
            acme.GetProperty("shortQuantity").GetDecimal().Should().Be(-40m);
        }

        using (var exposure = JsonDocument.Parse(await tools.GetPortfolioExposureAsync()))
        {
            // The futures contribution carries its multiplier: 2 x 5,000 x 50 = 500,000.
            exposure.RootElement.GetProperty("grossExposure").GetDecimal().Should().Be(521_200m,
                "the tool relays the enforcement basis, not a figure recomputed by the assistant");
            exposure.RootElement.GetProperty("netExposure").GetDecimal().Should().Be(508_800m);
            exposure.RootElement.GetProperty("top5Concentrations").EnumerateArray().First().GetString().Should().Contain("ESZ6");
        }

        using (var symbol = JsonDocument.Parse(await tools.GetSymbolExposureAsync("acme")))
        {
            symbol.RootElement.GetProperty("netQuantity").GetDecimal().Should().Be(60m);
            symbol.RootElement.GetProperty("grossQuantity").GetDecimal().Should().Be(140m);
        }

        using (var scenarios = JsonDocument.Parse(await tools.GetCashLadderScenariosAsync()))
            scenarios.RootElement.EnumerateArray().Select(item => item.GetProperty("scenarioId").GetString())
                .Should().Contain(["base", "rates-up-100bp"]);

        using (var ladder = JsonDocument.Parse(await tools.GetCashLadderAsync(scenario: "not-a-scenario", horizonDays: 30, bucketDays: 7)))
        {
            ladder.RootElement.GetProperty("horizonDays").GetInt32().Should().Be(30);
            ladder.RootElement.GetProperty("scenarioId").GetString().Should().Be("base");
            ladder.RootElement.GetProperty("warnings").EnumerateArray().Select(item => item.GetString())
                .Should().Contain(warning => warning!.Contains("Unknown scenario 'not-a-scenario'"),
                    "the server's own explanation of the fallback reaches the assistant");
        }
    }

    [Fact]
    public async Task McpPortfolioTools_StateAnUnconfiguredAggregation_InsteadOfAnEmptyBook()
    {
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            configureServices: services => services.RemoveAll<IAggregatePortfolioService>());
        using var http = app.GetTestClient();
        http.BaseAddress = new Uri("https://localhost/");
        var tools = new PortfolioTools(new LedgerApiClient(http, new("alice", McpFixturePassword)));

        (await tools.GetPortfolioExposureAsync()).Should().Be(
            "Portfolio exposure unavailable: the workstation has not configured the service that answers it (HTTP 503). Nothing can be inferred from its absence.");
        (await tools.GetPortfolioPositionsAsync()).Should().StartWith("Portfolio positions unavailable");
    }

    [Fact]
    public async Task McpPortfolioTools_EveryRouteIsAMappedGetEndpoint()
    {
        await using var app = await CreateMcpAuthenticationHostAsync(Guid.NewGuid(), Guid.NewGuid(), new int[1],
            mapEndpoints: app => app.MapPortfolioCashLadderEndpoints(ServerJsonOptions));
        var getRoutes = app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(endpoint => NormalizeRoute(endpoint.RoutePattern.RawText!).TrimEnd('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        new[]
        {
            PortfolioTools.AggregatePositionsRoute, PortfolioTools.ExposureRoute, PortfolioTools.SymbolExposureRoute,
            PortfolioTools.TradingReadinessRoute, PortfolioTools.CashLadderRoute, PortfolioTools.CashLadderScenariosRoute,
        }.Select(route => "/" + route)
            .Should().OnlyContain(route => getRoutes.Contains(route), "a portfolio tool must only read a route the workstation serves as GET");
    }
}
