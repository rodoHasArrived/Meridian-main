using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Strategies;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Tokens = Meridian.Contracts.Workstation.StrategyDeploymentDraftTokens;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    private static Action<IServiceCollection> RegisterDeploymentDraftServices(string root) => services =>
    {
        RegisterRunReadServices(services);
        services.AddSingleton<IStrategyDeploymentDraftStore>(new JsonlStrategyDeploymentDraftStore(root));
        services.AddSingleton(sp => new StrategyDeploymentDraftService(
            sp.GetRequiredService<IStrategyRepository>(), sp.GetRequiredService<IStrategyDeploymentDraftStore>()));
    };

    private static string NewDeploymentDraftRoot() =>
        Path.Combine(Path.GetTempPath(), "meridian-tests", "deployment-drafts-http", Guid.NewGuid().ToString("N"));

    private static CreateStrategyDeploymentDraftRequest DraftRequest(string? sourceRunId, decimal? lossTolerance = 25_000m) => new(
        SourceRunId: sourceRunId,
        Name: "Mean reversion paper sleeve",
        PlannedCapital: 250_000m,
        Currency: "USD",
        LossTolerance: lossTolerance);

    [Fact]
    public async Task DeploymentDraft_OverHttp_IsSavedReadFromItsRunRevisedAndWithdrawn()
    {
        var root = NewDeploymentDraftRoot();
        await using var app = await CreateAppAsync(RegisterDeploymentDraftServices(root), currentUserPermissions: UserPermission.ManageStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        // Source backtest: 1,000,000 starting capital, largest drawdown 8%. 8% of 250,000 is 20,000.
        await store.RecordRunAsync(StrategyRunResearchComparisonTests.Research() with { ParameterSet = null });
        var before = await store.GetRunByIdAsync("bt-1");
        var client = app.GetTestClient();

        var saved = await client.PostAsJsonAsync("/api/workstation/deployment-drafts", DraftRequest("bt-1"), ServerJsonOptions);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var draft = (await saved.Content.ReadFromJsonAsync<StrategyDeploymentDraftDto>(ServerJsonOptions))!;
        draft.CreatedBy.Should().Be("ops-user", "the record names the signed-in caller, not a value from the request");
        draft.TargetMode.Should().Be(Tokens.TargetPaper);
        draft.Capital.SourceCapital.Should().Be(1_000_000m);
        draft.Capital.CapitalRatio.Should().Be(0.25m);
        draft.Capital.DrawdownAtPlannedCapital.Should().Be(20_000m);
        draft.Readiness.Should().Be(Tokens.ReadinessCitable);
        draft.EvidenceReference.Should().Be($"DEPLOYMENT_DRAFT:deployment-draft/{draft.DraftId}@1");

        var fromRun = await client.GetFromJsonAsync<StrategyRunDeploymentDraftsDto>("/api/workstation/runs/bt-1/deployment-drafts", ServerJsonOptions);
        fromRun!.DraftsFromThisRun.Single().DraftId.Should().Be(draft.DraftId);
        fromRun.ApprovedUnder.Should().BeNull();

        var revise = new ReviseStrategyDeploymentDraftRequest(1, "Tighter tolerance", draft.Current.Name, 250_000m, "USD", LossTolerance: 15_000m);
        var revised = await client.PostAsJsonAsync($"/api/workstation/deployment-drafts/{draft.DraftId}/revisions", revise, ServerJsonOptions);
        revised.StatusCode.Should().Be(HttpStatusCode.OK, await revised.Content.ReadAsStringAsync());
        // 20,000 is above the restated tolerance of 15,000.
        var blocked = (await revised.Content.ReadFromJsonAsync<StrategyDeploymentDraftDto>(ServerJsonOptions))!;
        blocked.Readiness.Should().Be(Tokens.ReadinessBlocked);
        blocked.EvidenceReference.Should().BeNull();
        (await client.PostAsJsonAsync($"/api/workstation/deployment-drafts/{draft.DraftId}/revisions", revise, ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "the caller read revision 1 and the draft is at revision 2");

        var withdrawn = await client.PostAsJsonAsync($"/api/workstation/deployment-drafts/{draft.DraftId}/withdrawals",
            new WithdrawStrategyDeploymentDraftRequest("Not going ahead"), ServerJsonOptions);
        withdrawn.StatusCode.Should().Be(HttpStatusCode.OK, await withdrawn.Content.ReadAsStringAsync());
        var read = await client.GetFromJsonAsync<StrategyDeploymentDraftDto>($"/api/workstation/deployment-drafts/{draft.DraftId}", ServerJsonOptions);
        read!.Status.Should().Be(Tokens.StatusWithdrawn);
        read.WithdrawnBy.Should().Be("ops-user");
        read.Revisions.Select(revision => revision.LossTolerance).Should().Equal(15_000m, 25_000m);
        var list = await client.GetFromJsonAsync<StrategyDeploymentDraftListDto>("/api/workstation/deployment-drafts", ServerJsonOptions);
        list!.Drafts.Single().Status.Should().Be(Tokens.StatusWithdrawn);

        // Saving, revising and withdrawing a draft left the run exactly as it was.
        (await store.GetRunByIdAsync("bt-1")).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task DeploymentDraft_OverHttp_WritesNeedManageStrategies_AndRefusalsNameTheirReasons()
    {
        var root = NewDeploymentDraftRoot();
        string draftId;
        await using (var manager = await CreateAppAsync(RegisterDeploymentDraftServices(root), currentUserPermissions: UserPermission.ManageStrategies))
        {
            await manager.Services.GetRequiredService<IStrategyRepository>()
                .RecordRunAsync(StrategyRunResearchComparisonTests.Research() with { ParameterSet = null });
            var client = manager.GetTestClient();
            var invalid = await client.PostAsJsonAsync("/api/workstation/deployment-drafts",
                DraftRequest("no-such-run") with { PlannedCapital = null }, ServerJsonOptions);
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var body = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
                .Should().BeEquivalentTo("Run no-such-run was not found.", "State the planned capital.");

            (await client.GetAsync("/api/workstation/deployment-drafts/dd-unknown")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.PostAsJsonAsync("/api/workstation/deployment-drafts/dd-unknown/withdrawals",
                new WithdrawStrategyDeploymentDraftRequest("No"), ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/api/workstation/runs/no-such-run/deployment-drafts")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            var saved = await client.PostAsJsonAsync("/api/workstation/deployment-drafts", DraftRequest("bt-1"), ServerJsonOptions);
            draftId = (await saved.Content.ReadFromJsonAsync<StrategyDeploymentDraftDto>(ServerJsonOptions))!.DraftId;
        }

        await using var reader = await CreateAppAsync(RegisterDeploymentDraftServices(root), currentUserPermissions: UserPermission.ViewStrategies);
        (await reader.GetTestClient().GetFromJsonAsync<StrategyDeploymentDraftListDto>("/api/workstation/deployment-drafts", ServerJsonOptions))!
            .Drafts.Single().DraftId.Should().Be(draftId);
        (await reader.GetTestClient().PostAsJsonAsync("/api/workstation/deployment-drafts", DraftRequest("bt-1"), ServerJsonOptions))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.GetTestClient().PostAsJsonAsync($"/api/workstation/deployment-drafts/{draftId}/withdrawals",
            new WithdrawStrategyDeploymentDraftRequest("No"), ServerJsonOptions)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var denied = await CreateAppAsync(RegisterDeploymentDraftServices(root), currentUserPermissions: UserPermission.ViewTrades);
        (await denied.GetTestClient().GetAsync("/api/workstation/deployment-drafts")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.GetTestClient().GetAsync($"/api/workstation/deployment-drafts/{draftId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var otherCompany = await CreateAppAsync(RegisterDeploymentDraftServices(root),
            currentUserPermissions: UserPermission.ViewStrategies, currentUserCompanyId: "another-company");
        (await otherCompany.GetTestClient().GetAsync($"/api/workstation/deployment-drafts/{draftId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherCompany.GetTestClient().GetFromJsonAsync<StrategyDeploymentDraftListDto>("/api/workstation/deployment-drafts", ServerJsonOptions))!
            .Drafts.Should().BeEmpty();
    }
}
