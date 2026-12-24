using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed class ProviderCredentialOwnershipEndpointsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-ownership-http", Guid.NewGuid().ToString("N"));
    private const UserPermission Permissions = UserPermission.ManageCredentials | UserPermission.ManageProviders | UserPermission.ModifyConfig;
    private Meridian.Application.UI.ConfigStore Config => new(Path.Combine(_root, "appsettings.json"));

    [Fact]
    public async Task OwnedConnection_AuthenticatedCreationMigrationBindingAndRollbackRoundTrip()
    {
        await using var app = await CreateAppAsync();
        var http = app.GetTestClient();
        var create = await http.PostAsJsonAsync("/api/provider-routing/connections", new CreateOwnedProviderConnectionRequest(
            new("owned", "alpaca", "Paper evidence", ExternalAccountId: "account-a"), "paper"));
        create.StatusCode.Should().Be(HttpStatusCode.OK);
        Config.LoadRequired().ProviderConnections!.Connections!.Single().TenantId.Should().Be("tenant-a");
        var preview = await http.GetFromJsonAsync<ProviderCredentialStoreStatus>(
            "/api/provider-routing/connections/owned/credentials/migration-preview?providerId=alpaca");
        var request = new ProviderCredentialMigrationRequest("alpaca", "migration-a", preview!.AuditMetadata["credentialGeneration"]);
        var migrate = await http.PostAsJsonAsync("/api/provider-routing/connections/owned/credentials/migrate", request);
        migrate.StatusCode.Should().Be(HttpStatusCode.OK);
        var receipt = await migrate.Content.ReadFromJsonAsync<ProviderCredentialMigrationReceipt>();
        receipt!.Actor.Should().Be("operator-a");
        receipt.Scope.TenantId.Should().Be("tenant-a");
        var bind = await http.PutAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials", new BindProviderRuntimeCredentialRequest("alpaca"));
        bind.StatusCode.Should().Be(HttpStatusCode.OK);
        Config.LoadRequired().ProviderConnections!.RuntimeCredentials.Should().ContainSingle();
        var rollback = await http.PostAsJsonAsync("/api/provider-routing/connections/owned/credentials/rollback", request);
        rollback.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rollback.Content.ReadFromJsonAsync<ProviderCredentialMigrationReceipt>())!.RolledBack.Should().BeTrue();
        // A rollback never silently changes the host default: its now-empty scoped record blocks.
        (await app.Services.GetRequiredService<IProviderCredentialStore>().ReadForProviderAsync("alpaca"))!.Get("KeyId").Should().Be("legacy-key");
    }

    [Fact]
    public async Task OwnedConnection_AccountList_IsSavedAndReturned_AndABadOneSaysWhy()
    {
        await using var app = await CreateAppAsync();
        var http = app.GetTestClient();
        var connection = new CreateProviderConnectionRequest("ib", "ibkr", "IB", "Brokerage", ExternalAccountId: "DU-1");

        var refused = await http.PostAsJsonAsync("/api/provider-routing/connections",
            new CreateOwnedProviderConnectionRequest(connection with { Accounts = [new("DU-2")] }, "paper"));
        var saved = await http.PostAsync("/api/provider-routing/connections", new StringContent(
            """{"connection":{"connectionId":"ib","providerFamilyId":"ibkr","displayName":"IB","connectionType":"Brokerage","externalAccountId":"DU-1","accounts":[{"externalAccountId":"DU-1"},{"externalAccountId":"DU-2","enabled":false}]},"environment":"paper"}""",
            System.Text.Encoding.UTF8, "application/json"));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("ConnectionAccountsInvalid").And.Contain("own external account");
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saved.Content.ReadFromJsonAsync<ProviderConnectionDto>())!.Accounts.Should()
            .Equal(new ProviderConnectionAccountDto("DU-1"), new ProviderConnectionAccountDto("DU-2", Enabled: false));
        Config.LoadRequired().ProviderConnections!.Connections!.Single().Accounts.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task OwnershipCommands_RequireAllAdministrativeGrantsTenantAndActor(bool grants, bool tenant, bool actor)
    {
        await using var app = await CreateAppAsync(grants ? Permissions : UserPermission.ManageCredentials, tenant, actor);
        var response = await app.GetTestClient().PostAsJsonAsync("/api/provider-routing/connections",
            new CreateOwnedProviderConnectionRequest(new("owned", "alpaca", "Paper", ExternalAccountId: "account-a"), "paper"));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Config.LoadRequired().ProviderConnections.Should().BeNull();
    }

    [Fact]
    public async Task ForeignConnection_CannotBePreviewedBoundMigratedOrRolledBack()
    {
        await using var app = await CreateAppAsync();
        await new ProviderConnectionService(Config).UpsertForTenantAsync(new("foreign", "alpaca", "Foreign", ExternalAccountId: "account-b"), "tenant-b", "paper");
        var http = app.GetTestClient();
        (await http.GetAsync("/api/provider-routing/connections/foreign/credentials/migration-preview?providerId=alpaca")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.PutAsJsonAsync("/api/provider-routing/connections/foreign/runtime-credentials", new BindProviderRuntimeCredentialRequest("alpaca"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var action in new[] { "migrate", "rollback" })
        {
            var response = await http.PostAsJsonAsync($"/api/provider-routing/connections/foreign/credentials/{action}",
                new ProviderCredentialMigrationRequest("alpaca", "migration-a", "generation"));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task ScopedLifecycle_RechecksChangedOwnershipAndLegacyMutationCannotBypassIt()
    {
        await using var app = await CreateAppAsync();
        var connections = new ProviderConnectionService(Config);
        await connections.UpsertForTenantAsync(new("owned", "alpaca", "Paper", ExternalAccountId: "account-a"), "tenant-a", "paper");
        var lifecycle = app.Services.GetRequiredService<ProviderConnectionLifecycleService>();
        var selected = lifecycle.ForConnection("owned", "tenant-a", "alpaca");
        Func<Task> legacySave = () => lifecycle.SaveCredentialsAsync("alpaca", new(new Dictionary<string, string?> { ["KeyId"] = "forbidden" }));
        await legacySave.Should().ThrowAsync<UnauthorizedAccessException>();
        await connections.DeleteForTenantAsync("owned", "tenant-a");
        Func<Task> staleSave = () => selected.SaveCredentialsAsync("alpaca", new(new Dictionary<string, string?> { ["KeyId"] = "forbidden" }));
        await staleSave.Should().ThrowAsync<UnauthorizedAccessException>();
        (await app.Services.GetRequiredService<IProviderCredentialStore>().ReadForProviderAsync("alpaca"))!.Get("KeyId").Should().Be("legacy-key");
    }

    [Fact]
    public async Task RuntimeCredentialBinding_StaysPendingRestartUntilAnApplierRecyclesRunningInstances()
    {
        var applier = new RecordingApplier();
        await using var app = await CreateAppAsync(applier: applier);
        var http = app.GetTestClient();
        (await http.PostAsJsonAsync("/api/provider-routing/connections", new CreateOwnedProviderConnectionRequest(
            new("owned", "alpaca", "Paper evidence", ExternalAccountId: "account-a"), "paper"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var unbound = await http.GetFromJsonAsync<ProviderRuntimeCredentialApplicationStatus>(
            "/api/provider-routing/connections/owned/runtime-credentials/status?providerId=alpaca");
        unbound!.IsBound.Should().BeFalse();
        unbound.PendingRestart.Should().BeFalse();
        var applyUnbound = await http.PostAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials/apply", new ApplyProviderRuntimeCredentialRequest("alpaca"));
        applyUnbound.StatusCode.Should().Be(HttpStatusCode.Conflict, "nothing can be applied before a binding exists");

        (await http.PutAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials", new BindProviderRuntimeCredentialRequest("alpaca"))).StatusCode.Should().Be(HttpStatusCode.OK);
        var pending = await http.GetFromJsonAsync<ProviderRuntimeCredentialApplicationStatus>(
            "/api/provider-routing/connections/owned/runtime-credentials/status?providerId=alpaca");
        pending!.IsBound.Should().BeTrue();
        pending.PendingRestart.Should().BeTrue("a binding changed after host start has not reached running instances");
        pending.BoundAt.Should().NotBeNull();
        pending.AppliedAt.Should().BeNull();

        applier.Outcome = ProviderRuntimeCredentialApplyOutcome.PendingRestart;
        var stillPending = await http.PostAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials/apply", new ApplyProviderRuntimeCredentialRequest("alpaca"));
        stillPending.StatusCode.Should().Be(HttpStatusCode.OK);
        (await stillPending.Content.ReadFromJsonAsync<ProviderRuntimeCredentialApplicationStatus>())!.PendingRestart.Should().BeTrue();

        applier.Outcome = ProviderRuntimeCredentialApplyOutcome.Applied;
        var applied = await http.PostAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials/apply", new ApplyProviderRuntimeCredentialRequest("alpaca"));
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await applied.Content.ReadFromJsonAsync<ProviderRuntimeCredentialApplicationStatus>();
        status!.PendingRestart.Should().BeFalse();
        status.AppliedAt.Should().NotBeNull();
        applier.Applied.Should().ContainSingle().Which.Should().Be(("alpaca", "tenant-a", "owned", "operator-a"));
    }

    [Fact]
    public async Task RuntimeCredentialApply_DefaultHostHasNoHotActivation()
    {
        await using var app = await CreateAppAsync();
        var http = app.GetTestClient();
        (await http.PostAsJsonAsync("/api/provider-routing/connections", new CreateOwnedProviderConnectionRequest(
            new("owned", "alpaca", "Paper evidence", ExternalAccountId: "account-a"), "paper"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await http.PutAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials", new BindProviderRuntimeCredentialRequest("alpaca"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await http.PostAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials/apply", new ApplyProviderRuntimeCredentialRequest("alpaca"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<ProviderRuntimeCredentialApplicationStatus>();
        status!.PendingRestart.Should().BeTrue("the default applier never recycles instances in process");
        status.Detail.Should().Contain("restart the host deliberately");
    }

    [Fact]
    public async Task ProductionCredentialMutation_ReportsMaintenanceConflictBeforeChangingTheBoundVaultRecord()
    {
        await using var app = await CreateAppAsync(ownershipPolicy: new(true));
        var http = app.GetTestClient();
        (await http.PostAsJsonAsync("/api/provider-routing/connections", new CreateOwnedProviderConnectionRequest(
            new("owned", "alpaca", "Paper evidence", ExternalAccountId: "account-a"), "paper"))).StatusCode.Should().Be(HttpStatusCode.OK);
        var scope = new ProviderCredentialScope("tenant-a", "owned", "account-a", "paper");
        var vault = (IScopedProviderCredentialStore)app.Services.GetRequiredService<IProviderCredentialStore>();
        await vault.SaveScopedAsync(new("alpaca", new Dictionary<string, string?>
        {
            ["KeyId"] = "bound-key",
            ["SecretKey"] = "bound-secret"
        }, "paper"), scope);
        var generation = (await vault.ReadScopedAsync("alpaca", scope))!.CredentialGeneration;
        (await http.PutAsJsonAsync("/api/provider-routing/connections/owned/runtime-credentials",
            new BindProviderRuntimeCredentialRequest("alpaca"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await http.DeleteAsync("/api/providers/alpaca/credentials?connectionId=owned");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ProviderCredentialMaintenanceRequired")
            .And.Contain("requested change was refused").And.NotContain("bound-secret");
        (await vault.ReadScopedAsync("alpaca", scope))!.CredentialGeneration.Should().Be(generation);
    }

    private sealed class RecordingApplier : IProviderRuntimeCredentialApplier
    {
        public ProviderRuntimeCredentialApplyOutcome Outcome { get; set; } = ProviderRuntimeCredentialApplyOutcome.PendingRestart;
        public List<(string ProviderId, string TenantId, string ConnectionId, string Actor)> Applied { get; } = [];

        public Task<ProviderRuntimeCredentialApplyOutcome> ApplyAsync(ProviderRuntimeCredentialBinding binding, string actor, CancellationToken ct = default)
        {
            if (Outcome == ProviderRuntimeCredentialApplyOutcome.Applied)
                Applied.Add((binding.ProviderId, binding.TenantId, binding.ConnectionId, actor));
            return Task.FromResult(Outcome);
        }
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions = Permissions, bool tenant = true, bool actor = true,
        IProviderRuntimeCredentialApplier? applier = null, ProviderCredentialOwnershipPolicy? ownershipPolicy = null)
    {
        Directory.CreateDirectory(_root);
        await Config.SaveAsync(new AppConfig(DataRoot: _root));
        var store = new FileProviderCredentialStore(_root);
        await store.SaveAsync(new("alpaca", new Dictionary<string, string?> { ["KeyId"] = "legacy-key", ["SecretKey"] = "legacy-secret" }, "paper"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Config);
        builder.Services.AddSingleton(new ConfigStore(Config.ConfigPath));
        builder.Services.AddSingleton<IProviderCredentialStore>(store);
        if (ownershipPolicy is not null)
            builder.Services.AddSingleton(ownershipPolicy);
        builder.Services.AddSingleton<ProviderRuntimeCredentialApplicationTracker>();
        builder.Services.AddSingleton<ProviderRuntimeCredentialMutationGuard>();
        builder.Services.AddSingleton<ProviderConnectionService>();
        if (applier is not null)
            builder.Services.AddSingleton(applier);
        builder.Services.AddSingleton<ProviderRuntimeCredentialService>();
        builder.Services.AddSingleton<ProviderConnectionLifecycleService>();
        builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ => RateLimitPartition.GetNoLimiter("test")));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (actor)
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator-a";
            if (tenant)
            {
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "tenant-a";
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-a";
            }
            await next();
        });
        app.UseRateLimiter();
        app.MapProviderCredentialOwnershipEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        app.MapProviderConnectionEndpoints(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await app.StartAsync();
        return app;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
