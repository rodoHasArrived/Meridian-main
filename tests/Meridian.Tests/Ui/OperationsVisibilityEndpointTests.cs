using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Scheduling;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Meridian.Storage.Maintenance;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using BackfillCoordinator = Meridian.Application.Backfill.BackfillCoordinator;
using CoreStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

/// <summary>Permissions, tenant scope and missing services for the automation board, recovery card and backfill interruption.</summary>
public sealed class OperationsVisibilityEndpointTests : IDisposable
{
    private const string Board = "/api/diagnostics/automation";
    private const string Recovery = "/api/diagnostics/recovery";
    private const string Interruption = "/api/backfill/executions/job/interruption";
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-operations-visibility-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Board_ShowsOnlyPermittedSourcesAndTheCallersTenant()
    {
        await using var app = await StartAsync(UserPermission.ViewDirectLending);
        var board = await app.GetTestClient().GetFromJsonAsync<AutomationBoardDto>(Board, Json);

        board!.Schedules.Should().ContainSingle().Which.Id.Should().Be("mine");
        var sources = board.Sources.ToDictionary(source => source.Id);
        sources["statements"].State.Should().Be(AutomationSourceStateDto.Read);
        sources["maintenance"].State.Should().Be(AutomationSourceStateDto.NotPermitted);
        sources["maintenance"].ScheduleCount.Should().BeNull();
        sources["bond-studies"].State.Should().Be(AutomationSourceStateDto.NotPermitted);
    }

    [Fact]
    public async Task Board_JournalSourcesUseThePermissionsOfTheirOwnLists()
    {
        await using var app = await StartAsync(UserPermission.ManageDirectLending);
        var board = await app.GetTestClient().GetFromJsonAsync<AutomationBoardDto>(Board, Json);

        var sources = board!.Sources.ToDictionary(source => source.Id);
        // Permitted, though this host does not run them.
        sources["monthly-journals"].State.Should().Be(AutomationSourceStateDto.Unavailable);
        sources["valuations"].State.Should().Be(AutomationSourceStateDto.Unavailable);
        sources["recurring-journals"].State.Should().Be(AutomationSourceStateDto.NotPermitted);
    }

    [Fact]
    public async Task Board_NamesSourcesThisHostDoesNotRun()
    {
        await using var app = await StartAsync(UserPermission.AdminMaintenance | UserPermission.ViewReporting | UserPermission.ViewHistoricalData);
        var board = await app.GetTestClient().GetFromJsonAsync<AutomationBoardDto>(Board, Json);

        var sources = board!.Sources.ToDictionary(source => source.Id);
        sources["maintenance"].Should().Match<AutomationSourceDto>(source => source.State == AutomationSourceStateDto.Read && source.ScheduleCount == 1);
        foreach (var id in new[] { "reports", "backfills", "recurring-journals", "monthly-journals" })
        {
            sources[id].State.Should().Be(AutomationSourceStateDto.Unavailable);
            sources[id].ScheduleCount.Should().BeNull("a source that is not there is not a source with no schedules");
        }
    }

    [Fact]
    public async Task Board_RefusesACallerWithNoReadPermissionOrNoTenant()
    {
        await using (var app = await StartAsync(UserPermission.ExportData))
            (await app.GetTestClient().GetAsync(Board)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using (var app = await StartAsync(UserPermission.ViewDiagnostics, tenant: null))
            (await app.GetTestClient().GetAsync(Board)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Recovery_NeedsDiagnosticsPermissionAndNeverReturnsAPath()
    {
        await using (var app = await StartAsync(UserPermission.ViewHistoricalData))
            (await app.GetTestClient().GetAsync(Recovery)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var allowed = await StartAsync(UserPermission.ViewDiagnostics);
        var body = await allowed.GetTestClient().GetStringAsync(Recovery);
        body.Should().NotContain(_root).And.Contain("\"available\":true").And.Contain("Unproven");
    }

    [Fact]
    public async Task Interruption_CanBeReadWithViewAccessButSubmittedOnlyWithBackfillAccess()
    {
        await using var app = await StartAsync(UserPermission.ViewHistoricalData);
        var client = app.GetTestClient();
        (await client.GetAsync(Interruption)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(Interruption, new { confirmationCode = "x" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var operatorApp = await StartAsync(UserPermission.TriggerBackfill);
        var operatorClient = operatorApp.GetTestClient();
        (await operatorClient.PostAsJsonAsync(Interruption, new { confirmationCode = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await operatorClient.PostAsJsonAsync(Interruption, new { confirmationCode = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<WebApplication> StartAsync(UserPermission permissions, string? tenant = Tenant)
    {
        var configPath = Path.Combine(_root, "appsettings.json");
        await File.WriteAllTextAsync(configPath, """{"DataRoot":"."}""");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new ConfigStore(configPath));
        builder.Services.AddSingleton(_ => new BackfillCoordinator(new CoreStore(configPath)));
        // Held by the queue only: the board's backfill source stays absent because no schedule manager is registered.
        builder.Services.AddSingleton(new BackfillExecutionHistory());
        builder.Services.AddSingleton<WorkstationBackfillQueue>();

        var statements = new FileStatementFetchScheduleStore(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "reconciliation", "statement-fetch-schedules.json"), JsonSerializer.Serialize(new StatementFetchScheduleSnapshot(1,
        [
            Statement("mine", Tenant, Company), Statement("other-tenant", "tenant-b", Company),
            Statement("other-company", Tenant, "company-b"), Statement("unowned", null, null)
        ]), Json));
        builder.Services.AddSingleton<IStatementFetchScheduleStore>(statements);

        var maintenance = new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_root, Guid.NewGuid().ToString("N")));
        await maintenance.CreateScheduleAsync(new ArchiveMaintenanceSchedule { Name = "Nightly check" });
        builder.Services.AddSingleton(maintenance);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-operator";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = tenant is null ? null : Company;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.MapAutomationEndpoints(Json);
        app.MapRecoveryStatusEndpoints(Json);
        app.MapBackfillEndpoints(Json, Json);
        await app.StartAsync();
        return app;
    }

    private static StatementFetchSchedule Statement(string id, string? tenant, string? company) =>
        new(id, "ibflex", "account", "fund-account", "Example Bank", null, "default", 24, true, TenantId: tenant, CompanyId: company);
}
