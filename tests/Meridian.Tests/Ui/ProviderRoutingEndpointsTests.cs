using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.Config.Credentials;
using Meridian.DataIntegration.Credentials;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.Identity.Auth;
using Meridian.Contracts.Configuration;
using Meridian.ProviderSdk;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using ApplicationConfigStore = Meridian.Application.UI.ConfigStore;
using SharedConfigStore = Meridian.Ui.Shared.Services.ConfigStore;

namespace Meridian.Tests.Ui;

public sealed class ProviderRoutingEndpointsTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task TenantConnectionOwnership_ReloadsThroughSharedContractsAndSelectsOnlyItsCredentials()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "connection-ownership", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "appsettings.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { dataRoot = root }));
            var service = new ProviderConnectionService(new ApplicationConfigStore(path));
            var first = new CreateProviderConnectionRequest("connection-a", "alpaca", "First", ExternalAccountId: "account-a");
            var second = new CreateProviderConnectionRequest("connection-b", "alpaca", "Second", ExternalAccountId: "account-b");
            var created = await service.UpsertForTenantAsync(first, "tenant-a", "paper");
            await service.UpsertForTenantAsync(second, "tenant-b", "live");
            created.TenantId.Should().Be("tenant-a");
            created.CredentialEnvironment.Should().Be("paper");
            var reopened = new ProviderConnectionService(new ApplicationConfigStore(path));
            var scope = await reopened.GetCredentialScopeForTenantAsync("connection-a", "tenant-a");
            scope.Should().Be(new ProviderCredentialScope("tenant-a", "connection-a", "account-a", "paper"));
            (await reopened.GetCredentialScopeForTenantAsync("connection-a", "tenant-b")).Should().BeNull();

            var vault = new FileProviderCredentialStore(root);
            await vault.SaveScopedAsync(new ProviderCredentialSaveRequest("alpaca",
                new Dictionary<string, string?> { ["KeyId"] = "owned-key", ["SecretKey"] = "owned-secret" }, "paper"), scope!);
            var otherScope = await reopened.GetCredentialScopeForTenantAsync("connection-b", "tenant-b");
            (await vault.ReadScopedAsync("alpaca", otherScope!)).Should().BeNull();
            (await vault.ReadScopedAsync("alpaca", scope!))!.Get("KeyId").Should().Be("owned-key");
            var config = new ApplicationConfigStore(path).Load();
            var retained = config.ProviderConnections!.Connections!;
            retained.Single(c => c.ConnectionId == "connection-a").TenantId.Should().Be("tenant-a");
            retained.Single(c => c.ConnectionId == "connection-b").CredentialEnvironment.Should().Be("live");
            var response = Deserialize<ProviderConnectionDto>(JsonSerializer.Serialize(created));
            response.TenantId.Should().Be("tenant-a");
            response.CredentialEnvironment.Should().Be("paper");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task TenantConnectionOwnership_RejectsTakeoverReassignmentAndLegacyMutation()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "connection-ownership", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "appsettings.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { dataRoot = root }));
            var service = new ProviderConnectionService(new ApplicationConfigStore(path));
            var request = new CreateProviderConnectionRequest("owned", "alpaca", "Owned", ExternalAccountId: "account-a");
            await service.UpsertForTenantAsync(request, "tenant-a", "paper");
            var retained = await File.ReadAllTextAsync(path);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(request, "tenant-b", "paper"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(request with { ConnectionId = " owned " }, "tenant-b", "paper"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(request with { ExternalAccountId = "account-b" }, "tenant-a", "paper"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(request, "tenant-a", "live"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(request with { CredentialReference = "vault:alpaca/paper" }, "tenant-a", "paper"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertAsync(request));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync("owned"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteForTenantAsync("owned", "tenant-b"));
            (await File.ReadAllTextAsync(path)).Should().Be(retained);

            var legacy = request with { ConnectionId = "legacy" };
            await service.UpsertAsync(legacy);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpsertForTenantAsync(legacy, "tenant-a", "paper"));
            (await service.GetCredentialScopeForTenantAsync("legacy", "tenant-a")).Should().BeNull();
            (await service.DeleteForTenantAsync("owned", "tenant-a")).Should().BeTrue();
            (await service.GetConnectionAsync("legacy")).Should().NotBeNull();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ConfigureProvider_RefusesLegacySetupWhenOwnedConnectionCommitsWhileWaitingForConfigurationLock()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var service = app.Services.GetRequiredService<ProviderSetupService>();
        Task<ProviderSetupResult> pending;
        string committedConfig;
        using (var lease = new FileStream(store.ConfigPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            pending = service.ConfigureAsync(new ProviderSetupRequest("alpaca", "Setup", null, null, null, ["streaming"], "paper"));
            pending.IsCompleted.Should().BeFalse();
            var current = store.LoadRequired();
            var section = ProviderRoutingConfigExtensions.GetSection(current);
            var owned = new ProviderConnectionConfig("retained-owned", "alpaca", "Owned", ExternalAccountId: "account-a", TenantId: "tenant-test", CredentialEnvironment: "paper");
            var changed = current with { ProviderConnections = section with { Connections = [.. section.Connections ?? [], owned] } };
            committedConfig = JsonSerializer.Serialize(changed, AppConfigJsonOptions.Write);
            await File.WriteAllTextAsync(store.ConfigPath, committedConfig);
        }
        (await pending).Success.Should().BeFalse();
        (await File.ReadAllTextAsync(store.ConfigPath)).Should().Be(committedConfig);
        var final = store.LoadRequired();
        final.ProviderConnections!.Connections.Should().Contain(row => row.ConnectionId == "retained-owned" && row.TenantId == "tenant-test" && row.ExternalAccountId == "account-a");
        final.ProviderConnections.Connections.Should().NotContain(row => row.ConnectionId == "alpaca");
        final.DataSources?.Sources.Should().NotContain(row => row.Id == "alpaca");
    }

    [Fact]
    public async Task ConfigureProvider_StoresAlpacaCredentialsInEncryptedStoreAndLeavesConfigSecretFree()
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();
        var credentialStore = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var configStore = app.Services.GetRequiredService<ApplicationConfigStore>();
        var apiKey = $"alpaca-key-{Guid.NewGuid():N}";
        var apiSecret = $"alpaca-secret-{Guid.NewGuid():N}";

        var response = await client.PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "alpaca",
            displayName = "Alpaca Paper Setup",
            apiKey,
            apiSecret,
            environment = "paper",
            capabilities = new[] { "streaming", "backfill" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseJson = await response.Content.ReadAsStringAsync();
        responseJson.Should().NotContain(apiKey);
        responseJson.Should().NotContain(apiSecret);

        var result = Deserialize<ProviderSetupResult>(responseJson);
        result.Success.Should().BeTrue();
        result.ProviderId.Should().Be("alpaca");
        result.ConnectionId.Should().Be(result.ProviderId);
        result.BindingIds.Should().BeEquivalentTo("alpaca-realtime-market-data", "alpaca-historical-bars");
        result.CredentialState.Should().Be(ProviderCredentialStateDto.Configured);
        result.CredentialSource.Should().Be(ProviderCredentialSourceDto.LocalEncryptedStore);
        result.CredentialReference.Should().Be("vault:alpaca/paper");
        result.Environment.Should().Be("paper");

        var stored = await credentialStore.ReadForProviderAsync("alpaca");
        stored.Should().NotBeNull();
        stored!.Get("KeyId").Should().Be(apiKey);
        stored.Get("SecretKey").Should().Be(apiSecret);

        var configJson = await File.ReadAllTextAsync(configStore.ConfigPath);
        configJson.Should().NotContain(apiKey);
        configJson.Should().NotContain(apiSecret);

        var dataSources = await client.GetAsync(UiApiRoutes.ConfigDataSources);
        dataSources.StatusCode.Should().Be(HttpStatusCode.OK);
        var dataSourcesJson = await dataSources.Content.ReadAsStringAsync();
        dataSourcesJson.Should().NotContain(apiKey);
        dataSourcesJson.Should().NotContain(apiSecret);

        var vaultJson = await File.ReadAllTextAsync(credentialStore.VaultPath);
        vaultJson.Should().NotContain(apiKey);
        vaultJson.Should().NotContain(apiSecret);
    }

    [Fact]
    public async Task ConfigureProvider_WithPolygonCredential_StoresCredentialAndRoutesReferenceData()
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();
        var credentialStore = app.Services.GetRequiredService<IProviderCredentialStore>();
        var apiKey = $"polygon-key-{Guid.NewGuid():N}";

        var configureResponse = await client.PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "polygon",
            displayName = "Polygon Reference Setup",
            apiKey,
            capabilities = new[] { "reference" }
        }));

        configureResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var setup = await ReadAsync<ProviderSetupResult>(configureResponse);
        setup.ProviderId.Should().Be("polygon");
        setup.BindingIds.Should().Contain("polygon-reference-data");
        setup.CredentialState.Should().Be(ProviderCredentialStateDto.Configured);

        var stored = await credentialStore.ReadForProviderAsync("polygon");
        stored.Should().NotBeNull();
        stored!.Get("ApiKey").Should().Be(apiKey);

        var previewResponse = await client.PostAsync(
            UiApiRoutes.ProviderRoutingPreview,
            JsonContent(new RoutePreviewRequest(Capability: "ReferenceData", Symbol: "SPY")));

        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await ReadAsync<RoutePreviewResponse>(previewResponse);
        preview.IsRoutable.Should().BeFalse();
        preview.SelectedConnectionId.Should().BeNull();
        preview.SelectedProviderFamilyId.Should().BeNull();
        preview.Candidates.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfigureProvider_WithPlaidCredential_StoresCredentialOnlyWithoutMarketDataRoute()
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();
        var credentialStore = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        var configStore = app.Services.GetRequiredService<ApplicationConfigStore>();
        var clientId = $"plaid-client-{Guid.NewGuid():N}";
        var secret = $"plaid-secret-{Guid.NewGuid():N}";

        var response = await client.PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "plaid",
            displayName = "Plaid Sandbox Setup",
            apiKey = clientId,
            apiSecret = secret,
            environment = "sandbox",
            capabilities = new[] { "banking", "identity", "investments" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseJson = await response.Content.ReadAsStringAsync();
        responseJson.Should().NotContain(clientId);
        responseJson.Should().NotContain(secret);

        var result = Deserialize<ProviderSetupResult>(responseJson);
        result.Success.Should().BeTrue();
        result.ProviderId.Should().Be("plaid");
        result.ConnectionId.Should().BeNull();
        result.BindingIds.Should().BeEmpty();
        result.CredentialState.Should().Be(ProviderCredentialStateDto.Configured);
        result.CredentialSource.Should().Be(ProviderCredentialSourceDto.LocalEncryptedStore);
        result.CredentialReference.Should().Be("vault:plaid/sandbox");
        result.Environment.Should().Be("sandbox");

        var stored = await credentialStore.ReadForProviderAsync("plaid");
        stored.Should().NotBeNull();
        stored!.Get("ClientId").Should().Be(clientId);
        stored.Get("Secret").Should().Be(secret);

        var configJson = await File.ReadAllTextAsync(configStore.ConfigPath);
        configJson.Should().NotContain(clientId);
        configJson.Should().NotContain(secret);
        configJson.Should().NotContain("Plaid Sandbox Setup");

        var connectionsResponse = await client.GetAsync(UiApiRoutes.ProviderRoutingConnections);
        connectionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var connections = await ReadAsync<ProviderConnectionDto[]>(connectionsResponse);
        connections.Should().NotContain(connection => connection.ProviderFamilyId == "plaid");

        var bindingsResponse = await client.GetAsync(UiApiRoutes.ProviderRoutingBindings);
        bindingsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var bindings = await ReadAsync<ProviderBindingDto[]>(bindingsResponse);
        bindings.Should().NotContain(binding => binding.ConnectionId == "plaid");

        var vaultJson = await File.ReadAllTextAsync(credentialStore.VaultPath);
        vaultJson.Should().NotContain(clientId);
        vaultJson.Should().NotContain(secret);
    }

    [Theory]
    [InlineData(UiApiRoutes.ProviderRoutingConnections)]
    [InlineData(UiApiRoutes.ProviderRoutingBindings)]
    [InlineData(UiApiRoutes.ProviderRoutingTrustSnapshots)]
    [InlineData(UiApiRoutes.ProviderRoutingConnectionCapabilities)]
    [InlineData(UiApiRoutes.ProviderRoutingInstitutions)]
    public async Task RoutingDiscovery_ExcludesForeignAndUnassignedConnections(string route)
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load();
        config = config with
        {
            ProviderConnections = new ProviderConnectionsConfig(
            Connections: [
                new("owned", "yahoo", "Owned", TenantId: "tenant-test", ExternalAccountId: "account-owned", CredentialEnvironment: "paper"),
                new("foreign", "yahoo", "Foreign", TenantId: "tenant-other", ExternalAccountId: "account-foreign", CredentialEnvironment: "paper"),
                new("unassigned", "yahoo", "Unassigned"),
                new("ambiguous", "yahoo", "Ambiguous", TenantId: "tenant-test"),
                new("AMBIGUOUS", "yahoo", "Ambiguous other", TenantId: "tenant-other")],
            Bindings: [
                new("owned-binding", ProviderCapabilityKind.HistoricalBars, "owned", FailoverConnectionIds: ["foreign", "unassigned"]),
                new("foreign-binding", ProviderCapabilityKind.HistoricalBars, "foreign"),
                new("unassigned-binding", ProviderCapabilityKind.HistoricalBars, "unassigned"),
                new("ambiguous-binding", ProviderCapabilityKind.HistoricalBars, "ambiguous")])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "tenant-other");
        var response = await client.GetAsync(route + "?tenantId=tenant-other");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("owned").And.NotContain("foreign").And.NotContain("unassigned").And.NotContain("ambiguous");
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetArrayLength().Should().Be(1);
        if (route == UiApiRoutes.ProviderRoutingTrustSnapshots)
            ((HealthyProviderConnectionHealthSource)app.Services.GetRequiredService<IProviderConnectionHealthSource>())
                .ConnectionIds.Should().Equal("owned");
    }

    [Theory]
    [InlineData("tenant-test", true)]
    [InlineData("tenant-else", false)]
    public async Task RoutePreview_FiltersOwnershipBeforeRankingHealthAndFallback(string owner, bool available)
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
            Connections: [new("owned", "yahoo", "Owned", TenantId: owner),
                new("foreign", "yahoo", "Foreign", TenantId: "tenant-other"),
                new("legacy", "yahoo", "Legacy")],
            Bindings: [new("owned-binding", ProviderCapabilityKind.HistoricalBars, "owned", Priority: 100, FailoverConnectionIds: ["foreign", "legacy"]),
                new("foreign-binding", ProviderCapabilityKind.HistoricalBars, "foreign", Priority: 1),
                new("legacy-binding", ProviderCapabilityKind.HistoricalBars, "legacy", Priority: 1)])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));
        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderRoutingPreview + "?tenantId=tenant-other",
            JsonContent(new RoutePreviewRequest(Capability: "HistoricalBars", Symbol: "SPY")));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("foreign").And.NotContain("legacy");
        var preview = Deserialize<RoutePreviewResponse>(body);
        preview.IsRoutable.Should().Be(available);
        preview.SelectedConnectionId.Should().Be(available ? "owned" : null);
        var health = (HealthyProviderConnectionHealthSource)app.Services.GetRequiredService<IProviderConnectionHealthSource>();
        if (available)
            health.ConnectionIds.Should().NotBeEmpty().And.OnlyContain(id => id == "owned");
        else
            health.ConnectionIds.Should().BeEmpty();
        app.Services.GetRequiredService<ProviderRoutingService>().GetRouteHistory().Should().BeEmpty();
    }

    [Fact]
    public async Task RoutePreview_DisabledPrimaryCannotRankAboveAnEnabledConnection()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        await store.SaveAsync(store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
                Connections: [new("disabled", "yahoo", "Disabled", TenantId: "tenant-test", Enabled: false),
                    new("enabled", "yahoo", "Enabled", TenantId: "tenant-test")],
                Bindings: [new("disabled-binding", ProviderCapabilityKind.HistoricalBars, "disabled", Priority: 1),
                    new("enabled-binding", ProviderCapabilityKind.HistoricalBars, "enabled", Priority: 100)])
        });

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderRoutingPreview,
            JsonContent(new RoutePreviewRequest(Capability: "HistoricalBars", Symbol: "SPY")));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await ReadAsync<RoutePreviewResponse>(response);
        preview.IsRoutable.Should().BeTrue();
        preview.SelectedConnectionId.Should().Be("enabled");
        preview.Candidates.Should().NotContain(candidate => candidate.ConnectionId == "disabled");
        preview.SkippedCandidates.Should().Contain("Connection 'disabled' is disabled.");
        ((HealthyProviderConnectionHealthSource)app.Services.GetRequiredService<IProviderConnectionHealthSource>())
            .ConnectionIds.Should().NotContain("disabled");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RoutePreview_RejectsDisabledOrProductionGatedFallbacks(bool disabled)
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        await store.SaveAsync(store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
                Connections: [new("primary", "yahoo", "Primary", TenantId: "tenant-test", ProductionReady: false),
                    new("backup", "yahoo", "Backup", TenantId: "tenant-test", Enabled: !disabled, ProductionReady: disabled)],
                Bindings: [new("primary-binding", ProviderCapabilityKind.HistoricalBars, "primary", FailoverConnectionIds: ["backup"])])
        });
        var health = (HealthyProviderConnectionHealthSource)app.Services.GetRequiredService<IProviderConnectionHealthSource>();
        health.UnhealthyConnectionIds.Add("primary");

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderRoutingPreview,
            JsonContent(new RoutePreviewRequest(Capability: "HistoricalBars", RequireProductionReady: true)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = await ReadAsync<RoutePreviewResponse>(response);
        preview.IsRoutable.Should().BeFalse();
        preview.SelectedConnectionId.Should().BeNull();
        if (disabled)
        {
            preview.Candidates.Should().NotContain(candidate => candidate.ConnectionId == "backup");
            health.ConnectionIds.Should().NotContain("backup");
        }
    }

    [Fact]
    public async Task RoutePreview_FailsOverOnlyToFallbacksWhoseOwnScopeMatchesTheRoute()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
            Connections: [new("fund-a-primary", "yahoo", "Fund A primary", TenantId: "tenant-test", Scope: new ProviderConnectionScope(FundProfileId: "fund-a")),
                new("fund-b-fallback", "yahoo", "Fund B fallback", TenantId: "tenant-test", Scope: new ProviderConnectionScope(FundProfileId: "fund-b")),
                new("fund-a-fallback", "yahoo", "Fund A fallback", TenantId: "tenant-test", Scope: new ProviderConnectionScope(FundProfileId: "fund-a"))],
            Bindings: [new("fund-a-binding", ProviderCapabilityKind.HistoricalBars, "fund-a-primary",
                FailoverConnectionIds: ["fund-b-fallback", "fund-a-fallback"])])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));
        var health = (HealthyProviderConnectionHealthSource)app.Services.GetRequiredService<IProviderConnectionHealthSource>();
        health.UnhealthyConnectionIds.Add("fund-a-primary");

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderRoutingPreview,
            JsonContent(new RoutePreviewRequest(Capability: "HistoricalBars", FundProfileId: "fund-a", Symbol: "SPY")));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = Deserialize<RoutePreviewResponse>(await response.Content.ReadAsStringAsync());
        preview.SelectedConnectionId.Should().Be("fund-a-fallback", "the primary's scope match must not vouch for another fund's fallback");
        preview.Candidates.Should().NotContain(candidate => candidate.ConnectionId == "fund-b-fallback");
        preview.SkippedCandidates.Should().Contain("Fallback connection 'fund-b-fallback' scope does not match the requested route.");
        health.ConnectionIds.Should().NotContain("fund-b-fallback");
    }

    [Fact]
    public async Task RoutePreview_RanksATenantFallbackByItsOwnScopeWithoutOutrankingItsPrimary()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
            Connections: [new("fund-a-primary", "yahoo", "Fund A primary", TenantId: "tenant-test", Scope: new ProviderConnectionScope(FundProfileId: "fund-a")),
                new("broad-fallback", "yahoo", "Broad fallback", TenantId: "tenant-test"),
                new("workspace-primary", "yahoo", "Workspace primary", TenantId: "tenant-test", Scope: new ProviderConnectionScope(Workspace: "research")),
                new("fund-a-fallback", "yahoo", "Fund A fallback", TenantId: "tenant-test", Scope: new ProviderConnectionScope(FundProfileId: "fund-a"))],
            Bindings: [new("fund-a-binding", ProviderCapabilityKind.HistoricalBars, "fund-a-primary", FailoverConnectionIds: ["broad-fallback"]),
                new("workspace-binding", ProviderCapabilityKind.HistoricalBars, "workspace-primary", Priority: 200, FailoverConnectionIds: ["fund-a-fallback"])])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderRoutingPreview,
            JsonContent(new RoutePreviewRequest(Capability: "HistoricalBars", Workspace: "research", FundProfileId: "fund-a", Symbol: "SPY")));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = Deserialize<RoutePreviewResponse>(await response.Content.ReadAsStringAsync());
        var ranks = preview.Candidates.ToDictionary(candidate => candidate.ConnectionId, candidate => candidate.ScopeRank);
        ranks["fund-a-primary"].Should().Be(300);
        ranks["broad-fallback"].Should().BeLessThan(ranks["workspace-primary"], "a broad fallback keeps only the broad binding's rank, not its primary's fund-specific match");
        ranks["workspace-primary"].Should().Be(100);
        ranks["fund-a-fallback"].Should().Be(100, "a fallback never outranks the primary it backs up");
        preview.SelectedConnectionId.Should().Be("fund-a-primary");
    }

    [Fact]
    public async Task ProviderComparison_PreviewsOnlyTheAuthenticatedTenantsConnections()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
            Connections: [new("owned-stream", "yahoo", "Owned", TenantId: "tenant-test"),
                new("foreign-stream", "yahoo", "Foreign", TenantId: "tenant-other")],
            Bindings: [new("foreign-binding", ProviderCapabilityKind.RealtimeMarketData, "foreign-stream", Priority: 1),
                new("owned-binding", ProviderCapabilityKind.RealtimeMarketData, "owned-stream", Priority: 100)])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ProviderComparison);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("foreign-stream", "a tenant's diagnostics must not select or disclose another tenant's connection");
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("selection").GetProperty("selectedConnectionId").GetString().Should().Be("owned-stream");
    }

    [Fact]
    public async Task AmbiguousConnectionAndCertificationIds_AreExcludedInsteadOfFailingPreviewAndTrust()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
            Connections: [new("owned", "yahoo", "Owned", TenantId: "tenant-test"),
                new("ambiguous", "yahoo", "Ambiguous", TenantId: "tenant-test"),
                new("AMBIGUOUS", "yahoo", "Ambiguous other", TenantId: "tenant-other")],
            Bindings: [new("ambiguous-binding", ProviderCapabilityKind.HistoricalBars, "ambiguous", Priority: 1),
                new("owned-binding", ProviderCapabilityKind.HistoricalBars, "owned", Priority: 100)],
            Certifications: [new("owned", "Passed"), new("OWNED", "Failed")])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));
        var client = app.GetTestClient();

        var preview = await client.PostAsync(UiApiRoutes.ProviderRoutingPreview,
            JsonContent(new RoutePreviewRequest(Capability: "HistoricalBars", Symbol: "SPY")));
        var trust = await client.GetAsync(UiApiRoutes.ProviderRoutingTrustSnapshots);

        preview.StatusCode.Should().Be(HttpStatusCode.OK, "one misconfigured ID must not fail every tenant's preview");
        var previewBody = await preview.Content.ReadAsStringAsync();
        Deserialize<RoutePreviewResponse>(previewBody).SelectedConnectionId.Should().Be("owned");
        previewBody.Should().NotContainEquivalentOf("ambiguous");
        trust.StatusCode.Should().Be(HttpStatusCode.OK);
        var snapshots = await ReadAsync<ProviderTrustSnapshotDto[]>(trust);
        snapshots.Should().ContainSingle().Which.ConnectionId.Should().Be("owned");
        snapshots[0].IsCertificationFresh.Should().BeFalse("duplicate certification rows leave no single certification to trust");
        snapshots[0].Signals.Should().Contain("No certification run has been recorded.");
    }

    [Fact]
    public async Task ProviderRoutingEndpoints_ReturnConnectionsBindingsAndTrustSnapshotsForOwnedSetupConnections()
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();

        var configureResponse = await client.PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "yahoo",
            displayName = "Yahoo Backfill Setup",
            capabilities = new[] { "backfill" }
        }));
        configureResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // Establish explicit retained ownership in this fixture; production never claims legacy connections implicitly.
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load();
        config = config with
        {
            ProviderConnections = config.ProviderConnections! with
            {
                Connections = config.ProviderConnections!.Connections!.Select(connection => connection with
                {
                    TenantId = "tenant-test",
                    ExternalAccountId = "yahoo-account",
                    CredentialEnvironment = "paper"
                }).ToArray()
            }
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));

        var connectionsResponse = await client.GetAsync(UiApiRoutes.ProviderRoutingConnections);
        connectionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var connections = await ReadAsync<ProviderConnectionDto[]>(connectionsResponse);
        connections.Should().ContainSingle(connection =>
            connection.ConnectionId == "yahoo" &&
            connection.ProviderFamilyId == "yahoo" &&
            connection.ProductionReady == false);

        var bindingsResponse = await client.GetAsync(UiApiRoutes.ProviderRoutingBindings);
        bindingsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var bindings = await ReadAsync<ProviderBindingDto[]>(bindingsResponse);
        bindings.Should().ContainSingle(binding =>
            binding.ConnectionId == "yahoo" &&
            binding.Capability == nameof(ProviderCapabilityKind.HistoricalBars));

        var trustResponse = await client.GetAsync(UiApiRoutes.ProviderRoutingTrustSnapshots);
        trustResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var trust = await ReadAsync<ProviderTrustSnapshotDto[]>(trustResponse);
        trust.Should().ContainSingle(snapshot =>
            snapshot.ConnectionId == "yahoo" &&
            snapshot.ProviderFamilyId == "yahoo" &&
            snapshot.IsHealthy &&
            !snapshot.IsProductionReady);
    }

    [Fact]
    public async Task ConfigureProvider_WithoutSecrets_AllowsManageProvidersOnly()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageProviders);

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "yahoo",
            displayName = "Yahoo No Secret Setup",
            capabilities = new[] { "backfill" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ConfigureProvider_WithSubmittedCredentials_RequiresManageCredentials()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageProviders);

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "polygon",
            displayName = "Polygon Secret Setup",
            apiKey = "polygon-permission-key",
            capabilities = new[] { "backfill" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConnectionCapabilities_ReportAReadOnlyBrokerageAsUnableToTakeOrders()
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var account = Guid.Parse("0e5c2f0a-3f51-4a39-8b77-5c3e2d6f1a10");
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
                Connections: [
                    new("broker", "unlisted-broker", "Broker", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
                        TenantId: "tenant-test", ExternalAccountId: "U-100", CredentialEnvironment: "live")],
                Bindings: [
                    new("orders", ProviderCapabilityKind.OrderExecution, "broker", Target: new ProviderBindingTarget(AccountId: account)),
                    new("balances", ProviderCapabilityKind.AccountBalances, "broker", Target: new ProviderBindingTarget(AccountId: account))])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ProviderRoutingConnectionCapabilities);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var report = document.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        report.GetProperty("connectionId").GetString().Should().Be("broker");
        report.GetProperty("connectionMode").GetString().Should().Be("ReadOnly");
        var rows = report.GetProperty("capabilities").EnumerateArray()
            .ToDictionary(row => row.GetProperty("capability").GetString()!, row => row.GetProperty("state").GetString());
        rows["OrderExecution"].Should().Be("BlockedByConnectionMode");
        rows["AccountBalances"].Should().Be("Configured");
        rows["AccountPositions"].Should().Be("NotBound");
        // Nothing about the credential is part of the report.
        report.TryGetProperty("credentialReference", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ConnectionCapabilities_WithoutManageCredentials_ReturnsForbidden()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageProviders);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ProviderRoutingConnectionCapabilities);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Institutions_GroupOwnedConnectionsAndReportTheRoutersBackupDecision()
    {
        await using var app = await CreateAppAsync();
        await SaveInstitutionFixtureAsync(app);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ProviderRoutingInstitutions);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("foreign");
        using var document = JsonDocument.Parse(body);
        var relationship = document.RootElement.EnumerateArray().Should().ContainSingle().Subject;
        relationship.GetProperty("institutionLabel").GetString().Should().Be("Prime Broker");
        relationship.GetProperty("institutionStated").GetBoolean().Should().BeTrue();
        relationship.GetProperty("connections").GetArrayLength().Should().Be(3);
        // Two of the three connections reach account U-100; the third reaches U-200.
        relationship.GetProperty("externalAccounts").GetArrayLength().Should().Be(2);
        var backups = relationship.GetProperty("backups").EnumerateArray()
            .ToDictionary(row => row.GetProperty("backupConnectionId").GetString()!, row => row);
        backups["statements"].GetProperty("outcome").GetString().Should().Be("Eligible");
        backups["statements"].GetProperty("wouldBeUsed").GetBoolean().Should().BeTrue();
        backups["second-account"].GetProperty("outcome").GetString().Should().Be("DifferentExternalAccount");
        backups["second-account"].GetProperty("wouldBeUsed").GetBoolean().Should().BeFalse();
        // The view carries no credential reference.
        body.Should().NotContain("credentialReference");
    }

    [Fact]
    public async Task Institutions_WithoutManageCredentials_ReturnsForbidden()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageProviders);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ProviderRoutingInstitutions);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SetInstitution_RegroupsTheConnectionAndLeavesEverythingElseAsItWas()
    {
        await using var app = await CreateAppAsync(
            UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig);
        var store = await SaveInstitutionFixtureAsync(app);
        var before = store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "second-account");

        var response = await app.GetTestClient().PutAsync(
            UiApiRoutes.ProviderRoutingConnectionInstitution.Replace("{connectionId}", "second-account"),
            JsonContent(new { institutionId = "  Other   Broker " }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "second-account");
        after.InstitutionId.Should().Be("Other Broker");
        (after with { InstitutionId = before.InstitutionId }).Should().BeEquivalentTo(before, options => options.ComparingRecordsByMembers());
        using var document = JsonDocument.Parse(await (await app.GetTestClient().GetAsync(UiApiRoutes.ProviderRoutingInstitutions)).Content.ReadAsStringAsync());
        document.RootElement.EnumerateArray().Select(row => row.GetProperty("institutionLabel").GetString())
            .Should().Equal("Other Broker", "Prime Broker");
    }

    [Theory]
    [InlineData(UserPermission.ManageCredentials)]
    [InlineData(UserPermission.ManageCredentials | UserPermission.ManageProviders)]
    public async Task SetInstitution_WithoutConfigurationAdministration_IsForbiddenAndChangesNothing(UserPermission permissions)
    {
        await using var app = await CreateAppAsync(permissions);
        var store = await SaveInstitutionFixtureAsync(app);

        var response = await app.GetTestClient().PutAsync(
            UiApiRoutes.ProviderRoutingConnectionInstitution.Replace("{connectionId}", "gateway"),
            JsonContent(new { institutionId = "Other Broker" }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "gateway")
            .InstitutionId.Should().Be("Prime Broker");
    }

    [Fact]
    public async Task SetInstitution_OnAnotherTenantsConnection_IsNotFoundAndChangesNothing()
    {
        await using var app = await CreateAppAsync(
            UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig);
        var store = await SaveInstitutionFixtureAsync(app);

        var response = await app.GetTestClient().PutAsync(
            UiApiRoutes.ProviderRoutingConnectionInstitution.Replace("{connectionId}", "foreign"),
            JsonContent(new { institutionId = "Prime Broker" }));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "foreign")
            .InstitutionId.Should().Be("Elsewhere");
    }

    [Fact]
    public async Task SetManifestConnectionLink_RecordsTheSessionActor_AndRefusesWhatTheTenantDoesNotOwn()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "manifest-link", Guid.NewGuid().ToString("N"));
        var manifests = new Meridian.Storage.Integrations.FileProviderIntegrationManifestStore(root);
        var connection = new Meridian.Contracts.Integrations.ProviderConnectionDto("bank", "first-bank", "manifest", "First Bank", "production",
            Meridian.Contracts.Integrations.ProviderIntegrationActivationStateDto.Active, "vault://bank", [], "owner",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        await manifests.ForTenant("tenant-test").SaveConnectionAsync(connection);
        void Register(IServiceCollection services)
        {
            services.AddSingleton<Meridian.Contracts.Integrations.IProviderIntegrationManifestStore>(manifests);
            services.AddSingleton<ManifestConnectionLinkService>();
        }
        static string Route(string id) => UiApiRoutes.ProviderRoutingManifestConnectionLink.Replace("{connectionId}", id);
        await using var app = await CreateAppAsync(
            UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig, Register);
        await SaveInstitutionFixtureAsync(app);
        var client = app.GetTestClient();

        (await client.PutAsync(Route("bank"), JsonContent(new { routingConnectionId = "gateway" }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsync(Route("bank"), JsonContent(new { routingConnectionId = "foreign" }))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PutAsync(Route("missing"), JsonContent(new { routingConnectionId = "gateway" }))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var link = (await manifests.ForTenant("tenant-test").ListConnectionLinksAsync()).Should().ContainSingle().Subject;
        (link.RoutingConnectionId, link.ChangedBy).Should().Be(("gateway", "provider-routing-test-operator"));

        await using var limited = await CreateAppAsync(UserPermission.ManageCredentials | UserPermission.ManageProviders, Register);
        (await limited.GetTestClient().PutAsync(Route("bank"), JsonContent(new { routingConnectionId = (string?)null })))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task SetInstitution_WithAControlCharacter_IsABadRequest()
    {
        await using var app = await CreateAppAsync(
            UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig);
        await SaveInstitutionFixtureAsync(app);

        var response = await app.GetTestClient().PutAsync(
            UiApiRoutes.ProviderRoutingConnectionInstitution.Replace("{connectionId}", "gateway"),
            JsonContent(new { institutionId = "Prime\u0007Broker" }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("InstitutionLabelInvalid");
    }

    [Fact]
    public async Task SetAccounts_ReplacesOnlyTheListTheOperatorSaw()
    {
        await using var app = await CreateAppAsync(
            UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig);
        var store = await SaveInstitutionFixtureAsync(app);
        var client = app.GetTestClient();
        ProviderConnectionConfig Retained(string id) => store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == id);
        Task<HttpResponseMessage> Put(string id, object? accounts, object? expected) => client.PutAsync(
            UiApiRoutes.ProviderRoutingConnectionAccounts.Replace("{connectionId}", id), JsonContent(new { accounts, expectedAccounts = expected }));
        var before = Retained("second-account");
        object[] own = [new { externalAccountId = "U-200" }];
        object[] two = [new { externalAccountId = "U-200", enabled = true }, new { externalAccountId = " U-201 ", displayName = "Fund B", enabled = false }];

        (await Put("second-account", two, own)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = Retained("second-account");
        after.Accounts.Should().Equal(new ProviderConnectionAccountDto("U-200"), new ProviderConnectionAccountDto("U-201", "Fund B", false));
        (after with { Accounts = before.Accounts }).Should().BeEquivalentTo(before, options => options.ComparingRecordsByMembers());

        // A second editor still showing the one-account view cannot overwrite it.
        var stale = await Put("second-account", own, own);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("ConnectionAccountsChanged");
        var withoutOwn = await Put("second-account", new object[] { new { externalAccountId = "U-201" } }, after.Accounts);
        withoutOwn.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await withoutOwn.Content.ReadAsStringAsync()).Should().Contain("must include the connection's own external account");
        (await Put("second-account", own, null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Put("foreign", own, own)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Retained("second-account").Accounts.Should().Equal(after.Accounts);
        Retained("foreign").Accounts.Should().BeNull();
    }

    [Fact]
    public async Task SetAccounts_WithoutConfigurationAdministration_IsForbidden()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageCredentials | UserPermission.ManageProviders);
        var store = await SaveInstitutionFixtureAsync(app);
        object[] own = [new { externalAccountId = "U-100" }];

        var response = await app.GetTestClient().PutAsync(UiApiRoutes.ProviderRoutingConnectionAccounts.Replace("{connectionId}", "gateway"),
            JsonContent(new { accounts = own, expectedAccounts = own }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "gateway").Accounts.Should().BeNull();
    }

    private static async Task<ApplicationConfigStore> SaveInstitutionFixtureAsync(WebApplication app)
    {
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        var config = store.Load() with
        {
            ProviderConnections = new ProviderConnectionsConfig(
                Connections: [
                    new("gateway", "unlisted-broker", "Gateway", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
                        InstitutionId: "Prime Broker", ExternalAccountId: "U-100", TenantId: "tenant-test", CredentialEnvironment: "live"),
                    new("statements", "unlisted-statements", "Statements", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
                        InstitutionId: "prime broker", ExternalAccountId: "U-100", TenantId: "tenant-test", CredentialEnvironment: "live"),
                    new("second-account", "unlisted-broker", "Second account", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
                        InstitutionId: "Prime Broker", ExternalAccountId: "U-200", Tags: ["retain-me"], Description: "kept",
                        TenantId: "tenant-test", CredentialEnvironment: "live"),
                    new("foreign", "unlisted-broker", "Foreign", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
                        InstitutionId: "Elsewhere", ExternalAccountId: "U-100", TenantId: "tenant-other", CredentialEnvironment: "live")],
                Bindings: [
                    new("feed", ProviderCapabilityKind.ReconciliationFeed, "gateway",
                        FailoverConnectionIds: ["statements", "second-account"])])
        };
        await File.WriteAllTextAsync(store.ConfigPath, JsonSerializer.Serialize(config));
        return store;
    }

    [Fact]
    public async Task ConfigureProvider_WithoutManageProviders_ReturnsForbidden()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewTrades);

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "yahoo",
            displayName = "Yahoo Forbidden Setup",
            capabilities = new[] { "backfill" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfigureProvider_WithNoPermissionContext_ReturnsUnauthorized()
    {
        await using var app = await CreateAppAsync(permissions: null);

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "polygon",
            displayName = "Polygon Local Setup",
            apiKey = "local-setup-key",
            capabilities = new[] { "backfill" }
        }));

        // The route now declares ManageProviders, and a declared route distinguishes the two
        // refusals the handler collapsed into one: no permissions snapshot at all is
        // unauthenticated (401), a snapshot without the permission is forbidden (403). A caller
        // with no permission context is the former. The request is refused either way.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task DataSourceMutation_WithoutPermissionContext_ReturnsUnauthorized()
    {
        await using var app = await CreateAppAsync(permissions: null);

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ConfigDataSources, JsonContent(new
        {
            name = "No Session Provider",
            provider = "Yahoo",
            type = "Historical"
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task DataSourceMutation_WithoutManageProviders_ReturnsForbiddenAndDoesNotPersist()
    {
        await using var app = await CreateAppAsync(UserPermission.ViewTrades);
        var configStore = app.Services.GetRequiredService<ApplicationConfigStore>();

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ConfigDataSources, JsonContent(new
        {
            name = "Forbidden Provider",
            provider = "Yahoo",
            type = "Historical"
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var configJson = await File.ReadAllTextAsync(configStore.ConfigPath);
        configJson.Should().NotContain("Forbidden Provider");
    }

    [Fact]
    public async Task DataSourceMutation_WithSubmittedCredentials_RequiresManageCredentials()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageProviders);
        var configStore = app.Services.GetRequiredService<ApplicationConfigStore>();

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ConfigDataSources, JsonContent(new
        {
            name = "Polygon Secret Provider",
            provider = "Polygon",
            type = "Historical",
            polygon = new
            {
                apiKey = "polygon-secret-that-must-not-persist"
            }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var configJson = await File.ReadAllTextAsync(configStore.ConfigPath);
        configJson.Should().NotContain("polygon-secret-that-must-not-persist");
    }

    [Fact]
    public async Task DataSourceMutation_WithManageProvidersAndNoSecrets_Persists()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageProviders);
        var configStore = app.Services.GetRequiredService<ApplicationConfigStore>();

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ConfigDataSources, JsonContent(new
        {
            name = "Yahoo Historical",
            provider = "Yahoo",
            type = "Historical",
            enabled = true
        }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var configJson = await File.ReadAllTextAsync(configStore.ConfigPath);
        configJson.Should().Contain("Yahoo Historical");
    }


    [Fact]
    public async Task ConfigureProvider_UsesRegisteredHandlerWithoutChangingSetupService()
    {
        await using var app = await CreateAppAsync(registerServices: services =>
        {
            services.AddSingleton<IProviderSetupHandler>(new FakeProviderSetupHandler());
        });

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "fake-finnhub",
            displayName = "Fake Finnhub",
            apiKey = "fake-handler-key",
            environment = "paper",
            capabilities = new[] { "reference" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = Deserialize<ProviderSetupResult>(await response.Content.ReadAsStringAsync());
        result.Success.Should().BeTrue();
        result.ProviderId.Should().Be("finnhub");
        result.ConnectionId.Should().BeNull();
        result.Warnings.Should().Contain("Fake handler warning from DI.");

        var stored = await app.Services.GetRequiredService<IProviderCredentialStore>().ReadForProviderAsync("finnhub");
        stored.Should().NotBeNull();
        stored!.Get("ApiKey").Should().Be("fake-handler-key");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigureProvider_RequiresAndRetainsAuthenticatedActor(bool includeActor)
    {
        await using var app = await CreateAppAsync(includeActor: includeActor);
        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "alpaca",
            displayName = "Actor Test",
            apiKey = "actor-key",
            apiSecret = "actor-secret",
            environment = "paper",
            capabilities = new[] { "streaming" },
            requestedBy = "forged-operator"
        }));
        var store = app.Services.GetRequiredService<IProviderCredentialStore>();
        if (!includeActor)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            File.Exists(store.VaultPath).Should().BeFalse();
            return;
        }
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditPath = Path.Combine(Path.GetDirectoryName(store.VaultPath)!, "provider-credentials.audit.jsonl");
        var audit = JsonSerializer.Deserialize<JsonElement>((await File.ReadAllLinesAsync(auditPath)).Last());
        audit.GetProperty("actor").GetString().Should().Be("provider-routing-test-operator");
    }

    [Theory]
    [InlineData("tenant-test", "paper", true, false)]
    [InlineData("other-tenant", "paper", false, false)]
    [InlineData("tenant-test", "live", false, false)]
    [InlineData("tenant-test", "paper", false, true)]
    public async Task ConfigureOwnedConnection_PreservesRoutingAndCannotChangeCredentialOwnership(string owner, string requestedEnvironment, bool allowed, bool duplicate)
    {
        await using var app = await CreateAppAsync();
        var configStore = app.Services.GetRequiredService<ApplicationConfigStore>();
        await app.Services.GetRequiredService<ProviderConnectionService>().UpsertForTenantAsync(
            new CreateProviderConnectionRequest("existing", "alpaca", "Existing account", ExternalAccountId: "account-a"), owner, "paper");
        if (duplicate)
        {
            var config = configStore.Load();
            var original = config.ProviderConnections!.Connections!.Single();
            config = config with
            {
                ProviderConnections = config.ProviderConnections with
                {
                    Connections = [original, original with { ConnectionId = "EXISTING", ExternalAccountId = "account-b" }]
                }
            };
            await File.WriteAllTextAsync(configStore.ConfigPath, JsonSerializer.Serialize(config));
        }
        var retainedConfig = await File.ReadAllTextAsync(configStore.ConfigPath);
        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure + "?connectionId=existing", JsonContent(new
        {
            kind = "alpaca",
            displayName = "Must not create another connection",
            apiKey = "scoped-setup-key",
            apiSecret = "scoped-setup-secret",
            environment = requestedEnvironment,
            capabilities = new[] { "streaming" }
        }));
        var vault = (FileProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        (await File.ReadAllTextAsync(configStore.ConfigPath)).Should().Be(retainedConfig);
        if (allowed)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var result = Deserialize<ProviderSetupResult>(await response.Content.ReadAsStringAsync());
            result.ConnectionId.Should().Be("existing");
            result.ProviderId.Should().Be("alpaca", "the provider identity is separate from the connection identity");
            result.BindingIds.Should().BeEmpty();
            var stored = await vault.ReadScopedAsync("alpaca", new ProviderCredentialScope(owner, "existing", "account-a", "paper"));
            stored!.Get("KeyId").Should().Be("scoped-setup-key");
            stored.ExternalAccountId.Should().Be("account-a");
            stored.LastVerifiedAt.Should().BeNull();
            var audit = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(vault.VaultPath)!, "provider-credentials.audit.jsonl"));
            audit.Should().Contain("provider-routing-test-operator").And.NotContain("scoped-setup-secret");
        }
        else
        {
            response.StatusCode.Should().Be(owner == "other-tenant" || duplicate ? HttpStatusCode.Forbidden : HttpStatusCode.BadRequest);
            File.Exists(vault.VaultPath).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("partial-key", null)]
    public async Task ConfigureOwnedConnection_IncompleteCredentialsAreNotReportedAsConfigured(string? apiKey, string? apiSecret)
    {
        await using var app = await CreateAppAsync();
        await app.Services.GetRequiredService<ProviderConnectionService>().UpsertForTenantAsync(
            new CreateProviderConnectionRequest("existing", "alpaca", "Existing account", ExternalAccountId: "account-a"), "tenant-test", "paper");

        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure + "?connectionId=existing", JsonContent(new
        {
            kind = "alpaca",
            displayName = "Existing account",
            apiKey,
            apiSecret,
            environment = "paper",
            capabilities = new[] { "streaming" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an unusable connection must not be reported as configured");
        var result = Deserialize<ProviderSetupResult>(await response.Content.ReadAsStringAsync());
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("incomplete");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task ConfigureProvider_UnreadableConfigurationCannotCommitCredentials(string? content)
    {
        await using var app = await CreateAppAsync();
        var store = app.Services.GetRequiredService<ApplicationConfigStore>();
        if (content is null)
            File.Delete(store.ConfigPath);
        else
            await File.WriteAllTextAsync(store.ConfigPath, content);
        var response = await app.GetTestClient().PostAsync(UiApiRoutes.ProviderConfigure, JsonContent(new
        {
            kind = "alpaca",
            displayName = "Rejected setup",
            apiKey = "uncommitted-key",
            apiSecret = "uncommitted-secret",
            environment = "paper",
            capabilities = new[] { "streaming" }
        }));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("readable existing configuration").And.NotContain("uncommitted-key").And.NotContain("uncommitted-secret");
        var vault = app.Services.GetRequiredService<IProviderCredentialStore>();
        File.Exists(vault.VaultPath).Should().BeFalse();
        if (content is null)
            File.Exists(store.ConfigPath).Should().BeFalse();
        else
            (await File.ReadAllTextAsync(store.ConfigPath)).Should().Be(content);
    }

    private static async Task<WebApplication> CreateAppAsync(
        UserPermission? permissions = UserPermission.ManageProviders | UserPermission.ManageCredentials,
        Action<IServiceCollection>? registerServices = null,
        bool includeActor = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "provider-routing-endpoints", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "appsettings.json");
        var dataRoot = Path.Combine(root, "data");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new { dataRoot }));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new ApplicationConfigStore(configPath));
        builder.Services.AddSingleton(new SharedConfigStore(configPath));
        builder.Services.AddSingleton<IProviderCredentialStore>(_ => new FileProviderCredentialStore(dataRoot));
        foreach (var handler in DefaultProviderSetupHandlers.Create())
        {
            builder.Services.AddSingleton(typeof(IProviderSetupHandler), handler);
        }
        builder.Services.AddSingleton<IProviderSetupRegistry, ProviderSetupRegistry>();
        builder.Services.AddSingleton<ProviderSetupService>();
        builder.Services.AddSingleton<ProviderConnectionService>();
        builder.Services.AddSingleton<ProviderBindingService>();
        builder.Services.AddSingleton<ProviderConnectionCapabilityService>();
        builder.Services.AddSingleton<ProviderInstitutionRelationshipService>();
        builder.Services.AddSingleton<KernelObservabilityService>();
        builder.Services.AddSingleton<IProviderConnectionHealthSource, HealthyProviderConnectionHealthSource>();
        builder.Services.AddSingleton<IProviderFamilyCatalogService, TestProviderFamilyCatalogService>();
        builder.Services.AddSingleton<ProviderRoutingService>();
        builder.Services.AddSingleton<IBestOfBreedProviderSelector, BestOfBreedProviderSelector>();
        builder.Services.AddSingleton<ProviderRouteExplainabilityService>();
        builder.Services.AddSingleton<ProviderTrustScoringService>();
        registerServices?.Invoke(builder.Services);
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ =>
                RateLimitPartition.GetNoLimiter<string>("test"));
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-test";
            if (includeActor)
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "provider-routing-test-operator";
            if (permissions is not null)
            {
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions.Value;
            }

            await next();
        });

        app.UseRateLimiter();
        app.MapProviderEndpoints(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        app.MapProviderRoutingEndpoints(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        await app.StartAsync();
        return app;
    }

    private static StringContent JsonContent(object payload)
        => new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return Deserialize<T>(json);
    }

    private static T Deserialize<T>(string json)
    {
        var result = JsonSerializer.Deserialize<T>(json, JsonOptions);
        result.Should().NotBeNull($"expected {typeof(T).Name}, got {json}");
        return result!;
    }

    private sealed class HealthyProviderConnectionHealthSource : IProviderConnectionHealthSource
    {
        public List<string> ConnectionIds { get; } = [];
        public HashSet<string> UnhealthyConnectionIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(
            string connectionId,
            string providerFamilyId,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ConnectionIds.Add(connectionId);
            return ValueTask.FromResult(new ProviderConnectionHealthSnapshot(
                connectionId,
                providerFamilyId,
                IsHealthy: !UnhealthyConnectionIds.Contains(connectionId),
                Status: UnhealthyConnectionIds.Contains(connectionId) ? "unhealthy" : "healthy",
                Score: UnhealthyConnectionIds.Contains(connectionId) ? 0 : 100,
                CheckedAt: DateTimeOffset.UtcNow));
        }
    }

    private sealed class TestProviderFamilyCatalogService : IProviderFamilyCatalogService
    {
        private static readonly IReadOnlyDictionary<string, IProviderFamilyAdapter> Families =
            new[]
            {
                "alpaca",
                "polygon",
                "yahoo",
                "ibkr",
                "synthetic"
            }.ToDictionary(
                static providerId => providerId,
                static providerId => (IProviderFamilyAdapter)new TestProviderFamilyAdapter(providerId),
                StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<IProviderFamilyAdapter> GetFamilies() => Families.Values.ToArray();

        public IProviderFamilyAdapter? GetFamily(string providerFamilyId)
            => Families.TryGetValue(ProviderCredentialCatalog.NormalizeProviderId(providerFamilyId), out var family)
                ? family
                : null;
    }

    private sealed class TestProviderFamilyAdapter : IProviderFamilyAdapter
    {
        private static readonly ProviderCapabilityDescriptor[] Descriptors =
        [
            new(ProviderCapabilityKind.RealtimeMarketData, "Test realtime market data"),
            new(ProviderCapabilityKind.HistoricalBars, "Test historical bars"),
            new(ProviderCapabilityKind.ReferenceData, "Test reference data")
        ];

        public TestProviderFamilyAdapter(string providerFamilyId)
        {
            ProviderFamilyId = providerFamilyId;
            DisplayName = providerFamilyId;
            Description = "Test provider family.";
        }

        public string ProviderFamilyId { get; }

        public string DisplayName { get; }

        public string Description { get; }

        public IReadOnlyList<ProviderCapabilityDescriptor> CapabilityDescriptors => Descriptors;

        public bool SupportsCapability(ProviderCapabilityKind capability)
            => Descriptors.Any(descriptor => descriptor.Kind == capability);

        public Task InitializeConnectionAsync(string connectionId, ProviderConnectionScope scope, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<ProviderConnectionTestResult> TestConnectionAsync(string connectionId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new ProviderConnectionTestResult(
                Success: true,
                Checks: ["Test provider is available."],
                TestedAt: DateTimeOffset.UtcNow,
                Status: "healthy"));
        }

        public ValueTask<object?> ResolveCapabilityAsync(ProviderCapabilityKind capability, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult<object?>(null);
        }
    }

    private sealed class FakeProviderSetupHandler : IProviderSetupHandler
    {
        public ProviderSetupDescriptor Descriptor { get; } = new(
            "finnhub",
            ["fake-finnhub"],
            ProviderCredentialCatalog.BuildCredentialFields(ProviderCredentialCatalog.Find("finnhub")!),
            [],
            SupportsVerification: false,
            DefaultRoutingMode: ProviderConnectionMode.ReadOnly,
            EnableBindingsImmediately: false,
            CredentialOnly: true);

        public bool CanHandle(string providerIdOrAlias)
            => providerIdOrAlias.Equals("fake-finnhub", StringComparison.OrdinalIgnoreCase);

        public ProviderSetupValidationResult Validate(ProviderSetupContext context)
            => new(
                true,
                Credentials: new Dictionary<string, string?> { ["ApiKey"] = context.ApiKey },
                NormalizedEnvironment: "paper",
                Warnings: ["Fake handler warning from DI."]);

        public ProviderSetupExecutionResult BuildExecution(ProviderSetupContext context, ProviderCredentialStoreStatus credentialStatus)
            => new(null, ProviderConnectionMode.ReadOnly, EnableBindings: false, CredentialOnly: true, []);
    }

}
