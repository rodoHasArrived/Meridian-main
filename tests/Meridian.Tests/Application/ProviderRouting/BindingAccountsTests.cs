using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// One login lists several accounts, and two funds each bind to their own. A route names the account it
/// is for, and never quietly becomes a route to another account.
/// </summary>
public sealed class BindingAccountsTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private static readonly Guid FundOne = Guid.NewGuid();
    private static readonly Guid FundTwo = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binding-accounts", Guid.NewGuid().ToString("N"));

    public BindingAccountsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TwoBindingsOnOneConnection_EachRouteToTheirOwnAccount(bool tenantScoped, bool scored)
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2")], [Bind("one", "DU-1", FundOne), Bind("two", "DU-2", FundTwo)]);

        var one = await RouteAsync(store, new AccountHealth(), FundOne, tenantScoped, scored);
        var two = await RouteAsync(store, new AccountHealth(), FundTwo, tenantScoped, scored);

        (one.SelectedDecision!.ConnectionId, one.SelectedDecision.ExternalAccountId).Should().Be(("ib", "DU-1"));
        (two.SelectedDecision!.ConnectionId, two.SelectedDecision.ExternalAccountId).Should().Be(("ib", "DU-2"));
        ProviderRoutingMapper.ToDto(two).SelectedExternalAccountId.Should().Be("DU-2");
    }

    [Fact]
    public async Task BindingWithoutAnAccount_RoutesToTheWholeConnection()
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2")], [Bind("any", null, FundOne)]);

        var result = await RouteAsync(store, new AccountHealth(), FundOne);

        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ExternalAccountId.Should().BeNull();
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("turned-off")]
    [InlineData("different-case")]
    [InlineData("damaged-list")]
    [InlineData("one-account")]
    public async Task AccountTheConnectionCannotServe_IsSkippedAndNeverWidened(string problem)
    {
        var connection = problem switch
        {
            "unlisted" => Ib("DU-1", "DU-3"),
            "turned-off" => Ib("DU-1", "DU-2") with { Accounts = [new("DU-1"), new("DU-2", Enabled: false)] },
            "different-case" => Ib("DU-1", "du-2"),
            "damaged-list" => Ib("DU-1", "DU-2", "DU-2"),
            _ => Ib("DU-1") with { Accounts = null }
        };
        var store = await SaveAsync([connection], [Bind("two", "DU-2", FundTwo)]);

        var result = await RouteAsync(store, new AccountHealth(), FundTwo);

        result.IsSuccess.Should().BeFalse();
        result.Candidates.Should().BeEmpty();
        result.SkippedCandidates.Should().ContainSingle(reason => reason.StartsWith("Binding 'two' is skipped:"))
            .Which.Should().NotContain("DU-2", "reasons do not carry account numbers");
        var row = await CapabilityAsync(store, ProviderCapabilityKind.AccountBalances);
        row.State.Should().Be("BoundToUnavailableAccount");
    }

    [Fact]
    public async Task PartlyUsableBindings_StayConfiguredAndReportTheSkippedOne()
    {
        var store = await SaveAsync([Ib("DU-1")], [Bind("one", "DU-1", FundOne), Bind("two", "DU-2", FundTwo)]);

        var row = await CapabilityAsync(store, ProviderCapabilityKind.AccountBalances);

        row.State.Should().Be("Configured");
        row.Reason.Should().StartWith("One enabled binding").And.Contain("1 more name an account");
    }

    [Theory]
    [InlineData("DU-1", true, true)]
    [InlineData("DU-1", false, true)]
    [InlineData("DU-2", true, false)]
    public async Task OrderExecution_AcceptsOnlyTheConnectionsOwnAccount(string account, bool syncOn, bool routed)
    {
        var connection = Ib("DU-1", "DU-2") with
        {
            ConnectionMode = ProviderConnectionMode.Paper,
            Accounts = [new("DU-1", Enabled: syncOn), new("DU-2")]
        };
        var store = await SaveAsync([connection],
            [Bind("orders", account, FundOne) with { Capability = ProviderCapabilityKind.OrderExecution, SafetyModeOverride = null }]);

        var result = await RouteAsync(store, new AccountHealth(), FundOne, capability: ProviderCapabilityKind.OrderExecution);

        (result.Candidates.Count > 0).Should().Be(routed, "turning sync off does not stop orders, and orders never use another account");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneAccountsFailedSync_BlocksOnlyThatAccountsRoute(bool scored)
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2")], [Bind("one", "DU-1", FundOne), Bind("two", "DU-2", FundTwo)]);
        var health = new AccountHealth("ib/DU-1");

        (await RouteAsync(store, health, FundOne, scored: scored)).IsSuccess.Should().BeFalse();
        (await RouteAsync(store, health, FundTwo, scored: scored)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failover_KeepsTheAccount(bool scored)
    {
        var backup = Ib("DU-1", "DU-2") with { ConnectionId = "backup" };
        // The second binding also lists the backup, for the other account. It must not lend its candidate.
        var store = await SaveAsync([Ib("DU-1", "DU-2"), backup],
            [Bind("one", "DU-1", FundOne, "backup"), Bind("two", "DU-2", FundOne, "backup") with { Priority = 200 }]);

        var result = await RouteAsync(store, new AccountHealth("ib/DU-1", "ib/DU-2"), FundOne, scored: scored);

        (result.SelectedDecision!.ConnectionId, result.SelectedDecision.ExternalAccountId).Should().Be(("backup", "DU-1"));
    }

    public static TheoryData<string, string?, bool> OtherBindings()
    {
        var data = new TheoryData<string, string?, bool>();
        foreach (var problem in new[] { "turned-off", "connection-disabled", "failed-sync", "not-production-ready" })
        {
            foreach (var other in new[] { "DU-2", null })
            {
                data.Add(problem, other, false);
                data.Add(problem, other, true);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(OtherBindings))]
    public async Task Failover_KeepsTheAccount_WhenAnotherBindingCouldTakeOver(string problem, string? otherAccount, bool scored)
    {
        var first = problem switch
        {
            "turned-off" => Ib("DU-1", "DU-2") with { Accounts = [new("DU-1", Enabled: false), new("DU-2")] },
            "connection-disabled" => Ib("DU-1", "DU-2") with { Enabled = false },
            "not-production-ready" => Ib("DU-1", "DU-2") with { ProductionReady = false },
            _ => Ib("DU-1", "DU-2")
        };
        var other = Bind("other", otherAccount, FundOne) with { ConnectionId = "second", Priority = 200 };
        // Equal rank and priority must not let health order decide which account the route is for.
        if (otherAccount is not null)
            other = other with { Priority = 100 };
        var store = await SaveAsync([first, Ib("DU-1", "DU-2") with { ConnectionId = "second" }], [Bind("one", "DU-1", FundOne), other]);
        var health = problem == "failed-sync" ? new AccountHealth("ib/DU-1") : new AccountHealth();

        var result = await RouteAsync(store, health, FundOne, scored: scored, requireProductionReady: problem == "not-production-ready");

        result.SelectedDecision.Should().BeNull("the first binding names the account, and the other one is for a different account or none");
        var cause = problem switch
        {
            "turned-off" => "turned off",
            "connection-disabled" => "is disabled",
            "not-production-ready" => "not production ready",
            _ => "is unhealthy"
        };
        result.PolicyGate.Should().Contain(cause).And.NotContain("DU-");
        var preview = ProviderRoutingMapper.ToDto(result);
        preview.IsRoutable.Should().BeFalse();
        preview.Candidates.Single(candidate => candidate.ConnectionId == "second").PolicyGate
            .Should().Contain("Binding 'one' names the account for this route").And.NotContain("DU-");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurnedOffAccount_IsNotReplacedByABroaderBindingOnTheSameConnection(bool scored)
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2") with { Accounts = [new("DU-1", Enabled: false), new("DU-2")] }],
            [Bind("one", "DU-1", FundOne) with { Priority = 200 }, Bind("any", null, FundOne) with { Target = null, Priority = 1 }]);

        var result = await RouteAsync(store, new AccountHealth(), FundOne, scored: scored);

        result.SelectedDecision.Should().BeNull();
        result.PolicyGate.Should().Be("Binding 'one' is skipped: Connection 'ib' does not list the account this binding names, or has it turned off. "
            + "No binding for another account, or for the whole connection, is used instead.");
        (await RouteAsync(store, new AccountHealth(), FundTwo, scored: scored)).IsSuccess.Should().BeTrue("the named binding is for the other fund account");
    }

    [Fact]
    public async Task WholeConnectionBindingThatRanksFirst_StillRoutes()
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2") with { Accounts = [new("DU-1", Enabled: false), new("DU-2")] }],
            [Bind("any", null, FundOne) with { Priority = 1 }, Bind("one", "DU-1", FundOne)]);

        (await RouteAsync(store, new AccountHealth(), FundOne)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task NamedBindingOnAConnectionScopedToOtherWork_DoesNotHoldTheRoute()
    {
        var otherWork = Ib("DU-1") with { ConnectionId = "other", Scope = new ProviderConnectionScope(AccountId: FundTwo) };
        var store = await SaveAsync([otherWork, Ib("DU-1", "DU-2")],
            [Bind("elsewhere", "DU-1", FundOne) with { ConnectionId = "other", Target = null, Priority = 1 },
                Bind("two", "DU-2", FundOne)]);

        (await RouteAsync(store, new AccountHealth(), FundOne)).SelectedDecision!.ExternalAccountId.Should().Be("DU-2");
    }

    [Fact]
    public async Task AccountsThatDifferOnlyByCase_KeepTheirOwnHealth()
    {
        var store = await SaveAsync([Ib("DU-a", "DU-A")],
            [Bind("upper", "DU-A", FundOne), Bind("lower", "DU-a", FundOne) with { Priority = 200 }]);

        var result = await RouteAsync(store, new AccountHealth("ib/DU-A"), FundOne);

        result.Candidates.Single(candidate => candidate.ExternalAccountId == "DU-A").IsHealthy.Should().BeFalse();
        result.Candidates.Single(candidate => candidate.ExternalAccountId == "DU-a").IsHealthy.Should().BeTrue();
    }

    [Theory]
    [InlineData(ProviderSafetyMode.SameInstitutionOnly)]
    [InlineData(ProviderSafetyMode.HealthAwareFailover)]
    public async Task BackupWithoutTheAccount_IsRefused(ProviderSafetyMode mode)
    {
        var capability = mode is ProviderSafetyMode.HealthAwareFailover ? ProviderCapabilityKind.HistoricalBars : ProviderCapabilityKind.AccountBalances;
        var store = await SaveAsync([Ib("DU-1", "DU-2"), Ib("DU-1") with { ConnectionId = "backup" }],
            [Bind("two", "DU-2", FundTwo, "backup") with { Capability = capability, SafetyModeOverride = mode }]);

        var result = await RouteAsync(store, new AccountHealth("ib/DU-2"), FundTwo, capability: capability);

        result.Candidates.Should().ContainSingle().Which.ConnectionId.Should().Be("ib");
        result.SkippedCandidates.Should().Contain(reason => reason.StartsWith("Failover refused: Connection 'backup'"));
    }

    [Fact]
    public async Task Saving_ValidatesKeepsMovesAndClearsTheAccount()
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2"), Ib("DU-9") with { ConnectionId = "other" }], []);
        var service = new ProviderBindingService(store);
        var request = new UpdateProviderBindingRequest("two", "AccountBalances", "ib") { ExternalAccountId = " DU-2 " };

        (await service.UpsertAsync(request)).ExternalAccountId.Should().Be("DU-2");
        (await service.UpsertAsync(request with { ExternalAccountId = null, Priority = 5 })).ExternalAccountId.Should().Be("DU-2");
        var unlisted = () => service.UpsertAsync(request with { ExternalAccountId = "DU-7" });
        (await unlisted.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().NotContain("DU-7");
        var orders = () => service.UpsertAsync(request with { ExternalAccountId = null, Capability = "OrderExecution" });
        await orders.Should().ThrowAsync<ArgumentException>();
        var missing = () => service.UpsertAsync(request with { ConnectionId = "missing" });
        await missing.Should().ThrowAsync<ArgumentException>();
        (await service.UpsertAsync(request with { ExternalAccountId = "" })).ExternalAccountId.Should().BeNull();

        await service.UpsertAsync(request);
        (await service.UpsertAsync(request with { ExternalAccountId = null, ConnectionId = "other" })).ExternalAccountId
            .Should().BeNull("the account belonged to the other login");
    }

    [Fact]
    public async Task BindingWhoseAccountWasTurnedOff_CanStillBeDisabled()
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2") with { Accounts = [new("DU-1"), new("DU-2", Enabled: false)] }], [Bind("two", "DU-2", FundTwo)]);

        var saved = await new ProviderBindingService(store).UpsertAsync(new("two", "AccountBalances", "ib", Enabled: false));

        (saved.Enabled, saved.ExternalAccountId).Should().Be((false, "DU-2"));
    }

    [Fact]
    public async Task AccountHealth_UsesTheSharedLoginAndOnlyThatAccountsSyncs()
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2", "DU-3")], []);
        var outcomes = new ProviderConnectionOutcomeStore(store);
        await RecordAsync(outcomes, "DU-1", succeeded: false);
        await RecordAsync(outcomes, "DU-2", succeeded: true);
        IProviderConnectionHealthSource source = new DefaultProviderConnectionHealthSource(store, outcomes);

        (await source.GetConnectionHealthAsync("ib", "ibkr")).IsHealthy.Should().BeFalse();
        (await source.GetAccountHealthAsync("ib", "ibkr", "DU-1")).IsHealthy.Should().BeFalse();
        (await source.GetAccountHealthAsync("ib", "ibkr", "DU-2")).Status.Should().Be("healthy: last sync succeeded");
        (await source.GetAccountHealthAsync("ib", "ibkr", "DU-3")).Score.Should().BeNull("nothing was read for it");
    }

    [Fact]
    public async Task FailedDiscovery_EndsForEveryAccountOnceOneAccountSyncs()
    {
        var store = await SaveAsync([Ib("DU-1", "DU-2", "DU-3")], []);
        var outcomes = new ProviderConnectionOutcomeStore(store);
        IProviderConnectionHealthSource source = new DefaultProviderConnectionHealthSource(store, outcomes);
        var failedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await outcomes.RecordAsync(new ProviderCredentialScope(Tenant, "ib", "DU-1", "paper"),
            new ProviderConnectionOutcome(ProviderConnectionCheck.Discovery, false, failedAt));
        await outcomes.RecordAsync(new ProviderCredentialScope(Tenant, "ib", "DU-2", "paper"),
            new ProviderConnectionOutcome(ProviderConnectionCheck.Sync, true, failedAt.AddMinutes(-1)));
        (await source.GetAccountHealthAsync("ib", "ibkr", "DU-3")).IsHealthy.Should().BeFalse("an earlier sync does not end the failure");

        await RecordAsync(outcomes, "DU-2", succeeded: true);

        var unread = await source.GetAccountHealthAsync("ib", "ibkr", "DU-3");
        (unread.IsHealthy, unread.Status, unread.Score).Should().Be((true, "unknown", (double?)null), "the login works, and nothing was read for this account");
    }

    // ---- Helpers ----

    private static Task RecordAsync(ProviderConnectionOutcomeStore outcomes, string account, bool succeeded)
        => outcomes.RecordAsync(new ProviderCredentialScope(Tenant, "ib", account, "paper"),
            new ProviderConnectionOutcome(ProviderConnectionCheck.Sync, succeeded, DateTimeOffset.UtcNow));

    private static ProviderConnectionConfig Ib(params string[] accounts)
        => new("ib", "ibkr", "IB", ConnectionType: ProviderConnectionType.Brokerage, ConnectionMode: ProviderConnectionMode.ReadOnly,
            InstitutionId: "Synthetic Broker", ExternalAccountId: accounts[0], ProductionReady: true, TenantId: Tenant, CredentialEnvironment: "paper")
        { Accounts = accounts.Select(account => new ProviderConnectionAccountDto(account)).ToArray() };

    private static ProviderBindingConfig Bind(string id, string? account, Guid fundAccount, params string[] backups)
        => new(id, ProviderCapabilityKind.AccountBalances, "ib", new ProviderBindingTarget(AccountId: fundAccount),
            FailoverConnectionIds: backups, SafetyModeOverride: ProviderSafetyMode.SameInstitutionOnly)
        { ExternalAccountId = account };

    private async Task<ConfigStore> SaveAsync(ProviderConnectionConfig[] connections, ProviderBindingConfig[] bindings)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: _root, ProviderConnections: new ProviderConnectionsConfig(Connections: connections, Bindings: bindings,
            Policies: [new("balances", ProviderCapabilityKind.AccountBalances, ProviderSafetyMode.SameInstitutionOnly)])));
        return store;
    }

    private static IProviderFamilyCatalogService Catalog()
    {
        var adapter = Substitute.For<IProviderFamilyAdapter>();
        adapter.SupportsCapability(Arg.Any<ProviderCapabilityKind>()).Returns(true);
        var catalog = Substitute.For<IProviderFamilyCatalogService>();
        catalog.GetFamily(Arg.Any<string>()).Returns(adapter);
        return catalog;
    }

    private static async Task<ProviderConnectionCapabilityRowDto> CapabilityAsync(ConfigStore store, ProviderCapabilityKind capability)
        => (await new ProviderConnectionCapabilityService(store, Catalog()).GetReportsForTenantAsync(Tenant)).Single()
            .Capabilities.Single(row => row.Capability == capability.ToString());

    private static async Task<ProviderRouteResult> RouteAsync(ConfigStore store, AccountHealth health, Guid fundAccount,
        bool tenantScoped = true, bool scored = false, ProviderCapabilityKind capability = ProviderCapabilityKind.AccountBalances,
        bool requireProductionReady = false)
    {
        var router = new ProviderRoutingService(store, health, Catalog());
        var context = new ProviderRouteContext(capability, AccountId: fundAccount, RequireProductionReady: requireProductionReady);
        if (!scored)
            return tenantScoped ? await router.RouteForTenantAsync(context, Tenant) : await router.RouteAsync(context);
        var selector = new BestOfBreedProviderSelector(router, health, store);
        return tenantScoped ? await selector.SelectForTenantAsync(context, Tenant) : await selector.SelectAsync(context);
    }

    private sealed class AccountHealth(params string[] unhealthy) : IProviderConnectionHealthSource
    {
        public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(string connectionId, string providerFamilyId, CancellationToken ct = default)
            => ValueTask.FromResult(Snapshot(connectionId, providerFamilyId, unhealthy.Length == 0));

        public ValueTask<ProviderConnectionHealthSnapshot> GetAccountHealthAsync(
            string connectionId, string providerFamilyId, string externalAccountId, CancellationToken ct = default)
            => ValueTask.FromResult(Snapshot(connectionId, providerFamilyId, !unhealthy.Contains($"{connectionId}/{externalAccountId}")));

        private static ProviderConnectionHealthSnapshot Snapshot(string id, string family, bool healthy)
            => new(id, family, healthy, healthy ? "healthy" : "impaired", healthy ? 100 : 0);
    }
}
