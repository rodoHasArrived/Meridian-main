using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.ProviderSdk;
using Meridian.Tests.Ui;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// The host shares one adapter per provider family. An operator with two logins at one broker, or a
/// paper and a live connection, must be able to see which one the running host uses. The host
/// tests run the hosted gateway registration with a stubbed broker, because what they hold is how
/// the real sync and order paths choose an adapter.
/// </summary>
[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed class ProviderConnectionRuntimeTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "provider-connection-runtime", Guid.NewGuid().ToString("N"));

    public ProviderConnectionRuntimeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- The running host ----

    [Fact]
    public async Task Host_TwoLoginsAtOneBroker_ExactlyOneIsServedOnEachPath()
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await using var host = Host(accountNumber: "PA-1", LiveOrdersTo("alpaca"));
        await host.GetRequiredService<AlpacaBrokerageGateway>().ConnectAsync();

        var reports = await ReportAsync(store, host);

        PathOf(reports, "fund-1", "AccountSync").State.Should().Be("Serving");
        PathOf(reports, "fund-1", "OrderRouting").State.Should().Be("Serving");
        // Sync signs in to the second login with its own keys, but nothing running proves whose they are.
        PathOf(reports, "fund-2", "AccountSync").State.Should().Be("NotConfirmed");
        PathOf(reports, "fund-2", "AccountSync").Reason.Should().Contain("own saved credentials");
        PathOf(reports, "fund-2", "OrderRouting").State.Should().Be("ConfiguredNotServed");
    }

    // The selection and the running gateway can disagree, for example when the stored keys belong to
    // another account. Here the selection says fund-2 and the gateway's keys reach fund-1's account: sync must not read as served, and orders
    // really do go to fund-1.
    [Fact]
    public async Task Host_SelectionAndGatewayKeysDisagree_OrdersFollowTheAccountTheGatewayReached()
    {
        var store = await SaveAsync(selected: "fund-2", Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        await using var host = Host(accountNumber: "PA-1", LiveOrdersTo("alpaca"));
        await host.GetRequiredService<AlpacaBrokerageGateway>().ConnectAsync();

        var reports = await ReportAsync(store, host);

        PathOf(reports, "fund-2", "AccountSync").State.Should().Be("ConfiguredNotServed");
        PathOf(reports, "fund-2", "AccountSync").Reason.Should().Contain("a different account");
        PathOf(reports, "fund-2", "OrderRouting").State.Should().Be("ConfiguredNotServed");
        PathOf(reports, "fund-1", "AccountSync").State.Should().Be("NotConfirmed");
        PathOf(reports, "fund-1", "OrderRouting").State.Should().Be("Serving");
    }

    // Where a broker's sync cannot be opened per connection, the selection still excludes the rest.
    [Fact]
    public async Task Sync_OneLoginPerProvider_NamesTheConnectionThatHasIt()
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));

        var sync = PathOf(await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same)), "fund-2", "AccountSync");

        sync.State.Should().Be("ConfiguredNotServed");
        sync.Reason.Should().Contain("'fund-1'");
    }

    [Theory]
    [InlineData(false, ProviderConnectionType.Brokerage, "PA-1")]
    [InlineData(true, ProviderConnectionType.Brokerage, null)]
    public async Task Sync_OwnLoginThatSyncWouldRefuse_IsNotServed(bool enabled, ProviderConnectionType type, string? account)
    {
        var store = await SaveAsync(selected: null,
            Alpaca("fund-1", account!) with { Enabled = enabled, ConnectionType = type });
        await using var host = Host(accountNumber: "PA-1", LiveOrdersTo("alpaca"));

        PathOf(await ReportAsync(store, host), "fund-1", "AccountSync").State.Should().Be("ConfiguredNotServed");
    }

    [Fact]
    public async Task Host_PaperAndLivePair_TheLiveConnectionIsNotServedByAPaperGateway()
    {
        var store = await SaveAsync(selected: "live",
            Alpaca("paper", "PA-1"),
            Alpaca("live", "LA-1") with { CredentialEnvironment = "live", ConnectionMode = ProviderConnectionMode.Live });
        await using var host = Host(accountNumber: "PA-1", LiveOrdersTo("alpaca"));

        var reports = await ReportAsync(store, host);

        foreach (var path in new[] { "AccountSync", "OrderRouting" })
        {
            PathOf(reports, "live", path).State.Should().Be("ConfiguredNotServed");
            PathOf(reports, "live", path).Reason.Should().Contain("'paper'").And.Contain("'live'");
        }
    }

    [Fact]
    public async Task Host_NotConnected_NeverClaimsServing()
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"));
        await using var host = Host(accountNumber: "PA-1", LiveOrdersTo("alpaca"));

        var reports = await ReportAsync(store, host);

        PathOf(reports, "fund-1", "AccountSync").State.Should().Be("NotConfirmed");
        PathOf(reports, "fund-1", "OrderRouting").State.Should().Be("NotConfirmed");
        host.GetRequiredService<AlpacaBrokerageGateway>().IsConnected.Should().BeFalse("the report connects nothing");
    }

    [Theory]
    [InlineData("alpaca", false, "paper simulator")]
    [InlineData("paper", true, "paper simulator")]
    [InlineData("robinhood", true, "a different provider")]
    [InlineData("tradier", true, "not registered")]
    public async Task Host_OrdersGoElsewhere_SaysWhere(string gateway, bool live, string expected)
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"));
        await using var host = Host(accountNumber: "PA-1", new() { Gateway = gateway, LiveExecutionEnabled = live });

        var orders = PathOf(await ReportAsync(store, host), "fund-1", "OrderRouting");

        orders.State.Should().Be("ConfiguredNotServed");
        orders.Reason.Should().Contain(expected);
    }

    [Fact]
    public async Task Host_NoBrokerageComposed_SaysSoAndInventsNothing()
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"));
        await using var empty = new ServiceCollection().BuildServiceProvider();
        var withoutAdapters = await ReportAsync(store, empty);
        var withoutSource = await new ProviderConnectionCapabilityService(store, Substitute.For<IProviderFamilyCatalogService>(),
            runtime: new ProviderConnectionRuntimeService()).GetReportsForTenantAsync(Tenant);

        PathOf(withoutAdapters, "fund-1", "AccountSync").State.Should().Be("ConfiguredNotServed");
        PathOf(withoutAdapters, "fund-1", "OrderRouting").State.Should().Be("NotApplicable");
        withoutSource.Single().Runtime.Should().OnlyContain(path => path.State == "NotApplicable");
    }

    // ---- The selection ----

    [Fact]
    public async Task Sync_NothingSelected_NoConnectionIsServed()
    {
        var store = await SaveAsync(selected: null, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));

        var reports = await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same));

        reports.Should().HaveCount(2);
        reports.Select(report => PathOf(reports, report.ConnectionId, "AccountSync").State)
            .Should().OnlyContain(state => state == "ConfiguredNotServed");
    }

    [Fact]
    public async Task Sync_SelectionMadeAfterTheHostStarted_IsNotServedUntilRestart()
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"));
        var tracker = new ProviderRuntimeCredentialApplicationTracker();
        tracker.MarkBound("alpaca");

        var before = await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same), tracker);
        tracker.MarkApplied("alpaca");
        var after = await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same), tracker);

        PathOf(before, "fund-1", "AccountSync").State.Should().Be("ConfiguredNotServed");
        PathOf(before, "fund-1", "AccountSync").Reason.Should().Contain("restarts");
        PathOf(after, "fund-1", "AccountSync").State.Should().Be("Serving");
    }

    [Fact]
    public async Task Sync_AnotherTenantsConnectionIsSelected_ItIsNotNamed()
    {
        var store = await SaveAsync(selected: "secret-fund",
            Alpaca("fund-1", "PA-1"), Alpaca("secret-fund", "PA-9") with { TenantId = "tenant-b" });

        var reports = await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Different));

        var sync = PathOf(reports, "fund-1", "AccountSync");
        sync.State.Should().Be("ConfiguredNotServed");
        sync.Reason.Should().Contain("another connection").And.NotContain("secret-fund");
    }

    [Theory]
    [InlineData(ProviderRuntimeAccountMatch.Same, "connected to this connection's account, but the connection is disabled")]
    [InlineData(ProviderRuntimeAccountMatch.Unknown, "has not confirmed which account it reaches")]
    public async Task Orders_DisabledConnection_IsReportedAsRefusingNewOrdersOnly(ProviderRuntimeAccountMatch account, string reason)
    {
        var store = await SaveAsync(selected: null, Alpaca("fund-1", "PA-1") with { Enabled = false });

        var reports = await ReportAsync(store, Facts(account));

        PathOf(reports, "fund-1", "AccountSync").State.Should().Be("ConfiguredNotServed");
        var orders = PathOf(reports, "fund-1", "OrderRouting");
        orders.State.Should().Be("ConfiguredNotServed");
        orders.Reason.Should().Contain(reason).And.Contain("new orders are refused").And.Contain("still be cancelled");
    }

    [Fact]
    public async Task Orders_GatewayOnAnotherListedAccountOfADisabledConnection_IsReportedAsRefusingNewOrders()
    {
        var store = await SaveAsync(selected: null, Alpaca("fund-1", "PA-1") with
        {
            Enabled = false,
            Accounts = [new("PA-1"), new("PA-7", Enabled: false)]
        });
        var source = Facts(ProviderRuntimeAccountMatch.Different);
        var facts = source.ReadBrokerage("alpaca", "PA-1")!;
        source.ReadBrokerage("alpaca", "PA-7").Returns(facts with { OrderAccount = ProviderRuntimeAccountMatch.Same });

        var orders = PathOf(await ReportAsync(store, source), "fund-1", "OrderRouting");

        orders.State.Should().Be("ConfiguredNotServed");
        orders.Reason.Should().Contain("the connection is disabled, so new orders are refused");
    }

    [Theory]
    [InlineData(ProviderRuntimeAccountMatch.Same, true)]
    [InlineData(ProviderRuntimeAccountMatch.Different, false)]
    public async Task Orders_DisabledConnectionOfTheDefaultType_IsReportedWhenTheGatewayMayUseItsAccount(
        ProviderRuntimeAccountMatch account, bool reported)
    {
        var store = await SaveAsync(selected: null, Alpaca("fund-1", "PA-1") with { Enabled = false, ConnectionType = ProviderConnectionType.DataVendor });

        var orders = (await ReportAsync(store, Facts(account))).Single().Runtime!.Where(static path => path.Path == "OrderRouting").ToArray();

        orders.Should().HaveCount(reported ? 1 : 0);
        if (reported)
            orders[0].Reason.Should().Contain("new orders are refused");
    }

    [Fact]
    public async Task Orders_DisabledConnectionWithAnEnabledOneForTheSameAccount_IsReportedAsStillServed()
    {
        var store = await SaveAsync(selected: null, Alpaca("fund-1", "PA-1") with { Enabled = false }, Alpaca("fund-1b", "PA-1"));

        var orders = PathOf(await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same)), "fund-1", "OrderRouting");

        orders.State.Should().Be("Serving");
        orders.Reason.Should().Contain("another enabled connection still allows new orders");
    }

    [Theory]
    [InlineData(ProviderRuntimeAccountMatch.Same)]
    [InlineData(ProviderRuntimeAccountMatch.Unknown)]
    public async Task Orders_EnabledReadOnlyConnectionBesideADisabledPaperOne_IsNotReportedAsServed(ProviderRuntimeAccountMatch account)
    {
        var store = await SaveAsync(selected: null, Alpaca("fund-1", "PA-1") with { Enabled = false },
            Alpaca("reports", "PA-1") with { ConnectionMode = ProviderConnectionMode.ReadOnly });

        var orders = PathOf(await ReportAsync(store, Facts(account)), "reports", "OrderRouting");

        orders.State.Should().Be("ConfiguredNotServed");
        orders.Reason.Should().Contain("another connection that decides its orders is disabled or retired").And.Contain("new orders are refused");
    }

    [Fact]
    public async Task Orders_DisabledConnectionThatNamesNoAccount_SaysDisablingDoesNotStopOrders()
    {
        var store = await SaveAsync(selected: null, Alpaca("legacy", "PA-1") with
        {
            Enabled = false,
            ExternalAccountId = null,
            TenantId = Tenant,
            CredentialEnvironment = null
        });

        PathOf(await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Unknown)), "legacy", "OrderRouting")
            .Reason.Should().Contain("disabling it does not stop orders");
    }

    [Fact]
    public async Task UnreadableRuntime_LeavesTheConfigurationReportStanding()
    {
        var store = await SaveAsync(selected: "fund-1", Alpaca("fund-1", "PA-1"));
        await using var host = new ServiceCollection()
            .AddSingleton<IBrokeragePortfolioSync>(_ => throw new InvalidOperationException("no transport"))
            .BuildServiceProvider();

        var reports = await ReportAsync(store, host);

        reports.Single().Runtime.Should().OnlyContain(path => path.State == "NotConfirmed");
    }

    // ---- Market data ----

    [Fact]
    public async Task MarketData_FollowsTheCredentialTheInstanceWasBuiltFrom()
    {
        var store = await SaveAsync(selected: null, Vendor("desk-1"), Vendor("desk-2"));
        var context = Substitute.For<ICredentialContext>();
        context.ProvenanceConnectionId.Returns(Meridian.Contracts.Operations.ProviderProvenanceLabels.ConnectionId("tiingo", Tenant, "desk-1"));
        context.ProvenanceTenantId.Returns(Tenant);
        using var registry = new ProviderRegistry();
        registry.Register(ProviderRuntimeProvenance.Attach(HistoricalProvider("tiingo"), context));

        var reports = await ReportAsync(store, source: null, registry: registry);

        PathOf(reports, "desk-1", "MarketData").State.Should().Be("Serving");
        PathOf(reports, "desk-2", "MarketData").State.Should().Be("ConfiguredNotServed");
        reports.Should().OnlyContain(report => report.Runtime!.Count == 1, "a data vendor has no sync or order path");
    }

    [Fact]
    public async Task MarketData_InstanceWithoutProvenance_IsNotConfirmed_AndNoInstanceIsNotServed()
    {
        var store = await SaveAsync(selected: null, Vendor("desk-1"));
        using var registry = new ProviderRegistry();

        var none = await ReportAsync(store, source: null, registry: registry);
        registry.Register(HistoricalProvider("tiingo"));
        var unlabelled = await ReportAsync(store, source: null, registry: registry);

        PathOf(none, "desk-1", "MarketData").State.Should().Be("ConfiguredNotServed");
        PathOf(unlabelled, "desk-1", "MarketData").State.Should().Be("NotConfirmed");
    }

    // ---- Imports that read provider-wide credentials only ----

    [Theory]
    [InlineData("quickbooks", "AccountingImport", "book policy")]
    [InlineData("xero", "AccountingImport", "cannot use a connection that has an owner")]
    [InlineData("netsuite", "AccountingImport", "cannot use a connection that has an owner")]
    [InlineData("ib-flex", "StatementDownload", "statement file still works")]
    public async Task Import_OwnedConnection_IsNotInUseEvenWhenSelected(string family, string path, string expected)
    {
        var connection = Alpaca("owned", "A-1") with
        {
            ProviderFamilyId = family,
            ConnectionType = ProviderConnectionType.DataVendor,
            CredentialEnvironment = "production"
        };
        foreach (var selected in new[] { null, "owned" })
        {
            var store = await SaveAsync(selected, connection);

            // The only path: no market-data, sync or order row that would give another reason.
            var row = (await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same))).Single().Runtime.Should().ContainSingle().Subject;
            row.Path.Should().Be(path);
            row.State.Should().Be("ConfiguredNotServed");
            row.Reason.Should().Contain(expected);

            var read = () => new LegacyProviderRuntimeCredentialStore(store, new FileProviderCredentialStore(_root)).ReadForProviderAsync(family);
            await read.Should().ThrowAsync<ProviderCredentialOwnershipRequiredException>("the import reads through this store");
        }
    }

    /// <summary>
    /// A credentialed provider with no adapter that can be built from the selection must be one the
    /// report explains.
    /// </summary>
    [Fact]
    public void Import_EveryCredentialedProviderWithoutAnAdapter_IsExplained()
    {
        var adapters = typeof(ProviderFactory).Assembly.GetTypes()
            .Select(type => type.GetDataSourceAttribute()?.Id)
            .Where(id => id is not null)
            .Select(id => ProviderCredentialCatalog.NormalizeProviderId(id!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var families = ProviderCredentialCatalog.All.Where(entry => entry.RequiredFields.Count > 0)
            .Select(entry => entry.ProviderId).ToArray();

        var explained = families.Where(family =>
        {
            var connection = Alpaca("owned", "A-1") with { ProviderFamilyId = family };
            var report = new ProviderConnectionRuntimeService()
                .Describe(new AppConfig(ProviderConnections: new ProviderConnectionsConfig(Connections: [connection])), connection);
            if (ProviderCredentialCatalog.Find(family) is { SnapshotOnly: true })
            {
                // No global data-source adapter or host-wide import exists for these scoped readers.
                report.Should().ContainSingle(row => row.Path == "OrderRouting" && row.State == "NotApplicable");
                return report.Any(row => row.Path == "AccountSync" && row.State == "NotApplicable"
                    && row.Reason.Contains("Read-only portfolio comparison", StringComparison.Ordinal));
            }
            return report.Any(row => row.Path is "AccountingImport" or "StatementDownload" or "BankSync");
        });

        explained.Should().BeEquivalentTo(families.Where(family => !adapters.Contains(family)));
    }

    [Theory]
    [InlineData("snaptrade", "live", "NotConfirmed")]
    [InlineData("schwab", "live", "NotConfirmed")]
    [InlineData("ibkr-web", "gateway", "ConfiguredNotServed")]
    public void Comparison_AHostOrderGatewayCannotGrantTradingOrSubstituteForAnAssignedReader(
        string family, string environment, string expectedSync)
    {
        var connection = Alpaca("owned", "A-1") with
        {
            ProviderFamilyId = family,
            ConnectionMode = ProviderConnectionMode.ReadOnly,
            CredentialEnvironment = environment
        };
        var config = new AppConfig(ProviderConnections: new ProviderConnectionsConfig(Connections: [connection]));
        var source = Substitute.For<IProviderRuntimeBindingSource>();
        var facts = new ProviderBrokerageRuntimeFacts(true, environment, ProviderRuntimeAccountMatch.Same,
            ProviderRuntimeOrderRoute.BrokerGateway, family, true, environment, ProviderRuntimeAccountMatch.Same);
        source.ReadBrokerage(family, connection.ExternalAccountId).Returns(facts with { SyncOpensPerConnection = true });
        var service = new ProviderConnectionRuntimeService(source: source);
        var report = service.Describe(config, connection);

        report.Select(item => item.Path).Should().Equal("AccountSync", "OrderRouting");
        report[0].Reason.Should().Contain("Read-only portfolio comparison");
        report[0].State.Should().Be(expectedSync);
        report[1].State.Should().Be("NotApplicable");
        report[1].Reason.Should().Contain("cannot route orders");

        source.ReadBrokerage(family, connection.ExternalAccountId).Returns(facts);
        service.Describe(config, connection).First().State.Should().Be("ConfiguredNotServed");
    }

    // ---- Plaid ----

    /// <summary>
    /// The report and the sync must agree, so each case also asks the resolver that sync uses. It
    /// gets no further than the ownership check: no credentials are saved here.
    /// </summary>
    [Theory]
    [InlineData("authorized", "NotConfirmed", "authorize this connection")]
    [InlineData("link-only", "ConfiguredNotServed", "approved account mapping")]
    [InlineData("none", "ConfiguredNotServed", "do not name it")]
    [InlineData("other-tenant", "ConfiguredNotServed", "do not name it")]
    [InlineData("other-account", "ConfiguredNotServed", "external account and environment match")]
    [InlineData("other-environment", "ConfiguredNotServed", "external account and environment match")]
    [InlineData("duplicate-item", "ConfiguredNotServed", "mapped twice")]
    [InlineData("disabled", "ConfiguredNotServed", "Check that it is enabled")]
    public async Task Plaid_SyncFollowsTheHostSettings_AndTransfersRefuseTheOwnedConnection(string setup, string state, string expected)
    {
        var connection = PlaidConnection() with { Enabled = setup != "disabled" };
        var store = await SaveAsync(setup == "disabled" ? null : "bank", connection);
        var binding = new PlaidConnectionBinding(setup == "other-tenant" ? "tenant-b" : Tenant, "company-a", "bank",
            setup == "other-account" ? "inst-2" : "inst-1", setup == "other-environment" ? "production" : "sandbox",
            "item-1", new Dictionary<string, Guid> { ["deposit"] = Guid.NewGuid() });
        PlaidConnectionBinding[] bindings = setup switch
        {
            "none" or "link-only" => [],
            "duplicate-item" => [binding, binding with { ConnectionId = "bank-2" }],
            _ => [binding]
        };
        var vault = new FileProviderCredentialStore(_root);
        var accounts = Substitute.For<IFundAccountService>();
        var resolver = new PlaidSyncScopeResolver(store, vault, Substitute.For<IFinancialSyncCaller>(), accounts,
            PlaidOptions.Default, bindings, new(true), setup == "link-only"
                ? [new(Tenant, "company-a", "bank", "inst-1", "sandbox")] : []);

        var rows = (await new ProviderConnectionCapabilityService(store, Substitute.For<IProviderFamilyCatalogService>(),
            runtime: new ProviderConnectionRuntimeService(source: Facts(ProviderRuntimeAccountMatch.Same), plaid: resolver))
            .GetReportsForTenantAsync(Tenant)).Single().Runtime!;

        rows.Select(row => row.Path).Should().Equal("BankSync", "BankTransfer");
        rows[0].State.Should().Be(state);
        rows[0].Reason.Should().Contain(expected);
        rows[1].State.Should().Be("ConfiguredNotServed");
        rows[1].Reason.Should().Contain("cannot use a connection that has an owner");

        var sync = () => resolver.ResolveAsync("item-1", background: true, CancellationToken.None);
        await sync.Should().ThrowAsync<UnauthorizedAccessException>();
        // Sync reads the mapped accounts only once the connection itself is accepted.
        await accounts.Received(setup == "authorized" ? 1 : 0).GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        var transfer = () => new LegacyProviderRuntimeCredentialStore(store, vault).ReadForProviderAsync("plaid");
        await transfer.Should().ThrowAsync<ProviderCredentialOwnershipRequiredException>("transfers read through this store");
    }

    [Fact]
    public async Task Plaid_HostWithoutBankSync_SaysSo()
    {
        var store = await SaveAsync(selected: null, PlaidConnection());

        var rows = (await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same))).Single().Runtime!;

        rows.Select(row => (row.Path, row.State)).Should().Equal(("BankSync", "NotApplicable"), ("BankTransfer", "NotApplicable"));
    }

    [Fact]
    public async Task Plaid_RegisteredResolver_ReachesTheReport()
    {
        var store = await SaveAsync(selected: null, PlaidConnection());
        var services = new ServiceCollection();
        services.AddSingleton<ProviderConnectionRuntimeService>();
        services.AddSingleton(new PlaidSyncScopeResolver(store, new FileProviderCredentialStore(_root),
            Substitute.For<IFinancialSyncCaller>(), null, PlaidOptions.Default, [], new(true)));
        await using var host = services.BuildServiceProvider();

        host.GetRequiredService<ProviderConnectionRuntimeService>().Describe(store.LoadRequired(), PlaidConnection())[0].State
            .Should().Be("ConfiguredNotServed");
    }

    private static ProviderConnectionConfig PlaidConnection()
        => Alpaca("bank", "inst-1") with
        {
            ProviderFamilyId = "plaid",
            ConnectionType = ProviderConnectionType.DataVendor,
            CredentialEnvironment = "sandbox"
        };

    // ---- The institution view ----

    [Fact]
    public async Task InstitutionView_CarriesTheSameAnswerPerConnection()
    {
        var store = await SaveAsync(selected: "fund-1",
            Alpaca("fund-1", "PA-1") with { InstitutionId = "Alpaca" }, Alpaca("fund-2", "PA-2") with { InstitutionId = "Alpaca" });
        var runtime = new ProviderConnectionRuntimeService(source: Facts(ProviderRuntimeAccountMatch.Same));

        var view = (await new ProviderInstitutionRelationshipService(store, Substitute.For<IProviderFamilyCatalogService>(), runtime: runtime)
            .GetRelationshipsForTenantAsync(Tenant)).Single();
        var reports = await ReportAsync(store, Facts(ProviderRuntimeAccountMatch.Same));

        foreach (var connection in view.Connections)
            connection.Runtime.Should().Equal(reports.Single(report => report.ConnectionId == connection.ConnectionId).Runtime);
    }

    // ---- Where the hosted gateways get their keys ----

    /// <summary>
    /// Composes provider services before the hosted gateways, as UiServer does. The gateway built by
    /// ProviderFactory then wins, so sync and orders send the selected connection's keys.
    /// </summary>
    [Theory]
    [InlineData("fund-1")]
    [InlineData("fund-2")]
    public async Task ComposedHost_AlpacaSyncAndOrders_SendTheSelectedConnectionsKeys(string selected)
    {
        var store = await SaveAsync(selected, Alpaca("fund-1", "PA-1"), Alpaca("fund-2", "PA-2"));
        var broker = new BrokerStub("PA-1");
        await using var host = await ComposedHostAsync(store, broker, "alpaca", "KeyId", "SecretKey");

        var reports = await ReportAsync(store, host);
        PathOf(reports, selected, "AccountSync").Reason.Should().Contain("started with the selected connection's keys");
        PathOf(reports, selected, "OrderRouting").Reason.Should().Contain("takes its keys from the connection selected");

        await host.GetServices<IBrokerageAccountCatalog>().Single(catalog => catalog.ProviderId == "alpaca").GetAccountsAsync();
        var afterSync = broker.Keys.Count;
        await host.GetRequiredKeyedService<IBrokerageGateway>("alpaca").GetAccountInfoAsync();

        afterSync.Should().BePositive();
        broker.Keys.Count.Should().BeGreaterThan(afterSync);
        broker.Keys.Should().OnlyContain(key => key == selected + "-KeyId");
    }

    [Fact]
    public async Task ComposedHost_RobinhoodGateway_SendsTheSelectedConnectionsToken()
    {
        var store = await SaveAsync("fund-2", Alpaca("fund-1", "R-1") with { ProviderFamilyId = "robinhood" },
            Alpaca("fund-2", "R-2") with { ProviderFamilyId = "robinhood" });
        var broker = new BrokerStub("R-2");
        await using var host = await ComposedHostAsync(store, broker, "robinhood", "AccessToken");

        try
        {
            await host.GetRequiredKeyedService<IBrokerageGateway>("robinhood").ConnectAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The stub speaks no Robinhood; only the token that was sent matters.
        }

        broker.Keys.Should().NotBeEmpty().And.OnlyContain(key => key == "fund-2-AccessToken");
    }

    [Fact]
    public async Task Host_InteractiveBrokersNotConnected_DoesNotSayItUsesTheSelectedKeys()
    {
        var store = await SaveAsync(selected: null, Alpaca("desk", "U-1") with { ProviderFamilyId = "ibkr", CredentialEnvironment = null });
        await using var host = Host(accountNumber: "PA-1", LiveOrdersTo("ibkr"));

        PathOf(await ReportAsync(store, host), "desk", "OrderRouting").Reason.Should().Contain("does not take its access from the selected connection");
    }

    // ---- Helpers ----

    private static ProviderConnectionRuntimePathDto PathOf(
        IReadOnlyList<ProviderConnectionCapabilityReportDto> reports, string connectionId, string path)
        => reports.Single(report => report.ConnectionId == connectionId).Runtime!.Single(row => row.Path == path);

    private static Task<IReadOnlyList<ProviderConnectionCapabilityReportDto>> ReportAsync(ConfigStore store, IServiceProvider host)
        => ReportAsync(store, new HostedProviderRuntimeBindingSource(host, NullLogger<HostedProviderRuntimeBindingSource>.Instance));

    private static Task<IReadOnlyList<ProviderConnectionCapabilityReportDto>> ReportAsync(ConfigStore store,
        IProviderRuntimeBindingSource? source, ProviderRuntimeCredentialApplicationTracker? tracker = null, ProviderRegistry? registry = null)
        => new ProviderConnectionCapabilityService(store, Substitute.For<IProviderFamilyCatalogService>(),
            runtime: new ProviderConnectionRuntimeService(registry, source, tracker)).GetReportsForTenantAsync(Tenant);

    private static IProviderRuntimeBindingSource Facts(ProviderRuntimeAccountMatch account)
    {
        var source = Substitute.For<IProviderRuntimeBindingSource>();
        source.ReadBrokerage(Arg.Any<string>(), Arg.Any<string?>()).Returns(new ProviderBrokerageRuntimeFacts(
            true, "paper", account, ProviderRuntimeOrderRoute.BrokerGateway, "alpaca", true, "paper", account));
        return source;
    }

    private static BrokerageConfiguration LiveOrdersTo(string gateway) => new() { Gateway = gateway, LiveExecutionEnabled = true };

    private static ServiceProvider Host(string accountNumber, BrokerageConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHttpClientFactory>(new BrokerStub(accountNumber));
        services.AddSingleton(configuration);
        // No trade-updates stream: connecting must stay inside the stub.
        services.AddSingleton(sp => new AlpacaBrokerageGateway(sp.GetRequiredService<IHttpClientFactory>(), new AlpacaOptions(),
            NullLogger<AlpacaBrokerageGateway>.Instance, credentials: new("synthetic-key", "synthetic-secret", "paper", true)));
        services.AddHostedBrokerageGateways();
        return services.BuildServiceProvider();
    }

    private async Task<ServiceProvider> ComposedHostAsync(ConfigStore store, BrokerStub broker, string family, params string[] fields)
    {
        var vault = new FileProviderCredentialStore(_root);
        var config = store.LoadRequired();
        foreach (var connection in config.ProviderConnections!.Connections!)
        {
            await vault.SaveScopedAsync(
                new(family, fields.ToDictionary(field => field, field => (string?)$"{connection.ConnectionId}-{field}"), connection.CredentialEnvironment),
                new(Tenant, connection.ConnectionId, connection.ExternalAccountId!, connection.CredentialEnvironment!));
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IProviderCredentialResolver>(
            new StoredProviderCredentialResolver(vault, new EnvironmentCredentialResolver(), store, new(true)));
        services.AddSingleton(LiveOrdersTo(family));
        services.AddProviderServices(config, _ => store.LoadRequired());
        services.AddHostedBrokerageGateways();
        services.AddSingleton<IHttpClientFactory>(broker);
        return services.BuildServiceProvider();
    }

    private async Task<ConfigStore> SaveAsync(string? selected, params ProviderConnectionConfig[] connections)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: _root, ProviderConnections: new ProviderConnectionsConfig(Connections: connections)));
        if (selected is not null)
        {
            // A separate service, so the selection reads as made before this host started.
            await new ProviderRuntimeCredentialService(store, new FileProviderCredentialStore(_root))
                .BindAsync(connections[0].ProviderFamilyId, selected, connections.Single(connection => connection.ConnectionId == selected).TenantId!);
        }

        return store;
    }

    private static ProviderConnectionConfig Alpaca(string id, string account)
        => new(id, "alpaca", id, ConnectionType: ProviderConnectionType.Brokerage, ConnectionMode: ProviderConnectionMode.Paper,
            ExternalAccountId: account, TenantId: Tenant, CredentialEnvironment: "paper");

    private static ProviderConnectionConfig Vendor(string id)
        => new(id, "tiingo", id, ConnectionType: ProviderConnectionType.DataVendor, TenantId: Tenant);

    private static IHistoricalDataProvider HistoricalProvider(string id)
    {
        var provider = Substitute.For<IHistoricalDataProvider>();
        provider.ProviderId.Returns(id);
        provider.Name.Returns(id);
        provider.ProviderCapabilities.Returns(ProviderCapabilities.BackfillBarsOnly);
        return provider;
    }

    private sealed class BrokerStub(string accountNumber) : HttpMessageHandler, IHttpClientFactory
    {
        /// <summary>The Alpaca key or bearer token each request carried.</summary>
        public List<string?> Keys { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(request.Headers.TryGetValues("APCA-API-KEY-ID", out var keys) ? keys.Single() : request.Headers.Authorization?.Parameter);
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/v2/account"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"id":"uuid-{{accountNumber}}","account_number":"{{accountNumber}}","status":"ACTIVE","currency":"USD","cash":"1","equity":"1","buying_power":"1"}""",
                        Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
