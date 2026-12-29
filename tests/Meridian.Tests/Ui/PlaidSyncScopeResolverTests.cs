using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Application.Integrations;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using NSubstitute;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

public sealed class PlaidSyncScopeResolverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("financial-scope-").FullName;
    private readonly Guid _accountId = Guid.NewGuid();

    [Fact]
    public async Task ScopedSelection_RejectsUnknownCallerAmbiguityAndChangedGeneration()
    {
        var config = new CoreConfigStore(Path.Combine(_root, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: _root)
        {
            ProviderConnections = new ProviderConnectionsConfig([new ProviderConnectionConfig(
                "connection", "plaid", "Synthetic", ExternalAccountId: "institution", TenantId: "tenant", CredentialEnvironment: "sandbox")])
        });
        var binding = new PlaidConnectionBinding("tenant", "company", "connection", "institution", "sandbox",
            "item", new Dictionary<string, Guid> { ["bank"] = _accountId });
        var service = Substitute.For<IFundAccountService>();
        service.GetAccountAsync(_accountId, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(
            _accountId, AccountTypeDto.Bank, Guid.NewGuid(), null, null, null, "BANK", "Operating", "USD", null, true,
            DateTimeOffset.UnixEpoch, null, null, null, null, null));
        var vault = Substitute.For<IScopedProviderCredentialStore>();
        var generation = "initial";
        vault.ReadScopedAsync("plaid", Arg.Any<ProviderCredentialScope>(), Arg.Any<CancellationToken>()).Returns(_ =>
            new ProviderCredentialReadResult("plaid", default, new Dictionary<string, string>
            { ["ClientId"] = "synthetic", ["Secret"] = "synthetic" }, "sandbox", "institution",
                null, null, null, null, null, new Dictionary<string, string> { ["credentialGeneration"] = generation }));
        PlaidSyncScopeResolver Resolver(params PlaidConnectionBinding[] bindings) =>
            new(config, vault, new HttpFinancialSyncCaller(new HttpContextAccessor()), service, PlaidOptions.Default, bindings);
        var resolver = Resolver(binding);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync("item", false, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resolver(binding, binding).ResolveAsync("item", true, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resolver(binding with { TenantId = "different" }).ResolveAsync("item", true, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Resolver(binding with { Environment = "production" }).ResolveAsync("item", true, default));
        vault.ReceivedCalls().Should().BeEmpty();
        var access = await resolver.ResolveAsync("item", true, default);
        access.Actor.Should().Be("financial-sync-worker");
        generation = "rotated";
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.RecheckAsync(access, true, default));
        await vault.DidNotReceive().ReadForProviderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ExplicitOwnershipHost_RejectsUnboundLegacyItemsEvenBeforeTheFirstBinding()
    {
        var resolver = new PlaidSyncScopeResolver(new CoreConfigStore(Path.Combine(_root, "appsettings.json")),
            Substitute.For<IScopedProviderCredentialStore>(), new HttpFinancialSyncCaller(new HttpContextAccessor()), null, PlaidOptions.Default, [], new(true));
        resolver.Governed.Should().BeTrue();
        Assert.Throws<UnauthorizedAccessException>(() => resolver.RequireBinding("legacy"));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
