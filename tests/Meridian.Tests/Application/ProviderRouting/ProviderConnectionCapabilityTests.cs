using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using Xunit;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// One connection can offer several capabilities that are used independently. These tests hold the
/// distinction between what a connection is assumed to offer, what its mode lets Meridian use, and
/// what is actually bound, and they hold the router and the operator's report to the same rule.
/// </summary>
public sealed class ProviderConnectionCapabilityTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private static readonly Guid Account = Guid.Parse("7b1e0a52-58a7-4d0f-9a0c-2f6f8c1d9e01");

    private readonly string _directory;
    private readonly string _configPath;

    public ProviderConnectionCapabilityTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"meridian-connection-capabilities-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _configPath = Path.Combine(_directory, "appsettings.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- The shared rule ----

    [Theory]
    [InlineData(ProviderConnectionMode.ReadOnly, ProviderCapabilitySupportBasis.RefusedByConnectionMode)]
    [InlineData(ProviderConnectionMode.Research, ProviderCapabilitySupportBasis.RefusedByConnectionMode)]
    [InlineData(ProviderConnectionMode.Paper, ProviderCapabilitySupportBasis.AssumedFromConnectionType)]
    [InlineData(ProviderConnectionMode.Live, ProviderCapabilitySupportBasis.AssumedFromConnectionType)]
    public void Evaluate_OrderExecutionOnABrokerage_FollowsTheConnectionMode(
        ProviderConnectionMode mode, ProviderCapabilitySupportBasis expected)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Broker("broker", mode), adapter: null, ProviderCapabilityKind.OrderExecution);

        evaluation.Basis.Should().Be(expected);
        evaluation.IsSupported.Should().Be(expected is ProviderCapabilitySupportBasis.AssumedFromConnectionType);
    }

    [Theory]
    [InlineData(ProviderCapabilityKind.AccountBalances)]
    [InlineData(ProviderCapabilityKind.AccountPositions)]
    [InlineData(ProviderCapabilityKind.ExecutionHistory)]
    [InlineData(ProviderCapabilityKind.ReconciliationFeed)]
    public void Evaluate_ReadOnlyBrokerage_StillOffersItsReadCapabilities(ProviderCapabilityKind capability)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Broker("broker", ProviderConnectionMode.ReadOnly), adapter: null, capability);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.AssumedFromConnectionType);
        evaluation.Reason.Should().BeNull();
    }

    [Fact]
    public void Evaluate_AdapterDeclaringOrderExecution_DoesNotOverrideAReadOnlyConnection()
    {
        var adapter = new StubAdapter("broker-family", ProviderCapabilityKind.OrderExecution);

        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Broker("broker", ProviderConnectionMode.ReadOnly), adapter, ProviderCapabilityKind.OrderExecution);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.RefusedByConnectionMode);
        evaluation.Reason.Should().Be(
            "Connection 'broker' is in ReadOnly mode; 'OrderExecution' requires a Paper or Live connection.");
    }

    [Fact]
    public void Evaluate_Bank_OffersCashAndStatementsAndNeverOrderExecution()
    {
        // Live mode is deliberate: a mode that allows instructions does not make a bank a broker.
        var bank = Bank("bank") with { ConnectionMode = ProviderConnectionMode.Live };

        ProviderConnectionCapabilitySupport.Evaluate(bank, null, ProviderCapabilityKind.CashTransactions).Basis
            .Should().Be(ProviderCapabilitySupportBasis.AssumedFromConnectionType);
        ProviderConnectionCapabilitySupport.Evaluate(bank, null, ProviderCapabilityKind.BankStatements).Basis
            .Should().Be(ProviderCapabilitySupportBasis.AssumedFromConnectionType);
        ProviderConnectionCapabilitySupport.Evaluate(bank, null, ProviderCapabilityKind.OrderExecution).Basis
            .Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        ProviderConnectionCapabilitySupport.Evaluate(bank, null, ProviderCapabilityKind.HistoricalBars).Basis
            .Should().Be(ProviderCapabilitySupportBasis.NotSupported);
    }

    // ---- The router ----

    [Fact]
    public async Task Route_OrderExecutionToAReadOnlyBrokerage_IsRefusedAndNamesTheMode()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.ReadOnly)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "broker", Account)]);
        var health = new RecordingHealthSource();
        var router = new ProviderRoutingService(store, health, new StubCatalog());

        var result = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: Account), Tenant);

        result.IsSuccess.Should().BeFalse();
        result.SelectedDecision.Should().BeNull();
        result.Candidates.Should().BeEmpty();
        result.SkippedCandidates.Should().ContainSingle().Which.Should().Be(
            "Connection 'broker' is in ReadOnly mode; 'OrderExecution' requires a Paper or Live connection.");
        health.Requested.Should().BeEmpty("a connection that may not be used is not probed");
    }

    [Fact]
    public async Task Route_ReadOnlyBrokerage_StillServesBalancesWhileRefusingOrders()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.ReadOnly)],
            [
                Bind("execution", ProviderCapabilityKind.OrderExecution, "broker", Account),
                Bind("balances", ProviderCapabilityKind.AccountBalances, "broker", Account)
            ]);
        var router = new ProviderRoutingService(store, new RecordingHealthSource(), new StubCatalog());

        var balances = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.AccountBalances, AccountId: Account), Tenant);
        var orders = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: Account), Tenant);

        balances.IsSuccess.Should().BeTrue();
        balances.SelectedDecision!.ConnectionId.Should().Be("broker");
        orders.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task Route_OrderExecutionToAPaperBrokerage_IsSelected()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "broker", Account)]);
        var router = new ProviderRoutingService(store, new RecordingHealthSource(), new StubCatalog());

        var result = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: Account), Tenant);

        // The default order-execution policy requires a production-ready connection; this one is.
        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ConnectionId.Should().Be("broker");
    }

    [Fact]
    public async Task Route_ReadOnlyBrokerage_IsNotOfferedAsAnOrderExecutionFallback()
    {
        var store = await SaveAsync(
            [Broker("primary", ProviderConnectionMode.Paper), Broker("backup", ProviderConnectionMode.ReadOnly)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "primary", Account) with { FailoverConnectionIds = ["backup"] }],
            policies: [new ProviderPolicyConfig("orders", ProviderCapabilityKind.OrderExecution, ProviderSafetyMode.HealthAwareFailover)]);
        var router = new ProviderRoutingService(store, new RecordingHealthSource(), new StubCatalog());

        var result = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: Account), Tenant);

        result.Candidates.Select(candidate => candidate.ConnectionId).Should().Equal("primary");
        result.SkippedCandidates.Should().Contain(
            "Fallback: Connection 'backup' is in ReadOnly mode; 'OrderExecution' requires a Paper or Live connection.");
    }

    // ---- The operator's report ----

    [Fact]
    public async Task Report_PaperBrokerage_ListsEachCapabilityWithItsOwnState()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper) with { ProductionReady = false, ExternalAccountId = "PA-1" }],
            [
                Bind("execution", ProviderCapabilityKind.OrderExecution, "broker", Account),
                Bind("balances", ProviderCapabilityKind.AccountBalances, "broker", Account),
                Bind("balances-workspace", ProviderCapabilityKind.AccountBalances, "broker", accountId: null)
            ]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Subject;

        report.ConnectionMode.Should().Be("Paper");
        report.ExternalAccountId.Should().Be("PA-1");
        report.Certification.Should().BeNull("no certification was retained, which is not the same as a failed one");
        report.Capabilities.Select(row => row.Capability).Should().Equal(
            "OrderExecution", "ExecutionHistory", "AccountBalances", "AccountPositions", "ReconciliationFeed");
        report.Capabilities.Should().OnlyContain(row => row.Support == "AssumedFromConnectionType");
        report.Notes.Should().Equal(
            ProviderConnectionCapabilityService.ScopeNote, ProviderConnectionCapabilityService.AssumedNote);

        var orders = Row(report, "OrderExecution");
        orders.State.Should().Be("NotProductionReady");
        orders.SendsInstructions.Should().BeTrue();
        orders.IsAccountCapability.Should().BeTrue();
        orders.RequiresProductionReady.Should().BeTrue();
        orders.PolicyIsDefault.Should().BeTrue();
        orders.SafetyMode.Should().Be("NoAutomaticFailover");
        (orders.EnabledBindingCount, orders.AccountScopedBindingCount).Should().Be((1, 1));

        var balances = Row(report, "AccountBalances");
        balances.State.Should().Be("Configured");
        balances.SendsInstructions.Should().BeFalse();
        (balances.EnabledBindingCount, balances.AccountScopedBindingCount).Should().Be((2, 1));
        balances.Reason.Should().StartWith("2 enabled bindings send this capability to the connection.");

        Row(report, "AccountPositions").State.Should().Be("NotBound");
        Row(report, "ExecutionHistory").State.Should().Be("NotBound");
        Row(report, "ReconciliationFeed").State.Should().Be("NotBound");
    }

    [Fact]
    public async Task Report_ReadOnlyBrokerageBoundToOrders_ShowsTheModeAsTheBlock_AndTheRouterAgrees()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.ReadOnly)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "broker", Account)]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();
        var routed = await new ProviderRoutingService(store, new RecordingHealthSource(), new StubCatalog())
            .RouteForTenantAsync(new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: Account), Tenant);

        var orders = Row(report, "OrderExecution");
        orders.Support.Should().Be("RefusedByConnectionMode");
        orders.State.Should().Be("BlockedByConnectionMode");
        orders.EnabledBindingCount.Should().Be(1);
        routed.SkippedCandidates.Should().Equal(orders.Reason);
    }

    // The default policy for an account capability gates a request that names an account unless the
    // binding is for an account. A workspace-wide binding alone must not read as set up.
    [Fact]
    public async Task Report_AccountCapabilityBoundOnlyWorkspaceWide_NeedsAnAccountBinding_AndTheRouterGatesIt()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper)],
            [Bind("balances-wide", ProviderCapabilityKind.AccountBalances, "broker", accountId: null)]);

        var balances = Row((await Service(store).GetReportsForTenantAsync(Tenant)).Single(), "AccountBalances");
        var routed = await new ProviderRoutingService(store, new RecordingHealthSource(), new StubCatalog())
            .RouteForTenantAsync(new ProviderRouteContext(ProviderCapabilityKind.AccountBalances, AccountId: Account), Tenant);

        balances.State.Should().Be("NeedsAccountScopedBinding");
        (balances.EnabledBindingCount, balances.AccountScopedBindingCount).Should().Be((1, 0));
        routed.IsSuccess.Should().BeFalse();
        routed.PolicyGate.Should().Contain("account-scoped");
    }

    [Fact]
    public async Task Report_PolicyNotRequiringAnAccountBinding_AcceptsAWorkspaceWideOne()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper)],
            [Bind("balances-wide", ProviderCapabilityKind.AccountBalances, "broker", accountId: null)],
            policies: [new ProviderPolicyConfig("balances", ProviderCapabilityKind.AccountBalances,
                ProviderSafetyMode.NoAutomaticFailover, RequireExplicitBinding: false)]);

        Row((await Service(store).GetReportsForTenantAsync(Tenant)).Single(), "AccountBalances").State.Should().Be("Configured");
    }

    [Fact]
    public async Task Report_Bank_ListsCashCapabilitiesAndNoTradingRow()
    {
        var store = await SaveAsync(
            [Bank("bank")],
            [Bind("statements", ProviderCapabilityKind.BankStatements, "bank", Account)]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();

        report.Capabilities.Select(row => row.Capability).Should().Equal(
            "AccountBalances", "CashTransactions", "BankStatements", "ReconciliationFeed");
        report.Capabilities.Should().OnlyContain(row => !row.SendsInstructions);
        Row(report, "BankStatements").State.Should().Be("Configured");
        Row(report, "CashTransactions").State.Should().Be("NotBound");
    }

    [Fact]
    public async Task Report_BindingToACapabilityTheConnectionDoesNotOffer_IsShownAsSkipped()
    {
        var store = await SaveAsync(
            [Bank("bank")],
            [Bind("orders-on-a-bank", ProviderCapabilityKind.OrderExecution, "bank", Account)]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();

        var orders = Row(report, "OrderExecution");
        orders.Support.Should().Be("NotSupported");
        orders.State.Should().Be("BoundButNotSupported");
        orders.Reason.Should().Be(
            "A binding sends 'OrderExecution' to this connection, but provider family 'bank-family' does not support capability 'OrderExecution'. The binding is skipped.");
    }

    [Fact]
    public async Task Report_DataVendorWithAnAdapter_ListsOnlyWhatTheAdapterDeclared()
    {
        var store = await SaveAsync(
            [new ProviderConnectionConfig("bars", "bars-only", "Bars vendor", TenantId: Tenant)],
            [new ProviderBindingConfig("bars-binding", ProviderCapabilityKind.HistoricalBars, "bars")]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();

        var row = report.Capabilities.Should().ContainSingle().Subject;
        row.Capability.Should().Be("HistoricalBars");
        row.Support.Should().Be("DeclaredByAdapter");
        row.State.Should().Be("Configured");
        row.IsAccountCapability.Should().BeFalse();
        report.Notes.Should().Equal(ProviderConnectionCapabilityService.ScopeNote);
    }

    [Fact]
    public async Task Report_DisabledConnection_SaysSoOnEveryRow()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper) with { Enabled = false }],
            [Bind("balances", ProviderCapabilityKind.AccountBalances, "broker", Account)]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();

        report.Enabled.Should().BeFalse();
        report.Capabilities.Should().NotBeEmpty().And.OnlyContain(row => row.State == "ConnectionDisabled");
        report.Capabilities.Should().OnlyContain(row => row.Support == "AssumedFromConnectionType",
            "a disabled connection still shows what it would offer");
    }

    [Fact]
    public async Task Report_ConfiguredPolicy_ReplacesTheDefaultRequirement()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper) with { ProductionReady = false }],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "broker", Account)],
            policies: [new ProviderPolicyConfig("orders", ProviderCapabilityKind.OrderExecution,
                ProviderSafetyMode.ManualApprovalRequired, RequireExplicitBinding: true, RequireProductionReady: false)]);

        var orders = Row((await Service(store).GetReportsForTenantAsync(Tenant)).Single(), "OrderExecution");

        orders.State.Should().Be("Configured");
        orders.PolicyIsDefault.Should().BeFalse();
        orders.SafetyMode.Should().Be("ManualApprovalRequired");
        orders.RequiresProductionReady.Should().BeFalse();
    }

    [Fact]
    public async Task Report_Certification_IsExpiredOnlyAfterItsExpiry()
    {
        var expires = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Paper)],
            [],
            certifications: [new ProviderCertificationConfig("broker", "Passed",
                LastRunAt: expires.AddDays(-30), ExpiresAt: expires, ProductionReady: true)]);

        var before = (await Service(store, expires.AddSeconds(-1)).GetReportsForTenantAsync(Tenant)).Single();
        var after = (await Service(store, expires).GetReportsForTenantAsync(Tenant)).Single();

        before.Certification.Should().Be(new ProviderConnectionCertificationSummaryDto("Passed", expires.AddDays(-30), expires, Expired: false));
        after.Certification!.Expired.Should().BeTrue();
    }

    [Fact]
    public async Task Report_NeverIncludesAnotherTenantsConnection_OrAnAmbiguousOne()
    {
        var store = await SaveAsync(
            [
                Broker("mine", ProviderConnectionMode.Paper),
                Broker("theirs", ProviderConnectionMode.Paper) with { TenantId = "tenant-b" },
                Broker("unowned", ProviderConnectionMode.Paper) with { TenantId = null },
                Broker("twice", ProviderConnectionMode.Paper),
                Broker("TWICE", ProviderConnectionMode.Paper)
            ],
            [Bind("theirs-balances", ProviderCapabilityKind.AccountBalances, "theirs", Account)]);

        var reports = await Service(store).GetReportsForTenantAsync(Tenant);

        reports.Select(report => report.ConnectionId).Should().Equal("mine");
        (await Service(store).GetReportsForTenantAsync("tenant-c")).Should().BeEmpty();
    }

    [Fact]
    public async Task Report_ObservesCancellation()
    {
        var store = await SaveAsync([Broker("broker", ProviderConnectionMode.Paper)], []);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => Service(store).GetReportsForTenantAsync(Tenant, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Saved, not routed ----

    [Fact]
    public async Task SavedConnectionWithoutABinding_SaysSo_AndRoutingItMakesTheRouterSelectIt()
    {
        var store = await SaveAsync([Vendor("bars")], []);

        var saved = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();
        saved.Routing!.State.Should().Be("NotRouted");
        Row(saved, "HistoricalBars").CanBind.Should().BeTrue();

        var routed = await Service(store).BindForTenantAsync("BARS", Tenant, ["HistoricalBars"], "operator-1");
        await Service(store).BindForTenantAsync("bars", Tenant, ["HistoricalBars"], "operator-1");

        routed!.Routing!.State.Should().Be("Bound");
        Row(routed, "HistoricalBars").CanBind.Should().BeFalse();
        store.LoadRequired().ProviderConnections!.Bindings.Should().ContainSingle("a repeated request adds nothing");
        (await RouteBarsAsync(store)).SelectedDecision!.ConnectionId.Should().Be("bars");
    }

    [Fact]
    public async Task RoutingASecondConnection_RanksItAfterTheOneInUse_AndKeepsToItsOwnScope()
    {
        var store = await SaveAsync(
            [Vendor("first"), Vendor("second"), Vendor("fund") with { Scope = new ProviderConnectionScope(FundProfileId: "fund-1") }],
            [Bind("first-bars", ProviderCapabilityKind.HistoricalBars, "first", accountId: null) with { Priority = 300 }]);

        await Service(store).BindForTenantAsync("second", Tenant, ["HistoricalBars"], "operator-1");
        await Service(store).BindForTenantAsync("fund", Tenant, ["HistoricalBars"], "operator-1");

        var bindings = store.LoadRequired().ProviderConnections!.Bindings!;
        bindings.Select(binding => (binding.ConnectionId, binding.Priority)).Should().Equal(("first", 300), ("second", 310), ("fund", 320));
        bindings[2].Target!.FundProfileId.Should().Be("fund-1");
        (await RouteBarsAsync(store)).SelectedDecision!.ConnectionId.Should().Be("first");
    }

    [Fact]
    public async Task OrdersAndAccountCapabilities_AreNotOffered_AndAreRefusedWhenAsked()
    {
        var store = await SaveAsync([Broker("broker", ProviderConnectionMode.Live)], []);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();
        report.Routing!.State.Should().Be("NotRouted");
        report.Routing.Summary.Should().Contain("Account sync does not need a binding");
        report.Capabilities.Should().NotContain(row => row.CanBind);
        Row(report, "ReconciliationFeed").BindNote.Should().Contain("reported as covered");
        Row(report, "OrderExecution").BindNote.Should().Contain("sends instructions");
        Row(report, "AccountBalances").BindNote.Should().Contain("one fund account");

        var orders = () => Service(store).BindForTenantAsync("broker", Tenant, ["AccountBalances", "OrderExecution"], "operator-1");
        var numeric = () => Service(store).BindForTenantAsync("broker", Tenant, [((int)ProviderCapabilityKind.OrderExecution).ToString()], "operator-1");
        await orders.Should().ThrowAsync<InvalidOperationException>();
        await numeric.Should().ThrowAsync<ArgumentException>();
        store.LoadRequired().ProviderConnections!.Bindings.Should().BeEmpty("one refused capability adds none of them");
    }

    [Fact]
    public async Task ConnectionForOneFundAccount_IsOfferedItsAccountReads_ButNeverOrders()
    {
        var store = await SaveAsync([Broker("broker", ProviderConnectionMode.Live) with { Scope = new ProviderConnectionScope(AccountId: Account) }], []);

        var report = await Service(store).BindForTenantAsync("broker", Tenant, ["AccountBalances"], "operator-1");

        Row(report!, "AccountBalances").State.Should().Be("Configured");
        Row(report!, "OrderExecution").CanBind.Should().BeFalse();
        store.LoadRequired().ProviderConnections!.Bindings.Should().ContainSingle().Which.Target!.AccountId.Should().Be(Account);
    }

    [Fact]
    public async Task RemovingABinding_UndoesTheRouting_AndLeavesEveryOtherBinding()
    {
        var store = await SaveAsync([Vendor("bars"), Vendor("other")],
            [Bind("other-bars", ProviderCapabilityKind.HistoricalBars, "other", accountId: null)]);
        var added = (await Service(store).BindForTenantAsync("bars", Tenant, ["HistoricalBars"], "operator-1"))!.Bindings.Should().ContainSingle().Subject;
        added.CanRemove.Should().BeTrue();
        added.Notes.Should().Contain("operator-1");
        added.RemoveNote.Should().Contain("still bound for this capability: other.");

        var after = await Service(store).UnbindForTenantAsync("BARS", Tenant, added.BindingId, "operator-2");

        after!.Routing!.State.Should().Be("NotRouted");
        after.Bindings.Should().BeEmpty();
        Row(after, "HistoricalBars").CanBind.Should().BeTrue();
        store.LoadRequired().ProviderConnections!.Bindings.Should().ContainSingle().Which.BindingId.Should().Be("other-bars");
        var again = () => Service(store).UnbindForTenantAsync("bars", Tenant, added.BindingId, "operator-2");
        await again.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no longer retained*");
    }

    [Fact]
    public async Task RemovingABinding_RefusesOrdersOtherConnectionsAndOtherTenants()
    {
        var store = await SaveAsync(
            [Broker("broker", ProviderConnectionMode.Live), Vendor("bars"), Vendor("theirs") with { TenantId = "tenant-b" }],
            [
                .. new[] { ProviderCapabilityKind.OrderExecution, ProviderCapabilityKind.OrderCancellation, ProviderCapabilityKind.OrderPreview, ProviderCapabilityKind.OrderStatus }
                    .Select(capability => Bind(capability.ToString(), capability, "broker", Account)),
                Bind("mine", ProviderCapabilityKind.HistoricalBars, "bars", accountId: null),
                Bind("foreign", ProviderCapabilityKind.HistoricalBars, "theirs", accountId: null)
            ]);
        var service = Service(store);

        (await service.GetReportsForTenantAsync(Tenant)).Single(report => report.ConnectionId == "broker").Bindings
            .Should().HaveCount(4).And.OnlyContain(binding => !binding.CanRemove);
        foreach (var (connection, binding) in new[] { ("broker", "OrderExecution"), ("broker", "OrderCancellation"), ("broker", "OrderPreview"), ("broker", "OrderStatus"), ("broker", "mine"), ("bars", "foreign") })
        {
            var act = () => service.UnbindForTenantAsync(connection, Tenant, binding, "operator-1");
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        (await service.UnbindForTenantAsync("theirs", Tenant, "foreign", "operator-1")).Should().BeNull();
        store.LoadRequired().ProviderConnections!.Bindings.Should().HaveCount(6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovingTheLastBinding_SaysWhenTheHostDefaultReturns(bool enabled)
    {
        var binding = Bind("bars", ProviderCapabilityKind.HistoricalBars, "bars", accountId: null) with { Enabled = enabled };
        var store = await SaveAsync([Vendor("bars")], [binding]);
        var without = (await Service(store).GetReportsForTenantAsync(Tenant)).Single().Bindings.Should().ContainSingle().Subject;
        without.RemoveNote.Should().Contain(enabled ? "find no connection" : "changes no routing");

        await store.UpdateRequiredAsync(cfg => (cfg with { DataSources = new DataSourcesConfig(DefaultHistoricalSourceId: "host") }, true), default);

        (await Service(store).GetReportsForTenantAsync(Tenant)).Single().Bindings.Single().RemoveNote.Should().Contain("default data source serves this capability again");
    }

    [Fact]
    public async Task ReconciliationFeed_NeedsAConnectionForOneFundAccount_WhateverThePolicySays()
    {
        var store = await SaveAsync(
            [Broker("wide", ProviderConnectionMode.ReadOnly), Broker("one", ProviderConnectionMode.ReadOnly) with { Scope = new ProviderConnectionScope(AccountId: Account) }],
            [],
            policies: [new ProviderPolicyConfig("feed", ProviderCapabilityKind.ReconciliationFeed, ProviderSafetyMode.NoAutomaticFailover, RequireExplicitBinding: false)]);

        var wide = () => Service(store).BindForTenantAsync("wide", Tenant, ["ReconciliationFeed"], "operator-1");
        await wide.Should().ThrowAsync<InvalidOperationException>().WithMessage("*other accounts would be reported as covered*");
        Row((await Service(store).BindForTenantAsync("one", Tenant, ["ReconciliationFeed"], "operator-1"))!, "ReconciliationFeed").State.Should().Be("Configured");

        var binding = store.LoadRequired().ProviderConnections!.Bindings.Should().ContainSingle().Subject;
        binding.Target!.AccountId.Should().Be(Account);
        binding.Notes.Should().Contain("operator-1");
    }

    [Fact]
    public async Task ConnectionSyncingSeveralAccounts_IsNotOfferedAccountData()
    {
        var several = Broker("broker", ProviderConnectionMode.ReadOnly) with
        {
            Scope = new ProviderConnectionScope(AccountId: Account),
            ExternalAccountId = "A-1",
            Accounts = [new("A-1"), new("A-2")]
        };
        var both = (await Service(await SaveAsync([several], [])).GetReportsForTenantAsync(Tenant)).Single();
        var oneOn = (await Service(await SaveAsync([several with { Accounts = [new("A-1"), new("A-2", Enabled: false)] }], []))
            .GetReportsForTenantAsync(Tenant)).Single();

        foreach (var capability in new[] { "AccountBalances", "ReconciliationFeed" })
        {
            Row(both, capability).BindNote.Should().Contain("cannot say which one");
            Row(oneOn, capability).CanBind.Should().BeTrue();
        }
    }

    [Fact]
    public async Task AccountBinding_KeepsMeaningTheAccountItWasMadeFor()
    {
        var one = Broker("broker", ProviderConnectionMode.ReadOnly) with { Scope = new ProviderConnectionScope(AccountId: Account), ExternalAccountId = "A-1" };
        var vendor = Vendor("bars") with { ExternalAccountId = "A-9" };
        var store = await SaveAsync([one, vendor], []);
        await Service(store).BindForTenantAsync("broker", Tenant, ["AccountBalances"], "operator-1");
        await Service(store).BindForTenantAsync("bars", Tenant, ["HistoricalBars"], "operator-1");
        async Task<ProviderConnectionCapabilityReportDto> WithAccountsAsync(params ProviderConnectionAccountDto[] accounts)
        {
            await store.UpdateRequiredAsync(cfg => (cfg with
            { ProviderConnections = cfg.ProviderConnections! with { Connections = [one with { Accounts = accounts }, vendor] } }, true), default);
            return (await Service(store).GetReportsForTenantAsync(Tenant)).Single(report => report.ConnectionId == "broker");
        }

        store.LoadRequired().ProviderConnections!.Bindings!.Select(binding => (binding.Capability, binding.ExternalAccountId)).Should().BeEquivalentTo(
            [(ProviderCapabilityKind.AccountBalances, (string?)"A-1"), (ProviderCapabilityKind.HistoricalBars, null)]);
        var second = await WithAccountsAsync(new("A-1"), new("A-2"));
        Row(second, "AccountBalances").State.Should().Be("Configured");
        second.Bindings.Single(binding => binding.Capability == "AccountBalances").Limit.Should().Contain($"fund account {Account}").And.EndWith("external account A-1");
        Row(await WithAccountsAsync(new("A-1", Enabled: false), new("A-2")), "AccountBalances").State.Should().Be("BoundToUnavailableAccount");
    }

    [Fact]
    public async Task Bound_NamesOtherConnectionsForTheSameCapability_ButNeverAnotherTenants()
    {
        var store = await SaveAsync(
            [Vendor("mine"), Vendor("rival"), Vendor("off") with { Enabled = false }, Vendor("theirs") with { TenantId = "tenant-b" }],
            [.. new[] { "mine", "rival", "off", "theirs" }.Select(id => Bind(id, ProviderCapabilityKind.HistoricalBars, id, accountId: null))]);

        var routing = (await Service(store).GetReportsForTenantAsync(Tenant)).Single(report => report.ConnectionId == "mine").Routing!;

        routing.State.Should().Be("Bound");
        routing.Summary.Should().Contain("may be used first: rival.").And.NotContain("theirs").And.NotContain("off");
    }

    [Fact]
    public async Task BackupOnly_NeedsAUsablePrimaryOfTheSameTenant_AndAPolicyThatAllowsIt()
    {
        async Task<string> StateAsync(ProviderConnectionConfig primary, ProviderSafetyMode? tighter = null)
        {
            var store = await SaveAsync([primary, Vendor("backup")],
                [Bind("bars", ProviderCapabilityKind.HistoricalBars, "primary", accountId: null) with { FailoverConnectionIds = ["backup"], SafetyModeOverride = tighter }]);
            return (await Service(store).GetReportsForTenantAsync(Tenant)).Single(report => report.ConnectionId == "backup").Routing!.State;
        }

        (await StateAsync(Vendor("primary"))).Should().Be("BackupOnly");
        (await StateAsync(Vendor("primary") with { Enabled = false })).Should().Be("NotRouted");
        (await StateAsync(Vendor("primary") with { TenantId = "tenant-b" })).Should().Be("NotRouted");
        (await StateAsync(Vendor("primary"), ProviderSafetyMode.NoAutomaticFailover)).Should().Be("NotRouted");
    }

    [Fact]
    public async Task Routing_DoesNotReplaceTheHostDefault_OrRepeatABindingThatWasTurnedOff()
    {
        var store = await SaveAsync([Vendor("bars")], [Bind("off", ProviderCapabilityKind.HistoricalBars, "bars", accountId: null) with { Enabled = false }]);
        var turnedOff = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();
        Row(turnedOff, "HistoricalBars").BindNote.Should().Contain("turned off");

        await store.SaveAsync(new AppConfig(
            DataSources: new DataSourcesConfig(DefaultHistoricalSourceId: "host-default"),
            ProviderConnections: new ProviderConnectionsConfig(Connections: [Vendor("bars")])));
        var behindDefault = (await Service(store).GetReportsForTenantAsync(Tenant)).Single();
        Row(behindDefault, "HistoricalBars").BindNote.Should().Contain("default data source");
        var act = () => Service(store).BindForTenantAsync("bars", Tenant, ["HistoricalBars"], "operator-1");
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task RoutingState_DistinguishesBackupBlockedDisabledAndForeignConnections()
    {
        var store = await SaveAsync(
            [
                Vendor("primary"), Vendor("backup"), Vendor("off") with { Enabled = false },
                Broker("blocked", ProviderConnectionMode.Paper) with { ProductionReady = false },
                Vendor("theirs") with { TenantId = "tenant-b" }
            ],
            [
                Bind("bars", ProviderCapabilityKind.HistoricalBars, "primary", accountId: null) with { FailoverConnectionIds = ["backup"] },
                Bind("orders", ProviderCapabilityKind.OrderExecution, "blocked", Account)
            ]);

        (await Service(store).GetReportsForTenantAsync(Tenant)).ToDictionary(report => report.ConnectionId, report => report.Routing!.State)
            .Should().Equal(new Dictionary<string, string>
            {
                ["primary"] = "Bound",
                ["backup"] = "BackupOnly",
                ["off"] = "Disabled",
                ["blocked"] = "Blocked"
            });
        (await Service(store).BindForTenantAsync("theirs", Tenant, ["HistoricalBars"], "operator-1")).Should().BeNull();
    }

    private static ProviderConnectionConfig Vendor(string id)
        => new(id, "bars-only", id, ProviderConnectionType.DataVendor, ProviderConnectionMode.ReadOnly, TenantId: Tenant);

    private static async Task<ProviderRouteResult> RouteBarsAsync(ConfigStore store)
        => await new ProviderRoutingService(store, new RecordingHealthSource(), new StubCatalog())
            .RouteForTenantAsync(new ProviderRouteContext(ProviderCapabilityKind.HistoricalBars), Tenant);

    // ---- Fixtures ----

    private static ProviderConnectionCapabilityRowDto Row(ProviderConnectionCapabilityReportDto report, string capability)
        => report.Capabilities.Should().ContainSingle(row => row.Capability == capability).Subject;

    private static ProviderConnectionConfig Broker(string id, ProviderConnectionMode mode)
        => new(id, "broker-family", id, ProviderConnectionType.Brokerage, mode, ProductionReady: true, TenantId: Tenant);

    private static ProviderConnectionConfig Bank(string id)
        => new(id, "bank-family", id, ProviderConnectionType.Bank, ProviderConnectionMode.ReadOnly, ProductionReady: true, TenantId: Tenant);

    private static ProviderBindingConfig Bind(string id, ProviderCapabilityKind capability, string connectionId, Guid? accountId)
        => new(id, capability, connectionId, Target: new ProviderBindingTarget(AccountId: accountId));

    private static ProviderConnectionCapabilityService Service(ConfigStore store, DateTimeOffset? now = null)
        => new(store, new StubCatalog(), new FixedTime(now ?? new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)));

    private async Task<ConfigStore> SaveAsync(
        ProviderConnectionConfig[] connections,
        ProviderBindingConfig[] bindings,
        ProviderPolicyConfig[]? policies = null,
        ProviderCertificationConfig[]? certifications = null)
    {
        var store = new ConfigStore(_configPath);
        await store.SaveAsync(new AppConfig(ProviderConnections: new ProviderConnectionsConfig(
            Connections: connections, Bindings: bindings, Policies: policies, Certifications: certifications)));
        return store;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Brokers and banks have no adapter, as in the runtime catalog; the data vendor has one.</summary>
    private sealed class StubCatalog : IProviderFamilyCatalogService
    {
        public IReadOnlyList<IProviderFamilyAdapter> GetFamilies() => [new StubAdapter("bars-only", ProviderCapabilityKind.HistoricalBars)];

        public IProviderFamilyAdapter? GetFamily(string providerFamilyId)
            => providerFamilyId == "bars-only" ? new StubAdapter("bars-only", ProviderCapabilityKind.HistoricalBars) : null;
    }

    private sealed class StubAdapter(string familyId, params ProviderCapabilityKind[] capabilities) : IProviderFamilyAdapter
    {
        public string ProviderFamilyId => familyId;

        public string DisplayName => familyId;

        public string Description => "test adapter";

        public IReadOnlyList<ProviderCapabilityDescriptor> CapabilityDescriptors
            => capabilities.Select(capability => new ProviderCapabilityDescriptor(capability, capability.ToString())).ToArray();

        public bool SupportsCapability(ProviderCapabilityKind capability) => capabilities.Contains(capability);

        public Task InitializeConnectionAsync(string connectionId, ProviderConnectionScope scope, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<ProviderConnectionTestResult> TestConnectionAsync(string connectionId, CancellationToken ct = default)
            => throw new NotSupportedException("These tests contact no provider.");

        public ValueTask<object?> ResolveCapabilityAsync(ProviderCapabilityKind capability, CancellationToken ct = default)
            => throw new NotSupportedException("These tests resolve no provider client.");
    }

    private sealed class RecordingHealthSource : IProviderConnectionHealthSource
    {
        public List<string> Requested { get; } = [];

        public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(string connectionId, string providerFamilyId, CancellationToken ct = default)
        {
            Requested.Add(connectionId);
            return ValueTask.FromResult(new ProviderConnectionHealthSnapshot(
                connectionId, providerFamilyId, IsHealthy: true, Status: "healthy", Score: 100, CheckedAt: DateTimeOffset.UnixEpoch));
        }
    }
}
