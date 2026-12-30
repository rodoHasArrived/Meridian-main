using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Archival;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    [FundAccountDatabaseFact]
    public async Task PlaidFirstLink_HttpExchangeThenHostMappingAndApproval_AdmitsOnlyTheReviewedAccount()
    {
        var root = Directory.CreateTempSubdirectory("plaid-pending-http-").FullName;
        try
        {
            var config = new Meridian.Application.UI.ConfigStore(Path.Combine(root, "appsettings.json"));
            await config.SaveAsync(new AppConfig(DataRoot: root)
            {
                ProviderConnections = new ProviderConnectionsConfig([new ProviderConnectionConfig(
                    "connection", "plaid", "Synthetic", ExternalAccountId: "institution", TenantId: "tenant", CredentialEnvironment: "sandbox")])
            });
            var vault = new FileProviderCredentialStore(root, _ => null);
            await vault.SaveScopedAsync(new("plaid", new Dictionary<string, string?> { ["ClientId"] = "synthetic", ["Secret"] = "synthetic" },
                "sandbox", "operator"), new("tenant", "connection", "institution", "sandbox"));
            var provider = Substitute.For<IPlaidClient, IPlaidBankAccountVerifier>();
            ((IPlaidBankAccountVerifier)provider).VerifyDepositsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access",
                Arg.Any<string>(), Arg.Any<IReadOnlySet<string>>(), Arg.Any<CancellationToken>()).Returns(
                    Task.FromCanceled<PlaidDepositVerification>(new CancellationToken(canceled: true)),
                    Task.FromResult(new PlaidDepositVerification(true, null)));
            provider.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "public", Arg.Any<CancellationToken>())
                .Returns(_ => (Guid.NewGuid().ToString("N"), "synthetic-access", (string?)"request"));
            var store = Store();
            var accounts = new PostgresFundAccountService(store);
            var permissions = UserPermission.ManageCredentials | UserPermission.AdminMaintenance;

            async Task<WebApplication> StartAsync(PlaidConnectionBinding? binding)
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseTestServer();
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddMutationRateLimiter(forceEnable: true);
                builder.Services.AddSingleton(PlaidOptions.Default);
                builder.Services.AddSingleton(sp =>
                {
                    var resolver = new PlaidSyncScopeResolver(config, vault,
                        new HttpFinancialSyncCaller(sp.GetRequiredService<IHttpContextAccessor>()), accounts, PlaidOptions.Default,
                        binding is null ? [] : [binding], new(true),
                        binding is null ? [new("tenant", "company", "connection", "institution", "sandbox")] : []);
                    return new PlaidWorkstationService(provider, new FilePlaidConnectionRepository(root, new AtomicFileWriterAdapter()),
                        vault, PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, accounts, scopes: resolver, syncStore: store);
                });
                builder.Services.AddSingleton<IPlaidIngestionService>(sp => sp.GetRequiredService<PlaidWorkstationService>());
                builder.Services.AddSingleton<IPlaidTransferService>(sp => sp.GetRequiredService<PlaidWorkstationService>());
                var app = builder.Build();
                app.Use(async (context, next) =>
                {
                    context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
                    context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
                    context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
                    context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
                    await next();
                });
                app.UseRateLimiter();
                app.MapPlaidEndpoints(UiEndpoints.CreateEndpointJsonOptions());
                await app.StartAsync();
                return app;
            }

            string itemId;
            await using (var host = await StartAsync(null))
            {
                using var http = host.GetTestClient();
                var request = new PlaidPublicTokenExchangeRequest("public", "institution", "Synthetic",
                    [new("deposit", "Checking", null, "1234", "depository", "checking")], ConnectionId: "connection");
                using var response = await http.PostAsJsonAsync(UiApiRoutes.PlaidPublicTokenExchange, request);
                response.StatusCode.Should().Be(HttpStatusCode.Created);
                var json = await response.Content.ReadAsStringAsync();
                json.Should().NotContain("synthetic-access").And.NotContain("AccessToken:");
                using var body = JsonDocument.Parse(json);
                var item = body.RootElement.GetProperty("item");
                item.GetProperty("financialOwnerKey").ValueKind.Should().Be(JsonValueKind.Null);
                item.GetProperty("pendingExternalAccountId").ValueKind.Should().Be(JsonValueKind.Null);
                item.GetProperty("statusName").GetString().Should().Be("PendingMapping");
                itemId = item.GetProperty("itemId").GetString()!;
                var sync = await http.PostAsJsonAsync(UiApiRoutes.PlaidItemSync.Replace("{itemId}", itemId), new PlaidSyncRequest(itemId));
                sync.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            var account = (await MappedAsync("deposit")).Accounts.Single();
            var binding = new PlaidConnectionBinding("tenant", "company", "connection", "institution", "sandbox",
                itemId, new Dictionary<string, Guid> { ["deposit"] = account.AccountId });
            await using var restarted = await StartAsync(binding);
            using var manager = restarted.GetTestClient();
            var path = UiApiRoutes.PlaidApproveMapping.Replace("{itemId}", itemId);
            permissions = UserPermission.ViewTrades;
            (await manager.PostAsync(path, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            permissions = UserPermission.ManageCredentials | UserPermission.AdminMaintenance;
            (await manager.PostAsync(path, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var pending = await manager.GetAsync(UiApiRoutes.PlaidPendingLinks);
            pending.StatusCode.Should().Be(HttpStatusCode.OK);
            pending.Headers.CacheControl.Should().NotBeNull();
            pending.Headers.CacheControl!.NoStore.Should().BeTrue();
            var review = await pending.Content.ReadFromJsonAsync<PlaidPendingLinks>();
            var version = review!.Items.Single().MappingVersion;
            version.Should().NotBeNullOrWhiteSpace();
            (await manager.PostAsync(path + "?mappingVersion=stale", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            // The provider timed out while the browser was still connected. Keep the mapping pending.
            using var timeout = await manager.PostAsync(path + "?mappingVersion=" + version, null);
            timeout.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var current = await manager.GetFromJsonAsync<PlaidPendingLinks>(UiApiRoutes.PlaidPendingLinks);
            current!.Items.Single().MappingVersion.Should().Be(version);
            (await manager.PostAsync(path + "?mappingVersion=" + version, null)).StatusCode.Should().Be(HttpStatusCode.OK);
            provider.GetBalancesForItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", itemId, Arg.Any<CancellationToken>())
                .Returns(new PlaidBalanceDto[] { new("deposit", 20, 20, "USD", DateTimeOffset.UtcNow, true) { AccountType = "depository" } });
            var result = await manager.PostAsJsonAsync(UiApiRoutes.PlaidItemSync.Replace("{itemId}", itemId),
                new PlaidSyncRequest(itemId, SyncTransactions: false, SyncInvestments: false, SyncIdentity: false));
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            (await store.GetBalanceHistoryAsync(account.AccountId, null, null)).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
