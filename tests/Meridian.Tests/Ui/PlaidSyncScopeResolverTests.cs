using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Tenancy;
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

    [Theory]
    [InlineData("match")]
    [InlineData("production-match")]
    [InlineData("unowned-fund")]
    [InlineData("removed-fund")]
    [InlineData("remapped")]
    [InlineData("changed-environment")]
    [InlineData("previous-item")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("non-deposit")]
    [InlineData("owner")]
    [InlineData("entity")]
    [InlineData("external")]
    [InlineData("duplicate")]
    [InlineData("environment")]
    [InlineData("different-scope")]
    public async Task ProfileBankLink_RequiresExactMappingWithoutOpeningTheVault(string scenario)
    {
        var environment = scenario == "production-match" ? PlaidEnvironmentDto.Production : PlaidEnvironmentDto.Sandbox;
        var environmentName = environment.ToString().ToLowerInvariant();
        var config = new CoreConfigStore(Path.Combine(_root, "profile.json"));
        await config.SaveAsync(new AppConfig(DataRoot: _root)
        {
            ProviderConnections = new ProviderConnectionsConfig([new ProviderConnectionConfig(
                "connection", "plaid", "Synthetic", ExternalAccountId: "institution", TenantId: "tenant", CredentialEnvironment: environmentName)])
        });
        var binding = new PlaidConnectionBinding("tenant", "company", "connection", "institution", environmentName,
            "item", new Dictionary<string, Guid> { ["bank"] = _accountId });
        var fund = Guid.NewGuid();
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        if (scenario != "unowned-fund")
            tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant", "company"));
        var account = new AccountSummaryDto(_accountId, AccountTypeDto.Bank, Guid.NewGuid(), fund, null, null,
            "BANK", "Operating", "USD", null, true, DateTimeOffset.UnixEpoch, null, null, null, null, null);
        var accounts = Substitute.For<IFundAccountService>();
        accounts.GetAccountAsync(_accountId, Arg.Any<CancellationToken>())
            .Returns(scenario == "removed-fund" ? account with { FundId = null } : account);
        var caller = Substitute.For<IFinancialSyncCaller>();
        caller.RequireIdentity().Returns(("tenant", scenario == "different-scope" ? "other" : "company", "operator"));
        caller.CanAccessAsync(_accountId, Arg.Any<CancellationToken>()).Returns(true);
        var vault = Substitute.For<IScopedProviderCredentialStore>();
        var repository = Substitute.For<IPlaidConnectionRepository>();
        var now = new DateTimeOffset(2026, 4, 25, 12, 0, 0, TimeSpan.Zero);
        var item = new PlaidItemDto("item", "institution", "Synthetic",
            scenario == "environment" ? PlaidEnvironmentDto.Production : environment,
            scenario == "revoked" ? PlaidItemStatusDto.Revoked : PlaidItemStatusDto.Linked,
            "private-token-key", null, now.AddHours(-1), null, scenario == "expired" ? now : null, null, null, null)
        {
            FinancialOwnerKey = scenario == "owner" ? "other" : binding.Scope.Key
        };
        repository.GetItemAsync("item", Arg.Any<CancellationToken>()).Returns(item);
        var row = new PlaidAccountDto(scenario == "external" ? "other" : "bank", "item", "Synthetic", null,
            "1234", scenario == "non-deposit" ? "investment" : "depository", "checking", null, _accountId,
            scenario == "entity" ? Guid.NewGuid() : account.EntityId,
            "verified", "private-name");
        IReadOnlyList<PlaidAccountDto> rows = scenario == "duplicate" ? [row, row] : [row];
        repository.ListAccountsAsync("item", Arg.Any<CancellationToken>()).Returns(rows);
        var resolver = new PlaidSyncScopeResolver(config, vault, caller, accounts, new PlaidOptions(environment), [binding], tenancy: tenancy);
        var snapshot = new AccountBalanceSnapshotDto(Guid.NewGuid(), _accountId, fund, new DateOnly(2026, 4, 25),
            "USD", 100m, null, null, null, scenario is "changed-environment" or "production-match"
                ? PlaidSyncScopeResolver.ValidatedPlaidSource : PlaidSyncScopeResolver.ValidatedPlaidTestSource,
            now, scenario == "remapped" ? "previous" : "bank",
            FetchedAt: scenario == "previous-item" ? item.LinkedAt.AddMinutes(-1) : item.LinkedAt.AddMinutes(1));
        Task<ProfileBankLinkDto?> Read() => resolver.ReadProfileBankLinkAsync(account, repository, snapshot, now, default);

        if (scenario == "match")
            (await Read()).Should().Be(new ProfileBankLinkDto("Sandbox", "Linked", item.LinkedAt, null));
        else if (scenario == "production-match")
            (await Read()).Should().Be(new ProfileBankLinkDto("Production", "Linked", item.LinkedAt, true));
        else if (scenario is "remapped" or "changed-environment" or "previous-item")
            (await Read())!.BalanceMatchesLink.Should().BeFalse();
        else if (scenario == "different-scope")
        {
            (await Read()).Should().BeNull();
            repository.ReceivedCalls().Should().BeEmpty();
        }
        else
            await Assert.ThrowsAsync<UnauthorizedAccessException>(Read);
        if (scenario == "removed-fund")
            repository.ReceivedCalls().Should().BeEmpty();
        vault.ReceivedCalls().Should().BeEmpty();
    }

    public void Dispose() => Directory.Delete(_root, true);
}
