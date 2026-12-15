using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private const string PortfolioStudyRoute = "/api/workstation/runs/portfolio-study";

    [Fact]
    public async Task PortfolioStudy_OverHttp_AddsStoredRunsFromTheirRetainedDailyValues()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        // Same fixture as StrategyRunPortfolioStudyTests: combined value 150,000 to 154,000 with a
        // largest fall of 500, and 100,000 drawn together against 90,000 of shared cash.
        await store.RecordRunAsync(StrategyRunPortfolioStudyTests.RunA() with { ParameterSet = null });
        await store.RecordRunAsync(StrategyRunPortfolioStudyTests.RunB() with { ParameterSet = null });

        var response = await app.GetTestClient().PostAsJsonAsync(
            PortfolioStudyRoute,
            new StrategyRunPortfolioStudyRequest(["run-a", "run-b"], SharedCash: 90_000m),
            ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var study = await response.Content.ReadFromJsonAsync<StrategyRunPortfolioStudyDto>(ServerJsonOptions);
        study!.Status.Should().Be(StrategyRunPortfolioStudyTokens.StatusStudied);
        study.CommonDates.Should().Be(5, "the stored results keep their daily values through persistence");
        study.Combined!.EndValue.Should().Be(154_000m);
        study.Combined.MaxDrawdownAmount.Should().Be(500m);
        study.Cash!.PeakCombinedCashDrawn.Should().Be(100_000m);
        study.Cash.DatesOverSharedCash.Should().Be(2);
        study.SymbolOverlaps.Should().ContainSingle(overlap => overlap.Symbol == "AAPL" && overlap.DatesOpposed == 2);

        var stored = await store.GetRunByIdAsync("run-a");
        stored!.LastLifecycleEvent.Should().Be(StrategyRunPortfolioStudyTests.RunA().LastLifecycleEvent,
            "reading the study records nothing on the run");
    }

    [Fact]
    public async Task PortfolioStudy_OverHttp_HidesRunsOfAnotherTenant_RefusesBadRequests_AndNeedsStrategyAccess()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(StrategyRunPortfolioStudyTests.RunA() with { ParameterSet = null });
        // The fixture's own parameters scope this run to tenant-a, not this host's tenant.
        await store.RecordRunAsync(StrategyRunPortfolioStudyTests.RunB());
        var client = app.GetTestClient();

        (await client.PostAsJsonAsync(PortfolioStudyRoute, new StrategyRunPortfolioStudyRequest(["run-a", "run-b"]), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(PortfolioStudyRoute, new StrategyRunPortfolioStudyRequest(["run-a", "unknown"]), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var single = await client.PostAsJsonAsync(PortfolioStudyRoute, new StrategyRunPortfolioStudyRequest(["run-a"]), ServerJsonOptions);
        single.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await single.Content.ReadAsStringAsync()).Should().Contain("Name between 2 and 8 runs.");

        await using var denied = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
        (await denied.GetTestClient().PostAsJsonAsync(PortfolioStudyRoute, new StrategyRunPortfolioStudyRequest(["run-a", "run-b"]), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
