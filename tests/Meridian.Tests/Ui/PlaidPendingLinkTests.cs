using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.FundStructure;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Archival;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidPendingLinkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pending-link-").FullName;
    private readonly PlaidLinkTarget _target = new("tenant", "company", "connection", "institution", "sandbox");
    public interface ITestClient : IPlaidClient, IPlaidItemRemovalClient, IPlaidHoldingReader, IPlaidBankAccountVerifier { }
    private readonly ITestClient _client = Substitute.For<ITestClient>();
    private readonly ProviderCredentialScope _scope = new("tenant", "connection", "institution", "sandbox");
    private readonly FileProviderCredentialStore _vault;
    private readonly IFinancialSyncCaller _caller = Substitute.For<IFinancialSyncCaller>();
    private readonly IFundAccountService _accounts = Substitute.For<IFundAccountService>();
    private readonly IFinancialSyncStore _sync = Substitute.For<IFinancialSyncStore>();
    private readonly CoreConfigStore _config;
    private readonly PlaidPublicTokenExchangeRequest _request = new("public", "institution", "Bank",
        [new("deposit", "Checking", null, "1234", "depository", "checking")], "untrusted");

    public PlaidPendingLinkTests()
    {
        _config = new CoreConfigStore(Path.Combine(_root, "appsettings.json"));
        _caller.CanManageLinks.Returns(true);
        _client.VerifyDepositsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", Arg.Any<string>(),
            Arg.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { "deposit" })), Arg.Any<CancellationToken>())
            .Returns(new PlaidDepositVerification(true, DateTimeOffset.UtcNow.AddDays(20)));
        _caller.RequireIdentity().Returns(("tenant", "company", "operator"));
        _vault = new FileProviderCredentialStore(_root, _ => null);
        _client.CreateLinkTokenAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<PlaidLinkTokenRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PlaidLinkTokenResponse("link", null, null, [], null, null, PlaidEnvironmentDto.Sandbox));
        _client.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "public", Arg.Any<CancellationToken>())
            .Returns(_ => (Guid.NewGuid().ToString("N"), "synthetic-access", (string?)"exchange"));
    }

    private async Task ConfigureAsync()
    {
        await _config.SaveAsync(new AppConfig(DataRoot: _root)
        {
            ProviderConnections = new ProviderConnectionsConfig([new ProviderConnectionConfig(
                "connection", "plaid", "Synthetic", ExternalAccountId: "institution", TenantId: "tenant", CredentialEnvironment: "sandbox")])
        });
        await _vault.SaveScopedAsync(new("plaid", new Dictionary<string, string?>
        {
            ["ClientId"] = "synthetic",
            ["Secret"] = "synthetic"
        }, "sandbox", "operator"), _scope);
    }

    private static IConfiguration Settings() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Plaid:FinancialSync:LinkTargets:0:TenantId"] = "tenant",
        ["Plaid:FinancialSync:LinkTargets:0:CompanyId"] = "company",
        ["Plaid:FinancialSync:LinkTargets:0:ConnectionId"] = "connection",
        ["Plaid:FinancialSync:LinkTargets:0:ExternalAccountId"] = "institution",
        ["Plaid:FinancialSync:LinkTargets:0:Environment"] = "sandbox"
    }).Build();

    private PlaidWorkstationService Open(PlaidConnectionBinding[]? bindings = null, PlaidLinkTarget[]? targets = null,
        PlaidConfirmedRemoval[]? confirmations = null)
    {
        var settings = Settings();
        var resolver = new PlaidSyncScopeResolver(_config, _vault, _caller, _accounts, PlaidOptions.Default,
            bindings ?? PlaidConnectionBinding.Read(settings), new(true), targets ?? PlaidLinkTarget.Read(settings), confirmations, _tenancy);
        return new(_client, new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter()), _vault,
            PlaidOptions.Default, NullLogger<PlaidWorkstationService>.Instance, _accounts, scopes: resolver, syncStore: _sync);
    }

    [Fact]
    public async Task FirstLink_ItemIdIssuedOnlyAtExchange_RemainsPendingAcrossRestartAndCannotSync()
    {
        await ConfigureAsync();
        var service = Open();
        (await service.CreateLinkTokenAsync(new())).LinkToken.Should().Be("link");
        var result = await service.ExchangePublicTokenAsync(_request);
        result.Item.Status.Should().Be(PlaidItemStatusDto.PendingMapping);
        result.Accounts.Single().MeridianAccountId.Should().BeNull();

        var retained = await new FileProviderCredentialStore(_root, _ => null).ReadScopedAsync("plaid", _scope);
        retained!.Get(FilePlaidConnectionRepository.BuildAccessTokenKey(result.Item.ItemId)).Should().Be("synthetic-access");
        retained.Get("ClientId").Should().Be("synthetic");
        (await _vault.ReadForProviderAsync("plaid")).Should().BeNull();
        File.ReadAllText(Path.Combine(_root, "plaid", "connections.json")).Should().NotContain("synthetic-access");

        var reopened = Open();
        (await reopened.ListItemsAsync()).Single().ItemId.Should().Be(result.Item.ItemId);
        (await reopened.ListAccountsAsync()).Single().PlaidAccountId.Should().Be("deposit");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reopened.SyncItemAsync(new(result.Item.ItemId)));
        _sync.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("other", "company", true)]
    [InlineData("tenant", "other", true)]
    [InlineData("tenant", "company", false)]
    public async Task WrongScopeOrPermission_CannotDiscoverLinkOrExchange(string tenant, string company, bool manage)
    {
        await ConfigureAsync();
        var service = Open();
        var result = await service.ExchangePublicTokenAsync(_request);
        _caller.RequireIdentity().Returns((tenant, company, "other-actor"));
        _caller.CanManageLinks.Returns(manage);
        _client.ClearReceivedCalls();
        (await service.ListItemsAsync()).Should().BeEmpty();
        (await service.ListAccountsAsync(result.Item.ItemId)).Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateLinkTokenAsync(new()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangePublicTokenAsync(_request));
        _client.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task LinkTargets_RequireAnUnambiguousScopedConnection_AndIgnoreCallbackOverrides()
    {
        await ConfigureAsync();
        var settings = Settings();
        PlaidConnectionBinding.Read(settings).Should().BeEmpty();
        PlaidLinkTarget.Read(settings).Should().ContainSingle().Which.Should().Be(_target);
        var service = Open(targets: [_target, _target with { ConnectionId = "other" }]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateLinkTokenAsync(new()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangePublicTokenAsync(_request));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateLinkTokenAsync(new(ConnectionId: "other")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open(targets: []).CreateLinkTokenAsync(new()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Open(targets: [_target with { ExternalAccountId = "replaced" }]).CreateLinkTokenAsync(new()));
        _client.ReceivedCalls().Should().BeEmpty();
        await service.CreateLinkTokenAsync(new(ConnectionId: "connection", WebhookUrl: "https://untrusted.invalid"));
        await _client.Received().CreateLinkTokenAsync(Arg.Is<PlaidClientCredentials>(c => c.ClientId == "synthetic"),
            Arg.Is<PlaidLinkTokenRequest>(r => r.WebhookUrl == null), Arg.Any<CancellationToken>());
        (await service.ExchangePublicTokenAsync(_request with { ConnectionId = "connection" }))
            .Item.Status.Should().Be(PlaidItemStatusDto.PendingMapping);
    }

    [Fact]
    public async Task ForgedOrDuplicateAccountHints_AreRejectedBeforeConsumingThePublicToken()
    {
        await ConfigureAsync();
        var service = Open();
        var account = _request.Accounts.Single();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangePublicTokenAsync(
            _request with { Accounts = [account with { MeridianAccountId = Guid.NewGuid() }] }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangePublicTokenAsync(
            _request with { Accounts = [account with { EntityId = Guid.NewGuid() }] }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExchangePublicTokenAsync(
            _request with { Accounts = [account, account] }));
        _client.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task DuplicateItem_DoesNotOverwriteTheRetainedTokenOrAccounts()
    {
        await ConfigureAsync();
        var service = Open();
        var item = (await service.ExchangePublicTokenAsync(_request)).Item;
        _client.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "other", Arg.Any<CancellationToken>())
            .Returns((item.ItemId, "replacement", (string?)null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangePublicTokenAsync(
            _request with { PublicToken = "other", Accounts = [_request.Accounts.Single() with { PlaidAccountId = "other" }] }));
        (await _vault.ReadScopedAsync("plaid", _scope))!.Get(item.AccessTokenKey).Should().Be("synthetic-access");
        (await service.ListAccountsAsync()).Single().PlaidAccountId.Should().Be("deposit");
    }

    [Fact]
    public async Task UnknownExchangeOutcome_LeavesANonSecretRecoveryMarker()
    {
        await ConfigureAsync();
        _client.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "one-use-secret", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<(string, string, string?)>(new TimeoutException()));
        await Assert.ThrowsAsync<TimeoutException>(() => Open().ExchangePublicTokenAsync(_request with { PublicToken = "one-use-secret" }));
        var json = await File.ReadAllTextAsync(Path.Combine(_root, "plaid", "connections.json"));
        json.Should().NotContain("one-use-secret");
        (await Open().ListPendingAsync(default)).Attempts.Should().ContainSingle().Which.ConnectionId.Should().Be("connection");
        _caller.RequireIdentity().Returns(("tenant", "other", "operator"));
        (await Open().ListPendingAsync(default)).Attempts.Should().BeEmpty();
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("unresolvedLinkAttempts").EnumerateObject().Single()
            .Value.GetProperty("connectionId").GetString().Should().Be("connection");
        (await Open().ListItemsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task RotationDuringExchange_LeavesVisibleIncompleteItemWithoutSavingTheAccessToken()
    {
        await ConfigureAsync();
        _client.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "public", Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await _vault.SaveScopedAsync(new("plaid", new Dictionary<string, string?> { ["Secret"] = "changed" },
                    "sandbox", "operator"), _scope);
                return ("orphan", "unretained", (string?)null);
            });
        await Assert.ThrowsAsync<ProviderCredentialConflictException>(() => Open().ExchangePublicTokenAsync(_request));
        var item = (await Open().ListItemsAsync()).Single();
        item.Status.Should().Be(PlaidItemStatusDto.ExchangeIncomplete);
        (await _vault.ReadScopedAsync("plaid", _scope))!.Get(item.AccessTokenKey).Should().BeNull();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open().SyncItemAsync(new(item.ItemId)));
    }

    private PlaidConnectionBinding Map(string itemId, Guid accountId)
    {
        _caller.CanAccessAsync(accountId, Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(true);
        _accounts.GetAccountAsync(accountId, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(
            accountId, AccountTypeDto.Bank, Guid.NewGuid(), null, null, null, "BANK", "Operating", "USD", null, true,
            DateTimeOffset.UnixEpoch, null, null, null, null, null));
        return new("tenant", "company", "connection", "institution", "sandbox", itemId,
            new Dictionary<string, Guid> { ["deposit"] = accountId });
    }

    [Fact]
    public async Task OnlyAnExactAuthorizedHostMappingCanUnlockSync()
    {
        await ConfigureAsync();
        var itemId = (await Open().ExchangePublicTokenAsync(_request)).Item.ItemId;
        var id = Guid.NewGuid();
        var binding = Map(itemId, id);
        var service = Open([binding], []);
        _client.ClearReceivedCalls();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangePublicTokenAsync(_request));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateLinkTokenAsync(new(UpdateItemId: itemId)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RestoreItemAccessAsync(itemId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SyncItemAsync(new(itemId)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SyncGovernedAsync(new(itemId), true, null, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.RecordWebhookAsync(new("event", itemId, "TRANSACTIONS", "SYNC_UPDATES_AVAILABLE", DateTimeOffset.UtcNow)));
        _sync.ReceivedCalls().Should().BeEmpty();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Open([binding, binding with { ItemId = "other" }], []).ApproveMappingAsync(itemId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Open([binding with { Accounts = new Dictionary<string, Guid> { ["different"] = id } }], []).ApproveMappingAsync(itemId));
        _caller.CanAccessAsync(id, Arg.Any<CancellationToken>(), true).Returns(false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveMappingAsync(itemId));
        _caller.CanAccessAsync(id, Arg.Any<CancellationToken>(), false).Returns(false);
        (await service.ListItemsAsync()).Should().BeEmpty();
        _caller.CanAccessAsync(id, Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(true);
        _client.ReceivedCalls().Should().BeEmpty();
        var approvedItem = await service.ApproveMappingAsync(itemId);
        approvedItem.Status.Should().Be(PlaidItemStatusDto.Linked);
        approvedItem.ConsentExpiresAt.Should().NotBeNull();
        await _client.Received(1).VerifyDepositsAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", itemId,
            Arg.Any<IReadOnlySet<string>>(), Arg.Any<CancellationToken>());
        var reopened = Open([binding], []);
        (await reopened.ListAccountsAsync()).Single().MeridianAccountId.Should().Be(id);
        (await reopened.ListItemsAsync()).Single().ConsentExpiresAt.Should().Be(approvedItem.ConsentExpiresAt);
        await reopened.SyncItemAsync(new(itemId, SyncTransactions: false, SyncInvestments: false, SyncIdentity: false));
        await _client.Received(1).GetBalancesForItemAsync(Arg.Any<PlaidClientCredentials>(), "synthetic-access", itemId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LossOfConsentBeforeApproval_PreventsActivation(bool configured)
    {
        await ConfigureAsync();
        var itemId = (await Open().ExchangePublicTokenAsync(_request)).Item.ItemId;
        var binding = Map(itemId, Guid.NewGuid());
        var service = configured ? Open([binding], []) : Open();
        await service.RecordWebhookAsync(new("event", itemId, "ITEM", "USER_PERMISSION_REVOKED", DateTimeOffset.UtcNow));
        (await service.ListItemsAsync()).Single().Status.Should().Be(PlaidItemStatusDto.Revoked);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open([binding], []).ApproveMappingAsync(itemId));
    }

    [Fact]
    public async Task DisconnectedBrowser_DoesNotCancelRetentionAfterDispatch()
    {
        await ConfigureAsync();
        using var request = new CancellationTokenSource();
        _client.ExchangePublicTokenAsync(Arg.Any<PlaidClientCredentials>(), "public", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                request.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return ("item", "synthetic-access", (string?)null);
            });
        var result = await Open().ExchangePublicTokenAsync(_request, request.Token);
        (await Open().ListItemsAsync()).Single().Status.Should().Be(PlaidItemStatusDto.PendingMapping);
        var other = _target with { ExternalAccountId = "replacement" };
        (await Open(targets: [other]).ListAccountsAsync(result.Item.ItemId)).Should().BeEmpty();
    }

    [Fact]
    public async Task LegacyAccountAlreadyInUse_CannotBeClaimedByPendingItem()
    {
        await ConfigureAsync();
        var item = (await Open().ExchangePublicTokenAsync(_request)).Item;
        var id = Guid.NewGuid();
        var repo = new FilePlaidConnectionRepository(_root, new AtomicFileWriterAdapter());
        var account = (await repo.ListAccountsAsync(item.ItemId)).Single();
        await repo.UpsertItemAsync(item with
        {
            ItemId = "old",
            FinancialOwnerKey = null,
            PendingExternalAccountId = null,
            Status = PlaidItemStatusDto.Linked
        }, [account with { ItemId = "old", MeridianAccountId = id }]);
        var service = Open([Map(item.ItemId, id)], []);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveMappingAsync(item.ItemId));
        (await repo.GetItemAsync(item.ItemId))!.Status.Should().Be(PlaidItemStatusDto.PendingMapping);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
