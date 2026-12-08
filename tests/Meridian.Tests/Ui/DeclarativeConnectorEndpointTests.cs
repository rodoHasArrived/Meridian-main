using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.Storage.Integrations;
using Meridian.Tests.Infrastructure.Providers.Declarative;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class DeclarativeConnectorEndpointTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-declarative-endpoints", Guid.NewGuid().ToString("N"));
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public DeclarativeConnectorEndpointTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Catalog_ListsConfiguredAndRemovedInstances_ForViewers()
    {
        var definitionPath = Path.Combine(_directory, "acme.json");
        await File.WriteAllTextAsync(definitionPath, DeclarativeConnectorFixtures.AcmeDefinition);
        var store = new ConfigStore(Path.Combine(_directory, "appsettings.json"));
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(new AppConfig
        {
            Backfill = new BackfillConfig(DeclarativeConnectors:
            [
                new DeclarativeConnectorInstanceConfig("acme-us", definitionPath, SecretReference: "acme-api-key"),
                new DeclarativeConnectorInstanceConfig("acme-broken", Path.Combine(_directory, "missing.json")),
            ])
        }, AppConfigJsonOptions.Write));
        var evidence = new FileDeclarativeConnectorEvidenceStore(Path.Combine(_directory, "data"));
        await RetainRemovedInstanceEvidenceAsync(evidence, definitionPath);
        await using var app = await CreateAppAsync(store, evidence, UserPermission.ViewConfig);
        using var client = app.GetTestClient();

        var catalog = await client.GetFromJsonAsync<DeclarativeConnectorCatalogResponse>("/api/providers/declarative-connectors", _json);

        catalog!.Instances.Should().ContainSingle(i => i.InstanceId == "acme-us" && i.SecretReference == "acme-api-key");
        catalog.Failures.Should().ContainSingle(f => f.InstanceId == "acme-broken" && f.Diagnostics.Any(d => d.Code == "definition-unreadable"));
        catalog.RetainedOnlyInstanceIds.Should().Equal("acme-retired");

        var revisions = await client.GetFromJsonAsync<DeclarativeConnectorRevisionsResponse>(
            "/api/providers/declarative-connectors/acme-retired/revisions", _json);
        revisions!.Configured.Should().BeFalse();
        revisions.Revisions.Should().ContainSingle();
        var receipts = await client.GetFromJsonAsync<DeclarativeConnectorReceiptsResponse>(
            "/api/providers/declarative-connectors/acme-retired/receipts?symbol=AAPL&limit=10", _json);
        receipts!.Receipts.Should().ContainSingle(r => r.Outcome == "complete");

        using var invalid = await client.GetAsync("/api/providers/declarative-connectors/Not_An_Id/receipts");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(UserPermission.ViewConfig, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ManageProviders, HttpStatusCode.OK)]
    public async Task Validation_RequiresProviderManagement_AndReturnsDiagnostics(UserPermission permissions, HttpStatusCode expected)
    {
        var store = new ConfigStore(Path.Combine(_directory, "appsettings.json"));
        await File.WriteAllTextAsync(store.ConfigPath, "{}");
        await using var app = await CreateAppAsync(store, null, permissions);
        using var client = app.GetTestClient();
        var tampered = DeclarativeConnectorFixtures.AcmeDefinition.Replace("\"historicalBars\"", "\"submitOrder\": {}, \"historicalBars\"", StringComparison.Ordinal);

        using var response = await client.PostAsync("/api/providers/declarative-connectors/validate",
            new StringContent(tampered, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(expected);
        if (expected == HttpStatusCode.OK)
        {
            var result = await response.Content.ReadFromJsonAsync<DeclarativeConnectorValidationResponse>(_json);
            result!.Valid.Should().BeFalse("a definition cannot declare an order capability");
            result.Diagnostics.Should().NotBeEmpty();
        }
    }

    [Fact]
    public async Task Resolve_ExplainsEligibilityForViewers_WithoutContactingProviders()
    {
        var definitionPath = Path.Combine(_directory, "acme.json");
        await File.WriteAllTextAsync(definitionPath, DeclarativeConnectorFixtures.AcmeDefinition);
        var store = new ConfigStore(Path.Combine(_directory, "appsettings.json"));
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(new AppConfig
        {
            Backfill = new BackfillConfig(DeclarativeConnectors:
            [
                new DeclarativeConnectorInstanceConfig("acme-us", definitionPath, PermittedUses: ["research", "redistribution"]),
                new DeclarativeConnectorInstanceConfig("acme-internal", definitionPath, Priority: 1),
                new DeclarativeConnectorInstanceConfig("acme-meta", definitionPath, Priority: 2,
                    InstrumentMap: [new("META", "FB", null, "2026-01-06")], UnmappedInstruments: "refuse"),
            ])
        }, AppConfigJsonOptions.Write));
        await using var app = await CreateAppAsync(store, null, UserPermission.ViewConfig, ("acme-api-key", "synthetic"));
        using var client = app.GetTestClient();

        using var document = JsonDocument.Parse(await client.GetStringAsync(
            "/api/providers/declarative-connectors/resolve?symbol=AAPL&from=2026-01-05&to=2026-01-09&priceBasis=raw&currency=usd&use=redistribution"));

        var decision = document.RootElement.GetProperty("decision");
        decision.GetProperty("status").GetString().Should().Be("resolved");
        decision.GetProperty("eligibleInOrder").EnumerateArray().Select(e => e.GetString()).Should().Equal("acme-us");
        var excluded = decision.GetProperty("evaluations").EnumerateArray()
            .Where(e => !e.GetProperty("eligible").GetBoolean())
            .ToDictionary(e => e.GetProperty("sourceId").GetString()!, e => e.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("code").GetString()).ToArray());
        excluded["acme-internal"].Should().Contain("use-not-entitled");
        excluded["acme-meta"].Should().Contain(["use-not-entitled", "instrument-unresolved"]);
        document.RootElement.ToString().Should().NotContain("synthetic", "secret values are never returned");

        using var invalid = await client.GetAsync("/api/providers/declarative-connectors/resolve?symbol=AAPL&priceBasis=unknown");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var missing = await client.GetAsync("/api/providers/declarative-connectors/resolve");
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task RetainRemovedInstanceEvidenceAsync(FileDeclarativeConnectorEvidenceStore evidence, string definitionPath)
    {
        using var handler = StubHandler.Json(DeclarativeConnectorFixtures.GoodPage);
        using var runtime = new DeclarativeConnectorRuntime(
            new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "synthetic" }), _ => handler,
            enableResilience: false, evidence: evidence);
        var report = runtime.Discover([new DeclarativeConnectorInstanceConfig("acme-retired", definitionPath)]);
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;
        await provider.GetDailyBarsAsync("AAPL", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));
    }

    private static async Task<WebApplication> CreateAppAsync(
        ConfigStore store, FileDeclarativeConnectorEvidenceStore? evidence, UserPermission permissions, params (string Reference, string Value)[] secrets)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new DeclarativeConnectorCatalogService(
            new DeclarativeConnectorRuntime(new DictionarySecretResolver(secrets.ToDictionary(s => s.Reference, s => s.Value))), evidence));
        builder.Services.AddRateLimiter(options =>
            options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "provider-operator";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "provider-tenant";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.UseRateLimiter();
        app.MapDeclarativeConnectorEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
