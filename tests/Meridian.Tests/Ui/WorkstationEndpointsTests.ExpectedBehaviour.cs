using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task ExpectedBehaviour_OverHttp_ReadsTheRunAgainstItsEnvelope()
    {
        await using var app = await CreateAppAsync(services => RegisterRunReadServices(services),
            currentUserPermissions: UserPermission.ViewStrategies);
        await app.Services.GetRequiredService<IStrategyRepository>()
            .RecordRunAsync(StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null });
        var client = app.GetTestClient();

        var envelope = await client.GetFromJsonAsync<StrategyRunExpectedBehaviourDto>(
            "/api/workstation/runs/paper-1/expected-behaviour", ServerJsonOptions);

        envelope!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.NoEnvelope,
            "a run promoted without a recorded envelope has nothing to be compared against");
        (await client.GetAsync("/api/workstation/runs/unknown/expected-behaviour")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ExpectedBehaviour_OverHttp_NeedsAStrategyPermission()
    {
        await using var app = await CreateAppAsync(services => RegisterRunReadServices(services),
            currentUserPermissions: UserPermission.ModifySecurityMaster);
        await app.Services.GetRequiredService<IStrategyRepository>()
            .RecordRunAsync(StrategyRunResearchComparisonTests.Paper() with { ParameterSet = null });

        var response = await app.GetTestClient().GetAsync("/api/workstation/runs/paper-1/expected-behaviour");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
