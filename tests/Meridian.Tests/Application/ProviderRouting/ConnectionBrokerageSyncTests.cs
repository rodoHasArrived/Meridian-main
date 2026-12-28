using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.ProviderSdk;
using Meridian.Strategies.Services;
using Meridian.Tests.TestHelpers;
using Meridian.Tests.Ui;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// An operator with two logins at one broker syncs both into their own fund accounts. The tests run
/// the hosted gateway registration, the real vault and the real sync against a stubbed broker that
/// answers by API key, because what they hold is whose keys each read uses.
/// </summary>
[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed class ConnectionBrokerageSyncTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string HostKey = "host-key";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "connection-brokerage-sync", Guid.NewGuid().ToString("N"));
    private readonly BrokerStub _broker = new();

    public ConnectionBrokerageSyncTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(null)]
    [InlineData("fund-1")]
    public async Task TwoLogins_SyncIntoTwoFundAccounts_WithSeparateSnapshots(string? selected)
    {
        await using var host = await HostAsync(selected, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        // This host is composed without provider services, so its shared adapter takes the host's keys.
        _broker.Accounts[HostKey] = ("PA-1", 100m);
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var first = await LinkAsync(host, "fund-1", "PA-1");
        var second = await LinkAsync(host, "fund-2", "PA-2");

        (await SyncAsync(host, first)).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
        (await SyncAsync(host, second)).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);

        var one = (await Sync(host).GetActivityAsync(first))!;
        var two = (await Sync(host).GetActivityAsync(second))!;
        (one.Balance!.Equity, one.Link.ConnectionId, one.Link.ExternalAccountId).Should().Be((100m, "fund-1", "PA-1"));
        (two.Balance!.Equity, two.Link.ConnectionId, two.Link.ExternalAccountId).Should().Be((200m, "fund-2", "PA-2"));
        one.RawSnapshotPath.Should().NotBe(two.RawSnapshotPath);
        _broker.Requests.Select(request => request.Key).Distinct().Should()
            .BeEquivalentTo(selected is null ? ["key-fund-1", "key-fund-2"] : new[] { HostKey, "key-fund-2" });
        _broker.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task OneLoginFails_TheOtherIsUntouched_AndTheFailedOneKeepsItsLastGoodState()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var first = await LinkAsync(host, "fund-1", "PA-1");
        var second = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, first);
        await SyncAsync(host, second);
        var before = await File.ReadAllTextAsync((await Sync(host).GetActivityAsync(first))!.ProjectionPath);

        _broker.Accounts.TryRemove("key-fund-2", out _);
        var failed = await SyncAsync(host, second);

        failed.PortfolioReceived.Should().BeFalse();
        failed.Health.Should().NotBe(WorkstationBrokerageSyncHealth.Healthy);
        (await Sync(host).GetActivityAsync(second))!.Balance!.Equity.Should().Be(200m);
        (await File.ReadAllTextAsync((await Sync(host).GetActivityAsync(first))!.ProjectionPath)).Should().Be(before);
        (await SyncAsync(host, first)).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
    }

    [Fact]
    public async Task PaperAndLiveSideBySide_EachReadsItsOwnBrokerAddress()
    {
        await using var host = await HostAsync("paper", Alpaca("paper", "PA-1"),
            Alpaca("live", "LA-1") with { CredentialEnvironment = "live", ConnectionMode = ProviderConnectionMode.Live });
        _broker.Accounts[HostKey] = ("PA-1", 100m);
        await SaveKeysAsync(host, "live", "LA-1", 900m, "live");
        var paper = await LinkAsync(host, "paper", "PA-1");
        var live = await LinkAsync(host, "live", "LA-1");

        (await SyncAsync(host, paper)).Environment.Should().Be("paper");
        var status = await SyncAsync(host, live);

        status.Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
        status.Environment.Should().Be("live", "the link takes the connection's environment, not the shared adapter's");
        _broker.Requests.Where(request => request.Key == "key-live").Should().OnlyContain(request => request.Host == "api.alpaca.markets");
        _broker.Requests.Where(request => request.Key == HostKey).Should().OnlyContain(request => request.Host == "paper-api.alpaca.markets");
    }

    [Theory]
    [InlineData("other-tenant")]
    [InlineData("no-tenant")]
    [InlineData("disabled")]
    [InlineData("data-only")]
    [InlineData("no-saved-keys")]
    public async Task ConnectionThatMayNotBeRead_NeverReachesTheBroker(string problem)
    {
        var connection = Alpaca("fund-2", "PA-2");
        await using var host = await HostAsync("fund-1", Alpaca("fund-1", "PA-1"), connection);
        _broker.Accounts[HostKey] = ("PA-2", 1m); // Host keys that would work must still not be used.
        if (problem != "no-saved-keys")
            await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        await ChangeAsync(host, problem switch
        {
            "disabled" => connection with { Enabled = false },
            "data-only" => connection with { ConnectionType = ProviderConnectionType.DataVendor },
            _ => connection
        });

        var status = await Sync(host).RunSyncAsync(account,
            passportTenantId: problem switch { "other-tenant" => "tenant-b", "no-tenant" => null, _ => Tenant });

        status.Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        _broker.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SavedKeysReachAnotherAccount_NothingIsRetained()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        _broker.Accounts["key-fund-2"] = ("PA-9", 999m);
        var account = await LinkAsync(host, "fund-2", "PA-2");

        var status = await SyncAsync(host, account);

        (status.PortfolioReceived, status.ActivityReceived).Should().Be((false, false));
        (await Sync(host).GetActivityAsync(account))!.Balance.Should().BeNull();
    }

    [Fact]
    public async Task ConnectionDisabledDuringTheRead_ResultIsDiscarded()
    {
        var connection = Alpaca("fund-2", "PA-2");
        await using var host = await HostAsync(null, connection);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        _broker.OnPositions = () => ChangeAsync(host, connection with { Enabled = false });

        (await SyncAsync(host, account)).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);

        (await Sync(host).GetActivityAsync(account)).Should().BeNull();
    }

    // ---- Discovery ----

    [Fact]
    public async Task Discovery_ReadsEachLinkedLogin_AndOneFailureDoesNotHideTheOther()
    {
        await using var host = await HostAsync("fund-1", Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"), Alpaca("fund-3", "PA-3"));
        _broker.Accounts[HostKey] = ("PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        await SaveKeysAsync(host, "fund-3", "PA-3", 300m);
        await LinkAsync(host, "fund-1", "PA-1");
        await LinkAsync(host, "fund-2", "PA-2");
        await LinkAsync(host, "fund-3", "PA-3");

        var all = await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);
        _broker.Accounts.TryRemove("key-fund-2", out _);
        var oneDown = await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);

        all.IsComplete.Should().BeTrue();
        all.Accounts.Select(account => (account.ConnectionId, account.AccountId))
            .Should().BeEquivalentTo([("fund-1", "PA-1"), ("fund-2", "PA-2"), ("fund-3", "PA-3")]);
        oneDown.IsComplete.Should().BeFalse();
        oneDown.Providers.Select(outcome => (outcome.ConnectionId, outcome.Status)).Should().BeEquivalentTo(
        [
            ("fund-1", BrokerageDiscoveryStatusDto.Success),
            ("fund-2", BrokerageDiscoveryStatusDto.Unavailable),
            ("fund-3", BrokerageDiscoveryStatusDto.Success)
        ]);
        oneDown.Accounts.Select(account => account.AccountId).Should().BeEquivalentTo("PA-1", "PA-3");
    }

    [Fact]
    public async Task Discovery_ForAdministrators_ListsTheTenantsUnlinkedLoginsOnly()
    {
        await using var host = await HostAsync("fund-1", Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"),
            Alpaca("off", "PA-3") with { Enabled = false }, Alpaca("theirs", "PA-4") with { TenantId = "tenant-b" });
        _broker.Accounts[HostKey] = ("PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);

        var accounts = await Sync(host).DiscoverAccountsAsync(Allow, includeUnlinkedAccounts: true, tenantId: Tenant);

        accounts.Select(account => (account.ConnectionId, account.AccountId))
            .Should().BeEquivalentTo([("fund-1", "PA-1"), ("fund-2", "PA-2")]);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("fund-1", false)]
    [InlineData(null, true)]
    public async Task Discovery_ForAConnectionThatNamesItsAccountByUuid_ReturnsTheNameASyncAccepts(string? selected, bool listsSeveral)
    {
        var connection = Alpaca("fund-1", "uuid-PA-1");
        if (listsSeveral)
            connection = connection with { Accounts = [new("uuid-PA-1"), new("uuid-PA-2")] };
        await using var host = await HostAsync(selected, connection);
        await SaveKeysAsync(host, "fund-1", "uuid-PA-1", 100m);
        // The broker lists the account by its number and gives the UUID only as another name for it.
        _broker.Accounts[selected is null ? "key-fund-1" : HostKey] = ("PA-1", 100m);

        var row = (await Sync(host).DiscoverAccountsAsync(Allow, includeUnlinkedAccounts: true, tenantId: Tenant))
            .Should().ContainSingle().Which;

        row.ConnectionId.Should().Be("fund-1");
        row.AccountId.Should().Be("PA-1");
        row.ConfiguredAccountId.Should().Be("uuid-PA-1");
        row.AccountIds.Should().BeEquivalentTo("PA-1", "uuid-PA-1");
        (await SyncAsync(host, await LinkAsync(host, "fund-1", row.AccountId))).Health.Should().Be(WorkstationBrokerageSyncHealth.Failed);
        (await SyncAsync(host, await LinkAsync(host, "fund-1", row.ConfiguredAccountId!))).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_WhereASyncAcceptsEitherName_ReturnsBoth(bool connectionListsBoth)
    {
        await using var host = connectionListsBoth
            ? await HostAsync(null, Alpaca("fund-1", "PA-1") with { Accounts = [new("PA-1"), new("uuid-PA-1")] })
            : await HostAsync(null);
        if (connectionListsBoth)
            await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        else
            _broker.Accounts[HostKey] = ("PA-1", 100m);

        var row = (await Sync(host).DiscoverAccountsAsync(Allow, includeUnlinkedAccounts: true, tenantId: Tenant))
            .Should().ContainSingle().Which;

        row.ConfiguredAccountId.Should().Be(connectionListsBoth ? "PA-1" : null);
        row.AccountIds.Should().BeEquivalentTo("PA-1", "uuid-PA-1");
        foreach (var name in row.AccountIds!)
            (await SyncAsync(host, await LinkAsync(host, row.ConnectionId, name))).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy);
    }

    [Fact]
    public async Task Discovery_AnotherTenantOrUnauthorizedLinks_ReadNoLogin()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        await LinkAsync(host, "fund-2", "PA-2");

        var otherTenant = await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, "tenant-b");
        var unauthorized = await Sync(host).DiscoverAccountDiagnosticsAsync(
            (_, _) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), Tenant);

        otherTenant.Providers.Should().ContainSingle().Which.Status.Should().Be(BrokerageDiscoveryStatusDto.Unavailable);
        otherTenant.Accounts.Should().BeEmpty();
        unauthorized.Providers.Should().BeEmpty();
        _broker.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_SavedKeysReachAnotherAccount_ListsNothing()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        _broker.Accounts["key-fund-2"] = ("PA-9", 999m);
        await LinkAsync(host, "fund-2", "PA-2");

        var discovery = await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);

        discovery.Accounts.Should().BeEmpty();
        discovery.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task Orders_StillHaveOneGateway_WithTheHostsKeys()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        var before = host.GetRequiredKeyedService<IBrokerageGateway>("alpaca");

        await SyncAsync(host, account);

        host.GetRequiredKeyedService<IBrokerageGateway>("alpaca").Should().BeSameAs(before)
            .And.BeSameAs(host.GetRequiredService<AlpacaBrokerageGateway>());
        before.IsConnected.Should().BeFalse();
        host.GetRequiredService<IConnectionBrokerageSyncSource>().Supports("ibkr").Should().BeFalse();
    }

    // ---- Connection health ----

    [Fact]
    public async Task FailedSync_ImpairsThatConnectionAlone_WithTheFailureKindAndTime()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"), Alpaca("unused", "PA-3"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var first = await LinkAsync(host, "fund-1", "PA-1");
        var second = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, first);
        await SyncAsync(host, second);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");

        _broker.Accounts.TryRemove("key-fund-2", out _);
        var before = DateTimeOffset.UtcNow;
        await SyncAsync(host, second);

        var failed = await HealthAsync(host, "fund-2");
        (failed.IsHealthy, failed.Status).Should().Be((false, "impaired: last sync failed (Unauthorized)"));
        failed.CheckedAt.Should().BeOnOrAfter(before);
        (await HealthAsync(host, "fund-1")).IsHealthy.Should().BeTrue();
        (await HealthAsync(host, "fund-1")).IsKnown.Should().BeTrue();
        (await HealthAsync(host, "unused")).IsKnown.Should().BeFalse("nothing has been read with that login");

        // The trust read a client sees, from a host that starts later on the same files.
        var store = host.GetRequiredService<ConfigStore>();
        var trust = await new ProviderTrustScoringService(store,
                new DefaultProviderConnectionHealthSource(store, new ProviderConnectionOutcomeStore(store)))
            .GetTrustSnapshotsForTenantAsync(Tenant);
        trust.Where(snapshot => !snapshot.IsHealthy).Should().ContainSingle().Which.Should().Match<Meridian.Contracts.Api.ProviderTrustSnapshotDto>(
            snapshot => snapshot.ConnectionId == "fund-2" && snapshot.HealthStatus == failed.Status && snapshot.HealthCheckedAt == failed.CheckedAt);
        trust.Single(snapshot => snapshot.ConnectionId == "unused").HealthCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task FailedSync_IsClearedByALaterSync_NotByATestOrDiscovery()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        var account = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("impaired: last sync failed (CredentialMissing)");

        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        await RecordTestAsync(host, "fund-2", "PA-2", success: true);
        await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("impaired: last sync failed (CredentialMissing)");

        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");
    }

    [Fact]
    public async Task FailedTestOrDiscovery_ImpairsTheConnection_UntilASyncSucceeds()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        await LinkAsync(host, "fund-1", "PA-1");
        var account = await LinkAsync(host, "fund-2", "PA-2");

        await RecordTestAsync(host, "fund-2", "PA-2", success: false);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("impaired: last test failed");

        _broker.Accounts.TryRemove("key-fund-2", out _);
        await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("impaired: last discovery failed (Unavailable)");
        (await HealthAsync(host, "fund-1")).Status.Should().Be("healthy: last discovery succeeded");

        _broker.Accounts["key-fund-2"] = ("PA-2", 200m);
        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task RefusedOrDiscardedReads_SayNothingAboutTheConnection()
    {
        var connection = Alpaca("fund-2", "PA-2");
        await using var host = await HostAsync(null, connection);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");

        await Sync(host).RunSyncAsync(account, passportTenantId: "tenant-b");
        await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, "tenant-b");
        _broker.OnPositions = () => ChangeAsync(host, connection with { Enabled = false });
        await SyncAsync(host, account);

        (await HealthAsync(host, "fund-2")).IsKnown.Should().BeFalse();
    }

    [Fact]
    public async Task Outcome_IsNotCarriedToAnotherOwnerOfTheConnectionId()
    {
        var connection = Alpaca("fund-2", "PA-2");
        await using var host = await HostAsync(null, connection);
        await SyncAsync(host, await LinkAsync(host, "fund-2", "PA-2"));
        (await HealthAsync(host, "fund-2")).IsHealthy.Should().BeFalse();

        await ChangeAsync(host, connection with { TenantId = "tenant-b" });
        (await HealthAsync(host, "fund-2")).IsKnown.Should().BeFalse();
        await ChangeAsync(host, connection with { ExternalAccountId = "PA-9" });
        (await HealthAsync(host, "fund-2")).IsKnown.Should().BeFalse();
    }

    [Fact]
    public async Task FailedSync_BlocksThatConnectionOnly_WhereThePolicyForbidsFailover()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        var account = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, account);
        var store = host.GetRequiredService<ConfigStore>();
        var source = host.GetRequiredService<IProviderConnectionHealthSource>();

        foreach (var (id, routed) in new[] { ("fund-1", true), ("fund-2", false) })
        {
            await store.UpdateRequiredAsync(config => (config with
            {
                ProviderConnections = config.ProviderConnections! with
                {
                    Bindings = [new ProviderBindingConfig("balances", ProviderCapabilityKind.AccountBalances, id,
                        SafetyModeOverride: ProviderSafetyMode.NoAutomaticFailover)]
                }
            }, true));
            var result = await new ProviderRoutingService(store, source, NSubstitute.Substitute.For<IProviderFamilyCatalogService>())
                .RouteForTenantAsync(new ProviderRouteContext(ProviderCapabilityKind.AccountBalances), Tenant);
            result.IsSuccess.Should().Be(routed, string.Join("; ", result.SkippedCandidates.Append(result.PolicyGate)));
        }
    }

    [Fact]
    public async Task DamagedOutcomeFile_ReadsAsUnknown_AndTheNextSyncReplacesIt()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, account);
        await File.WriteAllTextAsync(Path.Combine(_root, "_status", "connection-outcomes.json"), "[{");

        (await HealthAsync(host, "fund-2")).IsKnown.Should().BeFalse();
        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");
    }

    [Fact]
    public async Task UnreadableOutcomeFile_IsNeverReplaced_SoOtherConnectionsKeepTheirs()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var first = await LinkAsync(host, "fund-1", "PA-1");
        var second = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, first);
        var path = Path.Combine(_root, "_status", "connection-outcomes.json");
        var before = await File.ReadAllTextAsync(path);

        // Another process holds the file for a moment, as a backup or virus scanner does.
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (await SyncAsync(host, second)).Health.Should().Be(WorkstationBrokerageSyncHealth.Healthy, "health evidence is secondary");
            (await HealthAsync(host, "fund-1")).IsKnown.Should().BeFalse();
        }

        (await File.ReadAllTextAsync(path)).Should().Be(before);
        (await HealthAsync(host, "fund-1")).Status.Should().Be("impaired: last sync failed (CredentialMissing)");
        await SyncAsync(host, second);
        (await HealthAsync(host, "fund-1")).IsHealthy.Should().BeFalse();
        (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Success_StopsCounting_WhenItsCredentialsAreReplacedOrDeleted(bool replace)
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        await SyncAsync(host, await LinkAsync(host, "fund-1", "PA-1"));
        var account = await LinkAsync(host, "fund-2", "PA-2");
        // The sync's success had cleared this failure, so it must not come back with the new keys.
        _broker.Accounts.TryRemove("key-fund-2", out _);
        await Sync(host).DiscoverAccountDiagnosticsAsync(Allow, Tenant);
        _broker.Accounts["key-fund-2"] = ("PA-2", 200m);
        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");

        if (replace)
            await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        else
            await host.GetRequiredService<IScopedProviderCredentialStore>()
                .DeleteScopedAsync("alpaca", new ProviderCredentialScope(Tenant, "fund-2", "PA-2", "paper"));

        (await HealthAsync(host, "fund-2")).IsKnown.Should().BeFalse("nothing has been read with the saved credentials");
        (await HealthAsync(host, "fund-1")).Status.Should().StartWith("healthy", "its credentials did not change");
        if (replace)
        {
            await SyncAsync(host, account);
            (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");
        }
    }

    [Fact]
    public async Task SuccessWithCredentialsReplacedDuringTheSync_DoesNotCountForTheNewOnes()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        _broker.OnPositions = () => SaveKeysAsync(host, "fund-2", "PA-2", 200m);

        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).IsKnown.Should().BeFalse();

        _broker.OnPositions = null;
        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("healthy: last sync succeeded");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-5, false)]
    public async Task RetainedOutcomeWithoutACredentialId_IsJudgedByWhenTheCredentialsWereSaved(int minutes, bool counts)
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        await host.GetRequiredService<ProviderConnectionOutcomeStore>().RecordAsync(
            new ProviderCredentialScope(Tenant, "fund-2", "PA-2", "paper"),
            new ProviderConnectionOutcome(ProviderConnectionCheck.Sync, true, DateTimeOffset.UtcNow.AddMinutes(minutes)));

        (await HealthAsync(host, "fund-2")).IsKnown.Should().Be(counts);
    }

    [Fact]
    public async Task LocalActivityFileFault_SaysNothingAboutTheConnection()
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        await SyncAsync(host, account);
        var healthy = await HealthAsync(host, "fund-2");
        healthy.Status.Should().Be("healthy: last sync succeeded");
        var checkpoint = Directory.GetFiles(Path.Combine(_root, "sync", "activity-inbox"), "checkpoint.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(checkpoint, "null");

        var status = await SyncAsync(host, account);

        status.Warnings.Should().Contain(warning => warning.StartsWith("Activity snapshot failed"));
        (await HealthAsync(host, "fund-2")).Should().Be(healthy, "the damaged file is ours, not the broker's");

        // A broker failure in the same sync still counts.
        _broker.Accounts.TryRemove("key-fund-2", out _);
        await SyncAsync(host, account);
        (await HealthAsync(host, "fund-2")).Status.Should().Be("impaired: last sync failed (Unauthorized)");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ProviderUnavailable")]
    [InlineData(HttpStatusCode.OK, null)]
    public async Task ActivityReadTheBrokerFailed_StillImpairsTheConnection(HttpStatusCode code, string? kind)
    {
        await using var host = await HostAsync(null, Alpaca("fund-2", "PA-2"));
        await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        var account = await LinkAsync(host, "fund-2", "PA-2");
        _broker.OnActivities = () => new HttpResponseMessage(code) { Content = new StringContent("not json", Encoding.UTF8, "application/json") };

        await SyncAsync(host, account);

        var health = await HealthAsync(host, "fund-2");
        health.IsHealthy.Should().BeFalse();
        health.Status.Should().StartWith("impaired: last sync failed");
        if (kind is not null)
            health.Status.Should().Contain(kind);
    }

    [Theory]
    [InlineData("own-keys", ProviderConnectionAccountDiscoveryStatus.Found)]
    [InlineData("no-saved-keys", ProviderConnectionAccountDiscoveryStatus.NotReadable)]
    [InlineData("another-accounts-keys", ProviderConnectionAccountDiscoveryStatus.DifferentLogin)]
    public async Task FindingAConnectionsAccounts_UsesOnlyItsOwnSavedKeys(string keys, ProviderConnectionAccountDiscoveryStatus expected)
    {
        await using var host = await HostAsync("fund-1", Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        _broker.Accounts[HostKey] = ("PA-2", 1m); // Host keys that would work must still not be used.
        if (keys != "no-saved-keys")
            await SaveKeysAsync(host, "fund-2", "PA-2", 200m);
        if (keys == "another-accounts-keys")
            _broker.Accounts["key-fund-2"] = ("PA-7", 700m);

        var found = (await Sync(host).DiscoverConnectionAccountsAsync("fund-2", Tenant))!;

        found.Status.Should().Be(expected);
        found.Accounts.Should().ContainSingle().Which.ExternalAccountId.Should().Be("PA-2", "another login's account is never offered");
        _broker.Requests.Should().NotContain(request => request.Key == HostKey);
    }

    // ---- Helpers ----

    [Theory]
    [InlineData(null)]
    [InlineData("fund-1")]
    public async Task ScheduledThreeWayRefresh_ReadsAnOwnedConnection_AsItsOwner(string? selected)
    {
        await using var host = await HostAsync(selected, Alpaca("fund-1", "PA-1"));
        _broker.Accounts[HostKey] = ("PA-1", 100m);
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        var account = await LinkAsync(host, "fund-1", "PA-1");
        var log = new RecordingLogger<ThreeWayReconciliationScheduleRunner>();

        await RefreshOnScheduleAsync(host, account, Tenant, log);

        (await Sync(host).GetStatusAsync(account)).LastSuccessfulSyncAt.Should().NotBeNull();
        _broker.Requests.Should().NotBeEmpty();
        log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task ScheduledThreeWayRefresh_SyncsUnderTheRetainedOwner_NotTheSchedulesSpelling()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        var account = await LinkAsync(host, "fund-1", "PA-1");
        var log = new RecordingLogger<ThreeWayReconciliationScheduleRunner>();

        await RefreshOnScheduleAsync(host, account, Tenant, log, scheduledTenant: " TENANT-A ", scheduledCompany: "COMPANY");

        log.Entries.Should().BeEmpty();
        // The household view compares this stamp exactly, so another spelling would hide the account.
        var stamp = (await Sync(host).GetActivityAsync(account))!.AmountPassportSnapshot!.Scope;
        stamp.TenantId.Should().Be(Tenant);
        stamp.CompanyId.Should().Be("company");
    }

    [Fact]
    public async Task ScheduledThreeWayRefresh_ThatIsRefused_SaysSoWithoutTheBrokerAccountNumber()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        var account = await LinkAsync(host, "fund-1", "PA-1");
        var log = new RecordingLogger<ThreeWayReconciliationScheduleRunner>();

        await RefreshOnScheduleAsync(host, account, "tenant-b", log);

        _broker.Requests.Should().BeEmpty();
        log.Entries.Should().ContainSingle().Which.Message.Should().Contain("Failed").And.NotContain("PA-1").And.NotContain(account.ToString());
    }

    [Fact]
    public async Task DailyComparison_RefreshesAnOldBrokerReportOnce_AndLeavesAFreshOneAlone()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        var account = await LinkAsync(host, "fund-1", "PA-1");
        var target = new ProviderLedgerDailyReconciliationTarget(Tenant, "company", Guid.NewGuid().ToString(), account);

        (await RefreshDailyAsync(host, target)).Should().BeTrue();
        var requests = _broker.Requests.Count;
        requests.Should().BePositive();
        (await RefreshDailyAsync(host, target)).Should().BeTrue();

        _broker.Requests.Should().HaveCount(requests);
    }

    [Fact]
    public async Task DailyComparison_UsesTheTargetsOwnAgeLimit_NotTheHostsShorterOne()
    {
        await using var host = await HostAsync(null);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var feed = new ActivityOnlyFeed();
        var sync = new BrokeragePortfolioSyncService(host.GetRequiredService<BrokeragePortfolioSyncOptions>(), [], [], [feed],
            new ServicesWithClock(host, clock), NullLogger<BrokeragePortfolioSyncService>.Instance);
        var account = await LinkAsync(host, null, "DC-1", sync, feed.ProviderId);
        var target = new ProviderLedgerDailyReconciliationTarget(Tenant, "company", Guid.NewGuid().ToString(), account, ProviderStaleAfterMinutes: 120);
        Task<bool> RefreshAsync() => ProviderLedgerDailyReconciliationWorker.RefreshBrokerAsync(sync, target, Tenant, "company", null, CancellationToken.None);
        (await RefreshAsync()).Should().BeTrue();

        clock.Advance(TimeSpan.FromMinutes(90));
        feed.Fails = true;
        (await sync.GetStatusAsync(account)).IsStale.Should().BeTrue("the host's limit is one hour");
        (await RefreshAsync()).Should().BeTrue();
        feed.Reads.Should().Be(1, "the target accepts a report up to two hours old");
        (await sync.GetActivityAsync(account))!.Status.IsStale.Should().BeFalse("a failed read would have marked a usable report stale");

        clock.Advance(TimeSpan.FromMinutes(31));
        (await RefreshAsync()).Should().BeFalse("the report is now older than the target allows");
        feed.Reads.Should().Be(2);
        (await sync.GetActivityAsync(account))!.Status.IsStale.Should().BeTrue("the failed read kept the old activity");
    }

    [Fact]
    public async Task DailyComparison_FailedRefreshIsReportedAsNotRefreshed_AndAnUnlinkedAccountNeedsNone()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        var account = await LinkAsync(host, "fund-1", "PA-1");
        _broker.Accounts.Clear();
        var log = new RecordingLogger<ProviderLedgerDailyReconciliationWorker>();

        (await RefreshDailyAsync(host, new(Tenant, "company", Guid.NewGuid().ToString(), account), log)).Should().BeFalse();
        log.Entries.Should().ContainSingle().Which.Message.Should().NotContain("PA-1");
        (await RefreshDailyAsync(host, new(Tenant, "company", Guid.NewGuid().ToString(), Guid.NewGuid()))).Should().BeTrue();
    }

    [Fact]
    public async Task DailyComparison_ReadsAgainARecentReportThatHasNoPortfolio()
    {
        await using var host = await HostAsync(null, Alpaca("fund-1", "PA-1"));
        await SaveKeysAsync(host, "fund-1", "PA-1", 100m);
        var account = await LinkAsync(host, "fund-1", "PA-1");
        _broker.OnPositions = () => throw new HttpRequestException("Synthetic portfolio failure.");
        var first = await SyncAsync(host, account);
        first.PortfolioReceived.Should().BeFalse();
        first.LastSuccessfulSyncAt.Should().NotBeNull("the activity read succeeded");
        first.IsStale.Should().BeFalse();
        (await RefreshDailyAsync(host, new(Tenant, "company", Guid.NewGuid().ToString(), account)))
            .Should().BeFalse("this broker reports a portfolio, so its activity alone is not a refresh");
        _broker.OnPositions = null;

        (await RefreshDailyAsync(host, new(Tenant, "company", Guid.NewGuid().ToString(), account))).Should().BeTrue();

        (await Sync(host).GetActivityAsync(account))!.Balance!.Equity.Should().Be(100m);
    }

    [Fact]
    public async Task DailyComparison_TakesTheActivityOfABrokerThatNeverReportsAPortfolioAsRefreshed()
    {
        await using var host = await HostAsync(null);
        var feed = new ActivityOnlyFeed { Fails = true };
        var sync = new BrokeragePortfolioSyncService(host.GetRequiredService<BrokeragePortfolioSyncOptions>(), [], [], [feed], host,
            NullLogger<BrokeragePortfolioSyncService>.Instance);
        var account = Guid.NewGuid();
        await host.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(account,
            AccountTypeDto.Brokerage, "OPS-1", "Synthetic account", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
        (await sync.LinkAccountAsync(account, new(feed.ProviderId, "DC-1"), tenantId: Tenant)).Should().NotBeNull();
        Task<bool> RefreshAsync() => ProviderLedgerDailyReconciliationWorker.RefreshBrokerAsync(sync,
            new(Tenant, "company", Guid.NewGuid().ToString(), account), Tenant, "company", null, CancellationToken.None);

        (await RefreshAsync()).Should().BeFalse("the activity read failed");
        feed.Fails = false;
        (await RefreshAsync()).Should().BeTrue();
        (await sync.GetStatusAsync(account)).PortfolioReceived.Should().BeFalse();
        (await RefreshAsync()).Should().BeTrue();

        feed.Reads.Should().Be(2, "the second good attempt finds a report that is still new enough");
    }

    [Fact]
    public async Task DailyComparison_DoesNotSyncAnAccountAgainstAGuessedBrokerAccount()
    {
        await using var host = await HostAsync(null);
        // Even a guess the host's own login would answer is not a link anyone made.
        _broker.Accounts[HostKey] = ("OPS-1", 100m);
        var account = Guid.NewGuid();
        await host.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(account,
            AccountTypeDto.Brokerage, "OPS-1", "Synthetic account", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
        (await Sync(host).GetStatusAsync(account)).IsLinked.Should().BeTrue("status infers a broker account from the account code");

        (await RefreshDailyAsync(host, new(Tenant, "company", Guid.NewGuid().ToString(), account))).Should().BeTrue();

        _broker.Requests.Should().BeEmpty();
        (await Sync(host).GetStatusAsync(account)).LastAttemptedSyncAt.Should().BeNull();
    }

    private static Task<bool> RefreshDailyAsync(IServiceProvider host, ProviderLedgerDailyReconciliationTarget target,
        Microsoft.Extensions.Logging.ILogger? log = null)
        => ProviderLedgerDailyReconciliationWorker.RefreshBrokerAsync(Sync(host), target, target.TenantId, target.CompanyId, log, CancellationToken.None);

    private async Task RefreshOnScheduleAsync(IServiceProvider host, Guid account, string tenant,
        RecordingLogger<ThreeWayReconciliationScheduleRunner> log, string? scheduledTenant = null, string scheduledCompany = "company")
    {
        var scope = new ThreeWayReconciliationScopeDto(tenant, "company", "fund", Guid.NewGuid(), account, Guid.NewGuid(), Guid.NewGuid(), "USD");
        var reader = NSubstitute.Substitute.For<IThreeWayReconciliationSourceReader>();
        NSubstitute.SubstituteExtensions.ReturnsForAnyArgs(reader.AuthorizeAsync(default, default!, default, default), scope);
        var options = new ThreeWayReconciliationOptions
        {
            RootDirectory = Path.Combine(_root, "three-way"),
            BrokerRefreshInterval = TimeSpan.FromMinutes(15),
            DailyRunAfterUtc = new(23, 59),
            Schedules = [new(scheduledTenant ?? tenant, scheduledCompany, account, scope.LedgerBookId, scope.AccountingPeriodId, true)]
        };
        var runs = new ThreeWayReconciliationService(reader, new FileThreeWayReconciliationEvidenceStore(options),
            new FileReconciliationBreakQueueRepository(options.RootDirectory, NullLogger<FileReconciliationBreakQueueRepository>.Instance), options, TimeProvider.System);
        await new ThreeWayReconciliationScheduleRunner(reader, runs, options, log, Sync(host))
            .RunDueAsync(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    }

    private static Task<ProviderConnectionHealthSnapshot> HealthAsync(IServiceProvider host, string connectionId)
        => host.GetRequiredService<IProviderConnectionHealthSource>().GetConnectionHealthAsync(connectionId, "alpaca").AsTask();

    private static async Task RecordTestAsync(IServiceProvider host, string connectionId, string account, bool success)
    {
        var vault = host.GetRequiredService<IScopedProviderCredentialStore>();
        var scope = new ProviderCredentialScope(Tenant, connectionId, account, "paper");
        await vault.RecordScopedVerificationAsync(new ProviderCredentialVerificationUpdate("alpaca", success,
            success ? null : "Synthetic failure.", VerifiedAt: DateTimeOffset.UtcNow)
        { ExpectedCredentialGeneration = (await vault.ReadScopedAsync("alpaca", scope))!.CredentialGeneration }, scope);
    }

    private static Task<IReadOnlySet<Guid>> Allow(IReadOnlyCollection<Guid> accounts, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<Guid>>(accounts.ToHashSet());

    private static BrokeragePortfolioSyncService Sync(IServiceProvider host) => host.GetRequiredService<BrokeragePortfolioSyncService>();

    private static Task<WorkstationBrokerageSyncStatusDto> SyncAsync(IServiceProvider host, Guid account)
        => Sync(host).RunSyncAsync(account, passportTenantId: Tenant);

    private static async Task<Guid> LinkAsync(IServiceProvider host, string? connectionId, string externalAccountId,
        BrokeragePortfolioSyncService? sync = null, string providerId = "alpaca")
    {
        var id = Guid.NewGuid();
        await host.GetRequiredService<IFundAccountService>().CreateAccountAsync(new CreateAccountRequest(id,
            AccountTypeDto.Brokerage, id.ToString("N"), "Synthetic account", "USD", DateTimeOffset.UtcNow.AddDays(-10), "tests"));
        (await (sync ?? Sync(host)).LinkAccountAsync(id, new(providerId, externalAccountId, ConnectionId: connectionId), tenantId: Tenant))
            .Should().NotBeNull();
        return id;
    }

    private async Task SaveKeysAsync(IServiceProvider host, string connectionId, string account, decimal equity, string environment = "paper")
    {
        _broker.Accounts[$"key-{connectionId}"] = (account, equity);
        await host.GetRequiredService<IScopedProviderCredentialStore>().SaveScopedAsync(
            new ProviderCredentialSaveRequest("alpaca", new Dictionary<string, string?>
            {
                ["KeyId"] = $"key-{connectionId}",
                ["SecretKey"] = "synthetic-secret"
            }, environment), new ProviderCredentialScope(Tenant, connectionId, account, environment));
    }

    private static Task ChangeAsync(IServiceProvider host, ProviderConnectionConfig changed)
        => host.GetRequiredService<ConfigStore>().UpdateRequiredAsync(config => (config with
        {
            ProviderConnections = config.ProviderConnections! with
            {
                Connections = config.ProviderConnections.Connections!
                    .Select(connection => connection.ConnectionId == changed.ConnectionId ? changed : connection).ToArray()
            }
        }, true));

    private async Task<ServiceProvider> HostAsync(string? selected, params ProviderConnectionConfig[] connections)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: _root, ProviderConnections: new ProviderConnectionsConfig(Connections: connections)));
        var vault = new FileProviderCredentialStore(_root);
        if (selected is not null)
            await new ProviderRuntimeCredentialService(store, vault).BindAsync("alpaca", selected, Tenant);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton<IScopedProviderCredentialStore>(vault);
        // A separate service, so the selection reads as made before this host started.
        services.AddSingleton(new ProviderRuntimeCredentialService(store, vault));
        services.AddSingleton<IHttpClientFactory>(_broker);
        services.AddSingleton<IFundAccountService, InMemoryFundAccountService>();
        services.AddSingleton(sp => new AlpacaBrokerageGateway(sp.GetRequiredService<IHttpClientFactory>(), new AlpacaOptions(),
            NullLogger<AlpacaBrokerageGateway>.Instance, credentials: new(HostKey, "synthetic-secret", "paper", true)));
        services.AddHostedBrokerageGateways();
        services.AddSingleton(new BrokeragePortfolioSyncOptions(Path.Combine(_root, "sync"), TimeSpan.FromHours(1), "alpaca"));
        services.AddSingleton<ProviderConnectionOutcomeStore>();
        services.AddSingleton<IProviderConnectionHealthSource, DefaultProviderConnectionHealthSource>();
        services.AddSingleton<BrokeragePortfolioSyncService>();
        return services.BuildServiceProvider();
    }

    private static ProviderConnectionConfig Alpaca(string id, string account)
        => new(id, "alpaca", id, ConnectionType: ProviderConnectionType.Brokerage, ConnectionMode: ProviderConnectionMode.Paper,
            ExternalAccountId: account, TenantId: Tenant, CredentialEnvironment: "paper");

    private sealed class ServicesWithClock(IServiceProvider inner, TimeProvider clock) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(TimeProvider) ? clock : inner.GetService(serviceType);
    }

    /// <summary>Reports orders and fills but no portfolio, as a FIX drop copy does.</summary>
    private sealed class ActivityOnlyFeed : IBrokerageActivitySync
    {
        public string ProviderId => "fix-drop-copy";
        public bool Fails { get; set; }
        public int Reads { get; private set; }

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
        {
            Reads++;
            return Fails
                ? throw new HttpRequestException("Synthetic activity failure.")
                : Task.FromResult(new BrokerageActivitySnapshotDto(ProviderId, externalAccountId, DateTimeOffset.UtcNow, [], [],
                    [new BrokerageCashTransactionDto("cash-1", "deposit", 10m, "USD", DateTimeOffset.UtcNow.AddDays(-1))]));
        }
    }

    /// <summary>Answers for the account the API key belongs to; an unknown key is refused.</summary>
    private sealed class BrokerStub : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentDictionary<string, (string Account, decimal Equity)> Accounts { get; } = new();
        public ConcurrentQueue<(string Key, string Host, HttpMethod Method)> Requests { get; } = new();
        public Func<Task>? OnPositions { get; set; }
        public Func<HttpResponseMessage>? OnActivities { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.Headers.GetValues("APCA-API-KEY-ID").Single();
            Requests.Enqueue((key, request.RequestUri!.Host, request.Method));
            if (!Accounts.TryGetValue(key, out var account))
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/v2/positions" && OnPositions is { } change)
                await change();
            if (path.StartsWith("/v2/account/activities", StringComparison.Ordinal) && OnActivities is { } activities)
                return activities();
            var equity = account.Equity.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var body = path == "/v2/account"
                ? $$"""{"id":"uuid-{{account.Account}}","account_number":"{{account.Account}}","status":"ACTIVE","currency":"USD","cash":"{{equity}}","equity":"{{equity}}","buying_power":"{{equity}}","trading_blocked":false,"account_blocked":false,"transfers_blocked":false}"""
                : "[]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
