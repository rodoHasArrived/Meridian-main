using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Tenancy;
using Meridian.Execution.Sdk;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>Catalog gaps and outages must not widen account access or imply a successful portfolio sync.</summary>
public sealed partial class FundAccountEndpointAuthorizationTests
{
    [Fact]
    public async Task Discovery_ReportsOnlyAuthorizedCatalogOutcomes_AndKeepsOtherProvidersUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var linked = new[]
        {
            BrokerLink("first", "PA-01"), BrokerLink("first", "PA-02"),
            BrokerLink("offline", "PB-01"), BrokerLink("absent", "PC-01"),
            BrokerLink("empty", "PD-01"), BrokerLink("other", "HIDDEN")
        };
        var first = Catalog("first", [Row("first", "PA-01"), Row("first", "pa-02"), Row("first", "HIDDEN")]);
        var offline = Catalog("offline", []);
        offline.GetAccountsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<BrokerageExternalAccountDto>>(new TaskCanceledException("private-provider-message")));
        var other = Catalog("other", [Row("other", "HIDDEN")]);
        var portfolio = Substitute.For<IBrokeragePortfolioSync>();
        portfolio.ProviderId.Returns("first");
        await using var app = await CreateAppAsync(linked,
            linked.Take(5).Select(account => (AccessScopeKindDto.Account, account.AccountId)).ToArray(),
            UserPermission.ViewTrades, includeTenantScope: true,
            configureServices: services =>
            {
                RegisterDiscovery(services, first, offline, other, Catalog("empty", []));
                services.AddSingleton(portfolio);
            });
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        body.Should().NotContain("private-provider-message").And.NotContain("HIDDEN").And.NotContain("pa-02");
        var result = JsonSerializer.Deserialize<BrokerageAccountDiscoveryDto>(body, JsonOptions)!;
        result.IsComplete.Should().BeFalse();
        result.Accounts.Should().ContainSingle().Which.AccountId.Should().Be("PA-01");
        result.Providers.Should().Equal(
            new BrokerageCatalogOutcomeDto("absent", BrokerageDiscoveryStatusDto.NotRegistered, 0, false, false),
            new BrokerageCatalogOutcomeDto("empty", BrokerageDiscoveryStatusDto.NoVisibleAccounts, 0, false, false),
            new BrokerageCatalogOutcomeDto("first", BrokerageDiscoveryStatusDto.Partial, 1, true, false),
            new BrokerageCatalogOutcomeDto("offline", BrokerageDiscoveryStatusDto.Unavailable, 0, false, false));

        var legacy = await client.GetFromJsonAsync<WorkstationBrokerageAccountDto[]>(UiApiRoutes.FundAccountBrokerageSyncAccounts, timeout.Token);
        legacy.Should().Equal(result.Accounts);
        await other.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
        await portfolio.DidNotReceive().GetPortfolioSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Discovery_ForeignFundIsExcludedBeforeProviderReadsEvenWithAnAccountGrant()
    {
        var link = BrokerLink("first", "PA-01");
        var catalog = Catalog("first", [Row("first", "PA-01")]);
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.IsAccessibleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(false);
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)], UserPermission.ViewTrades, true,
            services =>
            {
                RegisterDiscovery(services, catalog);
                services.AddSingleton(registry);
            });
        var client = app.GetTestClient();
        var result = await client.GetFromJsonAsync<BrokerageAccountDiscoveryDto>(UiApiRoutes.FundAccountBrokerageSyncDiscovery);
        result!.Providers.Should().BeEmpty();
        result.Accounts.Should().BeEmpty();
        (await client.GetAsync($"/api/fund-accounts/{link.AccountId}/brokerage-sync/status")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await catalog.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
        await registry.DidNotReceive().BindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, UserPermission.ViewTrades)]
    [InlineData(true, UserPermission.ManageDirectLending)]
    public async Task Discovery_WithoutTenantOrReadPermission_NeverCallsProvider(bool tenant, UserPermission permission)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "PA-01");
        var catalog = Catalog("first", [Row("first", "PA-01")]);
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)],
            permission, tenant, services => RegisterDiscovery(services, catalog));

        using var response = await app.GetTestClient().GetAsync(UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await catalog.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("foreign-provider")]
    [InlineData("ambiguous-alias")]
    [InlineData("duplicate-primary-first")]
    [InlineData("duplicate-primary-last")]
    [InlineData("valid-alias")]
    public async Task Discovery_ValidatesProviderAndAccountIdentityBeforeReturningRows(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "UUID-01");
        var row = Row(scenario == "foreign-provider" ? "second" : "first", "PA-01") with
        {
            Metadata = new Dictionary<string, string> { [BrokerageExternalAccountMetadata.AccountIdAliases] = "UUID-01" }
        };
        var catalog = Catalog("first", scenario switch
        {
            "ambiguous-alias" => [row, row with { AccountId = "PA-02" }],
            "duplicate-primary-first" => [Row("first", "PA-01"), row],
            "duplicate-primary-last" => [row, Row("first", "PA-01")],
            _ => [row]
        });
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)],
            UserPermission.ViewTrades, true, services => RegisterDiscovery(services, catalog));

        var result = await app.GetTestClient().GetFromJsonAsync<BrokerageAccountDiscoveryDto>(
            UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);
        if (scenario == "valid-alias")
        {
            result!.IsComplete.Should().BeTrue();
            result.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.Success);
            result.Accounts.Should().ContainSingle().Which.AccountId.Should().Be("PA-01");
        }
        else
        {
            result!.IsComplete.Should().BeFalse();
            result.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.InvalidResponse);
            result.Accounts.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    public async Task Discovery_UnreadableAndMismatchedConnectionLinks_DoNotFallBackToTheDefaultCatalog(string brokenLink)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var missing = BrokerLink("first", "PA-01");
        var otherConnection = BrokerLink("second", "PB-01");
        var first = Catalog("first", [Row("first", "PA-01")]);
        var second = Catalog("second", [Row("second", "PB-01")]);
        await using var app = await CreateAppAsync([missing, otherConnection],
            [(AccessScopeKindDto.Account, missing.AccountId), (AccessScopeKindDto.Account, otherConnection.AccountId)],
            UserPermission.ViewTrades, true, services => RegisterDiscovery(services, first, second));
        var root = app.Services.GetRequiredService<BrokeragePortfolioSyncOptions>().RootDirectory;
        try
        {
            var links = Directory.CreateDirectory(Path.Combine(root, "links"));
            await File.WriteAllTextAsync(Path.Combine(links.FullName, $"{missing.AccountId:N}.json"), brokenLink, timeout.Token);
            var retained = new WorkstationBrokerageAccountLinkDto(otherConnection.AccountId, "second", "PB-01",
                "Broker", DateTimeOffset.UnixEpoch, ConnectionId: "retired-connection");
            await File.WriteAllTextAsync(Path.Combine(links.FullName, $"{otherConnection.AccountId:N}.json"),
                JsonSerializer.Serialize(retained, JsonOptions), timeout.Token);
            var result = await app.GetTestClient().GetFromJsonAsync<BrokerageAccountDiscoveryDto>(
                UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);

            result!.IsComplete.Should().BeFalse();
            result.UnverifiedLinks.Should().Be(1);
            result.Accounts.Should().BeEmpty();
            result.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.Unavailable);
            await first.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
            await second.DidNotReceive().GetAccountsAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("live", false, BrokerageDiscoveryStatusDto.InvalidResponse)]
    [InlineData("paper", true, BrokerageDiscoveryStatusDto.Unavailable)]
    [InlineData("paper", false, BrokerageDiscoveryStatusDto.Success)]
    public async Task Discovery_ValidatesCatalogEnvironmentAcrossTheEntireRead(
        string rowEnvironment, bool changeDuringRead, BrokerageDiscoveryStatusDto expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "PA-01");
        var catalog = Substitute.For<IBrokerageAccountCatalog, IBrokerageSyncEnvironment>();
        catalog.ProviderId.Returns("first");
        var environment = "paper";
        ((IBrokerageSyncEnvironment)catalog).SyncEnvironment.Returns(_ => environment);
        var row = Row("first", "PA-01") with { Metadata = new Dictionary<string, string> { ["environment"] = rowEnvironment } };
        catalog.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (changeDuringRead)
                environment = "live";
            return Task.FromResult<IReadOnlyList<BrokerageExternalAccountDto>>([row]);
        });
        await using var app = await CreateAppAsync([link], [(AccessScopeKindDto.Account, link.AccountId)],
            UserPermission.ViewTrades, true, services => RegisterDiscovery(services, catalog));
        var result = await app.GetTestClient().GetFromJsonAsync<BrokerageAccountDiscoveryDto>(
            UiApiRoutes.FundAccountBrokerageSyncDiscovery, timeout.Token);
        result!.Providers.Should().ContainSingle().Which.Status.Should().Be(expected);
        result.IsComplete.Should().Be(expected == BrokerageDiscoveryStatusDto.Success);
        result.Accounts.Should().HaveCount(expected == BrokerageDiscoveryStatusDto.Success ? 1 : 0);
    }

    [Fact]
    public async Task Discovery_ProviderCancelsCaller_DoesNotReturnAnEmptySuccess()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var link = BrokerLink("first", "PA-01");
        var catalog = Catalog("first", []);
        catalog.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            timeout.Cancel();
            return Task.FromResult<IReadOnlyList<BrokerageExternalAccountDto>>([]);
        });
        await using var app = await CreateAppAsync([link], [], configureServices: services => RegisterDiscovery(services, catalog));
        var sync = app.Services.GetRequiredService<BrokeragePortfolioSyncService>();
        var attempt = () => sync.DiscoverAccountDiagnosticsAsync(
            (ids, _) => Task.FromResult<IReadOnlySet<Guid>>(ids.ToHashSet()), ct: timeout.Token);
        await attempt.Should().ThrowAsync<OperationCanceledException>();
    }

    private static void RegisterDiscovery(IServiceCollection services, params IBrokerageAccountCatalog[] catalogs)
    {
        services.AddSingleton(new BrokeragePortfolioSyncOptions(
            Path.Combine(Path.GetTempPath(), $"broker-discovery-{Guid.NewGuid():N}"), TimeSpan.FromMinutes(30), "first"));
        foreach (var catalog in catalogs)
            services.AddSingleton(catalog);
        services.AddSingleton<BrokeragePortfolioSyncService>();
    }

    private static CreateAccountRequest BrokerLink(string provider, string code)
        => BuildAccount(Guid.NewGuid(), Guid.NewGuid(), code) with { AccountType = AccountTypeDto.Brokerage, Institution = provider };

    private static IBrokerageAccountCatalog Catalog(string id, IReadOnlyList<BrokerageExternalAccountDto> rows)
    {
        var catalog = Substitute.For<IBrokerageAccountCatalog>();
        catalog.ProviderId.Returns(id);
        catalog.GetAccountsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(rows));
        return catalog;
    }

    private static BrokerageExternalAccountDto Row(string provider, string account)
        => new(provider, account, account, "ACTIVE", "EUR", new DateTimeOffset(2026, 11, 24, 14, 0, 0, TimeSpan.Zero));
}
