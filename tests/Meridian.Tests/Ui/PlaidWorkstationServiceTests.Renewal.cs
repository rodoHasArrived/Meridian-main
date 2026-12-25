using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidWorkstationServiceTests
{
    private static readonly PlaidSyncRequest BalancesOnly =
        new("item-1", SyncTransactions: false, SyncInvestments: false, SyncIdentity: false);

    private static string RestoreRoute(string itemId) => UiApiRoutes.PlaidItemRestoreAccess.Replace("{itemId}", itemId, StringComparison.Ordinal);

    private static void AssertHoldsNoToken(string body) => body.Should().NotContain("access-token-1").And.NotContain("AccessToken:");

    private static PlaidWebhookEventDto Webhook(string code, string type = "ITEM") =>
        new($"item-1:{type}:{code}", "item-1", type, code, DateTimeOffset.UtcNow);

    [Fact]
    public async Task ExpiredConsent_RenewedInUpdateMode_KeepsTheSameBankAndSyncsAgain()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var accountId = await LinkBankAccountAsync(fixture);
        await fixture.Repository.UpdateConsentExpiryAsync("item-1", DateTimeOffset.UtcNow.AddDays(-1));
        var linked = await fixture.Repository.GetItemAsync("item-1");
        var accounts = await fixture.Repository.ListAccountsAsync("item-1");
        await fixture.Service.Invoking(service => service.SyncItemAsync(BalancesOnly))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*current consent*");
        await using var app = await CreateEndpointAppAsync(fixture, includeActor: true);
        var client = app.GetTestClient();

        var token = await client.PostAsJsonAsync(UiApiRoutes.PlaidLinkToken,
            new PlaidLinkTokenRequest(UserId: "forged", WebhookUrl: "https://attacker.example") { UpdateItemId = "item-1" });
        token.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertHoldsNoToken(await token.Content.ReadAsStringAsync());
        fixture.Client.LastRenewalToken.Should().Be("access-token-1");
        fixture.Client.LastLinkTokenRequest!.Products.Should().BeNull();
        fixture.Client.LastLinkTokenRequest.WebhookUrl.Should().NotBe("https://attacker.example");
        fixture.Client.LastLinkTokenRequest.UserId.Should().Be("plaid-http-operator");

        var renewed = DateTimeOffset.UtcNow.AddDays(180);
        fixture.Client.NextAccess = new(null, renewed);
        var restored = await client.PostAsync(RestoreRoute("item-1"), null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertHoldsNoToken(await restored.Content.ReadAsStringAsync());

        (await fixture.Repository.ListItemsAsync()).Should().ContainSingle().Which.Should().Be(linked! with { ConsentExpiresAt = renewed });
        (await fixture.Repository.ListAccountsAsync("item-1")).Should().Equal(accounts);
        accounts.Should().ContainSingle().Which.MeridianAccountId.Should().Be(accountId);
        (await fixture.Service.SyncItemAsync(BalancesOnly)).BalanceSnapshotsRecorded.Should().Be(1);
    }

    [Theory]
    [InlineData("ITEM_LOGIN_REQUIRED", 90, null)]
    [InlineData(null, -1, null)]
    [InlineData(null, 5, "PENDING_DISCONNECT")]
    [InlineData(null, 5, "PENDING_EXPIRATION")]
    public async Task RestoreAccess_PlaidDoesNotConfirmRenewal_KeepsTheRefusal(string? error, int daysLeft, string? webhook)
    {
        var fixture = await PlaidFixture.CreateAsync();
        await LinkBankAccountAsync(fixture);
        if (webhook is null)
            await fixture.Repository.UpdateConsentExpiryAsync("item-1", DateTimeOffset.UtcNow.AddDays(-1));
        else
            await fixture.Repository.UpdateItemStatusAsync("item-1", PlaidItemStatusDto.RequiresUpdate, "ITEM", webhook, null);
        var before = await fixture.Repository.GetItemAsync("item-1");
        fixture.Client.NextAccess = new(error, DateTimeOffset.UtcNow.AddDays(daysLeft));
        await using var app = await CreateEndpointAppAsync(fixture, includeActor: true);

        (await app.GetTestClient().PostAsync(RestoreRoute("item-1"), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await fixture.Repository.GetItemAsync("item-1")).Should().Be(before);
        await fixture.Service.Invoking(service => service.SyncItemAsync(BalancesOnly)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(PlaidItemStatusDto.RequiresUpdate)]
    [InlineData(PlaidItemStatusDto.Revoked)]
    [InlineData(PlaidItemStatusDto.Error)]
    public async Task RestoreAccess_PlaidReportsAWorkingItem_LinksItAgain(PlaidItemStatusDto status)
    {
        var fixture = await PlaidFixture.CreateAsync();
        await LinkBankAccountAsync(fixture);
        await fixture.Repository.UpdateItemStatusAsync("item-1", status, "ITEM", "ERROR", "raw");

        var item = await fixture.Service.RestoreItemAccessAsync("item-1");

        (item.Status, item.LastError, item.ConsentExpiresAt).Should().Be((PlaidItemStatusDto.Linked, null, null));
    }

    [Fact]
    public async Task RestoreAccess_WithoutAnActor_IsRefusedBeforePlaidIsAsked()
    {
        var fixture = await PlaidFixture.CreateAsync();
        await LinkBankAccountAsync(fixture);
        await using var app = await CreateEndpointAppAsync(fixture, includeActor: false);

        (await app.GetTestClient().PostAsync(RestoreRoute("item-1"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        fixture.Client.LastRenewalToken.Should().BeNull();
    }

    [Fact]
    public async Task GovernedBank_ExpiredConsent_RenewsOnlyForItsOwnCompanyAndKeepsItsBinding()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var company = "company";
        var (service, scopes, binding) = await LinkGovernedBankAsync(fixture, () => company);
        var expired = DateTimeOffset.UtcNow.AddDays(-1);
        await fixture.Repository.UpdateConsentExpiryAsync("item-1", expired);
        var linked = (await fixture.Repository.GetItemAsync("item-1"))!;
        var version = (await scopes.ResolveAsync("item-1", false, default)).Version;
        var renewed = DateTimeOffset.UtcNow.AddDays(180);
        fixture.Client.NextAccess = new(null, renewed);

        company = "different";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateLinkTokenAsync(new() { UpdateItemId = "item-1" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RestoreItemAccessAsync("item-1"));
        fixture.Client.LastRenewalToken.Should().BeNull();
        company = "company";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RestoreItemAccessAsync("another-item"));
        var access = await scopes.ResolveAsync("item-1", false, default);
        Assert.Throws<UnauthorizedAccessException>(() => access.AccessToken(linked));

        await service.CreateLinkTokenAsync(new() { UpdateItemId = "item-1" });
        await service.RestoreItemAccessAsync("item-1");

        var item = (await fixture.Repository.GetItemAsync("item-1"))!;
        item.Should().Be(linked with { ConsentExpiresAt = renewed });
        item.FinancialOwnerKey.Should().Be(binding.Scope.Key);
        access = await scopes.ResolveAsync("item-1", false, default);
        access.Version.Should().Be(version);
        access.AccessToken(item).Should().Be("access-token-1");
    }

    [Theory]
    [InlineData("PENDING_EXPIRATION", null)]
    [InlineData("PENDING_DISCONNECT", null)]
    [InlineData("PENDING_DISCONNECT", 90)]
    public async Task RestoreAccess_AfterAnEndingNotice_NeedsASignInForThatBank(string notice, int? daysLeft)
    {
        var fixture = await PlaidFixture.CreateAsync();
        await LinkBankAccountAsync(fixture);
        await fixture.Repository.TryAppendWebhookAsync(Webhook(notice));
        fixture.Client.NextAccess = new(null, daysLeft is { } days ? DateTimeOffset.UtcNow.AddDays(days) : null);
        await using var app = await CreateEndpointAppAsync(fixture, includeActor: true);
        var client = app.GetTestClient();

        (await client.PostAsync(RestoreRoute("item-1"), null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        fixture.Client.SignedInItemId = "item-2";
        (await client.PostAsJsonAsync(RestoreRoute("item-1"), new PlaidRestoreAccessRequest("public-2"))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await fixture.Repository.GetItemAsync("item-1"))!.Status.Should().Be(PlaidItemStatusDto.RequiresUpdate);

        fixture.Client.SignedInItemId = "item-1";
        var restored = await client.PostAsJsonAsync(RestoreRoute("item-1"), new PlaidRestoreAccessRequest("public-1"));
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await restored.Content.ReadAsStringAsync();
        AssertHoldsNoToken(body);
        body.Should().NotContain("public-1");
        (await fixture.Repository.GetItemAsync("item-1"))!.Status.Should().Be(PlaidItemStatusDto.Linked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoreAccess_AfterAnAccountWasWithdrawn_NeedsEveryMappedAccount(bool governed)
    {
        var fixture = await PlaidFixture.CreateAsync();
        var service = fixture.Service;
        if (governed)
            (service, _, _) = await LinkGovernedBankAsync(fixture, () => "company");
        else
            await LinkBankAccountAsync(fixture);
        // The withdrawal is the stronger notice, so it must replace the earlier one and stay.
        await service.RecordWebhookAsync(Webhook("PENDING_EXPIRATION"));
        await service.RecordWebhookAsync(Webhook("USER_ACCOUNT_REVOKED"));
        await service.RecordWebhookAsync(Webhook("ERROR"));
        await service.CreateLinkTokenAsync(new() { UpdateItemId = "item-1" });
        fixture.Client.LastSelectedAccounts.Should().BeTrue();
        fixture.Client.SharedAccounts = ["plaid-account-2"];

        await service.Invoking(s => s.RestoreItemAccessAsync("item-1", "public-1")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*mapped account*");
        (await fixture.Repository.GetItemAsync("item-1"))!.Status.Should().Be(PlaidItemStatusDto.Revoked);

        fixture.Client.SharedAccounts = ["plaid-account-1", "plaid-account-2"];
        (await service.RestoreItemAccessAsync("item-1")).Status.Should().Be(PlaidItemStatusDto.Linked);
    }

    [Theory]
    [InlineData("TRANSACTIONS", "SYNC_UPDATES_AVAILABLE")]
    [InlineData("ITEM", "LOGIN_REPAIRED")]
    public async Task Webhook_NeverRestoresLostAccess(string type, string code)
    {
        var fixture = await PlaidFixture.CreateAsync();
        await LinkBankAccountAsync(fixture);
        await fixture.Service.RecordWebhookAsync(Webhook(code, type));
        (await fixture.Repository.GetItemAsync("item-1"))!.Status.Should().Be(PlaidItemStatusDto.Linked);
        await fixture.Service.RecordWebhookAsync(Webhook("PENDING_DISCONNECT"));
        var before = await fixture.Repository.GetItemAsync("item-1");
        before!.Status.Should().Be(PlaidItemStatusDto.RequiresUpdate);

        await fixture.Service.RecordWebhookAsync(Webhook(code, type) with { EventId = "later" });

        (await fixture.Repository.GetItemAsync("item-1")).Should().Be(before);
    }

    [Theory]
    [InlineData("ITEM_LOGIN_REQUIRED", true)]
    [InlineData("INTERNAL_SERVER_ERROR", false)]
    public async Task Sync_LoginRequiredWithoutAWebhook_IsListedAsNeedingRenewal(string error, bool lost)
    {
        var fixture = await PlaidFixture.CreateAsync();
        await LinkBankAccountAsync(fixture);
        using var http = new HttpClient(new RenewalHandler(
            _ => Task.FromResult($$"""{"error_code":"{{error}}","error_message":"private-test-value"}"""), HttpStatusCode.BadRequest));
        var service = new PlaidWorkstationService(new PlaidHttpClient(http), fixture.Repository, fixture.CredentialStore, PlaidOptions.Default,
            NullLogger<PlaidWorkstationService>.Instance, fixture.FundAccounts);
        await using var app = await CreateEndpointAppAsync(fixture, true, service);
        var client = app.GetTestClient();

        var refused = await client.PostAsJsonAsync(UiApiRoutes.PlaidItemSync.Replace("{itemId}", "item-1", StringComparison.Ordinal), BalancesOnly);
        refused.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await refused.Content.ReadAsStringAsync()).Should().NotContain("private-test-value").And.NotContain("access-token-1");

        // This is the status the browser turns into "Sign in to bank again".
        (await service.ListItemsAsync()).Single().Status.Should().Be(lost ? PlaidItemStatusDto.RequiresUpdate : PlaidItemStatusDto.Linked);
        if (lost)
            (await fixture.Service.RestoreItemAccessAsync("item-1")).Status.Should().Be(PlaidItemStatusDto.Linked);
    }

    [Fact]
    public async Task GovernedSync_LoginRequiredWithoutAWebhook_IsListedAsNeedingRenewal()
    {
        var fixture = await PlaidFixture.CreateAsync();
        var store = Substitute.For<IFinancialSyncStore>();
        var run = new FinancialSyncRun(Guid.NewGuid(), "item-1", "connection", "sandbox", "transactions", FinancialSyncStatus.Fetching,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 0, false, null, null, new(0, 0), FinancialVerification.Unavailable, 1);
        store.BeginAsync(default!, default, default).ReturnsForAnyArgs(call => new FinancialSyncClaim(run,
            new(call.Arg<FinancialSyncRequest>(), run.RunId, Guid.NewGuid(), 1, 1, new(1, "cursor"))));
        store.FindAsync(default!, default, default).ReturnsForAnyArgs((FinancialSyncRun?)null);
        store.FailAsync(default!, default, default!, default).ReturnsForAnyArgs(call =>
            run with { Status = call.Arg<FinancialSyncStatus>(), FailureCode = call.Arg<string>() });
        store.HasBaselineAsync(default!, default).ReturnsForAnyArgs(true);
        store.ListAsync(default!, default, default, default).ReturnsForAnyArgs([]);
        var (service, scopes, _) = await LinkGovernedBankAsync(fixture, () => "company", store);
        fixture.Client.TransactionPage = _ => throw new PlaidProviderException(PlaidFailureKind.ConsentRequired) { ItemAccessLost = true };

        var result = await service.SyncItemAsync(new("item-1", SyncInvestments: false, SyncIdentity: false));

        result.TransactionSync!.FailureCode.Should().Be("consent-required");
        var item = (await fixture.Repository.GetItemAsync("item-1"))!;
        item.Status.Should().Be(PlaidItemStatusDto.RequiresUpdate);
        (await scopes.ResolveAsync("item-1", false, default)).Invoking(access => access.AccessToken(item)).Should().Throw<UnauthorizedAccessException>();
        (await service.RestoreItemAccessAsync("item-1")).Status.Should().Be(PlaidItemStatusDto.Linked);
    }

    private static async Task<(PlaidWorkstationService Service, PlaidSyncScopeResolver Scopes, PlaidConnectionBinding Binding)> LinkGovernedBankAsync(
        PlaidFixture fixture, Func<string> company, IFinancialSyncStore? store = null)
    {
        var accountId = Guid.NewGuid();
        var config = new CoreConfigStore(Path.Combine(fixture.Root, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: fixture.Root)
        {
            ProviderConnections = new ProviderConnectionsConfig([new ProviderConnectionConfig(
                "connection", "plaid", "Synthetic", ExternalAccountId: "institution", TenantId: "tenant", CredentialEnvironment: "sandbox")])
        });
        await fixture.CredentialStore.SaveScopedAsync(new("plaid", new Dictionary<string, string?> { ["ClientId"] = "synthetic", ["Secret"] = "synthetic" },
            "sandbox", "operator"), new ProviderCredentialScope("tenant", "connection", "institution", "sandbox"));
        var caller = Substitute.For<IFinancialSyncCaller>();
        caller.RequireIdentity().Returns(_ => ("tenant", company(), "operator"));
        caller.CanAccessAsync(accountId, Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(true);
        var funds = Substitute.For<IFundAccountService>();
        funds.GetAccountAsync(accountId, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(
            accountId, AccountTypeDto.Bank, Guid.NewGuid(), null, null, null, "BANK", "Operating", "USD", null, true,
            DateTimeOffset.UnixEpoch, null, null, null, null, null));
        var binding = new PlaidConnectionBinding("tenant", "company", "connection", "institution", "sandbox", "item-1",
            new Dictionary<string, Guid> { ["plaid-account-1"] = accountId });
        var scopes = new PlaidSyncScopeResolver(config, fixture.CredentialStore, caller, funds, PlaidOptions.Default, [binding]);
        var service = new PlaidWorkstationService(fixture.Client, fixture.Repository, fixture.CredentialStore, PlaidOptions.Default,
            NullLogger<PlaidWorkstationService>.Instance, funds, scopes: scopes, syncStore: store);
        await service.ExchangePublicTokenAsync(new("public", "ins", "Bank",
            [new PlaidAccountLinkRequest("plaid-account-1", "Checking", null, null, "depository", "checking")], "operator"));
        return (service, scopes, binding);
    }

    [Fact]
    public async Task HttpClient_Renewal_SendsTheTokenWithoutProductsAndReadsTheItemsAccess()
    {
        var requests = new List<(string Path, JsonElement Body)>();
        var item = """{"item_id":"item-1","error":null,"consent_expiration_time":"2027-03-01T00:00:00Z"}""";
        using var http = new HttpClient(new RenewalHandler(async request =>
        {
            requests.Add((request.RequestUri!.AbsolutePath, await request.Content!.ReadFromJsonAsync<JsonElement>()));
            return request.RequestUri.AbsolutePath == "/item/get" ? $$"""{"item":{{item}}}"""
                : """{"link_token":"link-1","expiration":"2027-01-01T00:00:00Z","request_id":"r"}""";
        }));
        var plaid = new PlaidHttpClient(http);
        var credentials = new PlaidClientCredentials("client", "secret", PlaidEnvironmentDto.Sandbox);

        await plaid.CreateUpdateLinkTokenAsync(credentials, "access-token-1", new("operator", InstitutionId: "ins_1", Products: [PlaidProductDto.Auth]), selectAccounts: false);
        var state = await plaid.GetItemAccessAsync(credentials, "access-token-1", "item-1");

        requests[0].Path.Should().Be("/link/token/create");
        requests[0].Body.GetProperty("access_token").GetString().Should().Be("access-token-1");
        requests[0].Body.TryGetProperty("products", out _).Should().BeFalse();
        requests[0].Body.TryGetProperty("institution_id", out _).Should().BeFalse();
        requests[0].Body.TryGetProperty("update", out _).Should().BeFalse();
        state.Should().Be(new PlaidItemAccessState(null, new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero)));

        item = """{"item_id":"item-1","error":{"error_code":"ITEM_LOGIN_REQUIRED"},"consent_expiration_time":null}""";
        (await plaid.GetItemAccessAsync(credentials, "access-token-1", "item-1")).ErrorCode.Should().Be("ITEM_LOGIN_REQUIRED");
        await Assert.ThrowsAsync<InvalidDataException>(() => plaid.GetItemAccessAsync(credentials, "access-token-1", "item-2"));

        await plaid.CreateUpdateLinkTokenAsync(credentials, "access-token-1", new("operator"), selectAccounts: true);
        requests[^1].Body.GetProperty("update").GetProperty("account_selection_enabled").GetBoolean().Should().BeTrue();
    }

    private sealed class RenewalHandler(Func<HttpRequestMessage, Task<string>> respond, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(status) { Content = new StringContent(await respond(request), System.Text.Encoding.UTF8, "application/json") };
    }
}
