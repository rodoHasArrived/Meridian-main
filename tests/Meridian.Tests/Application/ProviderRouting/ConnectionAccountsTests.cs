using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.ProviderSdk;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// One Interactive Brokers login manages several accounts. The operator saves one connection that lists
/// them, and each account syncs, fails and is turned off on its own.
/// </summary>
public sealed class ConnectionAccountsTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private static readonly string[] Managed = ["DU-1", "DU-2", "DU-3", "DU-4"];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "connection-accounts", Guid.NewGuid().ToString("N"));
    private readonly BrokerSession _session = new();

    public ConnectionAccountsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task OneConnectionWithFourAccounts_YieldsFourSyncRecords()
    {
        await using var host = await HostAsync(Ib(Managed));
        var links = await LinkAllAsync(host, Managed);

        var results = await Task.WhenAll(links.Values.Select(id => SyncAsync(host, id)));

        results.Should().OnlyContain(status => status.LastSuccessfulSyncAt != null && status.LastError == null);
        foreach (var (account, id) in links)
        {
            var view = (await Sync(host).GetActivityAsync(id))!;
            (view.Link.ConnectionId, view.Link.ExternalAccountId, view.Balance!.Equity).Should().Be(("ib", account, Equity(account)));
            (await OutcomesAsync(host, account)).Should().ContainSingle(outcome => outcome.Check == ProviderConnectionCheck.Sync && outcome.Succeeded);
        }
        (await HealthAsync(host)).Status.Should().Be("healthy: last sync succeeded for 4 of 4 accounts");
    }

    [Fact]
    public async Task TurningOffOneAccount_StopsOnlyThatAccountsSync()
    {
        await using var host = await HostAsync(Ib(Managed));
        var links = await LinkAllAsync(host, Managed);
        await ChangeAsync(host, connection => connection with { Accounts = Off(connection.Accounts!, "DU-2") });

        var stopped = await SyncAsync(host, links["DU-2"]);
        var others = await Task.WhenAll(links.Where(link => link.Key != "DU-2").Select(link => SyncAsync(host, link.Value)));

        stopped.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        stopped.LastError.Should().Contain("turned off for this account");
        others.Should().OnlyContain(status => status.LastError == null);
        _session.Reads.Should().BeEquivalentTo("DU-1", "DU-3", "DU-4");
        (await OutcomesAsync(host, "DU-2")).Should().BeEmpty("the broker was not asked");
        (await HealthAsync(host)).Status.Should().Be("healthy: last sync succeeded for 3 of 3 accounts");
    }

    [Fact]
    public async Task TurningOffTheConnectionsOwnAccount_LeavesTheOthersSyncing()
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2") with { Accounts = [new("DU-1", Enabled: false), new("DU-2")] });
        var links = await LinkAllAsync(host, "DU-1", "DU-2");

        (await SyncAsync(host, links["DU-1"])).LastError.Should().Contain("turned off for this account");
        (await SyncAsync(host, links["DU-2"])).LastError.Should().BeNull();
    }

    [Theory]
    [InlineData("DU-1", true)]
    [InlineData("DU-2", false)]
    public async Task AccountTurnedOffDuringARead_DiscardsOnlyThatAccountsResult(string turnedOff, bool discarded)
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2", "DU-3"));
        var links = await LinkAllAsync(host, "DU-1");
        _session.OnPortfolio = () => ChangeAsync(host, connection => connection with { Accounts = Off(connection.Accounts!, turnedOff) });

        var status = await SyncAsync(host, links["DU-1"]);

        (status.LastSuccessfulSyncAt is null).Should().Be(discarded);
        (await OutcomesAsync(host, "DU-1")).Should().HaveCount(discarded ? 0 : 1);
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("one-account")]
    [InlineData("other-tenant")]
    [InlineData("damaged-list")]
    [InlineData("connection-disabled")]
    public async Task AccountTheConnectionDoesNotCover_NeverReachesTheBroker(string problem)
    {
        var connection = problem switch
        {
            "unlisted" => Ib("DU-1", "DU-3"),
            "one-account" => Ib("DU-1") with { Accounts = null },
            "damaged-list" => Ib("DU-1", "DU-2", "DU-2"),
            _ => Ib("DU-1", "DU-2")
        };
        await using var host = await HostAsync(connection);
        var links = await LinkAllAsync(host, "DU-2");
        if (problem == "connection-disabled")
            await ChangeAsync(host, saved => saved with { Enabled = false });

        var status = await Sync(host).RunSyncAsync(links["DU-2"], passportTenantId: problem == "other-tenant" ? "tenant-b" : Tenant);

        status.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        status.LastError.Should().Contain("scope could not be verified");
        _session.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectionWithoutAList_IsAOneAccountConnection()
    {
        await using var host = await HostAsync(Ib("DU-1") with { Accounts = null });
        var links = await LinkAllAsync(host, "DU-1");

        (await SyncAsync(host, links["DU-1"])).LastError.Should().BeNull();
        (await HealthAsync(host)).Status.Should().Be("healthy: last sync succeeded");
    }

    [Fact]
    public async Task OneAccountFails_TheConnectionIsImpaired_UntilThatAccountSyncs()
    {
        await using var host = await HostAsync(Ib(Managed));
        var links = await LinkAllAsync(host, Managed);
        _session.Refused = "DU-3";
        foreach (var account in Managed)
            await SyncAsync(host, links[account]);

        var impaired = await HealthAsync(host);
        (impaired.IsHealthy, impaired.Status).Should().Be((false, "impaired: last sync failed for 1 of 4 accounts (Unauthorized)"));
        impaired.Status.Should().NotContain("DU-3");

        _session.Refused = null;
        await SyncAsync(host, links["DU-1"]);
        (await HealthAsync(host)).IsHealthy.Should().BeFalse("another account's success says nothing about DU-3");
        await SyncAsync(host, links["DU-3"]);
        (await HealthAsync(host)).IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task FailedAccountThatIsTurnedOff_NoLongerImpairsTheConnection()
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2"));
        var links = await LinkAllAsync(host, "DU-1", "DU-2");
        _session.Refused = "DU-2";
        await SyncAsync(host, links["DU-1"]);
        await SyncAsync(host, links["DU-2"]);
        (await HealthAsync(host)).IsHealthy.Should().BeFalse();

        await ChangeAsync(host, connection => connection with { Accounts = Off(connection.Accounts!, "DU-2") });

        (await HealthAsync(host)).IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task FailedDiscovery_IsAboutTheLogin_SoAnyAccountsLaterSyncClearsIt()
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2"));
        var links = await LinkAllAsync(host, "DU-2");
        _session.CatalogFails = true;
        await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);
        (await HealthAsync(host)).Status.Should().StartWith("impaired: last discovery failed");

        await SyncAsync(host, links["DU-2"]);

        (await HealthAsync(host)).IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task Discovery_ShowsTheListedAccountsThatAreOn_AndNoOther()
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2", "DU-3") with
        {
            Accounts = [new("DU-1"), new("DU-2"), new("DU-3", Enabled: false)]
        });

        var all = await Sync(host).DiscoverAccountsAsync(Allow, includeUnlinkedAccounts: true, tenantId: Tenant);
        await LinkAllAsync(host, "DU-2", "DU-3", "DU-4");
        var linked = await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);

        all.Select(account => account.AccountId).Should().BeEquivalentTo("DU-1", "DU-2");
        linked.Accounts.Select(account => (account.ConnectionId, account.AccountId)).Should().BeEquivalentTo([("ib", "DU-2")]);
        linked.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.Partial);
    }

    [Fact]
    public async Task Upsert_RetainsTheList_AndACallerThatOmitsItDropsNothing()
    {
        await using var host = await HostAsync(Ib("DU-1") with { Accounts = null });
        var service = new ProviderConnectionService(host.GetRequiredService<ConfigStore>());

        var saved = await service.UpsertForTenantAsync(Request([new(" DU-1 ", " Main "), new("DU-2", Enabled: false)]), Tenant, "paper");
        var renamed = await service.UpsertForTenantAsync(Request(null) with { DisplayName = "Renamed" }, Tenant, "paper");

        saved.Accounts.Should().Equal(new ProviderConnectionAccountDto("DU-1", "Main"), new ProviderConnectionAccountDto("DU-2", Enabled: false));
        renamed.Accounts.Should().Equal(saved.Accounts);
        renamed.ExternalAccountId.Should().Be("DU-1", "the login's identity does not move");
        (await service.GetCredentialScopeForTenantAsync("ib", Tenant))!.ExternalAccountId.Should().Be("DU-1");
        (await service.RetireForTenantAsync("ib", Tenant)).Should().BeTrue();
        (await service.GetRetiredConnectionsForTenantAsync(Tenant)).Single().Accounts.Should().Equal(saved.Accounts);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("missing-own")]
    [InlineData("duplicate")]
    [InlineData("blank")]
    [InlineData("null-entry")]
    [InlineData("all-off")]
    [InlineData("control-character")]
    [InlineData("too-many")]
    public async Task Upsert_RefusesAListThatDoesNotDescribeOneLogin(string problem)
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2"));
        ProviderConnectionAccountDto[] accounts = problem switch
        {
            "empty" => [],
            "missing-own" => [new("DU-2")],
            "duplicate" => [new("DU-1"), new("DU-2"), new(" DU-2")],
            "blank" => [new("DU-1"), new(" ")],
            "null-entry" => [new("DU-1"), null!],
            "all-off" => [new("DU-1", Enabled: false)],
            "control-character" => [new("DU-1"), new("DU\n2")],
            _ => [.. Enumerable.Range(1, ProviderConnectionAccounts.MaximumAccounts + 1).Select(number => new ProviderConnectionAccountDto($"DU-{number}"))]
        };

        var act = () => new ProviderConnectionService(host.GetRequiredService<ConfigStore>())
            .UpsertForTenantAsync(Request(accounts), Tenant, "paper");

        await act.Should().ThrowAsync<ArgumentException>();
        host.GetRequiredService<ConfigStore>().LoadRequired().ProviderConnections!.Connections!.Single().Accounts.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true, SameInstitutionFailoverOutcome.Eligible)]
    [InlineData(false, SameInstitutionFailoverOutcome.DifferentExternalAccount)]
    public void Failover_NeedsTheBackupToReachTheSameAccounts(bool same, SameInstitutionFailoverOutcome expected)
    {
        var primary = Ib("DU-1", "DU-2") with { InstitutionId = "Broker" };
        var backup = (same ? Ib("DU-1", "DU-2") : Ib("DU-1") with { Accounts = null }) with { ConnectionId = "backup", InstitutionId = "Broker" };

        ProviderInstitutionIdentity.EvaluateSameInstitutionFailover(primary, backup).Outcome.Should().Be(expected);
        ProviderInstitutionIdentity.EvaluateSameInstitutionFailover(backup, primary).Outcome.Should().Be(expected);
    }

    [Fact]
    public async Task FindingAccounts_ShowsEveryAccountTheLoginReaches_BesideTheRetainedList()
    {
        await using var host = await HostAsync(Ib("DU-1") with { Accounts = [new("DU-1", "Main"), new("DU-3", Enabled: false), new("DU-9")] });

        var found = (await Sync(host).DiscoverConnectionAccountsAsync("ib", Tenant))!;

        found.Status.Should().Be(ProviderConnectionAccountDiscoveryStatus.Found);
        found.Accounts.Select(account => (account.ExternalAccountId, account.IsConnectionAccount, account.Listed, account.Enabled, account.Reported))
            .Should().Equal(("DU-1", true, true, true, true), ("DU-3", false, true, false, true), ("DU-9", false, true, true, false),
                ("DU-2", false, false, false, true), ("DU-4", false, false, false, true));
        found.Accounts[0].DisplayName.Should().Be("Main", "the retained label is the operator's");
        _session.Reads.Should().BeEmpty("no account is synced");
        Retained(host).Accounts.Should().HaveCount(3, "finding accounts saves none");
        (await HealthAsync(host)).Status.Should().Be("healthy: last discovery succeeded");
    }

    [Theory]
    [InlineData("disabled", ProviderConnectionAccountDiscoveryStatus.NotReadable)]
    [InlineData("not-selected", ProviderConnectionAccountDiscoveryStatus.NotReadable)]
    [InlineData("changed-during-read", ProviderConnectionAccountDiscoveryStatus.NotReadable)]
    [InlineData("outage", ProviderConnectionAccountDiscoveryStatus.Unavailable)]
    [InlineData("no-accounts", ProviderConnectionAccountDiscoveryStatus.NoAccounts)]
    [InlineData("other-login", ProviderConnectionAccountDiscoveryStatus.DifferentLogin)]
    [InlineData("other-environment", ProviderConnectionAccountDiscoveryStatus.InvalidResponse)]
    [InlineData("duplicate", ProviderConnectionAccountDiscoveryStatus.InvalidResponse)]
    public async Task FindingAccounts_WhenTheReadCannotBeTrusted_OffersNoNewAccount(string problem, ProviderConnectionAccountDiscoveryStatus expected)
    {
        await using var host = await HostAsync(Ib("DU-1") with { Accounts = null });
        _session.CatalogFails = problem == "outage";
        _session.Rewrite = rows => problem switch
        {
            "no-accounts" => [],
            "other-login" => rows.Where(row => row.AccountId != "DU-1").ToArray(),
            "other-environment" => rows.Select(row => row.AccountId == "DU-2"
                ? row with { Metadata = new Dictionary<string, string> { ["environment"] = "live" } } : row).ToArray(),
            "duplicate" => [.. rows, rows[1]],
            _ => rows
        };
        if (problem == "changed-during-read")
            _session.OnCatalog = () => ChangeAsync(host, connection => connection with { Enabled = false });
        if (problem == "disabled")
            await ChangeAsync(host, connection => connection with { Enabled = false });
        if (problem == "not-selected")
            await host.GetRequiredService<ConfigStore>().UpdateRequiredAsync(config => (config with
            {
                ProviderConnections = config.ProviderConnections! with { RuntimeCredentials = [] }
            }, true));

        var found = (await Sync(host).DiscoverConnectionAccountsAsync("ib", Tenant))!;

        found.Status.Should().Be(expected);
        found.Detail.Should().NotBeNullOrWhiteSpace();
        found.Accounts.Should().ContainSingle().Which.Should().Match<ProviderConnectionDiscoveredAccountDto>(account =>
            account.ExternalAccountId == "DU-1" && account.Reported == null);
        (await OutcomesAsync(host, "DU-1")).Should().HaveCount(expected is ProviderConnectionAccountDiscoveryStatus.NotReadable ? 0 : 1);
    }

    [Fact]
    public async Task FindingAccounts_OnAnotherTenantsConnection_IsReportedAsMissing_WithoutAskingTheBroker()
    {
        await using var host = await HostAsync(Ib(Managed));
        _session.OnCatalog = () => throw new InvalidOperationException("The broker must not be asked.");

        (await Sync(host).DiscoverConnectionAccountsAsync("ib", "tenant-b")).Should().BeNull();
        (await Sync(host).DiscoverConnectionAccountsAsync("missing", Tenant)).Should().BeNull();
    }

    [Fact]
    public async Task ChosenAccount_IsSavedAndThenSyncs_AndNothingElseOnTheConnectionChanges()
    {
        await using var host = await HostAsync(Ib("DU-1") with { Accounts = null, InstitutionId = "Broker" });
        var links = await LinkAllAsync(host, "DU-1", "DU-2");
        (await SyncAsync(host, links["DU-2"])).LastError.Should().NotBeNull("the account is not listed yet");
        var before = Retained(host);

        var saved = await Connections(host).SetAccountsForTenantAsync("IB", Tenant, [new("DU-1"), new("DU-2", "Second")], [new("DU-1")]);

        saved!.Accounts.Should().Equal(new ProviderConnectionAccountDto("DU-1"), new ProviderConnectionAccountDto("DU-2", "Second"));
        (Retained(host) with { Accounts = null }).Should().BeEquivalentTo(before, options => options.ComparingRecordsByMembers());
        (await SyncAsync(host, links["DU-2"])).LastError.Should().BeNull();
    }

    [Fact]
    public async Task SavingAccounts_FromAnOlderScreen_DoesNotTurnAnAccountBackOn()
    {
        await using var host = await HostAsync(Ib("DU-1", "DU-2"));
        ProviderConnectionAccountDto[] shown = [new("DU-1"), new("DU-2")];
        await Connections(host).SetAccountsForTenantAsync("ib", Tenant, Off(shown, "DU-2"), shown);

        var stale = () => Connections(host).SetAccountsForTenantAsync("ib", Tenant, [.. shown, new("DU-3")], shown);

        await stale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed since it was shown*");
        Retained(host).Accounts.Should().Equal(Off(shown, "DU-2"));
        (await Connections(host).SetAccountsForTenantAsync("ib", Tenant, Off(shown, "DU-2"), shown))
            .Should().NotBeNull("repeating a save that already took effect is not a conflict");
        (await Connections(host).SetAccountsForTenantAsync("ib", "tenant-b", shown, shown)).Should().BeNull();
    }

    // ---- Helpers ----

    private static ProviderConnectionService Connections(IServiceProvider host) => new(host.GetRequiredService<ConfigStore>());

    private static ProviderConnectionConfig Retained(IServiceProvider host)
        => host.GetRequiredService<ConfigStore>().LoadRequired().ProviderConnections!.Connections!.Single();

    private static decimal Equity(string account) => 100m * (account[^1] - '0');

    private static ProviderConnectionAccountDto[] Off(ProviderConnectionAccountDto[] accounts, string account)
        => accounts.Select(item => item.ExternalAccountId == account ? item with { Enabled = false } : item).ToArray();

    private static CreateProviderConnectionRequest Request(ProviderConnectionAccountDto[]? accounts)
        => new("ib", "ibkr", "IB", "Brokerage", "ReadOnly", ExternalAccountId: "DU-1") { Accounts = accounts };

    private static ProviderConnectionConfig Ib(params string[] accounts)
        => new("ib", "ibkr", "IB", ConnectionType: ProviderConnectionType.Brokerage, ConnectionMode: ProviderConnectionMode.ReadOnly,
            ExternalAccountId: accounts[0], TenantId: Tenant, CredentialEnvironment: "paper")
        { Accounts = accounts.Select(account => new ProviderConnectionAccountDto(account)).ToArray() };

    private static Task<IReadOnlySet<Guid>> Allow(IReadOnlyCollection<Guid> accounts, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<Guid>>(accounts.ToHashSet());

    private static BrokeragePortfolioSyncService Sync(IServiceProvider host) => host.GetRequiredService<BrokeragePortfolioSyncService>();

    private static Task<WorkstationBrokerageSyncStatusDto> SyncAsync(IServiceProvider host, Guid account)
        => Sync(host).RunSyncAsync(account, passportTenantId: Tenant);

    private static Task<ProviderConnectionHealthSnapshot> HealthAsync(IServiceProvider host)
        => host.GetRequiredService<IProviderConnectionHealthSource>().GetConnectionHealthAsync("ib", "ibkr").AsTask();

    private static Task<IReadOnlyList<ProviderConnectionOutcome>> OutcomesAsync(IServiceProvider host, string account)
        => host.GetRequiredService<ProviderConnectionOutcomeStore>().GetAsync(new ProviderCredentialScope(Tenant, "ib", account, "paper"));

    private static async Task<Dictionary<string, Guid>> LinkAllAsync(IServiceProvider host, params string[] accounts)
    {
        var links = new Dictionary<string, Guid>();
        foreach (var account in accounts)
        {
            var id = links[account] = Guid.NewGuid();
            await host.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(id,
                AccountTypeDto.Brokerage, id.ToString("N"), "Synthetic account", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
            (await Sync(host).LinkAccountAsync(id, new("ibkr", account, ConnectionId: "ib"), tenantId: Tenant)).Should().NotBeNull();
        }
        return links;
    }

    private static Task ChangeAsync(IServiceProvider host, Func<ProviderConnectionConfig, ProviderConnectionConfig> change)
        => host.GetRequiredService<ConfigStore>().UpdateRequiredAsync(config => (config with
        {
            ProviderConnections = config.ProviderConnections! with
            {
                Connections = config.ProviderConnections.Connections!.Select(change).ToArray()
            }
        }, true));

    private async Task<ServiceProvider> HostAsync(ProviderConnectionConfig connection)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: _root, ProviderConnections: new ProviderConnectionsConfig(Connections: [connection])));
        var vault = new FileProviderCredentialStore(_root);
        await new ProviderRuntimeCredentialService(store, vault).BindAsync("ibkr", "ib", Tenant);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton<IScopedProviderCredentialStore>(vault);
        // A separate service, so the selection reads as made before this host started.
        services.AddSingleton(new ProviderRuntimeCredentialService(store, vault));
        services.AddSingleton<IFundAccountService, InMemoryFundAccountService>();
        services.AddSingleton<IBrokerageAccountCatalog>(_session);
        services.AddSingleton<IBrokeragePortfolioSync>(_session);
        services.AddSingleton<IBrokerageActivitySync>(_session);
        services.AddSingleton(new BrokeragePortfolioSyncOptions(Path.Combine(_root, "sync"), TimeSpan.FromHours(1), "ibkr"));
        services.AddSingleton<ProviderConnectionOutcomeStore>();
        services.AddSingleton<IProviderConnectionHealthSource, DefaultProviderConnectionHealthSource>();
        services.AddSingleton<BrokeragePortfolioSyncService>();
        return services.BuildServiceProvider();
    }

    /// <summary>One logged-in session that manages every account, as an IB Gateway does.</summary>
    private sealed class BrokerSession : IBrokerageAccountCatalog, IBrokeragePortfolioSync, IBrokerageActivitySync, IBrokerageSyncEnvironment
    {
        public string ProviderId => "ibkr";
        public string ProviderDisplayName => "Synthetic session";
        public string SyncEnvironment => "paper";
        public ConcurrentQueue<string> Reads { get; } = new();
        public string? Refused { get; set; }
        public bool CatalogFails { get; set; }
        public Func<Task>? OnPortfolio { get; set; }
        public Func<Task>? OnCatalog { get; set; }
        public Func<BrokerageExternalAccountDto[], BrokerageExternalAccountDto[]> Rewrite { get; set; } = static rows => rows;

        public async Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default)
        {
            if (OnCatalog is { } before)
                await before();
            return CatalogFails
                ? throw new HttpRequestException("Synthetic outage.", null, HttpStatusCode.ServiceUnavailable)
                : Rewrite(Managed.Select(Account).ToArray());
        }

        public async Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            Reads.Enqueue(externalAccountId);
            if (externalAccountId == Refused)
                throw new HttpRequestException("Synthetic refusal.", null, HttpStatusCode.Forbidden);
            if (OnPortfolio is { } change)
                await change();
            return new(Account(externalAccountId), new BrokerageBalanceSnapshotDto(Equity(externalAccountId), Equity(externalAccountId),
                Equity(externalAccountId), "USD"), [], DateTimeOffset.UtcNow, IsComplete: true);
        }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId, DateTimeOffset.UtcNow, [], [], []));

        private static BrokerageExternalAccountDto Account(string account)
            => new("ibkr", account, account, "active", "USD", DateTimeOffset.UtcNow,
                new Dictionary<string, string> { ["environment"] = "paper" });
    }
}
