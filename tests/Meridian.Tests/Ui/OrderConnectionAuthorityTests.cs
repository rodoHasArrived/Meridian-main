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
using CoreConfigStore = Meridian.Application.UI.ConfigStore;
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
    [InlineData("data-only", false)]
    [InlineData("names-no-account", false)]
    public async Task NewOrders_AreStoppedOnlyWhenEveryConnectionForTheAccountIsOff(string setup, bool refused)
    {
        var off = Connection("off") with { Enabled = false };
        var retired = off with { ConnectionId = "old", RetiredAt = DateTimeOffset.UtcNow };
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
            "data-only" => new ProviderConnectionsConfig([off with { ConnectionType = ProviderConnectionType.DataVendor }]),
            "names-no-account" => new ProviderConnectionsConfig([off with { ExternalAccountId = null }]),
            _ => new ProviderConnectionsConfig()
        };
        var store = await SaveAsync(section);
        // The login's own account is another one; the gateway reached the second account it lists.
        static ProviderConnectionConfig Listing(ProviderConnectionConfig connection, bool sync) => connection with
        {
            ExternalAccountId = "PA-2",
            Accounts = [new("PA-2"), new(AccountId, Enabled: sync)]
        };

        var refusal = Authority(store).EvaluateNewOrder(new Broker());

        (refusal?.ReasonCode).Should().Be(refused ? Disabled : null);
        if (refused)
            refusal!.Reason.Should().Contain("disabled or retired").And.Contain("still be cancelled");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GatewayThatDoesNotNameItsAccount_IsStoppedUnlessSomeConnectionIsEnabled(bool anyEnabled, bool refused)
    {
        var store = await SaveAsync(new([Connection("off") with { Enabled = false }, Connection("other", "PA-2") with { Enabled = anyEnabled }]));

        (Authority(store).EvaluateNewOrder(new Broker { Account = null })?.ReasonCode).Should().Be(refused ? Disabled : null);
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
        await new CoreConfigStore(path).SaveAsync(new AppConfig(DataRoot: _root, ProviderConnections: section));
        return new ConfigStore(path);
    }

    private static Task DisableAsync(ConfigStore store) => new CoreConfigStore(store.ConfigPath).UpdateAsync(config => config with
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
