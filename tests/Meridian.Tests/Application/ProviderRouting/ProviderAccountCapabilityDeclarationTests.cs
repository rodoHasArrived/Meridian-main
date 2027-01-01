using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Plaid;
using Meridian.Core.Config;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Xunit;
using AdapterCatalog = Meridian.Infrastructure.Adapters.Core.ProviderCapabilityDescriptorCatalog;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// A provider family's account capabilities come from the adapter code this build contains, not
/// from the type an operator gave the connection. These tests hold the declarations to the adapter
/// types, hold the router and the report to the declarations, and hold the older assumption in
/// place for a family the catalog does not know.
/// </summary>
public sealed class ProviderAccountCapabilityDeclarationTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private static readonly Guid Account = Guid.Parse("5d0c9a4e-6f0b-4b7e-8f51-0a4a4f1c7b02");

    private readonly string _directory;

    public ProviderAccountCapabilityDeclarationTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"meridian-account-capabilities-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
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

    // ---- The declarations ----

    // These exact sets predate the move from family exceptions to positive read declarations.
    [Theory]
    [InlineData("alpaca", "OrderExecution ExecutionHistory AccountBalances AccountPositions CashTransactions ReconciliationFeed MarginAndFinancing MarginRequirements")]
    [InlineData("ibkr", "OrderExecution ExecutionHistory AccountBalances AccountPositions ReconciliationFeed SettlementStatus MarginAndFinancing MarginRequirements")]
    [InlineData("robinhood", "OrderExecution ExecutionHistory AccountBalances AccountPositions CashTransactions ReconciliationFeed SettlementStatus MarginAndFinancing SecuritiesBorrow BorrowAvailability MarginRequirements CollateralHoldings")]
    [InlineData("snaptrade", "AccountBalances AccountPositions")]
    [InlineData("schwab", "AccountBalances AccountPositions")]
    [InlineData("ibkr-web", "AccountBalances AccountPositions")]
    [InlineData("ib-flex", "ExecutionHistory AccountBalances AccountPositions CashTransactions ReconciliationFeed SettlementStatus MarginAndFinancing SecuritiesBorrow BorrowAvailability MarginRequirements CollateralHoldings")]
    [InlineData("plaid", "AccountBalances CashTransactions BankStatements ReconciliationFeed")]
    public void CompatibilityMatrix_PreservesEveryEstablishedAccountOffer(string family, string offers)
    {
        ProviderAccountCapabilityCatalog.ForFamily(family).Select(item => item.Capability.ToString())
            .Should().BeEquivalentTo(offers.Split(' '));
    }

    [Fact]
    public void NewReader_OnlyGainsTheOptionalFactsItExplicitlyDeclares()
    {
        var minimal = ProviderAccountCapabilityCatalog.DescribeBrokerage("new", null, typeof(MinimalReader));
        minimal.Select(item => item.Capability).Should().Equal(
            ProviderCapabilityKind.AccountBalances, ProviderCapabilityKind.AccountPositions);

        var richer = ProviderAccountCapabilityCatalog.DescribeBrokerage("new", null, typeof(SettlementReader));
        richer.Select(item => item.Capability).Should().BeEquivalentTo(
            new[] { ProviderCapabilityKind.AccountBalances, ProviderCapabilityKind.AccountPositions, ProviderCapabilityKind.SettlementStatus });

        var supplementary = ProviderAccountCapabilityCatalog.DescribeBrokerage("new", null,
            typeof(Meridian.Infrastructure.Adapters.Alpaca.AlpacaBrokerageGateway));
        supplementary.Should().NotContain(item => item.Capability == ProviderCapabilityKind.OrderExecution);
    }

    [Theory]
    [InlineData(typeof(InvalidOrderReader))]
    [InlineData(typeof(MissingActivityContract))]
    public void InvalidReadDeclaration_CannotPromoteAReader(Type reader)
    {
        Assert.Throws<InvalidOperationException>(() =>
            ProviderAccountCapabilityCatalog.DescribeBrokerage("new", null, reader));
    }

    [Theory]
    [InlineData("schwab")]
    [InlineData("ib-flex")]
    [InlineData("snaptrade")]
    public void GenericRegistryClaimsCannotPromoteKnownReadOnlyFamilies(string family)
    {
        var connection = Connection("test", family, ProviderConnectionType.Brokerage, ProviderConnectionMode.Live);
        ProviderConnectionCapabilitySupport.Evaluate(connection, new OrdersAdapter(), ProviderCapabilityKind.OrderExecution)
            .Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
    }

    private abstract class MinimalReader : IBrokeragePortfolioSync
    {
        public abstract string ProviderId { get; }
        public abstract Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default);
    }

    [BrokerageAccountReads(ProviderCapabilityKind.SettlementStatus)]
    private abstract class SettlementReader : MinimalReader { }

    [BrokerageAccountReads(ProviderCapabilityKind.OrderExecution)]
    private abstract class InvalidOrderReader : MinimalReader { }

    [BrokerageAccountReads(ProviderCapabilityKind.CashTransactions)]
    private abstract class MissingActivityContract : MinimalReader { }

    [Fact]
    public void EveryDeclaration_NamesAnAdapterTypeThatImplementsItsContract()
    {
        ProviderAccountCapabilityCatalog.Declarations.Should().NotBeEmpty();
        foreach (var declaration in ProviderAccountCapabilityCatalog.Declarations)
        {
            declaration.Contract.IsAssignableFrom(declaration.Implementation).Should().BeTrue(
                $"{declaration.ProviderFamilyId} declares {declaration.Capability} through {declaration.Evidence}");
            declaration.Implementation.IsAbstract.Should().BeFalse();
            ProviderAccountCapabilityCatalog.Covers(declaration.Capability).Should().BeTrue();
            declaration.Meaning.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void EveryDeclaration_IsUniquePerFamilyAndCapability()
    {
        ProviderAccountCapabilityCatalog.Declarations
            .GroupBy(declaration => (declaration.ProviderFamilyId.ToLowerInvariant(), declaration.Capability))
            .Should().OnlyContain(group => group.Count() == 1);
    }

    [Fact]
    public void EveryBrokerageFamilyInTheAdapterCatalog_DeclaresOrderExecutionThroughItsGateway()
    {
        var brokerages = AdapterCatalog.Descriptors.Where(descriptor => descriptor.Brokerage is not null).ToArray();
        brokerages.Select(descriptor => descriptor.ProviderId).Should().Contain(["alpaca", "ibkr", "robinhood"]);

        foreach (var descriptor in brokerages)
        {
            var declaration = ProviderAccountCapabilityCatalog.Find(descriptor.ProviderId, ProviderCapabilityKind.OrderExecution);
            declaration.Should().NotBeNull($"{descriptor.ProviderId} has a brokerage gateway");
            declaration!.Implementation.Should().Be(descriptor.Brokerage);
            declaration.Contract.Should().Be(typeof(IBrokerageGateway));
        }
    }

    [Fact]
    public void AMarketDataFamilyWithNoBrokerageGateway_DeclaresNoAccountCapability()
    {
        foreach (var descriptor in AdapterCatalog.Descriptors.Where(descriptor => descriptor.Brokerage is null))
        {
            ProviderAccountCapabilityCatalog.Describes(descriptor.ProviderId).Should().BeFalse(
                $"{descriptor.ProviderId} has no account adapter in the adapter catalog");
        }
    }

    [Fact]
    public void Alpaca_DeclaresWhatItsGatewayImplements()
    {
        ProviderAccountCapabilityCatalog.ForFamily("alpaca").Select(declaration => declaration.Capability)
            .Should().Equal(
                ProviderCapabilityKind.OrderExecution,
                ProviderCapabilityKind.ExecutionHistory,
                ProviderCapabilityKind.AccountBalances,
                ProviderCapabilityKind.AccountPositions,
                ProviderCapabilityKind.CashTransactions,
                ProviderCapabilityKind.ReconciliationFeed,
                ProviderCapabilityKind.MarginAndFinancing,
                ProviderCapabilityKind.MarginRequirements);
        ProviderAccountCapabilityCatalog.Find("ALPACA", ProviderCapabilityKind.AccountBalances)!.Evidence
            .Should().Be("AlpacaBrokerageGateway implements IBrokeragePortfolioSync");
    }

    [Fact]
    public void Robinhood_ReadsAccountsThroughItsReadOnlyAdapter_AndSendsOrdersThroughItsGateway()
    {
        ProviderAccountCapabilityCatalog.Find("robinhood", ProviderCapabilityKind.OrderExecution)!.Evidence
            .Should().Be("RobinhoodBrokerageGateway implements IBrokerageGateway");
        ProviderAccountCapabilityCatalog.Find("robinhood", ProviderCapabilityKind.AccountPositions)!.Evidence
            .Should().Be("RobinhoodReadOnlyBrokerageSyncAdapter implements IBrokeragePortfolioSync");
    }

    [Fact]
    public void Plaid_IsABankFeed_NotABroker()
    {
        ProviderAccountCapabilityCatalog.ForFamily("plaid").Select(declaration => declaration.Capability)
            .Should().Equal(
                ProviderCapabilityKind.AccountBalances,
                ProviderCapabilityKind.CashTransactions,
                ProviderCapabilityKind.BankStatements,
                ProviderCapabilityKind.ReconciliationFeed);
        ProviderAccountCapabilityCatalog.ForFamily("plaid").Should().OnlyContain(
            declaration => declaration.Contract == typeof(IPlaidClient));
    }

    [Fact]
    public void InteractiveBrokersFlex_IsAStatementFeed_AndNeverDeclaresOrderExecution()
    {
        var declared = ProviderAccountCapabilityCatalog.ForFamily("ib-flex");

        declared.Select(declaration => declaration.Capability).Should().Equal(
            ProviderCapabilityKind.ExecutionHistory,
            ProviderCapabilityKind.AccountBalances,
            ProviderCapabilityKind.AccountPositions,
            ProviderCapabilityKind.CashTransactions,
            ProviderCapabilityKind.ReconciliationFeed,
            ProviderCapabilityKind.SettlementStatus,
            ProviderCapabilityKind.MarginAndFinancing,
            ProviderCapabilityKind.SecuritiesBorrow,
            ProviderCapabilityKind.BorrowAvailability,
            ProviderCapabilityKind.MarginRequirements,
            ProviderCapabilityKind.CollateralHoldings);
        declared.Should().OnlyContain(declaration => declaration.Contract == typeof(IFetchingStatementConnector));
    }

    // The gateway implements the activity contract but returns executions only; Flex statements
    // are the source for Interactive Brokers cash activity.
    [Fact]
    public void InteractiveBrokersGateway_DoesNotDeclareCashTransactionsItNeverReturns()
    {
        ProviderAccountCapabilityCatalog.ForFamily("ibkr").Select(declaration => declaration.Capability).Should().Equal(
            ProviderCapabilityKind.OrderExecution,
            ProviderCapabilityKind.ExecutionHistory,
            ProviderCapabilityKind.AccountBalances,
            ProviderCapabilityKind.AccountPositions,
            ProviderCapabilityKind.ReconciliationFeed,
            ProviderCapabilityKind.SettlementStatus,
            ProviderCapabilityKind.MarginAndFinancing,
            ProviderCapabilityKind.MarginRequirements);
        ProviderAccountCapabilityCatalog.Find("ib-flex", ProviderCapabilityKind.CashTransactions).Should().NotBeNull();
    }

    // A connection saved as "ib" reaches the same gateway as one saved as "ibkr". The Flex statement
    // feed keeps its own alias, so neither name is read as the other.
    [Theory]
    [InlineData("ib", "ibkr")]
    [InlineData("InteractiveBrokers", "ibkr")]
    [InlineData("ibflex", "ib-flex")]
    [InlineData("alpaca-brokerage", "alpaca")]
    public void AnAcceptedAliasOfAFamily_ReadsThatFamilysDeclarations(string alias, string family)
    {
        ProviderAccountCapabilityCatalog.ForFamily(family).Should().NotBeEmpty();
        ProviderAccountCapabilityCatalog.ForFamily(alias).Should().Equal(ProviderAccountCapabilityCatalog.ForFamily(family));
    }

    [Fact]
    public void Evaluate_AConnectionSavedUnderAnAlias_IsDeclaredAndNoLongerAssumed()
    {
        var gateway = Connection("ib-paper", "ib", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper);
        var flex = Connection("flex", "ibflex", ProviderConnectionType.Brokerage, ProviderConnectionMode.Live);

        ProviderConnectionCapabilitySupport.Evaluate(gateway, null, ProviderCapabilityKind.OrderExecution).Basis
            .Should().Be(ProviderCapabilitySupportBasis.DeclaredByAdapter);
        ProviderConnectionCapabilitySupport.Evaluate(gateway, null, ProviderCapabilityKind.CashTransactions).Basis
            .Should().Be(ProviderCapabilitySupportBasis.NotSupported, "the gateway returns executions only, under any name");
        ProviderConnectionCapabilitySupport.Evaluate(flex, null, ProviderCapabilityKind.OrderExecution).Basis
            .Should().Be(ProviderCapabilitySupportBasis.NotSupported, "a statement feed takes no orders, under any name");
    }

    [Fact]
    public void AnUnknownFamily_HasNoDeclarations()
    {
        ProviderAccountCapabilityCatalog.ForFamily("regional-custodian").Should().BeEmpty();
        ProviderAccountCapabilityCatalog.ForFamily(null).Should().BeEmpty();
        ProviderAccountCapabilityCatalog.Describes(" ").Should().BeFalse();
    }

    // ---- The shared rule ----

    [Theory]
    [InlineData(ProviderCapabilityKind.OrderExecution)]
    [InlineData(ProviderCapabilityKind.AccountBalances)]
    [InlineData(ProviderCapabilityKind.AccountPositions)]
    [InlineData(ProviderCapabilityKind.ExecutionHistory)]
    [InlineData(ProviderCapabilityKind.CashTransactions)]
    [InlineData(ProviderCapabilityKind.ReconciliationFeed)]
    public void Evaluate_AlpacaPaperBrokerage_OffersWhatTheGatewayDeclares(ProviderCapabilityKind capability)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("alpaca-paper", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper), adapter: null, capability);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.DeclaredByAdapter);
        evaluation.Reason.Should().BeNull();
    }

    [Fact]
    public void Evaluate_ADeclaringFamily_DoesNotOfferWhatItDoesNotDeclare_EvenWhenTheTypeWouldAllowIt()
    {
        var bank = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("alpaca-bank", "alpaca", ProviderConnectionType.Bank, ProviderConnectionMode.ReadOnly), null,
            ProviderCapabilityKind.BankStatements);
        var gateway = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("ib-gateway", "ibkr", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper), null,
            ProviderCapabilityKind.CashTransactions);

        bank.Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        bank.Reason.Should().Be(
            "Provider family 'alpaca' declares its account capabilities, and 'BankStatements' is not one of them.");
        gateway.Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        gateway.Reason.Should().Be(
            "Provider family 'ibkr' declares its account capabilities, and 'CashTransactions' is not one of them.");
    }

    // A Flex connection is typed Brokerage because it reaches a brokerage account. Before the
    // declarations, that type alone made it look able to send orders.
    [Theory]
    [InlineData(ProviderConnectionMode.Paper)]
    [InlineData(ProviderConnectionMode.Live)]
    public void Evaluate_FlexStatementConnectionTypedAsBrokerage_NeverOffersOrderExecution(ProviderConnectionMode mode)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("flex", "ib-flex", ProviderConnectionType.Brokerage, mode), null, ProviderCapabilityKind.OrderExecution);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        evaluation.IsSupported.Should().BeFalse();
        evaluation.Reason.Should().Be(
            "Provider family 'ib-flex' declares its account capabilities, and 'OrderExecution' is not one of them.");
    }

    [Fact]
    public void Evaluate_DeclaredOrderExecution_StillYieldsToAReadOnlyConnection()
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("alpaca-read", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly), null,
            ProviderCapabilityKind.OrderExecution);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.RefusedByConnectionMode);
        evaluation.IsSupported.Should().BeFalse();
    }

    // A declaration never widens what the connection's type allows: market-data keys reach no
    // account, and only a brokerage connection sends orders.
    [Theory]
    [InlineData(ProviderConnectionType.DataVendor, ProviderCapabilityKind.OrderExecution)]
    [InlineData(ProviderConnectionType.DataVendor, ProviderCapabilityKind.AccountBalances)]
    [InlineData(ProviderConnectionType.Exchange, ProviderCapabilityKind.AccountPositions)]
    [InlineData(ProviderConnectionType.Other, ProviderCapabilityKind.CashTransactions)]
    [InlineData(ProviderConnectionType.Bank, ProviderCapabilityKind.OrderExecution)]
    [InlineData(ProviderConnectionType.Bank, ProviderCapabilityKind.AccountPositions)]
    [InlineData(ProviderConnectionType.Bank, ProviderCapabilityKind.ExecutionHistory)]
    [InlineData(ProviderConnectionType.Custodian, ProviderCapabilityKind.OrderExecution)]
    [InlineData(ProviderConnectionType.Custodian, ProviderCapabilityKind.AccountBalances)]
    [InlineData(ProviderConnectionType.Custodian, ProviderCapabilityKind.CashTransactions)]
    public void Evaluate_DeclaredCapability_IsStillBoundedByTheConnectionType(
        ProviderConnectionType type, ProviderCapabilityKind capability)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("alpaca-other", "alpaca", type, ProviderConnectionMode.Live), null, capability);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        evaluation.Reason.Should().Be($"A {type} connection does not offer capability '{capability}'.");
    }

    [Theory]
    [InlineData(ProviderCapabilityKind.AccountPositions)]
    [InlineData(ProviderCapabilityKind.ExecutionHistory)]
    [InlineData(ProviderCapabilityKind.OrderExecution)]
    public void Evaluate_PlaidTypedAsBrokerage_OffersNoBrokerageCapability(ProviderCapabilityKind capability)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("plaid-item", "plaid", ProviderConnectionType.Brokerage, ProviderConnectionMode.Live), null, capability);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
    }

    [Theory]
    [InlineData(ProviderCapabilityKind.AccountBalances)]
    [InlineData(ProviderCapabilityKind.CashTransactions)]
    [InlineData(ProviderCapabilityKind.BankStatements)]
    [InlineData(ProviderCapabilityKind.ReconciliationFeed)]
    public void Evaluate_PlaidBank_OffersItsDeclaredCashCapabilities(ProviderCapabilityKind capability)
    {
        var evaluation = ProviderConnectionCapabilitySupport.Evaluate(
            Connection("plaid-item", "plaid", ProviderConnectionType.Bank, ProviderConnectionMode.ReadOnly), null, capability);

        evaluation.Basis.Should().Be(ProviderCapabilitySupportBasis.DeclaredByAdapter);
    }

    // The ceiling holds for an adapter object that registers an account capability too.
    [Fact]
    public void Evaluate_ARegisteredAdapterDeclaringOrders_DoesNotMakeADataVendorConnectionSendThem()
    {
        var adapter = new OrdersAdapter();

        ProviderConnectionCapabilitySupport.Evaluate(
                Connection("keys", "custom-family", ProviderConnectionType.DataVendor, ProviderConnectionMode.Live), adapter,
                ProviderCapabilityKind.OrderExecution)
            .Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        ProviderConnectionCapabilitySupport.Evaluate(
                Connection("broker", "custom-family", ProviderConnectionType.Brokerage, ProviderConnectionMode.Live), adapter,
                ProviderCapabilityKind.OrderExecution)
            .Basis.Should().Be(ProviderCapabilitySupportBasis.DeclaredByAdapter);
    }

    [Fact]
    public void Evaluate_AFamilyTheCatalogDoesNotKnow_KeepsTheAssumptionFromItsConnectionType()
    {
        var custom = Connection("custom", "regional-broker", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper);

        ProviderConnectionCapabilitySupport.Evaluate(custom, null, ProviderCapabilityKind.OrderExecution).Basis
            .Should().Be(ProviderCapabilitySupportBasis.AssumedFromConnectionType);
        ProviderConnectionCapabilitySupport.Evaluate(custom, null, ProviderCapabilityKind.CashTransactions).Basis
            .Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        ProviderConnectionCapabilitySupport.DescribeDeclaration(custom, ProviderCapabilityKind.OrderExecution).Should().BeNull();
    }

    [Fact]
    public void Evaluate_ATemplateThatDidNotRequestADeclaredCapability_StillWithholdsIt()
    {
        var template = new ProviderConnectionTemplateDto(
            "Alpaca balances", "alpaca", 1, "paper", "Brokerage", "Paper", "Tenant",
            [new ProviderTemplateCapabilityDto(nameof(ProviderCapabilityKind.AccountBalances), 1)],
            new ProviderTemplateBindingDto(nameof(ProviderCapabilityKind.AccountBalances), 100), "ProviderContract", ["CapabilitySample"]);
        var paper = Connection("alpaca-paper", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper);
        var connection = paper with { SetupTemplate = template };

        ProviderConnectionCapabilitySupport.Evaluate(connection, null, ProviderCapabilityKind.AccountBalances).Basis
            .Should().Be(ProviderCapabilitySupportBasis.DeclaredByAdapter);
        ProviderConnectionCapabilitySupport.Evaluate(connection, null, ProviderCapabilityKind.OrderExecution).Basis
            .Should().Be(ProviderCapabilitySupportBasis.NotRequestedByTemplate);
    }

    // ---- The router and the report agree ----

    [Fact]
    public async Task Route_OrderExecutionBoundToAFlexStatementConnection_IsRefusedAndSaysWhy()
    {
        var store = await SaveAsync(
            [Connection("flex", "ib-flex", ProviderConnectionType.Brokerage, ProviderConnectionMode.Live)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "flex")]);
        var router = new ProviderRoutingService(store, new HealthySource(), new EmptyCatalog());

        var result = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: Account), Tenant);

        result.IsSuccess.Should().BeFalse();
        result.SelectedDecision.Should().BeNull();
        result.SkippedCandidates.Should().ContainSingle().Which.Should().Be(
            "Provider family 'ib-flex' declares its account capabilities, and 'OrderExecution' is not one of them.");
    }

    [Fact]
    public async Task Route_ReconciliationFeedBoundToAFlexStatementConnection_IsSelected()
    {
        var store = await SaveAsync(
            [Connection("flex", "ib-flex", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly)],
            [Bind("recon", ProviderCapabilityKind.ReconciliationFeed, "flex")]);
        var router = new ProviderRoutingService(store, new HealthySource(), new EmptyCatalog());

        var result = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.ReconciliationFeed, AccountId: Account), Tenant);

        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ConnectionId.Should().Be("flex");
    }

    [Fact]
    public async Task Report_AlpacaPaperBrokerage_NamesTheAdapterBehindEachDeclaredCapability()
    {
        var store = await SaveAsync(
            [Connection("alpaca-paper", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "alpaca-paper")]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Subject;

        var orders = Row(report, nameof(ProviderCapabilityKind.OrderExecution));
        orders.Support.Should().Be(nameof(ProviderCapabilitySupportBasis.DeclaredByAdapter));
        orders.State.Should().Be("Configured");
        orders.DeclaredBy.Should().Be("AlpacaBrokerageGateway implements IBrokerageGateway");
        Row(report, nameof(ProviderCapabilityKind.CashTransactions)).DeclaredBy
            .Should().Be("AlpacaBrokerageGateway implements IBrokerageActivitySync");
        report.Capabilities.Should().NotContain(row => row.Support == nameof(ProviderCapabilitySupportBasis.AssumedFromConnectionType));
        report.Notes.Should().Contain(ProviderConnectionCapabilityService.DeclaredNote)
            .And.NotContain(ProviderConnectionCapabilityService.AssumedNote);
    }

    [Fact]
    public async Task Report_ReadOnlyAlpaca_KeepsTheDeclarationVisibleWhileTheModeBlocksOrders()
    {
        var store = await SaveAsync(
            [Connection("alpaca-read", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly)],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "alpaca-read")]);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Subject;

        var orders = Row(report, nameof(ProviderCapabilityKind.OrderExecution));
        orders.State.Should().Be("BlockedByConnectionMode");
        orders.DeclaredBy.Should().Be("AlpacaBrokerageGateway implements IBrokerageGateway");
    }

    [Fact]
    public async Task Report_FlexConnectionBoundToOrders_ShowsTheBindingAsSkipped_AndListsNoOrderCapabilityOtherwise()
    {
        var store = await SaveAsync(
            [
                Connection("flex-bound", "ib-flex", ProviderConnectionType.Brokerage, ProviderConnectionMode.Live),
                Connection("flex-plain", "ib-flex", ProviderConnectionType.Brokerage, ProviderConnectionMode.Live)
            ],
            [Bind("execution", ProviderCapabilityKind.OrderExecution, "flex-bound")]);

        var reports = await Service(store).GetReportsForTenantAsync(Tenant);

        var bound = Row(reports.Single(report => report.ConnectionId == "flex-bound"), nameof(ProviderCapabilityKind.OrderExecution));
        bound.State.Should().Be("BoundButNotSupported");
        bound.DeclaredBy.Should().BeNull();
        reports.Single(report => report.ConnectionId == "flex-plain").Capabilities
            .Should().NotContain(row => row.Capability == nameof(ProviderCapabilityKind.OrderExecution));
    }

    [Fact]
    public async Task Report_UnknownBrokerFamily_IsStillMarkedAssumed()
    {
        var store = await SaveAsync(
            [Connection("custom", "regional-broker", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper)], []);

        var report = (await Service(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Subject;

        report.Capabilities.Should().OnlyContain(row =>
            row.Support == nameof(ProviderCapabilitySupportBasis.AssumedFromConnectionType) && row.DeclaredBy == null);
        report.Notes.Should().Contain(ProviderConnectionCapabilityService.AssumedNote)
            .And.NotContain(ProviderConnectionCapabilityService.DeclaredNote);
    }

    public static TheoryData<ProviderCapabilityKind> ReportedOnly() =>
    [
        ProviderCapabilityKind.SettlementStatus, ProviderCapabilityKind.MarginAndFinancing, ProviderCapabilityKind.SecuritiesBorrow,
        ProviderCapabilityKind.FinancingTerms, ProviderCapabilityKind.BorrowAvailability, ProviderCapabilityKind.MarginRequirements,
        ProviderCapabilityKind.CollateralHoldings
    ];

    // A margin loan balance is an amount owed. Until something reads a limit, a rate or a maturity, no
    // connection may claim to give a loan's terms.
    [Fact]
    public void NoAdapterDeclaresFinancingTerms()
    {
        ProviderAccountCapabilityCatalog.Declarations
            .Should().NotContain(declaration => declaration.Capability == ProviderCapabilityKind.FinancingTerms);
    }

    [Theory]
    [MemberData(nameof(ReportedOnly))]
    public void Evaluate_AReportedOnlyFact_IsNeverAssumedForAFamilyWithNoDeclaration(ProviderCapabilityKind capability)
    {
        foreach (var type in Enum.GetValues<ProviderConnectionType>())
        {
            ProviderConnectionCapabilitySupport.Evaluate(
                    Connection("custom", "regional-broker", type, ProviderConnectionMode.Paper), adapter: null, capability)
                .Basis.Should().Be(ProviderCapabilitySupportBasis.NotSupported);
        }
    }

    // A template lists what is routed. Its silence about a fact the account read carries does not
    // stop the broker reporting it.
    [Fact]
    public void Evaluate_ATemplateThatNamesNoReportedOnlyFact_DoesNotHideIt_AndNoTemplateMayRequestOne()
    {
        var template = ProviderConnectionTemplateCatalog.BuiltIns.First(item => item.ProviderKind == "alpaca" && item.ConnectionType == "Brokerage");
        var connection = Connection("alpaca-paper", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper) with { SetupTemplate = template };

        ProviderConnectionCapabilitySupport.Evaluate(connection, adapter: null, ProviderCapabilityKind.MarginAndFinancing)
            .Basis.Should().Be(ProviderCapabilitySupportBasis.DeclaredByAdapter);

        var requesting = template with
        {
            RequestedCapabilities = [.. template.RequestedCapabilities, template.RequestedCapabilities[0] with { Capability = nameof(ProviderCapabilityKind.MarginAndFinancing) }]
        };
        ProviderConnectionTemplateCatalog.Validate(template, "template").Should().BeEmpty();
        ProviderConnectionTemplateCatalog.Validate(requesting, "template").Should().ContainSingle()
            .Which.Code.Should().Be("UnsupportedCapability");
    }

    [Fact]
    public async Task Report_ReportedOnlyFacts_NeedNoBinding_AndAnAbsentOneSaysNotOffered()
    {
        var store = await SaveAsync(
            [
                Connection("alpaca-paper", "alpaca", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper),
                Connection("ib-paper", "ibkr", ProviderConnectionType.Brokerage, ProviderConnectionMode.Paper),
                Connection("plaid-bank", "plaid", ProviderConnectionType.Bank, ProviderConnectionMode.ReadOnly),
                Connection("plaid-off", "plaid", ProviderConnectionType.Bank, ProviderConnectionMode.ReadOnly) with { Enabled = false },
                Connection("alpaca-data", "alpaca", ProviderConnectionType.DataVendor, ProviderConnectionMode.ReadOnly)
            ],
            []);

        var reports = await Service(store).GetReportsForTenantAsync(Tenant);

        string[] States(string id) => reports.Single(report => report.ConnectionId == id).Capabilities
            .Where(row => ProviderSafetyModes.IsReportedOnly(Enum.Parse<ProviderCapabilityKind>(row.Capability)))
            .Select(row => $"{row.Capability}:{row.State}").ToArray();
        string[] Rows(params string[] offered) => Enum.GetValues<ProviderCapabilityKind>()
            .Where(ProviderSafetyModes.IsReportedOnly)
            .Select(kind => $"{kind}:{(offered.Contains(kind.ToString()) ? "ReportedOnly" : "NotOffered")}").ToArray();
        States("alpaca-paper").Should().Equal(Rows("MarginAndFinancing", "MarginRequirements"));
        States("ib-paper").Should().Equal(Rows("SettlementStatus", "MarginAndFinancing", "MarginRequirements"));
        States("plaid-bank").Should().Equal(Rows());
        States("plaid-off").Should().Equal(States("plaid-bank"), "enabling the connection would not make Plaid read them");
        States("alpaca-data").Should().BeEmpty("market-data keys reach no account, so there is nothing to be silent about");
    }

    // ---- Fixtures ----

    private static ProviderConnectionCapabilityRowDto Row(ProviderConnectionCapabilityReportDto report, string capability)
        => report.Capabilities.Should().ContainSingle(row => row.Capability == capability).Subject;

    private static ProviderConnectionConfig Connection(
        string id, string family, ProviderConnectionType type, ProviderConnectionMode mode)
        => new(id, family, id, type, mode, ProductionReady: true, TenantId: Tenant);

    private static ProviderBindingConfig Bind(string id, ProviderCapabilityKind capability, string connectionId)
        => new(id, capability, connectionId, Target: new ProviderBindingTarget(AccountId: Account));

    private static ProviderConnectionCapabilityService Service(ConfigStore store)
        => new(store, new EmptyCatalog());

    private async Task<ConfigStore> SaveAsync(ProviderConnectionConfig[] connections, ProviderBindingConfig[] bindings)
    {
        var store = new ConfigStore(Path.Combine(_directory, "appsettings.json"));
        await store.SaveAsync(new AppConfig(ProviderConnections: new ProviderConnectionsConfig(
            Connections: connections, Bindings: bindings)));
        return store;
    }

    /// <summary>No registry adapter: every account capability here comes from the declarations.</summary>
    private sealed class EmptyCatalog : IProviderFamilyCatalogService
    {
        public IReadOnlyList<IProviderFamilyAdapter> GetFamilies() => [];

        public IProviderFamilyAdapter? GetFamily(string providerFamilyId) => null;
    }

    private sealed class OrdersAdapter : IProviderFamilyAdapter
    {
        public string ProviderFamilyId => "custom-family";

        public string DisplayName => "Custom";

        public string Description => "test adapter";

        public IReadOnlyList<Meridian.ProviderSdk.ProviderCapabilityDescriptor> CapabilityDescriptors
            => [new(ProviderCapabilityKind.OrderExecution, "orders")];

        public bool SupportsCapability(ProviderCapabilityKind capability) => capability is ProviderCapabilityKind.OrderExecution;

        public Task InitializeConnectionAsync(string connectionId, ProviderConnectionScope scope, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<ProviderConnectionTestResult> TestConnectionAsync(string connectionId, CancellationToken ct = default)
            => throw new NotSupportedException("These tests contact no provider.");

        public ValueTask<object?> ResolveCapabilityAsync(ProviderCapabilityKind capability, CancellationToken ct = default)
            => throw new NotSupportedException("These tests resolve no provider client.");
    }

    private sealed class HealthySource : IProviderConnectionHealthSource
    {
        public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(
            string connectionId, string providerFamilyId, CancellationToken ct = default)
            => ValueTask.FromResult(new ProviderConnectionHealthSnapshot(connectionId, providerFamilyId, IsHealthy: true, Status: "healthy", Score: 100, CheckedAt: DateTimeOffset.UnixEpoch));
    }
}
