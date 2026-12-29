using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class StatementToleranceProfileEndpointsTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-tolerance-endpoints-");
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _root.Delete(recursive: true);
    }

    private async Task<HttpClient> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new StatementToleranceProfileStore(_root.FullName));
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            var permissions = UserPermission.ViewDirectLending;
            if (context.Request.Headers.ContainsKey("Can-Modify-Config"))
                permissions |= UserPermission.ModifyConfig;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller@example.test";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        _app.MapStatementToleranceProfileEndpoints(Json);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static StatementToleranceRulesDto Rules(decimal cash) => new(
        [new StatementCashToleranceRuleDto("cash", cash, null, 1m)],
        [new StatementPositionToleranceRuleDto("position", 0m, 0m, 0m)],
        [new StatementTransactionToleranceRuleDto("transaction", cash, 1m, 0m)]);

    private static string ById(string profileId) => UiApiRoutes.ReconciliationToleranceProfileById.Replace("{profileId}", profileId);

    private static string Pending(string profileId, string action) => (action == "approve"
        ? UiApiRoutes.ReconciliationToleranceProfileApprove
        : UiApiRoutes.ReconciliationToleranceProfileWithdraw).Replace("{profileId}", profileId);

    [Fact]
    public async Task Readers_SeeProfilesAndRecordedVersionsButCannotPreviewOrChangeThem()
    {
        var client = await StartAsync();

        var catalog = await client.GetFromJsonAsync<StatementToleranceProfileCatalogDto>(UiApiRoutes.ReconciliationToleranceProfiles, Json);
        var version = await client.GetFromJsonAsync<StatementToleranceProfileVersionDto>(
            UiApiRoutes.ReconciliationToleranceProfileVersion.Replace("{profileId}", "statement-default").Replace("{version:int}", "1"), Json);
        var create = await client.PostAsJsonAsync(UiApiRoutes.ReconciliationToleranceProfiles,
            new CreateStatementToleranceProfileRequest("reader-attempt", Rules(1m), "Should be refused"), Json);
        var preview = await client.PostAsJsonAsync(UiApiRoutes.ReconciliationToleranceProfilePreview.Replace("{profileId}", "statement-default"),
            new PreviewStatementToleranceProfileRequest(Rules(1m)), Json);

        catalog!.DefaultProfileId.Should().Be(StatementToleranceProfile.DefaultProfileId);
        version!.Origin.Should().Be(StatementToleranceProfileOrigins.BuiltIn);
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        preview.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfigEditors_CreatePreviewReviseAndGetExplicitConflicts()
    {
        var client = await StartAsync();
        client.DefaultRequestHeaders.Add("Can-Modify-Config", "1");

        var created = await client.PostAsJsonAsync(UiApiRoutes.ReconciliationToleranceProfiles,
            new CreateStatementToleranceProfileRequest("custody-cash", Rules(1m), "Custodian cash"), Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await created.Content.ReadFromJsonAsync<StatementToleranceProfileDto>(Json))!.Current.ChangedBy.Should().Be("controller@example.test");

        var preview = await client.PostAsJsonAsync(UiApiRoutes.ReconciliationToleranceProfilePreview.Replace("{profileId}", "custody-cash"),
            new PreviewStatementToleranceProfileRequest(Rules(5m)), Json);
        (await preview.Content.ReadFromJsonAsync<StatementToleranceImpactPreviewDto>(Json))!.Loosens.Should().BeTrue();

        var unconfirmed = await client.PutAsJsonAsync(ById("custody-cash"), new ReviseStatementToleranceProfileRequest(1, Rules(5m), "Wider"), Json);
        unconfirmed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unconfirmed.Content.ReadAsStringAsync()).Should().Contain("loosening_not_acknowledged");

        var revised = await client.PutAsJsonAsync(ById("custody-cash"),
            new ReviseStatementToleranceProfileRequest(1, Rules(5m), "Wider", AcknowledgeLoosening: true), Json);
        revised.StatusCode.Should().Be(HttpStatusCode.OK);
        var waiting = (await revised.Content.ReadFromJsonAsync<StatementToleranceProfileDto>(Json))!.Pending!;
        waiting.ProposedVersion.Should().Be(2);

        var withoutId = await client.PostAsJsonAsync(Pending("custody-cash", "approve"), new { proposedVersion = 2, reason = "Old client" }, Json);
        withoutId.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await withoutId.Content.ReadAsStringAsync()).Should().Contain("stale_pending_revision");

        var selfApproval = await client.PostAsJsonAsync(Pending("custody-cash", "approve"),
            new ApproveStatementToleranceRevisionRequest(2, waiting.ProposalId!, "Mine"), Json);
        selfApproval.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await selfApproval.Content.ReadAsStringAsync()).Should().Contain("self_approval");

        var withdrawn = await client.PostAsJsonAsync(Pending("custody-cash", "withdraw"),
            new WithdrawStatementToleranceRevisionRequest(2, waiting.ProposalId!, "Not needed"), Json);
        withdrawn.StatusCode.Should().Be(HttpStatusCode.OK);
        var tightened = await client.PutAsJsonAsync(ById("custody-cash"), new ReviseStatementToleranceProfileRequest(1, Rules(0.5m), "Narrower"), Json);
        tightened.StatusCode.Should().Be(HttpStatusCode.OK);

        var stale = await client.PutAsJsonAsync(ById("custody-cash"), new ReviseStatementToleranceProfileRequest(1, Rules(0.2m), "Late editor"), Json);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("stale_version");

        var unknown = await client.PutAsJsonAsync(ById("missing-profile"), new ReviseStatementToleranceProfileRequest(1, Rules(2m), "Nope"), Json);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
