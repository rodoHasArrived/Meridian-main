using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Application.Scheduling;
using Meridian.Tests.Application.Backfill;
using BackfillRoutingRuntime = Meridian.Application.Backfill.BackfillRoutingRuntime;
using WorkstationBackfillQueue = Meridian.Application.Backfill.WorkstationBackfillQueue;
using CoreCoordinator = Meridian.Application.Backfill.BackfillCoordinator;
using CoreStore = Meridian.Application.UI.ConfigStore;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.TwelveData;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class BackfillProviderEditorTests
{
    [Fact]
    public async Task ProviderStatuses_WhenConfigurationAndRuntimeAreMissing_ReturnsServiceUnavailable()
    {
        var (app, store, root) = await CreateApp(UserPermission.ViewHistoricalData);
        await using (app)
        {
            (store.Load().Backfill?.Providers).Should().BeNull();
            app.Services.GetService<Meridian.Application.Backfill.BackfillRoutingRuntime>().Should().BeNull();
            using var client = app.GetTestClient();
            using var response = await client.GetAsync("/api/backfill/providers/statuses");

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("service").GetString().Should().Be("backfill provider configuration");
        }
        Directory.Delete(root, true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(6)]
    public void Catalog_RejectsLimitsOutsideDeclaredTier(int limit)
    {
        var apply = () => BackfillProviderCatalog.Apply(new(), "polygon", new(true, 4, RateLimitPerMinute: limit));
        apply.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Catalog_PreservesSecretsAndArchiveSemantics()
    {
        var original = new BackfillProvidersConfig(Alpaca: new(SecretKey: "retained-secret", Adjustment: "raw"));
        var changed = BackfillProviderCatalog.Apply(original, "alpaca", new(true, 2, RateLimitPerMinute: 10));
        changed.Alpaca!.SecretKey.Should().Be("retained-secret");
        changed.Alpaca.Adjustment.Should().Be("raw");
        changed.Alpaca.RateLimitPerMinute.Should().Be(10);
    }

    [Fact]
    public void Catalog_InitialAlpacaPriorityEditKeepsTheInheritedHostFeed()
    {
        var changed = BackfillProviderCatalog.Apply(new(), "alpaca", new(true, 2));
        changed.Alpaca!.Feed.Should().BeEmpty();
        changed.Alpaca.Priority.Should().Be(2);
    }

    [Fact]
    public void Catalog_StarterPresetFeedsRuntimePriorityAndLimit()
    {
        var cfg = BackfillProviderCatalog.Apply(new(), "polygon", new(true, 3, "starter"));
        using var http = new HttpClient();
        using var provider = new PolygonHistoricalDataProvider(apiKey: "synthetic-fixture", httpClient: http,
            runtimeOptions: BackfillProviderRuntimeOptions.FromConfig(cfg, "polygon"));
        provider.Priority.Should().Be(3);
        provider.MaxRequestsPerWindow.Should().Be(100);
        provider.RateLimitDelay.Should().Be(TimeSpan.FromMilliseconds(600));
        provider.GetRateLimitInfo().MaxRequests.Should().Be(100);
    }

    [Fact]
    public void Catalog_TwelveDataLowerLimitFeedsBothCapabilities()
    {
        var cfg = BackfillProviderCatalog.Apply(new(), "twelvedata", new(true, 7, RateLimitPerMinute: 4));
        var options = BackfillProviderRuntimeOptions.FromConfig(cfg, "twelvedata");
        using var http = new HttpClient();
        using var registry = new RateLimiterRegistry();
        using var provider = new TwelveDataHistoricalDataProvider(apiKey: "synthetic-fixture", httpClient: http, rateLimiterRegistry: registry, runtimeOptions: options);
        using var search = new TwelveDataSymbolSearchProvider(apiKey: "synthetic-fixture", httpClient: http, rateLimiterRegistry: registry, runtimeOptions: options);
        provider.Priority.Should().Be(7);
        search.Priority.Should().Be(7);
        // The editor bounds physical requests; account capacity and diagnostics retain credits.
        provider.MaxRequestsPerWindow.Should().Be(8);
        provider.RateLimitDelay.Should().Be(TimeSpan.FromSeconds(15));
        provider.GetRateLimitDiagnosticsSnapshot().QuotaUnit.Should().Be("credits");
    }

    [Fact]
    public async Task Put_RejectsMissingConfigurationPermission()
    {
        var (app, store, root) = await CreateApp(UserPermission.ManageProviders);
        await using (app)
        {
            var response = await app.GetTestClient().PutAsJsonAsync("/api/backfill/providers/polygon", new BackfillProviderEdit(true, 3));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            store.Load().Backfill.Should().BeNull();
        }
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task Put_RejectsOverCeilingWithoutWriting_ThenSavesSecretFreeOptions()
    {
        var tiingo = new TiingoConfig(Priority: 7);
        var initial = new AppConfig(Backfill: new BackfillConfig(Providers:
            new BackfillProvidersConfig(Tiingo: tiingo)));
        var (app, store, root) = await CreateApp(UserPermission.ManageProviders | UserPermission.ModifyConfig, initial);
        await using (app)
        {
            var client = app.GetTestClient();
            var original = await File.ReadAllTextAsync(store.ConfigPath);
            var secretWrite = await client.PutAsJsonAsync("/api/backfill/providers/polygon", new { enabled = true, priority = 3, tierId = "free", apiKey = "rejected-fixture-secret" });
            secretWrite.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await File.ReadAllTextAsync(store.ConfigPath)).Should().Be(original);
            var refused = await client.PutAsJsonAsync("/api/backfill/providers/polygon", new BackfillProviderEdit(true, 3, RateLimitPerMinute: 6));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await File.ReadAllTextAsync(store.ConfigPath)).Should().Be(original);
            var response = await client.PutAsJsonAsync("/api/backfill/providers/polygon", new BackfillProviderEdit(true, 3, "starter", 20));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            store.Load().Backfill!.Providers!.Polygon!.RateLimitPerMinute.Should().Be(20);
            store.Load().Backfill!.Providers!.Tiingo.Should().Be(tiingo);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("rejected-fixture-secret");
            using var document = JsonDocument.Parse(body);
            document.RootElement.TryGetProperty("changeImpact", out _).Should().BeTrue();
            document.RootElement.GetProperty("options").EnumerateObject().Select(property => property.Name)
                .Should().NotContain(name => name.Equals("apiKey", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("apiToken", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("secretKey", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("keyId", StringComparison.OrdinalIgnoreCase));
        }
        Directory.Delete(root, true);
    }

    [Theory]
    [InlineData(UserPermission.ManageProviders)]
    [InlineData(UserPermission.ModifyConfig)]
    [InlineData(UserPermission.ViewHistoricalData)]
    public async Task BudgetRequiresBothPermissions(UserPermission permissions)
    {
        var (app, store, root) = await CreateApp(permissions);
        await using (app)
        {
            var response = await app.GetTestClient().PutAsJsonAsync("/api/backfill/providers/budgets/quota-test",
                new BackfillBudgetEdit(50, 1, true));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            store.Load().Backfill.Should().BeNull();
        }
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task BudgetPreviewIsReadOnlyAndSaveChangesSubsequentAdmission()
    {
        const string route = "/api/backfill/providers/budgets";
        var config = new AppConfig(Backfill: new(EnableSymbolResolution: false,
            OperationalBudgets: new() { ["Quota-Test"] = new(ApprovedEquivalentProviders: ["stooq"]) }));
        var (app, store, root) = await CreateApp(UserPermission.ManageProviders | UserPermission.ModifyConfig, config, true);
        await using (app)
        {
            var client = app.GetTestClient();
            var original = await File.ReadAllTextAsync(store.ConfigPath);
            var draft = new BackfillBudgetEdit(50, 1, true);
            foreach (var invalid in new[] { draft with { ReserveHeadroomPercent = -1 }, draft with { ReserveHeadroomPercent = 100 },
                draft with { MaxConcurrentRequests = 0 }, draft with { MaxConcurrentRequests = -1 } })
            {
                var rejected = await client.PutAsJsonAsync(route + "/quota-test", invalid);
                rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }
            var job = new Meridian.Contracts.Api.BackfillRequestDto("quota-test", ["SPY", "QQQ", "DIA"], new(2024, 1, 16), new(2024, 1, 16));
            var preview = await client.PostAsJsonAsync(route + "/preview", new { draft, job });
            preview.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
            var result = document.RootElement;
            result.GetProperty("active").GetProperty("dailyBackfillAllowance").GetInt32().Should().Be(4);
            result.GetProperty("draft").GetProperty("dailyBackfillAllowance").GetInt32().Should().Be(2);
            result.GetProperty("draft").GetProperty("queuedCommitment").GetProperty("wouldBeRefused").GetBoolean().Should().BeTrue();
            (await File.ReadAllTextAsync(store.ConfigPath)).Should().Be(original);

            var saved = await client.PutAsJsonAsync(route + "/quota-test", draft);
            saved.EnsureSuccessStatusCode();
            var budgets = store.Load().Backfill!.OperationalBudgets!;
            budgets.Should().ContainSingle();
            budgets.Values.Single().ApprovedEquivalentProviders.Should().Equal("stooq");
            var queue = app.Services.GetRequiredService<WorkstationBackfillQueue>();
            var request = new Meridian.Application.Backfill.BackfillRequest("quota-test", ["SPY"], job.From, job.To);
            var receipt = await queue.SubmitAsync(Guid.NewGuid(), "synthetic-provider-tenant", request, null, null);
            receipt.Quota.ReservedHeadroomPercent.Should().Be(50);
            receipt.Quota.MaxConcurrentRequests.Should().Be(1);
            receipt.Quota.QueuedCommitment!.Enforced.Should().BeTrue();
            var reset = await client.PutAsJsonAsync(route + "/quota-test", new BackfillBudgetEdit(0, null, false));
            reset.EnsureSuccessStatusCode();
            (await queue.PreviewAsync(request, "synthetic-provider-tenant")).Quota.DailyBackfillAllowance.Should().Be(4);
        }
        Directory.Delete(root, true);
    }

    private static async Task<(WebApplication App, ConfigStore Store, string Root)> CreateApp(UserPermission permissions, AppConfig? initial = null,
        bool withBudgetRuntime = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-provider-editor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "appsettings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(initial ?? new AppConfig(), AppConfigJsonOptions.Write));
        var store = new ConfigStore(path);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        if (withBudgetRuntime)
        {
            builder.Services.AddSingleton(new CoreStore(path));
            builder.Services.AddSingleton(new ProviderFactory(initial!, new EnvironmentCredentialResolver()));
            builder.Services.AddSingleton(_ => new RateLimiter(new RequestBudgetConfiguration(100, TimeSpan.FromMinutes(1),
                TimeSpan.Zero, DailyMaximum: 4, Unit: "requests")));
            builder.Services.AddSingleton(sp =>
            {
                var registry = new ProviderRegistry();
                registry.Register(new WorkstationBackfillQuotaTests.MeteredProvider(quota: sp.GetRequiredService<RateLimiter>()));
                return registry;
            });
            builder.Services.AddSingleton<BackfillRoutingRuntime>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<BackfillRoutingRuntime>());
            builder.Services.AddSingleton(sp => new CoreCoordinator(sp.GetRequiredService<CoreStore>(),
                sp.GetRequiredService<ProviderRegistry>(), routingRuntime: sp.GetRequiredService<BackfillRoutingRuntime>()));
            builder.Services.AddSingleton(sp => new BackfillCoordinator(sp.GetRequiredService<CoreCoordinator>()));
            builder.Services.AddSingleton(new BackfillExecutionHistory(Path.Combine(root, "queue.json")));
            builder.Services.AddSingleton<WorkstationBackfillQueue>();
        }
        else
            builder.Services.AddSingleton<BackfillCoordinator>();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-provider-operator";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "synthetic-provider-tenant";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            await next();
        });
        app.MapBackfillEndpoints(new(JsonSerializerDefaults.Web), new(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return (app, store, root);
    }
}
