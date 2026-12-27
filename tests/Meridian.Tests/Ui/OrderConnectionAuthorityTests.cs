using System.Collections.Concurrent;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.ProviderSdk;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ConfigStore = Meridian.Application.UI.ConfigStore;
using ExecutionMode = Meridian.Execution.Sdk.ExecutionMode;

namespace Meridian.Tests.Ui;

/// <summary>Disabling a connection stops new broker orders and leaves cancellation working.</summary>
public sealed class OrderConnectionAuthorityTests : IDisposable
{
    private static readonly string Disabled = ConfiguredOrderConnectionAuthority.DisabledCode;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "order-connection", Guid.NewGuid().ToString("N"));

    public OrderConnectionAuthorityTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- Which connections decide ----

    [Theory]
    [InlineData("disabled", true)]
    [InlineData("retired", true)]
    [InlineData("disabled-under-the-account's-other-name", true)]
    [InlineData("disabled-listing-the-account", true)]
    [InlineData("disabled-listing-the-account-with-its-sync-off", true)]
    [InlineData("enabled-listing-the-account-with-its-sync-off", false)]
    [InlineData("disabled-listing-other-accounts", false)]
    [InlineData("enabled", false)]
    [InlineData("disabled-and-enabled", false)]
    [InlineData("retired-and-enabled", false)]
    [InlineData("none", false)]
    [InlineData("other-account", false)]
    [InlineData("other-environment", false)]
    [InlineData("other-provider", false)]
    [InlineData("disabled-of-the-default-type", true)]
    [InlineData("disabled-brokerage-and-enabled-data", true)]
    [InlineData("disabled-data-and-enabled-brokerage", false)]
    [InlineData("retired-brokerage-and-enabled-replacement-of-the-default-type", false)]
    [InlineData("disabled-in-production", true)]
    [InlineData("disabled-with-an-unknown-environment-label", true)]
    [InlineData("disabled-in-sandbox", false)]
    [InlineData("names-no-account", false)]
    [InlineData("read-only", false)]
    [InlineData("disabled-read-only", true)]
    [InlineData("disabled-read-only-and-read-only", false)]
    [InlineData("disabled-live-and-read-only", true)]
    [InlineData("retired-live-and-read-only", true)]
    [InlineData("disabled-live-of-the-default-type-and-read-only-brokerage", true)]
    [InlineData("disabled-live-and-research", true)]
    [InlineData("disabled-live-and-paper-mode", false)]
    [InlineData("disabled-live-and-live-and-read-only", false)]
    [InlineData("disabled-live-of-another-account-and-read-only", false)]
    [InlineData("own-disabled-and-a-login-that-lists-it", true)]
    [InlineData("own-live-disabled-own-read-only-and-a-login-that-lists-it", true)]
    [InlineData("own-enabled-and-a-login-that-lists-it", false)]
    [InlineData("own-retired-and-a-login-that-lists-it", false)]
    [InlineData("own-read-only-and-a-disabled-login-that-lists-it", true)]
    public async Task NewOrders_AreStoppedWhenTheConnectionThatDecidesForTheAccountIsOff(string setup, bool refused)
    {
        var off = Connection("off") with { Enabled = false };
        var retired = off with { ConnectionId = "old", RetiredAt = DateTimeOffset.UtcNow };
        var readOnly = Connection("read-only") with { ConnectionMode = ProviderConnectionMode.ReadOnly };
        var section = setup switch
        {
            "disabled" => new ProviderConnectionsConfig([off]),
            "retired" => new ProviderConnectionsConfig([]) { RetiredConnections = [retired] },
            "disabled-under-the-account's-other-name" => new ProviderConnectionsConfig([off with { ExternalAccountId = "uuid-1" }]),
            "disabled-listing-the-account" => new ProviderConnectionsConfig([Listing(off, true)]),
            "disabled-listing-the-account-with-its-sync-off" => new ProviderConnectionsConfig([Listing(off, false)]),
            "enabled-listing-the-account-with-its-sync-off" => new ProviderConnectionsConfig([Listing(Connection("on"), false)]),
            "disabled-listing-other-accounts" => new ProviderConnectionsConfig([off with
            {
                ExternalAccountId = "PA-2",
                Accounts = [new("PA-2"), new("PA-3")]
            }]),
            "enabled" => new ProviderConnectionsConfig([Connection("on")]),
            "disabled-and-enabled" => new ProviderConnectionsConfig([off, Connection("on")]),
            "retired-and-enabled" => new ProviderConnectionsConfig([Connection("on")]) { RetiredConnections = [retired] },
            "other-account" => new ProviderConnectionsConfig([off with { ExternalAccountId = "PA-2" }]),
            "other-environment" => new ProviderConnectionsConfig([off with { CredentialEnvironment = "paper" }]),
            "other-provider" => new ProviderConnectionsConfig([off with { ProviderFamilyId = "robinhood" }]),
            "disabled-of-the-default-type" => new ProviderConnectionsConfig([off with { ConnectionType = ProviderConnectionType.DataVendor }]),
            "disabled-brokerage-and-enabled-data" => new ProviderConnectionsConfig([off, Connection("data") with { ConnectionType = ProviderConnectionType.DataVendor }]),
            "disabled-data-and-enabled-brokerage" => new ProviderConnectionsConfig([off with { ConnectionType = ProviderConnectionType.DataVendor }, Connection("on")]),
            "retired-brokerage-and-enabled-replacement-of-the-default-type" => new ProviderConnectionsConfig(
                [Connection("new") with { ConnectionType = ProviderConnectionType.DataVendor }])
            { RetiredConnections = [retired] },
            "disabled-in-production" => new ProviderConnectionsConfig([off with { CredentialEnvironment = "Production" }]),
            "disabled-with-an-unknown-environment-label" => new ProviderConnectionsConfig([off with { CredentialEnvironment = "public" }]),
            "disabled-in-sandbox" => new ProviderConnectionsConfig([off with { CredentialEnvironment = "sandbox" }]),
            "names-no-account" => new ProviderConnectionsConfig([off with { ExternalAccountId = null }]),
            "read-only" => new ProviderConnectionsConfig([readOnly]),
            "disabled-read-only" => new ProviderConnectionsConfig([readOnly with { Enabled = false }]),
            "disabled-read-only-and-read-only" => new ProviderConnectionsConfig([off with { ConnectionMode = ProviderConnectionMode.ReadOnly }, readOnly]),
            "disabled-live-and-read-only" => new ProviderConnectionsConfig([off, readOnly]),
            "retired-live-and-read-only" => new ProviderConnectionsConfig([readOnly]) { RetiredConnections = [retired] },
            "disabled-live-of-the-default-type-and-read-only-brokerage" => new ProviderConnectionsConfig(
                [off with { ConnectionType = ProviderConnectionType.DataVendor }, readOnly]),
            "disabled-live-and-research" => new ProviderConnectionsConfig([off, readOnly with { ConnectionMode = ProviderConnectionMode.Research }]),
            "disabled-live-and-paper-mode" => new ProviderConnectionsConfig([off, readOnly with { ConnectionMode = ProviderConnectionMode.Paper }]),
            "disabled-live-and-live-and-read-only" => new ProviderConnectionsConfig([off, Connection("on"), readOnly]),
            "disabled-live-of-another-account-and-read-only" => new ProviderConnectionsConfig([off with { ExternalAccountId = "PA-2" }, readOnly]),
            "own-disabled-and-a-login-that-lists-it" => new ProviderConnectionsConfig([off, Listing(Connection("login"), true)]),
            "own-live-disabled-own-read-only-and-a-login-that-lists-it" => new ProviderConnectionsConfig([off, readOnly, Listing(Connection("login"), true)]),
            "own-enabled-and-a-login-that-lists-it" => new ProviderConnectionsConfig([Connection("on"), Listing(Connection("login"), true)]),
            "own-retired-and-a-login-that-lists-it" => new ProviderConnectionsConfig([Listing(Connection("login"), true)]) { RetiredConnections = [retired] },
            "own-read-only-and-a-disabled-login-that-lists-it" => new ProviderConnectionsConfig([readOnly, Listing(off with { ConnectionId = "login" }, true)]),
            _ => new ProviderConnectionsConfig()
        };
        var store = await SaveAsync(section);
        // The login's own account is another one; the gateway reached the second account it lists.
        static ProviderConnectionConfig Listing(ProviderConnectionConfig connection, bool sync) => connection with
        {
            ExternalAccountId = "PA-2",
            Accounts = [new("PA-2"), new("PA-1", Enabled: sync)]
        };

        var refusal = Authority(store).EvaluateNewOrder(new Broker());

        (refusal?.ReasonCode).Should().Be(refused ? Disabled : null);
        if (refused)
            refusal!.Reason.Should().Contain("disabled or retired").And.Contain("still be cancelled")
                .And.Contain("may belong to another organization on this host");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GatewayThatDoesNotNameItsAccount_IsStoppedUnlessSomeConnectionIsEnabled(bool anyEnabled, bool refused)
    {
        var store = await SaveAsync(new([Connection("off") with { Enabled = false }, Connection("other", "PA-2") with { Enabled = anyEnabled }]));

        (Authority(store).EvaluateNewOrder(new Broker { Account = null })?.ReasonCode).Should().Be(refused ? Disabled : null);
    }

    // An Interactive Brokers session that reaches several accounts names none of them, and an order can
    // choose any, so every account that still has an enabled connection must itself allow orders.
    [Theory]
    [InlineData("own-disabled", true)]
    [InlineData("own-enabled", false)]
    [InlineData("own-retired", false)]
    [InlineData("own-disabled-but-not-listed", false)]
    [InlineData("disabled-live-and-read-only-for-one-account", true)]
    [InlineData("disabled-live-and-read-only-for-different-accounts", false)]
    [InlineData("disabled-live-and-a-read-only-login-that-also-lists-another-account", true)]
    [InlineData("disabled-live-login-and-a-read-only-login-that-share-a-listed-account", true)]
    [InlineData("disabled-brokerage-and-enabled-data-for-different-accounts", false)]
    public async Task GatewayThatReachesSeveralAccounts_IsStoppedByAnyAccountInUseThatRefusesOrders(string setup, bool refused)
    {
        var login = Connection("login") with { Accounts = [new("PA-1"), new("PA-2")] };
        var own = Connection("own", "PA-2") with { Enabled = false };
        var readOnly = Connection("read-only", "PA-2") with { ConnectionMode = ProviderConnectionMode.ReadOnly };
        var store = await SaveAsync(setup switch
        {
            "own-disabled" => new([login, own]),
            "own-enabled" => new([login, own with { Enabled = true }]),
            "own-retired" => new([login]) { RetiredConnections = [own with { RetiredAt = DateTimeOffset.UtcNow }] },
            "own-disabled-but-not-listed" => new([Connection("login"), own]),
            "disabled-live-and-read-only-for-one-account" => new([own, readOnly]),
            "disabled-live-and-a-read-only-login-that-also-lists-another-account" => new([own, readOnly with { Accounts = [new("PA-2"), new("PA-3")] }]),
            "disabled-live-login-and-a-read-only-login-that-share-a-listed-account" => new(
                [login with { Enabled = false }, readOnly with { ExternalAccountId = "PA-3", Accounts = [new("PA-2"), new("PA-3")] }]),
            "disabled-brokerage-and-enabled-data-for-different-accounts" => new(
                [own, Connection("data", "PA-3") with { ConnectionType = ProviderConnectionType.DataVendor }]),
            _ => new ProviderConnectionsConfig([own, readOnly with { ExternalAccountId = "PA-3" }])
        });

        var refusal = Authority(store).EvaluateNewOrder(new Broker { Account = null });

        (refusal?.ReasonCode).Should().Be(refused ? Disabled : null);
        if (refused)
            refusal!.Reason.Should().Contain("does not say which account").And.Contain("may belong to another organization on this host");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task UnreadableSettings_StopLiveOrdersButNotAVerifiedPaperSession(bool verifiedPaper, bool refused)
    {
        var path = Path.Combine(_root, "appsettings.json");
        await File.WriteAllTextAsync(path, "{ not json");

        var refusal = Authority(new ConfigStore(path)).EvaluateNewOrder(new Broker { VerifiedPaper = verifiedPaper });

        (refusal?.ReasonCode).Should().Be(refused ? ConfiguredOrderConnectionAuthority.UnreadableCode : null);
        if (refused)
            refusal!.Reason.Should().Contain("could not read the connection settings");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SettingsFileThatDisappears_IsNotReadAsNoConnections(bool verifiedPaper, bool refused)
    {
        var store = await SaveAsync(new([Connection("desk") with { Enabled = false }]));
        File.Delete(store.ConfigPath);

        (Authority(store).EvaluateNewOrder(new Broker { VerifiedPaper = verifiedPaper })?.ReasonCode)
            .Should().Be(refused ? ConfiguredOrderConnectionAuthority.UnreadableCode : null);
    }

    [Fact]
    public async Task DisablingWithoutRepeatingTheType_KeepsTheRetainedType()
    {
        var store = await SaveAsync(new());
        var service = new ProviderConnectionService(store);
        var request = new CreateProviderConnectionRequest("desk", "ibkr", "Desk", "Brokerage", ExternalAccountId: "U100");
        await service.UpsertForTenantAsync(request, "tenant-a", "live");

        var disabled = await service.UpsertForTenantAsync(request with { ConnectionType = null, Enabled = false }, "tenant-a", "live");

        disabled.ConnectionType.Should().Be("Brokerage");
        store.Load().ProviderConnections!.Connections!.Single().ConnectionType.Should().Be(ProviderConnectionType.Brokerage);
    }

    // Dropping to ReadOnly would hide that the disabled connection was the one that allowed orders.
    [Fact]
    public async Task DisablingWithoutRepeatingTheMode_KeepsTheRetainedModeAndStillStopsOrders()
    {
        var store = await SaveAsync(new([Connection("read-only") with { ConnectionMode = ProviderConnectionMode.ReadOnly }]));
        var service = new ProviderConnectionService(store);
        var request = new CreateProviderConnectionRequest("desk", "alpaca", "Desk", "Brokerage", "Live", ExternalAccountId: "PA-1");
        await service.UpsertForTenantAsync(request, "tenant-a", "live");

        var disabled = await service.UpsertForTenantAsync(request with { ConnectionMode = null, Enabled = false }, "tenant-a", "live");
        var created = await service.UpsertForTenantAsync(
            request with { ConnectionId = "new", ConnectionMode = null, Enabled = false }, "tenant-a", "live");

        disabled.ConnectionMode.Should().Be("Live");
        created.ConnectionMode.Should().Be("ReadOnly");
        (Authority(store).EvaluateNewOrder(new Broker())?.ReasonCode).Should().Be(Disabled);
    }

    // ---- What the order path does with it ----

    [Fact]
    public async Task DisabledConnection_RefusesNewOrdersButStillCancelsAndReducesWorkingOnes()
    {
        var store = await SaveAsync(new([Connection("desk")]));
        await using var host = await HostAsync(Authority(store));
        (await host.Oms.PlaceOrderAsync(Order("working"))).Success.Should().BeTrue();
        await DisableAsync(store);

        var refused = await host.Oms.PlaceOrderAsync(Order("after-disable"));
        var increased = await host.Oms.ModifyOrderAsync("working", new OrderModification { NewQuantity = 20m });
        var repriced = await host.Oms.ModifyOrderAsync("working", new OrderModification { NewLimitPrice = 151m });
        var retrailed = await host.Oms.ModifyOrderAsync("working", new OrderModification { NewQuantity = 9m, NewTrail = 1m });
        var reduced = await host.Oms.ModifyOrderAsync("working", new OrderModification { NewQuantity = 5m });
        var cancelled = await host.Oms.CancelOrderAsync("working");

        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("disabled or retired");
        refused.RequiresOrderReconciliation.Should().BeFalse();
        host.Broker.Submitted.Should().Equal("working");
        increased.Success.Should().BeFalse();
        increased.ErrorMessage.Should().Contain("Only a smaller quantity");
        repriced.Success.Should().BeFalse();
        retrailed.Success.Should().BeFalse();
        reduced.Success.Should().BeTrue("reducing a working order adds no exposure");
        host.Broker.Modified.Should().ContainSingle().Which.NewQuantity.Should().Be(5m);
        cancelled.Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(5, 150, null, true)]    // smaller, with the limit price the order already has
    [InlineData(5, 151, null, false)]   // smaller, but the price moves
    [InlineData(5, 150, 149, false)]    // smaller, but adds a stop price the order does not have
    [InlineData(20, 150, null, false)]  // larger
    [InlineData(null, 150, null, false)] // reduces nothing
    public async Task DisabledConnection_AcceptsASmallerQuantitySentWithTheUnchangedPrice(
        int? quantity, int? limitPrice, int? stopPrice, bool accepted)
    {
        var store = await SaveAsync(new([Connection("desk")]));
        await using var host = await HostAsync(Authority(store));
        (await host.Oms.PlaceOrderAsync(Order("working"))).Success.Should().BeTrue();
        await DisableAsync(store);

        var result = await host.Oms.ModifyOrderAsync("working",
            new OrderModification { NewQuantity = quantity, NewLimitPrice = limitPrice, NewStopPrice = stopPrice });

        result.Success.Should().Be(accepted);
        host.Broker.Modified.Should().HaveCount(accepted ? 1 : 0);
    }

    [Fact]
    public async Task CancelAll_NeverConsultsTheConnectionSettings()
    {
        var authority = new SwitchableAuthority();
        await using var host = await HostAsync(authority);
        (await host.Oms.PlaceOrderAsync(Order("working"))).Success.Should().BeTrue();
        var calls = authority.Calls;
        authority.Refuse = true;

        await host.Oms.CancelAllAsync();

        host.Broker.Cancelled.Should().ContainSingle();
        authority.Calls.Should().Be(calls);
    }

    [Fact]
    public async Task ConnectionTurnedOffAfterAdmission_StopsTheOrderBeforeTheGatewayWithoutRecovery()
    {
        // Allows admission, then refuses the check made immediately before dispatch.
        var authority = new SwitchableAuthority { AllowedCalls = 1 };
        await using var host = await HostAsync(authority);

        var result = await host.Oms.PlaceOrderAsync(Order("raced"));

        authority.Calls.Should().Be(2);
        result.Success.Should().BeFalse();
        result.OrderState!.Status.Should().Be(OrderStatus.Rejected);
        result.RequiresOrderReconciliation.Should().BeFalse();
        host.Broker.Submitted.Should().BeEmpty();
        host.Oms.GetRecoveryOrders(AccountId).Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_NamesTheDisabledConnection()
    {
        var store = await SaveAsync(new([Connection("desk") with { Enabled = false }]));
        var preview = await new OrderPreviewService(new Broker(), Substitute.For<IOrderManager>(), Substitute.For<IRiskValidator>(),
            Substitute.For<IOrderMarketReferenceSource>(), NullLogger<OrderPreviewService>.Instance,
            orderConnections: Authority(store)).PreviewAsync(Order("preview"));

        preview.CanSubmit.Should().BeFalse();
        preview.Checks.Should().ContainSingle(check => check.Code == Disabled).Which.Status.Should().Be("blocked");
    }

    [Fact]
    public async Task PaperSimulator_IsNotAffected()
    {
        var authority = new SwitchableAuthority { Refuse = true };
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        await gateway.ConnectAsync();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, orderConnections: authority);
        await oms.StartAsync();

        (await oms.PlaceOrderAsync(Order("simulated"))).Success.Should().BeTrue();

        authority.Calls.Should().Be(0);
    }

    [Fact]
    public async Task WorkstationServices_RegisterTheConfiguredAuthority()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(await SaveAsync(new()));
        services.AddWorkstationSharedServices();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOrderConnectionAuthority>().Should().BeOfType<ConfiguredOrderConnectionAuthority>();
    }

    // ---- Helpers ----

    private static readonly Guid AccountId = Guid.Parse("5bb7f0a4-8a5e-4a37-9d7e-1b8f0a6a1c11");

    private static ProviderConnectionConfig Connection(string id, string account = "PA-1") =>
        new(id, "alpaca", id, ConnectionType: ProviderConnectionType.Brokerage, ConnectionMode: ProviderConnectionMode.Live,
            ExternalAccountId: account, TenantId: "tenant-a", CredentialEnvironment: "live");

    private static OrderRequest Order(string id) => new()
    {
        ClientOrderId = id,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 10m,
        LimitPrice = 150m,
        FundAccountId = AccountId
    };

    private static ConfiguredOrderConnectionAuthority Authority(ConfigStore store) =>
        new(store, NullLogger<ConfiguredOrderConnectionAuthority>.Instance);

    private async Task<ConfigStore> SaveAsync(ProviderConnectionsConfig section)
    {
        // The core store: the workstation's save guard checks unrelated sections this test leaves out.
        var path = Path.Combine(_root, "appsettings.json");
        await new ConfigStore(path).SaveAsync(new AppConfig(DataRoot: _root, ProviderConnections: section));
        return new ConfigStore(path);
    }

    private static Task DisableAsync(ConfigStore store) => store.UpdateAsync(config => config with
    {
        ProviderConnections = config.ProviderConnections! with
        {
            Connections = [.. config.ProviderConnections.Connections!.Select(connection => connection with { Enabled = false })]
        }
    });

    private async Task<Host> HostAsync(IOrderConnectionAuthority authority)
    {
        var broker = new Broker { VerifiedPaper = false };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IExecutionGateway>(broker);
        var routing = new BrokerageConfiguration { Gateway = broker.GatewayId };
        routing.BrokerFlows[broker.GatewayId] = new BrokerFlowFlags { PaperOrderFlowEnabled = true };
        services.AddSingleton(routing);
        services.AddSingleton(authority);
        services.AddSingleton(new FileBrokerageOrderRecoveryStore(Path.Combine(_root, "orders.json"), broker.GatewayId));
        var provider = services.BuildServiceProvider();
        var oms = OrderManagementSystemFactory.Create(provider, OrderManagementSystemComposition.BrokerageExecution);
        await oms.StartAsync();
        return new(provider, broker, oms);
    }

    private sealed record Host(ServiceProvider Provider, Broker Broker, OrderManagementSystem Oms) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Oms.DisposeAsync();
            await Provider.DisposeAsync();
        }
    }

    private sealed class SwitchableAuthority : IOrderConnectionAuthority
    {
        public bool Refuse { get; set; }
        public int AllowedCalls { get; init; } = int.MaxValue;
        public int Calls { get; private set; }

        public OrderConnectionRefusal? EvaluateNewOrder(IBrokerageGateway gateway) =>
            ++Calls > AllowedCalls || Refuse ? new(Disabled, "New orders are stopped.") : null;
    }

    /// <summary>
    /// A broker whose session is live for the connection rule. It reports paper execution to the OMS
    /// so these tests need no live-order authority, which is not under test.
    /// </summary>
    private sealed class Broker : IBrokerageGateway, IExecutionGatewayModeProvider, IBrokerageConnectionState,
        IBrokerageAccountIdentity, IBrokerageSyncEnvironment
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();
        public ConcurrentQueue<string> Submitted { get; } = new();
        public ConcurrentQueue<string> Cancelled { get; } = new();
        public ConcurrentQueue<OrderModification> Modified { get; } = new();
        public string? Account { get; init; } = "PA-1";
        public bool VerifiedPaper { get; init; }

        public string GatewayId => "alpaca";
        public string BrokerDisplayName => "Test Broker";
        public BrokerageCapabilities BrokerageCapabilities { get; } = BrokerageCapabilities.UsEquity(modification: true);
        public bool IsConnected => true;
        public ExecutionMode ExecutionMode => ExecutionMode.Paper;
        public long ConnectionGeneration => 1;
        public bool IsExecutionStreamHealthy => true;
        public string? ScopeIdentity => "live:PA-1";
        public bool IsVerifiedPaperSession => VerifiedPaper;
        public string? VerifiedDispatchAccountId => Account;
        public string SyncEnvironment => "live";
        public bool IdentifiesConnectedAccount(string externalAccountId) => externalAccountId == "uuid-1";

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default)
        {
            Submitted.Enqueue(request.ClientOrderId!);
            return Task.FromResult(Report(request.ClientOrderId!, ExecutionReportType.New, OrderStatus.Accepted, request.Quantity));
        }

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default)
        {
            Cancelled.Enqueue(orderId);
            return Task.FromResult(Report("working", ExecutionReportType.Cancelled, OrderStatus.Cancelled, 10m));
        }

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default)
        {
            Modified.Enqueue(modification);
            return Task.FromResult(Report("working", ExecutionReportType.Modified, OrderStatus.Accepted, modification.NewQuantity ?? 10m));
        }

        private static ExecutionReport Report(string id, ExecutionReportType type, OrderStatus status, decimal quantity) => new()
        {
            OrderId = "broker-" + id,
            GatewayOrderId = "broker-" + id,
            ClientOrderId = id,
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            ReportType = type,
            OrderStatus = status,
            OrderQuantity = quantity
        };

        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) => _reports.Reader.ReadAllAsync(ct);
        public Task<AccountInfo> GetAccountInfoAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BrokerPosition>> GetPositionsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BrokerOrder>> GetOpenOrdersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BrokerOrder>>([]);
        public Task<BrokerHealthStatus> CheckHealthAsync(CancellationToken ct = default) => Task.FromResult(BrokerHealthStatus.Healthy());
    }
}
