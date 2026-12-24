using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Setup;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using BackfillCoordinator = Meridian.Application.Backfill.BackfillCoordinator;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;
using ConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

/// <summary>
/// The generated-price switch: saved through the authoritative configuration, applied by the real
/// backfill routing runtime without a restart, and reported from that runtime.
/// </summary>
public sealed class SetupGeneratedPricesTests
{
    private static readonly UpdateSetupGeneratedPricesRequestDto TurnOn = new(true, ExpectedCurrent: false, AcknowledgeConsequences: true);
    private static readonly UpdateSetupGeneratedPricesRequestDto TurnOff = new(false, ExpectedCurrent: true, AcknowledgeConsequences: false);

    [Fact]
    public async Task TurningOn_LetsTheNextLoadStoreLabelledBars_WithoutARestart_AndSurvivesOne()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(TurningOn_LetsTheNextLoadStoreLabelledBars_WithoutARestart_AndSurvivesOne));
        var path = await WriteConfigAsync(artifacts.RootPath);
        await using (var host = await StartAsync(path))
        {
            var service = host.GetRequiredService<SetupGeneratedPricesService>();
            service.Get().Should().Match<SetupGeneratedPricesDto>(state => state.SavedEnabled == false && state.RunningEnabled == false);

            var result = await service.UpdateAsync(TurnOn);

            result.Applied.Should().BeTrue(result.Message);
            result.State.Should().Match<SetupGeneratedPricesDto>(state => state.SavedEnabled == true && state.RunningEnabled == true);
            host.GetRequiredService<ConfigStore>().GetChangeStatus().PendingChanges.Should().BeEmpty();

            // The consumer: an actual load, then the inspection Setup uses to look for stored bars.
            using var coordinator = new BackfillCoordinator(host.GetRequiredService<ConfigStore>(), host.GetRequiredService<ProviderRegistry>(),
                routingRuntime: host.GetRequiredService<BackfillRoutingRuntime>());
            var load = await coordinator.RunAsync(new BackfillRequest("synthetic", ["SPY"], new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 10)));
            load.Success.Should().BeTrue(load.Error);
            load.BarsWritten.Should().BePositive();
            var history = SetupPriceHistoryInspector.Inspect(Path.Combine(artifacts.RootPath, "data"));
            history.State.Should().Be(SetupPriceHistoryState.DailyBarsStored);
            history.HasSimulatedBars.Should().BeTrue("generated bars stay labelled");

            (await service.UpdateAsync(TurnOff)).State.RunningEnabled.Should().BeFalse();
            SetupPriceHistoryInspector.Inspect(Path.Combine(artifacts.RootPath, "data")).State
                .Should().Be(SetupPriceHistoryState.DailyBarsStored, "turning the source off deletes nothing");
            (await service.UpdateAsync(TurnOn)).Applied.Should().BeTrue();
        }

        await using var restarted = await StartAsync(path);
        restarted.GetRequiredService<SetupGeneratedPricesService>().Get().RunningEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Change_KeepsEveryOtherSetting_AndRanksGeneratedPricesLast()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Change_KeepsEveryOtherSetting_AndRanksGeneratedPricesLast));
        var path = await WriteConfigAsync(artifacts.RootPath, """
            , "Execution": { "Brokerage": { "Gateway": "paper", "LiveExecutionEnabled": false } }
            , "Backfill": { "Providers": { "Stooq": { "Enabled": true, "Priority": 7 } } }
            """);
        await using var host = await StartAsync(path);
        var service = host.GetRequiredService<SetupGeneratedPricesService>();

        var result = await service.UpdateAsync(TurnOn);

        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var brokerage = saved.RootElement.EnumerateObject().Single(item => item.Name.Equals("Execution", StringComparison.OrdinalIgnoreCase)).Value;
        brokerage.GetRawText().Should().Contain("\"LiveExecutionEnabled\": false");
        var providers = ConfigStore.LoadConfig(path).Backfill!.Providers!;
        providers.Stooq!.Priority.Should().Be(7);
        providers.Synthetic!.Priority.Should().Be(SyntheticMarketDataConfig.LastResortPriority);
        host.GetRequiredService<BackfillRoutingRuntime>().Current!.Providers[^1].ProviderId.Should().Be("synthetic");
        result.State.RealSources.Should().NotBeEmpty();
        result.State.EnableConsequences.Should().Contain(item => item.Contains("can store generated bars", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExistingSection_KeepsItsSeedAndPriority()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExistingSection_KeepsItsSeedAndPriority));
        var path = await WriteConfigAsync(artifacts.RootPath, """, "Backfill": { "Providers": { "Synthetic": { "Enabled": false, "Seed": 42, "Priority": 50 } } }""");
        await using var host = await StartAsync(path);

        (await host.GetRequiredService<SetupGeneratedPricesService>().UpdateAsync(TurnOn)).State.RunningEnabled.Should().BeTrue();

        ConfigStore.LoadConfig(path).Backfill!.Providers!.Synthetic.Should().Match<SyntheticMarketDataConfig>(item => item.Enabled && item.Seed == 42 && item.Priority == 50);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UnacknowledgedOrStaleRequest_ChangesNothing(bool acknowledged, bool expectedCurrent)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnacknowledgedOrStaleRequest_ChangesNothing));
        var path = await WriteConfigAsync(artifacts.RootPath);
        var before = await File.ReadAllBytesAsync(path);
        await using var host = await StartAsync(path);

        var result = await host.GetRequiredService<SetupGeneratedPricesService>().UpdateAsync(new(true, expectedCurrent, acknowledged));

        result.Applied.Should().BeFalse();
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
        result.State.RunningEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task UnreadableConfiguration_IsLeftAlone_AndNeverReportedAsOff()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnreadableConfiguration_IsLeftAlone_AndNeverReportedAsOff));
        var path = await WriteConfigAsync(artifacts.RootPath);
        await using var host = await StartAsync(path);
        await File.WriteAllTextAsync(path, "{broken");

        var result = await host.GetRequiredService<SetupGeneratedPricesService>().UpdateAsync(TurnOn);

        result.Applied.Should().BeFalse();
        result.State.SavedEnabled.Should().BeNull();
        (await File.ReadAllTextAsync(path)).Should().Be("{broken");
    }

    [Fact]
    public async Task HostWithoutBackfillRouting_ReportsTheSaveAsUnconfirmed()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostWithoutBackfillRouting_ReportsTheSaveAsUnconfirmed));
        var store = new ConfigStore(await WriteConfigAsync(artifacts.RootPath));

        var result = await new SetupGeneratedPricesService(store, () => null).UpdateAsync(TurnOn);

        result.State.Should().Match<SetupGeneratedPricesDto>(state => state.SavedEnabled == true && state.RunningEnabled == null);
        result.Message.Should().Contain("has not confirmed");
    }

    [Fact]
    public async Task Endpoint_NeedsBothConfigurationPermissions_AndReturns422WhenRefused()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(Endpoint_NeedsBothConfigurationPermissions_AndReturns422WhenRefused));
        var path = await WriteConfigAsync(artifacts.RootPath);
        await using var host = await StartAsync(path);
        var permissions = UserPermission.ViewDiagnostics | UserPermission.ModifyConfig;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(host.GetRequiredService<SetupGeneratedPricesService>());
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.MapSetupAssistantEndpoints();
        await app.StartAsync();
        var client = app.GetTestClient();
        const string route = "/api/workstation/setup-assistant/generated-prices";

        (await client.GetFromJsonAsync<SetupGeneratedPricesDto>(route))!.SavedEnabled.Should().BeFalse();
        (await client.PutAsJsonAsync(route, TurnOn)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        ConfigStore.LoadConfig(path).Backfill?.Providers?.Synthetic.Should().BeNull();

        permissions |= UserPermission.ManageProviders;
        (await client.PutAsJsonAsync(route, TurnOn with { AcknowledgeConsequences = false })).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await client.PutAsJsonAsync(route, TurnOn)).StatusCode.Should().Be(HttpStatusCode.OK);
        await app.StopAsync();
    }

    private static async Task<string> WriteConfigAsync(string root, string extra = "")
    {
        var path = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        await File.WriteAllTextAsync(path, $$"""{ "DataRoot": "data", "DataSource": "Synthetic"{{extra}} }""");
        return path;
    }

    /// <summary>The real factory, registry and routing runtime over one configuration file.</summary>
    private static async Task<ServiceProvider> StartAsync(string path)
    {
        var store = new ConfigStore(path);
        var factory = new ProviderFactory(store.Load(), new NoCredentials());
        var registry = new ProviderRegistry();
        await factory.CreateAndRegisterAllAsync(registry);
        var host = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(factory)
            .AddSingleton(registry)
            .AddSingleton<BackfillRoutingRuntime>()
            .AddSingleton(sp => new SetupGeneratedPricesService(store, () => sp.GetRequiredService<BackfillRoutingRuntime>().Current))
            .BuildServiceProvider();
        await host.GetRequiredService<BackfillRoutingRuntime>().StartAsync(CancellationToken.None);
        return host;
    }

    private sealed class NoCredentials : IProviderCredentialResolver, ICredentialContext
    {
        public ICredentialContext CreateContext(Type providerType, IReadOnlyDictionary<string, string?>? configuredValues = null) => this;
        public string? Get(string name) => null;
        public bool IsConfigured(string name) => false;
    }
}
