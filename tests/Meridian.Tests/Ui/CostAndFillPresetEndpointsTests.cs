using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class CostAndFillPresetEndpointsTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-cost-preset-endpoints-");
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
        builder.Services.AddSingleton(new CostAndFillPresetStore(_root.FullName));
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            var permissions = UserPermission.ViewStrategies;
            if (context.Request.Headers.ContainsKey("Can-Modify-Config"))
                permissions |= UserPermission.ModifyConfig;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller@example.test";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        _app.MapCostAndFillPresetEndpoints(Json);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static CostAndFillSettingsDto Settings(decimal slippage) =>
        new("PerShare", 0.005m, 1m, null, slippage, 0.1m, 0m, "NextBar", "Conservative");

    [Fact]
    public async Task Readers_SeeTheCatalogButCannotChangeIt()
    {
        var client = await StartAsync();

        var catalog = await client.GetFromJsonAsync<CostAndFillPresetCatalogDto>(UiApiRoutes.StrategyCostAndFillPresets, Json);
        var create = await client.PostAsJsonAsync(UiApiRoutes.StrategyCostAndFillPresets,
            new CreateCostAndFillPresetRequest("Reader attempt", Settings(5m), "Should be refused"), Json);

        catalog!.DefaultPresetId.Should().Be(CostAndFillPresetStore.BuiltInPresetId);
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfigEditors_CreateReviseAndHitStaleVersionConflicts()
    {
        var client = await StartAsync();
        client.DefaultRequestHeaders.Add("Can-Modify-Config", "1");

        var created = await client.PostAsJsonAsync(UiApiRoutes.StrategyCostAndFillPresets,
            new CreateCostAndFillPresetRequest("High friction", Settings(25m), "Stress costs"), Json);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var preset = (await created.Content.ReadFromJsonAsync<CostAndFillPresetDto>(Json))!;
        preset.Current.ChangedBy.Should().Be("controller@example.test");

        var route = UiApiRoutes.StrategyCostAndFillPresetById.Replace("{presetId}", preset.PresetId);
        var revised = await client.PutAsJsonAsync(route,
            new UpdateCostAndFillPresetRequest(1, Settings(30m), "Wider spreads"), Json);
        var stale = await client.PutAsJsonAsync(route,
            new UpdateCostAndFillPresetRequest(1, Settings(35m), "Concurrent edit"), Json);
        var unknown = await client.PutAsJsonAsync(
            UiApiRoutes.StrategyCostAndFillPresetById.Replace("{presetId}", "missing"),
            new UpdateCostAndFillPresetRequest(1, Settings(35m), "Missing"), Json);

        revised.StatusCode.Should().Be(HttpStatusCode.OK);
        (await revised.Content.ReadFromJsonAsync<CostAndFillPresetDto>(Json))!.Current.Version.Should().Be(2);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InvalidSettings_ReturnBadRequestWithTheReason()
    {
        var client = await StartAsync();
        client.DefaultRequestHeaders.Add("Can-Modify-Config", "1");

        var response = await client.PostAsJsonAsync(UiApiRoutes.StrategyCostAndFillPresets,
            new CreateCostAndFillPresetRequest("Negative", Settings(-1m), "Bounds check"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Slippage cannot be negative.");
    }

    [Fact]
    public async Task BrokerFeeSchedules_ListVersionProvenanceAndNativeBacktestReadiness()
    {
        var client = await StartAsync();

        var schedules = await client.GetFromJsonAsync<BrokerFeeScheduleSummaryDto[]>(UiApiRoutes.StrategyBrokerFeeSchedules, Json);

        var axos = schedules!.Single(schedule => schedule.Id == "lean.axos");
        axos.Version.Should().Be("lean-8d37eb82315f");
        axos.NativeBacktestReady.Should().BeTrue();
        axos.UpstreamPath.Should().Be("Common/Orders/Fees/AxosFeeModel.cs");
        axos.License.Should().Be("Apache-2.0");
        var crypto = schedules!.Single(schedule => schedule.Id == "lean.public.crypto");
        crypto.NativeBacktestReady.Should().BeFalse();
        crypto.NativeBacktestRefusal.Should().Contain("US equities");
    }

    [Theory]
    [InlineData("lean.not-a-broker", "lean-8d37eb82315f", "unknown_fee_schedule")]
    [InlineData("lean.axos", "lean-000000000000", "fee_schedule_version")]
    [InlineData("lean.public.crypto", null, "fee_schedule_not_backtestable")]
    public async Task BrokerSchedulePresets_NamingAScheduleThisHostCannotApply_AreRefused(string id, string? version, string code)
    {
        var client = await StartAsync();
        client.DefaultRequestHeaders.Add("Can-Modify-Config", "1");
        version ??= EndpointsSchedules().Single(schedule => schedule.Id == id).Version;
        var settings = new CostAndFillSettingsDto("BrokerSchedule", 0m, 0m, null, 5m, 0.1m, 0m, "NextBar", "Conservative", id, version);

        var response = await client.PostAsJsonAsync(UiApiRoutes.StrategyCostAndFillPresets,
            new CreateCostAndFillPresetRequest("Schedule " + code, settings, "Test"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(code);
    }

    [Fact]
    public async Task BrokerSchedulePresets_PinnedToTheHostVersion_AreCreated()
    {
        var client = await StartAsync();
        client.DefaultRequestHeaders.Add("Can-Modify-Config", "1");
        var ibkr = EndpointsSchedules().Single(schedule => schedule.Id == "lean.interactive-brokers.fixed");
        var settings = new CostAndFillSettingsDto("BrokerSchedule", 0m, 0m, null, 5m, 0.1m, 0m, "NextBar", "Conservative", ibkr.Id, ibkr.Version);

        var response = await client.PostAsJsonAsync(UiApiRoutes.StrategyCostAndFillPresets,
            new CreateCostAndFillPresetRequest("IBKR fixed", settings, "Broker-accurate research costs"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var preset = (await response.Content.ReadFromJsonAsync<CostAndFillPresetDto>(Json))!;
        preset.Current.Settings.CommissionScheduleVersion.Should().Be(ibkr.Version);
    }

    private static IReadOnlyList<BrokerFeeScheduleSummaryDto> EndpointsSchedules() => CostAndFillPresetEndpoints.ListBrokerFeeSchedules();
}
