using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static Action<IServiceCollection> RegisterRetirementServices(string root) => services =>
    {
        RegisterRunReadServices(services);
        services.AddSingleton<IStrategyRetirementStore>(new JsonlStrategyRetirementStore(root));
        services.AddSingleton(sp => new StrategyRetirementService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyRetirementStore>()));
    };

    [Fact]
    public async Task Retirement_OverHttp_RequiresAReason_RetainsThePostMortemAndRefusesASecond()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "retirements-http", Guid.NewGuid().ToString("N"));
        await using var app = await CreateAppAsync(RegisterRetirementServices(root), currentUserPermissions: UserPermission.ManageStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null });
        var client = app.GetTestClient();

        var missingReason = await client.PostAsJsonAsync("/api/workstation/runs/paper-1/retirement",
            new RetireStrategyRunRequest(null, "Edge decayed."), ServerJsonOptions);
        var retired = await client.PostAsJsonAsync("/api/workstation/runs/paper-1/retirement",
            new RetireStrategyRunRequest("Decay", "Hit rate fell by half over six weeks."), ServerJsonOptions);
        var again = await client.PostAsJsonAsync("/api/workstation/runs/paper-1/retirement",
            new RetireStrategyRunRequest("Other", "Second try."), ServerJsonOptions);
        var read = await client.GetFromJsonAsync<StrategyRunPostMortem>("/api/workstation/runs/paper-1/retirement", ServerJsonOptions);
        var list = await client.GetFromJsonAsync<StrategyRunPostMortemListDto>("/api/workstation/run-retirements", ServerJsonOptions);
        var envelope = await client.GetFromJsonAsync<StrategyRunExpectedBehaviourDto>(
            "/api/workstation/runs/paper-1/expected-behaviour", ServerJsonOptions);

        missingReason.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        retired.StatusCode.Should().Be(HttpStatusCode.OK, await retired.Content.ReadAsStringAsync());
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        read!.ReasonCode.Should().Be(StrategyRetirementReasons.Decay);
        read.RetiredBy.Should().Be("ops-user", "the post-mortem names the signed-in caller");
        list!.PostMortems.Should().ContainSingle().Which.RunId.Should().Be("paper-1");
        envelope!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.NoEnvelope);
        (await client.GetAsync("/api/workstation/runs/unknown/retirement")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Retirement_OverHttp_NeedsManageStrategiesToRetire()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "retirements-http", Guid.NewGuid().ToString("N"));
        await using var app = await CreateAppAsync(RegisterRetirementServices(root), currentUserPermissions: UserPermission.ViewStrategies);
        await app.Services.GetRequiredService<IStrategyRepository>()
            .RecordRunAsync(StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null });

        var response = await app.GetTestClient().PostAsJsonAsync("/api/workstation/runs/paper-1/retirement",
            new RetireStrategyRunRequest("Decay", "Edge decayed."), ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.GetTestClient().GetAsync("/api/workstation/runs/paper-1/retirement")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "nothing was retired");
    }
}
