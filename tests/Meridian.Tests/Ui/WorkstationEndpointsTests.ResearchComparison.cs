using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task ResearchComparison_OverHttp_ReadsAPaperRunAgainstItsParentBacktest()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        // Same fixture as StrategyRunResearchComparisonTests: 75 fills over 15 weekdays against
        // 524 fills over 262, so 5.0 against 2.0 fills per weekday.
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Research() with { ParameterSet = null });
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null });

        var response = await app.GetTestClient().GetAsync("/api/workstation/runs/paper-1/research-comparison");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var comparison = await response.Content.ReadFromJsonAsync<StrategyRunResearchComparisonDto>(ServerJsonOptions);
        comparison!.Status.Should().Be(StrategyRunResearchComparisonTokens.StatusCompared);
        comparison.ResearchRunId.Should().Be("bt-1");
        var frequency = comparison.Measures.Single(measure => measure.Code == "fills-per-day");
        frequency.Research.Should().Be(2m);
        frequency.Observed.Should().Be(5m);
        frequency.Reading.Should().Be(StrategyRunResearchComparisonTokens.ReadingAbove);
        comparison.Observed!.FillCount.Should().Be(75, "the stored paper result keeps its fill rows through persistence");

        var stored = await store.GetRunByIdAsync("paper-1");
        stored!.LastLifecycleEvent.Should().Be(StrategyRunResearchComparisonTests.Paper().LastLifecycleEvent,
            "reading the comparison records nothing on the run");
    }

    [Fact]
    public async Task ResearchComparison_OverHttp_HidesRunsOfAnotherTenant_AndNeedsStrategyAccess()
    {
        await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        // The fixture's own parameters scope these runs to tenant-a, not this host's tenant.
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Research());
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Paper());

        (await app.GetTestClient().GetAsync("/api/workstation/runs/paper-1/research-comparison")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await app.GetTestClient().GetAsync("/api/workstation/runs/unknown/research-comparison")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);

        await using var denied = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: UserPermission.ViewTrades);
        (await denied.GetTestClient().GetAsync("/api/workstation/runs/paper-1/research-comparison")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
    }
}
