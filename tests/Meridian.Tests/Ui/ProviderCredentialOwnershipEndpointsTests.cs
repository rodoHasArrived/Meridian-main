using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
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

    [Fact]
    public async Task AccountLookup_ReturnsTheAccountBehindTheCredentials_AndSavesNothing()
    {
        var broker = new BrokerAccountStub();
        await using var app = await CreateAppAsync(clients: broker);
        var vault = app.Services.GetRequiredService<IProviderCredentialStore>().VaultPath;
        var before = await File.ReadAllBytesAsync(vault);
        // An owned connection of the family must not stop a second one from being set up.
        await new ProviderConnectionService(Config).UpsertForTenantAsync(new("owned", "alpaca", "Paper", ExternalAccountId: "account-a"), "tenant-a", "paper");
        async Task<ProviderAccountLookupResultDto> LookUpAsync(string provider, string environment, object credentials)
        {
            var response = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ProviderRoutingAccountLookup, new { providerId = provider, environment, credentials });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("synthetic-secret");
            return (await response.Content.ReadFromJsonAsync<ProviderAccountLookupResultDto>())!;
        }

        var found = await LookUpAsync("alpaca", "live", new { KeyId = "known-key", SecretKey = "synthetic-secret" });
        var refused = await LookUpAsync("alpaca", "paper", new { KeyId = "unknown-key", SecretKey = "synthetic-secret" });
        var incomplete = await LookUpAsync("alpaca", "paper", new { KeyId = "known-key" });
        var unsupported = await LookUpAsync("polygon", "default", new { ApiKey = "synthetic-secret" });

        (found.Status, found.ExternalAccountId, found.Environment).Should().Be((ProviderCredentialDraftStatusDto.Verified, "PA-9", "live"));
        broker.Hosts.Should().Equal("api.alpaca.markets", "paper-api.alpaca.markets");
        (refused.Status, refused.ExternalAccountId).Should().Be((ProviderCredentialDraftStatusDto.Rejected, null));
        (incomplete.Status, incomplete.ExternalAccountId).Should().Be((ProviderCredentialDraftStatusDto.Rejected, null));
        (unsupported.Status, unsupported.ExternalAccountId).Should().Be((ProviderCredentialDraftStatusDto.Unavailable, null));
        (await File.ReadAllBytesAsync(vault)).Should().Equal(before);
        Config.LoadRequired().ProviderConnections!.Connections.Should().ContainSingle();
    }

    [Fact]
    public async Task ConnectionAccounts_AreSavedByTheirOwner_AndRefusalsSayWhy()
    {
        await using var app = await CreateAppAsync();
        var connections = new ProviderConnectionService(Config);
        await connections.UpsertForTenantAsync(new("ib", "ibkr", "IB", "Brokerage", ExternalAccountId: "DU-1"), "tenant-a", "paper");
        await connections.UpsertForTenantAsync(new("foreign", "ibkr", "IB", "Brokerage", ExternalAccountId: "DU-1"), "tenant-b", "paper");
        Task<HttpResponseMessage> SaveAsync(string id, object request)
            => app.GetTestClient().PutAsJsonAsync(UiApiRoutes.ProviderRoutingConnectionAccounts.Replace("{connectionId}", id), request);
        ProviderConnectionAccountDto[] own = [new("DU-1")], two = [new("DU-1"), new("DU-2")];

        var saved = await SaveAsync("ib", new { accounts = two, expectedAccounts = own });
        var stale = await SaveAsync("ib", new { accounts = own, expectedAccounts = own });
        var withoutOwn = await SaveAsync("ib", new { accounts = new[] { two[1] }, expectedAccounts = two });
        var withoutExpected = await SaveAsync("ib", new { accounts = own });
        var foreign = await SaveAsync("foreign", new { accounts = two, expectedAccounts = own });

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await saved.Content.ReadFromJsonAsync<ProviderConnectionDto>())!.Accounts.Should().Equal(two);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).Should().Contain("changed since it was shown");
        withoutOwn.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await withoutOwn.Content.ReadAsStringAsync()).Should().Contain("own external account");
        withoutExpected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Config.LoadRequired().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "ib").Accounts.Should().Equal(two);
    }

    [Fact]
    public async Task AccountCommands_RequireAllAdministrativeGrants()
    {
        var broker = new BrokerAccountStub();
        await using var app = await CreateAppAsync(UserPermission.ManageCredentials, clients: broker);
        var http = app.GetTestClient();

        (await http.PostAsJsonAsync(UiApiRoutes.ProviderRoutingAccountLookup,
            new { providerId = "alpaca", credentials = new { KeyId = "known-key", SecretKey = "synthetic-secret" } })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.PostAsJsonAsync(UiApiRoutes.ProviderRoutingConnectionAccountDiscovery.Replace("{connectionId}", "ib"), new { }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await http.PutAsJsonAsync(UiApiRoutes.ProviderRoutingConnectionAccounts.Replace("{connectionId}", "ib"),
            new { accounts = Array.Empty<object>(), expectedAccounts = Array.Empty<object>() })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        broker.Hosts.Should().BeEmpty();
    }

    [Fact]
    public async Task AccountDiscovery_AnswersForTheOwnersConnection_AndNotFoundForAnyOther()
    {
        await using var app = await CreateAppAsync();
        var connections = new ProviderConnectionService(Config);
        await connections.UpsertForTenantAsync(new("ib", "ibkr", "IB", "Brokerage", ExternalAccountId: "DU-1"), "tenant-a", "paper");
        await connections.UpsertForTenantAsync(new("foreign", "ibkr", "IB", "Brokerage", ExternalAccountId: "DU-2"), "tenant-b", "paper");
        Task<HttpResponseMessage> FindAsync(string id)
            => app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ProviderRoutingConnectionAccountDiscovery.Replace("{connectionId}", id), new { });

        var own = await (await FindAsync("ib")).Content.ReadFromJsonAsync<ProviderConnectionAccountDiscoveryDto>();

        // This host has no Interactive Brokers session, and says so rather than failing.
        own!.Status.Should().Be(ProviderConnectionAccountDiscoveryStatus.NotReadable);
        own.Accounts.Should().ContainSingle().Which.ExternalAccountId.Should().Be("DU-1");
        (await FindAsync("foreign")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ConnectionBindings_AreAddedForTheOwner_AndRefusalsSayWhy()
    {
        await using var app = await CreateAppAsync();
        var connections = new ProviderConnectionService(Config);
        await connections.UpsertForTenantAsync(new("own", "alpaca", "Own", "Brokerage", ExternalAccountId: "A-1", Scope: new() { AccountId = Guid.NewGuid() }), "tenant-a", "paper");
        await connections.UpsertForTenantAsync(new("foreign", "alpaca", "Foreign", "Brokerage", ExternalAccountId: "A-2"), "tenant-b", "paper");
        Task<HttpResponseMessage> BindAsync(string id, params string[] capabilities)
            => app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ProviderRoutingConnectionBindings.Replace("{connectionId}", id), new { capabilities });

        var added = await BindAsync("own", "ReconciliationFeed");
        var orders = await BindAsync("own", "OrderExecution");
        var none = await BindAsync("own");
        var foreign = await BindAsync("foreign", "ReconciliationFeed");

        added.StatusCode.Should().Be(HttpStatusCode.OK);
        (await added.Content.ReadFromJsonAsync<ProviderConnectionCapabilityReportDto>())!.Routing!.State.Should().Be("Bound");
        orders.StatusCode.Should().Be(HttpStatusCode.Conflict);
        none.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Config.LoadRequired().ProviderConnections!.Bindings.Should().ContainSingle().Which.ConnectionId.Should().Be("own");

        var bindingId = Config.LoadRequired().ProviderConnections!.Bindings![0].BindingId;
        (await app.GetTestClient().DeleteAsync(BindingRoute("foreign", bindingId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var removed = await app.GetTestClient().DeleteAsync(BindingRoute("own", bindingId));
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await removed.Content.ReadFromJsonAsync<ProviderConnectionCapabilityReportDto>())!.Bindings.Should().BeEmpty();
        (await app.GetTestClient().DeleteAsync(BindingRoute("own", bindingId))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        Config.LoadRequired().ProviderConnections!.Bindings.Should().BeEmpty();
    }

    private static string BindingRoute(string connectionId, string bindingId)
        => UiApiRoutes.ProviderRoutingConnectionBinding.Replace("{connectionId}", connectionId).Replace("{bindingId}", bindingId);

    [Fact]
    public async Task ConnectionBindings_RequireAllAdministrativeGrants()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageCredentials);
        (await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ProviderRoutingConnectionBindings.Replace("{connectionId}", "own"),
            new { capabilities = new[] { "ReconciliationFeed" } })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.GetTestClient().DeleteAsync(BindingRoute("own", "any"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private sealed class NoAdapters : IProviderFamilyCatalogService
    {
        public IReadOnlyList<Meridian.ProviderSdk.IProviderFamilyAdapter> GetFamilies() => [];
        public Meridian.ProviderSdk.IProviderFamilyAdapter? GetFamily(string providerFamilyId) => null;
    }

    private sealed class BrokerAccountStub : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Hosts { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(request.Headers.GetValues("APCA-API-KEY-ID").Single() == "known-key"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"uuid-9","account_number":"PA-9"}""") }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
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
        IProviderRuntimeCredentialApplier? applier = null, ProviderCredentialOwnershipPolicy? ownershipPolicy = null,
        IHttpClientFactory? clients = null)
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
        builder.Services.AddSingleton<Meridian.PortfolioRecords.FundAccounts.IFundAccountService, Meridian.PortfolioRecords.FundAccounts.InMemoryFundAccountService>();
        builder.Services.AddSingleton(new BrokeragePortfolioSyncOptions(Path.Combine(_root, "sync"), TimeSpan.FromHours(1), "alpaca"));
        builder.Services.AddSingleton<BrokeragePortfolioSyncService>();
        builder.Services.AddSingleton<IProviderFamilyCatalogService>(new NoAdapters());
        builder.Services.AddSingleton(services => new ProviderConnectionCapabilityService(Config, services.GetRequiredService<IProviderFamilyCatalogService>()));
        if (clients is not null)
            builder.Services.AddSingleton(clients);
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
