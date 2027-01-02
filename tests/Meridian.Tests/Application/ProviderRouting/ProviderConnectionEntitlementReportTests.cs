using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Xunit;
using Report = Meridian.Application.ProviderRouting.ProviderConnectionEntitlementReportBuilder;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// A connection can be declared and configured for something the institution does not allow on the
/// account. These tests hold the three statements apart: what the adapter declares, what
/// configuration would route, and what the institution last reported. Nothing the institution did
/// not say is read as permission.
/// </summary>
public sealed class ProviderConnectionEntitlementReportTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private static readonly Guid FundAccountA = Guid.Parse("11111111-2222-4333-8444-555555555501");
    private static readonly Guid FundAccountB = Guid.Parse("11111111-2222-4333-8444-555555555502");
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reported = new(2026, 12, 14, 9, 12, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    private readonly string _directory;

    public ProviderConnectionEntitlementReportTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"meridian-connection-entitlements-{Guid.NewGuid():N}");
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

    [Fact]
    public async Task AccountEvidence_SameConnectionDoesNotShareFactsOrFreshnessAcrossAccounts()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: null);
        var current = State(FundAccountA, "PA-1", false, false) with
        {
            MaintenanceMargin = 0m,
            MarginDebit = null,
            SettledCash = 300m,
            IsComplete = false
        };
        var older = State(FundAccountB, "PA-2", true, false) with
        {
            MarginDebit = 125m,
            ReportedAt = Now.AddHours(-2)
        };

        var report = Report.Build(capabilities, [older, current], Now, StaleAfter).Single();
        var first = report.Accounts.Single(account => account.FundAccountId == FundAccountA);
        var second = report.Accounts.Single(account => account.FundAccountId == FundAccountB);

        first.ReadComplete.Should().BeFalse();
        var maintenance = first.Capabilities.Single(row => row.Capability == "MarginRequirements");
        maintenance.State.Should().Be("Reported");
        maintenance.ReportedFacts.Should().Equal("maintenance margin");
        maintenance.DeclaredBy.Should().Be("AlpacaBrokerageGateway implements IBrokeragePortfolioSync");
        first.Capabilities.Single(row => row.Capability == "MarginAndFinancing").State.Should().Be("Declared");
        first.Capabilities.Single(row => row.Capability == "OrderExecution").ReportedFacts.Should().BeEmpty();
        var settlement = first.Capabilities.Single(row => row.Capability == "SettlementStatus");
        settlement.State.Should().Be("Unavailable");
        settlement.ReportedFacts.Should().BeEmpty("undeclared data cannot bootstrap support");
        second.Capabilities.Single(row => row.Capability == "MarginRequirements").State.Should().Be("Declared");
        var loan = second.Capabilities.Single(row => row.Capability == "MarginAndFinancing");
        loan.State.Should().Be("Stale");
        loan.ReportedFacts.Should().Equal("a margin loan");
        second.Capabilities.Single(row => row.Capability == "OrderExecution").ReportedFacts.Should().Equal("trading blocked");
        Row(report, ProviderCapabilityKind.MarginAndFinancing).Entitlement.Should().Be(Report.ReportedForSome);
        Row(report, ProviderCapabilityKind.MarginAndFinancing).StaleEvidence.Should().BeTrue();
        Row(report, ProviderCapabilityKind.MarginRequirements).StaleEvidence.Should().BeFalse();
    }

    [Fact]
    public async Task AccountEvidence_UndatedClearFlagsAndAmountsCannotProveAccountAccess()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var undated = State(FundAccountA, "PA-1", false, false) with { ReportedAt = null, InitialMargin = 10m };
        var report = Report.Build(capabilities, [undated], Now, StaleAfter).Single();
        report.Accounts.Single().Capabilities.Should().OnlyContain(item => item.ReportedFacts.Count == 0);
        Row(report, ProviderCapabilityKind.OrderExecution).Entitlement.Should().Be(Report.NotReported);
    }

    [Theory]
    [InlineData(ProviderConnectionMode.Paper)]
    [InlineData(ProviderConnectionMode.ReadOnly)]
    public async Task AccountEvidence_AnAssumedConnectionTypeIsNeverAnAdapterDeclaration(ProviderConnectionMode mode)
    {
        var store = await SaveAsync([Connection("custom", "legacy", mode, "PA-1")], []);
        var capabilities = await Service(store).GetReportsForTenantAsync(Tenant);
        var state = State(FundAccountA, "PA-1", false, false) with { ProviderId = "legacy", ConnectionId = "custom" };
        var account = Report.Build(capabilities, [state], Now, StaleAfter).Single().Accounts.Single();
        var balances = account.Capabilities.Single(item => item.Capability == "AccountBalances");
        balances.DeclaredBy.Should().BeNull();
        balances.State.Should().Be("Unverified");
        var orders = account.Capabilities.Single(item => item.Capability == "OrderExecution");
        orders.State.Should().Be("Unverified");
        orders.ReportedFacts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ProviderConnectionMode.Live, "paper")]
    [InlineData(ProviderConnectionMode.Paper, "LIVE")]
    public async Task AccountEvidence_ConflictingEnvironmentsAreExcluded(ProviderConnectionMode mode, string environment)
    {
        var store = await SaveAsync([Connection("reused", "alpaca", mode, "PA-1")], []);
        var capabilities = await Service(store).GetReportsForTenantAsync(Tenant);
        var state = State(FundAccountA, "PA-1", false, false) with { ConnectionId = "reused", Environment = environment };
        var report = Report.Build(capabilities, [state], Now, StaleAfter).Single();
        report.UnmatchedAccounts.Should().ContainSingle().Which.Reason.Should().Contain("environment");
        report.Accounts.Should().BeEmpty();
        Row(report, ProviderCapabilityKind.OrderExecution).Entitlement.Should().Be(Report.NoAccountObserved);
    }

    [Fact]
    public async Task ConfiguredForOrders_AndTheBrokerReportsTradingNotBlocked_IsReportedAllowedWithItsTime()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(capabilities, [State(FundAccountA, "PA-1", tradingBlocked: false, accountBlocked: false)], Now, StaleAfter)
            .Should().ContainSingle().Subject;

        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Support.Should().Be(nameof(ProviderCapabilitySupportBasis.DeclaredByAdapter));
        orders.DeclaredBy.Should().Be("AlpacaBrokerageGateway implements IBrokerageGateway");
        orders.ConfigurationState.Should().Be("Configured");
        orders.SendsInstructions.Should().BeTrue();
        orders.Entitlement.Should().Be(Report.ReportedAllowed);
        orders.EntitlementReason.Should().Be(
            "The institution reported trading and the account not blocked on account 'PA-1' (as of 2026-12-14 09:12 UTC).");
        orders.Conflict.Should().BeFalse();
        report.GeneratedAt.Should().Be(Now);
        report.Accounts.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            FundAccountId = FundAccountA,
            ExternalAccountId = "PA-1",
            ReportedAt = (DateTimeOffset?)Reported,
            MarginRegime = "RegulationT",
            ShortingEnabled = (bool?)false,
            OptionsApprovedLevel = (int?)2,
            OptionsTradingLevel = (int?)1,
            ReadComplete = true
        });
        report.Notes.Should().Equal(Report.ScopeNote, Report.AuthorityNote);
    }

    [Fact]
    public async Task ConfiguredForOrders_AndTheBrokerReportsTradingBlocked_IsAConflict()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(capabilities, [State(FundAccountA, "PA-1", tradingBlocked: true, accountBlocked: false)], Now, StaleAfter).Single();

        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.ConfigurationState.Should().Be("Configured", "the join never rewrites what configuration says");
        orders.Entitlement.Should().Be(Report.ReportedBlocked);
        orders.EntitlementReason.Should().Be(
            "The institution reported trading blocked on account 'PA-1' (trading blocked, as of 2026-12-14 09:12 UTC).");
        orders.Conflict.Should().BeTrue();
    }

    [Fact]
    public async Task AnAccountBlockAlone_BlocksOrders()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(capabilities, [State(FundAccountA, "PA-1", tradingBlocked: false, accountBlocked: true)], Now, StaleAfter).Single();

        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.ReportedBlocked);
        orders.EntitlementReason.Should().Contain("(account blocked, as of 2026-12-14 09:12 UTC)");
        orders.Conflict.Should().BeTrue();
    }

    // An Interactive Brokers gateway snapshot carries no block flags. Silence is not permission.
    [Theory]
    [InlineData(null, null, "neither the trading block nor the account block was reported")]
    [InlineData(null, false, "the trading block was not reported")]
    [InlineData(false, null, "the account block was not reported")]
    public async Task AnUnreportedBlock_IsNeverReadAsAllowed(bool? tradingBlocked, bool? accountBlocked, string expectedDetail)
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(capabilities, [State(FundAccountA, "PA-1", tradingBlocked, accountBlocked)], Now, StaleAfter).Single();

        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.NotReported);
        orders.EntitlementReason.Should().Be(
            $"The institution did not report whether trading is blocked on account 'PA-1' ({expectedDetail}, as of 2026-12-14 09:12 UTC).");
        orders.Conflict.Should().BeFalse();
    }

    [Fact]
    public async Task ASyncThatRetainedNoAccountEvidence_IsNotReported_AndAnswersNoRead()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var failed = State(FundAccountA, "PA-1", tradingBlocked: null, accountBlocked: null) with { ReportedAt = null, Status = null };

        var report = Report.Build(capabilities, [failed], Now, StaleAfter).Single();

        Row(report, ProviderCapabilityKind.OrderExecution).EntitlementReason.Should().Be(
            "The institution did not report whether trading is blocked on account 'PA-1' (no account evidence retained).");
        var balances = Row(report, ProviderCapabilityKind.AccountBalances);
        balances.Entitlement.Should().Be(Report.NotApplicable);
        balances.LastAnsweredAt.Should().BeNull();
        balances.EntitlementReason.Should().Be(
            "Institutions report no permission flag for this capability, and no answered account read through this connection is retained.");
    }

    [Fact]
    public async Task NoLinkedAccount_IsNoAccountObserved_NotAllowed()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(capabilities, [], Now, StaleAfter).Single();

        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.NoAccountObserved);
        orders.Conflict.Should().BeFalse();
        report.Accounts.Should().BeEmpty();
        report.Notes.Should().Equal(Report.ScopeNote, Report.AuthorityNote, Report.NoAccountNote);
    }

    [Fact]
    public async Task TwoAccountsThroughOneConnection_WithDifferentPermissions_AreReportedMixed()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: null);
        var later = Reported.AddMinutes(5);

        var report = Report.Build(
            capabilities,
            [
                State(FundAccountB, "PA-2", tradingBlocked: true, accountBlocked: false) with { ReportedAt = later },
                State(FundAccountA, "PA-1", tradingBlocked: false, accountBlocked: false)
            ],
            Now, StaleAfter).Single();

        report.Accounts.Select(account => account.ExternalAccountId).Should().Equal("PA-1", "PA-2");
        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.ReportedMixed);
        orders.EntitlementReason.Should().Be(
            "The institution reported trading blocked on account 'PA-2' (trading blocked, as of 2026-12-14 09:17 UTC); " +
            "it reported not blocked on account 'PA-1' (as of 2026-12-14 09:12 UTC).");
        orders.Conflict.Should().BeTrue();
        Row(report, ProviderCapabilityKind.AccountPositions).LastAnsweredAt.Should().Be(later, "the latest answered read is shown");
    }

    [Fact]
    public async Task AReadOnlyConnection_ShowsTheBrokerAllowsTrading_WithoutBecomingConfiguredForIt()
    {
        var store = await SaveAsync(
            [Connection("alpaca-read", "alpaca", ProviderConnectionMode.ReadOnly, "PA-1")],
            [Bind(ProviderCapabilityKind.OrderExecution, "alpaca-read")]);
        var path = Path.Combine(_directory, "appsettings.json");
        var before = await File.ReadAllBytesAsync(path);
        var capabilities = await Service(store).GetReportsForTenantAsync(Tenant);

        var report = Report.Build(
            capabilities, [State(FundAccountA, "PA-1", false, false) with { ConnectionId = "alpaca-read" }], Now, StaleAfter).Single();

        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.ReportedAllowed);
        orders.ConfigurationState.Should().Be("BlockedByConnectionMode",
            "what the broker allows does not lift what the operator's connection mode forbids");
        orders.Conflict.Should().BeFalse();
        var evidence = report.Accounts.Single().Capabilities.Single(row => row.Capability == "OrderExecution");
        evidence.State.Should().Be("Reported");
        evidence.ConfigurationState.Should().Be("BlockedByConnectionMode");
        var router = new ProviderRoutingService(store, NSubstitute.Substitute.For<IProviderConnectionHealthSource>(), new EmptyCatalog());
        var route = await router.RouteForTenantAsync(
            new ProviderRouteContext(ProviderCapabilityKind.OrderExecution, AccountId: FundAccountA), Tenant);
        route.IsSuccess.Should().BeFalse();
        route.SelectedDecision.Should().BeNull();
        (await File.ReadAllBytesAsync(path)).Should().Equal(before, "discovery cannot change permissions or bindings");
    }

    [Fact]
    public async Task EvidenceForAnotherAccountOrAnotherProvider_IsSetAside_AndUsedForNothing()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: "PA-1");

        var report = Report.Build(
            capabilities,
            [
                State(FundAccountA, "PA-9", tradingBlocked: false, accountBlocked: false),
                State(FundAccountB, "PA-1", tradingBlocked: false, accountBlocked: false) with { ProviderId = "ibkr" }
            ],
            Now, StaleAfter).Single();

        report.Accounts.Should().BeEmpty();
        report.UnmatchedAccounts.Should().BeEquivalentTo(
        [
            new ProviderConnectionUnmatchedAccountDto(FundAccountB, "ibkr", "PA-1",
                "The linked account was synced through provider 'ibkr', but this connection belongs to provider family 'alpaca'."),
            new ProviderConnectionUnmatchedAccountDto(FundAccountA, "alpaca", "PA-9",
                "The linked account is 'PA-9', but this connection is configured for account 'PA-1'.")
        ]);
        Row(report, ProviderCapabilityKind.OrderExecution).Entitlement.Should().Be(Report.NoAccountObserved);
    }

    // The sync records the gateway's canonical ID. A connection saved under an accepted alias of it
    // is the same provider, so its evidence is used; a different provider is still set aside.
    [Fact]
    public async Task EvidenceSyncedAsIbkr_IsUsedForAConnectionSavedAsIb_AndNotForAFlexConnection()
    {
        var store = await SaveAsync(
            [
                Connection("ib-gateway", "ib", ProviderConnectionMode.Paper, "U100"),
                Connection("ib-statements", "ibflex", ProviderConnectionMode.Paper, "U100")
            ],
            []);
        var capabilities = await Service(store).GetReportsForTenantAsync(Tenant);
        var gatewayState = State(FundAccountA, "U100", tradingBlocked: true, accountBlocked: false) with
        {
            ProviderId = "ibkr",
            ConnectionId = "ib-gateway"
        };
        var flexState = gatewayState with { FundAccountId = FundAccountB, ConnectionId = "ib-statements" };

        var reports = Report.Build(capabilities, [gatewayState, flexState], Now, StaleAfter);

        var gateway = reports.Single(report => report.ConnectionId == "ib-gateway");
        gateway.UnmatchedAccounts.Should().BeEmpty();
        gateway.Accounts.Should().ContainSingle().Which.ExternalAccountId.Should().Be("U100");
        var flex = reports.Single(report => report.ConnectionId == "ib-statements");
        flex.Accounts.Should().BeEmpty();
        flex.UnmatchedAccounts.Should().ContainSingle().Which.Reason.Should().Contain("'ibkr'").And.Contain("'ibflex'");
    }

    [Fact]
    public async Task EvidenceNamingAConnectionOutsideTheReport_IsIgnored()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var reports = Report.Build(
            capabilities,
            [State(FundAccountB, "PA-1", true, true) with { ConnectionId = "another-tenants-connection" }],
            Now, StaleAfter);

        var report = reports.Should().ContainSingle().Subject;
        report.ConnectionId.Should().Be("alpaca-paper");
        report.Accounts.Should().BeEmpty();
        report.UnmatchedAccounts.Should().BeEmpty();
    }

    // A link made before connections were recorded names none. Guessing a connection from the
    // account number could attach an account to a connection that does not own it.
    [Fact]
    public async Task EvidenceNamingNoConnection_IsNeverGuessedOntoAConnection_EvenWhenProviderAndAccountMatch()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: "PA-1");

        var report = Report.Build(
            capabilities,
            [
                State(FundAccountA, "PA-1", true, false) with { ConnectionId = null },
                State(FundAccountB, "PA-1", true, false) with { ConnectionId = " " }
            ],
            Now, StaleAfter).Single();

        report.Accounts.Should().BeEmpty();
        report.UnmatchedAccounts.Should().BeEmpty();
        Row(report, ProviderCapabilityKind.OrderExecution).Entitlement.Should().Be(Report.NoAccountObserved);
    }

    // An adapter may fill a flag the institution omitted and record the omission only as an
    // incomplete read. "Not blocked" from such a read is not the institution's statement.
    [Fact]
    public async Task NotBlockedFlagsFromAnIncompleteRead_AreNotReliedOn_ButABlockStillCounts()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: null);
        var incomplete = State(FundAccountA, "PA-1", tradingBlocked: false, accountBlocked: false) with
        {
            IsComplete = false,
            CompletenessIssues = ["Account trading restrictions were not reported."]
        };

        var unblocked = Report.Build(capabilities, [incomplete], Now, StaleAfter).Single();
        var blocked = Report.Build(capabilities, [incomplete with { TradingBlocked = true }], Now, StaleAfter).Single();

        var orders = Row(unblocked, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.NotReported);
        orders.EntitlementReason.Should().Be(
            "The institution did not report whether trading is blocked on account 'PA-1' " +
            "(the read was not complete, so its \"not blocked\" flags are not relied on, as of 2026-12-14 09:12 UTC).");
        unblocked.Accounts.Single().ReadComplete.Should().BeFalse();
        Row(blocked, ProviderCapabilityKind.OrderExecution).Entitlement.Should().Be(Report.ReportedBlocked);
    }

    [Fact]
    public async Task ReadCapabilities_ShowWhenTheInstitutionLastAnswered_AndClaimNoPermission()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(capabilities, [State(FundAccountA, "PA-1", false, false)], Now, StaleAfter).Single();

        foreach (var capability in new[]
                 {
                     ProviderCapabilityKind.AccountBalances, ProviderCapabilityKind.AccountPositions,
                     ProviderCapabilityKind.ReconciliationFeed
                 })
        {
            var row = Row(report, capability);
            row.Entitlement.Should().Be(Report.NotApplicable);
            row.LastAnsweredAt.Should().Be(Reported);
            row.EntitlementReason.Should().Be(
                "Institutions report no permission flag for this capability. An account read through this connection was last answered at 2026-12-14 09:12 UTC.");
            row.Conflict.Should().BeFalse();
        }

        var history = Row(report, ProviderCapabilityKind.ExecutionHistory);
        history.LastAnsweredAt.Should().BeNull("a portfolio read says nothing about the activity feed");
        history.EntitlementReason.Should().Be("Institutions report no account permission for this capability.");
    }

    [Fact]
    public async Task MarginFiguresInTheLastRead_AreReported_WithTheBrokersTime()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var state = State(FundAccountA, "PA-1", false, false) with { InitialMargin = 1_200m, MaintenanceMargin = 900m };

        var row = Row(Report.Build(capabilities, [state], Now, StaleAfter).Single(), ProviderCapabilityKind.MarginRequirements);

        row.ConfigurationState.Should().Be("ReportedOnly");
        row.DeclaredBy.Should().Be("AlpacaBrokerageGateway implements IBrokeragePortfolioSync");
        row.Entitlement.Should().Be(Report.Reported);
        row.LastAnsweredAt.Should().Be(Reported);
        row.EntitlementReason.Should().Be(
            "The institution reported initial margin, maintenance margin on account 'PA-1' (as of 2026-12-14 09:12 UTC).");
        row.StaleEvidence.Should().BeFalse();
        row.Conflict.Should().BeFalse();
    }

    // A requirement is not a debt, and a debt is not its terms.
    [Fact]
    public async Task ALoanAndARequirement_AreSeparateReports_AndNeitherStatesTheLoansTerms()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var none = State(FundAccountA, "PA-1", false, false);

        string Entitlement(BrokerReportedAccountStateDto state, ProviderCapabilityKind capability)
            => Row(Report.Build(capabilities, [state], Now, StaleAfter).Single(), capability).Entitlement;

        var loan = none with { MarginDebit = 1_200m };
        var requirement = none with { MaintenanceMargin = 0m };
        Entitlement(loan, ProviderCapabilityKind.MarginAndFinancing).Should().Be(Report.Reported);
        Entitlement(loan, ProviderCapabilityKind.MarginRequirements).Should().Be(Report.NotReported);
        Entitlement(requirement, ProviderCapabilityKind.MarginAndFinancing).Should().Be(Report.NotReported);
        Entitlement(requirement, ProviderCapabilityKind.MarginRequirements).Should().Be(Report.Reported, "a reported zero is a report");
        Entitlement(loan, ProviderCapabilityKind.FinancingTerms).Should().Be(Report.NotOffered);
    }

    // Alpaca's adapter concludes "no loan" from the cash balance, which is not a report on margin.
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task NoMarginFigure_IsNotReported_AndIsNeverCalledZero(int? marginDebit)
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var state = State(FundAccountA, "PA-1", false, false) with { MarginDebit = marginDebit };

        var row = Row(Report.Build(capabilities, [state], Now, StaleAfter).Single(), ProviderCapabilityKind.MarginAndFinancing);

        row.Entitlement.Should().Be(Report.NotReported);
        row.LastAnsweredAt.Should().BeNull();
        row.EntitlementReason.Should().Be(
            "The institution did not report it for account 'PA-1' (as of 2026-12-14 09:12 UTC); that is unknown, not zero.");
    }

    [Fact]
    public async Task MarginReportedForOneOfTwoAccounts_NamesBoth_AndAStaleReportIsMarked()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: null);

        var row = Row(Report.Build(
            capabilities,
            [
                State(FundAccountA, "PA-1", false, false) with { ExcessLiquidity = 10m },
                State(FundAccountB, "PA-2", null, null) with { ReportedAt = null }
            ],
            Reported.AddHours(1), StaleAfter).Single(), ProviderCapabilityKind.MarginRequirements);

        row.Entitlement.Should().Be(Report.ReportedForSome);
        row.LastAnsweredAt.Should().Be(Reported);
        row.StaleEvidence.Should().BeTrue();
        row.EntitlementReason.Should().StartWith(
            "The institution reported excess liquidity on account 'PA-1' (as of 2026-12-14 09:12 UTC). " +
            "The institution did not report it for account 'PA-2' (no account evidence retained); that is unknown, not zero.")
            .And.Contain("The report for account 'PA-1' is older than the sync's staleness limit");
    }

    [Fact]
    public async Task AFactTheAdapterDoesNotRead_IsNotOffered_WhateverTheRetainedStateCarries()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var state = State(FundAccountA, "PA-1", false, false) with { SettledCash = 5m, BorrowTermsReported = true, BorrowAvailabilityReported = true, CollateralReported = true };

        var report = Report.Build(capabilities, [state], Now, StaleAfter).Single();

        foreach (var capability in new[]
                 {
                     ProviderCapabilityKind.SettlementStatus, ProviderCapabilityKind.SecuritiesBorrow,
                     ProviderCapabilityKind.BorrowAvailability, ProviderCapabilityKind.CollateralHoldings
                 })
        {
            Row(report, capability).Entitlement.Should().Be(Report.NotOffered);
            Row(report, capability).EntitlementReason.Should().Contain("not a statement that there is none");
        }
    }

    [Fact]
    public async Task SettledCashAndBorrowTerms_AreReportedWhereTheAdapterReadsThem()
    {
        var store = await SaveAsync([Connection("rh", "robinhood", ProviderConnectionMode.ReadOnly, "RH-1")], []);
        var capabilities = await Service(store).GetReportsForTenantAsync(Tenant);
        var state = State(FundAccountA, "RH-1", false, false) with
        {
            ProviderId = "robinhood",
            ConnectionId = "rh",
            SettledCash = 0m,
            BorrowTermsReported = true,
            CollateralReported = true
        };

        var reported = Report.Build(capabilities, [state], Now, StaleAfter).Single();
        var unobserved = Report.Build(capabilities, [], Now, StaleAfter).Single();

        Row(reported, ProviderCapabilityKind.SettlementStatus).Entitlement.Should().Be(Report.Reported, "a reported zero is a report");
        Row(reported, ProviderCapabilityKind.SecuritiesBorrow).Entitlement.Should().Be(Report.Reported);
        Row(reported, ProviderCapabilityKind.CollateralHoldings).Entitlement.Should().Be(Report.Reported);
        Row(reported, ProviderCapabilityKind.BorrowAvailability).Entitlement.Should().Be(Report.NotReported, "a borrow's terms say nothing about what is left to borrow");
        Row(unobserved, ProviderCapabilityKind.SettlementStatus).Entitlement.Should().Be(Report.NoAccountObserved);
    }

    // ---- Historical market data ----

    [Fact]
    public async Task ARefusedHistoricalRequest_IsStatedWithItsLastAnswer_AndConflictsWithAConfiguredBinding()
    {
        var capabilities = await VendorBoundToBarsAsync();

        var row = Row(BuildWithHistory(capabilities, Now, Bars("history", Reported.AddDays(-3), Reported, HistoricalAccessRefusal.PlanLimit)),
            ProviderCapabilityKind.HistoricalBars);

        row.Entitlement.Should().Be(Report.VendorRefused);
        row.EntitlementReason.Should().Be(
            "The last request for price history was refused at 2026-12-14 09:12 UTC: the vendor said the plan does not include it. It was last answered at 2026-12-11 09:12 UTC.");
        row.LastAnsweredAt.Should().Be(Reported.AddDays(-3));
        row.StaleEvidence.Should().BeFalse();
        row.Conflict.Should().BeTrue();
    }

    [Fact]
    public async Task AForbiddenRequest_IsNotCalledAPlanLoss_AndOneRefusedKindDoesNotSpeakForTheOther()
    {
        var capabilities = await VendorBoundToBarsAsync();

        var report = BuildWithHistory(capabilities, Now,
            Bars("daily bars", Reported, null, null),
            Bars("intraday bars", null, Reported, HistoricalAccessRefusal.NotPermitted));

        var row = Row(report, ProviderCapabilityKind.HistoricalBars);
        row.Entitlement.Should().Be(Report.VendorRefusedSome);
        row.EntitlementReason.Should().Contain("The last request for daily bars was answered at 2026-12-14 09:12 UTC.")
            .And.Contain("can be the plan, the symbol or the dates asked for")
            .And.Contain("It has not been answered since this host started.");
    }

    [Fact]
    public async Task AnAnswerAfterARefusal_IsAnswered_AndOldEvidenceIsMarkedStale()
    {
        var capabilities = await VendorBoundToBarsAsync();
        var evidence = Bars("history", Reported, Reported.AddHours(-1), HistoricalAccessRefusal.CredentialsRefused);

        var fresh = Row(BuildWithHistory(capabilities, Now, evidence), ProviderCapabilityKind.HistoricalBars);
        var old = Row(BuildWithHistory(capabilities, Reported.AddHours(25), evidence), ProviderCapabilityKind.HistoricalBars);

        fresh.Entitlement.Should().Be(Report.VendorAnswered);
        fresh.EntitlementReason.Should().EndWith("An earlier one was refused at 2026-12-14 08:12 UTC: the vendor did not accept the key.");
        fresh.Conflict.Should().BeFalse();
        fresh.StaleEvidence.Should().BeFalse();
        old.Entitlement.Should().Be(Report.VendorAnswered);
        old.StaleEvidence.Should().BeTrue();
    }

    [Fact]
    public async Task NoHistoricalEvidence_IsUnknown_NeverAllowed()
    {
        var capabilities = await VendorBoundToBarsAsync();

        var row = Row(BuildWithHistory(capabilities, Now), ProviderCapabilityKind.HistoricalBars);

        row.Entitlement.Should().Be(Report.NotApplicable);
        row.EntitlementReason.Should().Be(ProviderHistoricalAccessVerdict.NothingObserved);
    }

    private async Task<IReadOnlyList<ProviderConnectionCapabilityReportDto>> VendorBoundToBarsAsync()
    {
        var store = await SaveAsync(
            [Connection("vendor", "tiingo", ProviderConnectionMode.ReadOnly, "V-1") with { ConnectionType = ProviderConnectionType.DataVendor }],
            [new ProviderBindingConfig("vendor-bars", ProviderCapabilityKind.HistoricalBars, "vendor")]);
        return await Service(store).GetReportsForTenantAsync(Tenant);
    }

    private static ProviderConnectionEntitlementReportDto BuildWithHistory(
        IReadOnlyList<ProviderConnectionCapabilityReportDto> capabilities, DateTimeOffset at, params HistoricalAccessObservation[] observations)
        => Report.Build(capabilities, [], at, StaleAfter, _ => observations).Single();

    private static HistoricalAccessObservation Bars(string request, DateTimeOffset? answered, DateTimeOffset? refused, HistoricalAccessRefusal? refusal)
        => new(ProviderCapabilityKind.HistoricalBars, request, answered, refused, refusal);

    [Fact]
    public void NoConnections_YieldNoReports()
    {
        Report.Build([], [State(FundAccountA, "PA-1", false, false)], Now, StaleAfter).Should().BeEmpty();
    }

    // An "allowed" verdict from an old report is what the broker last said, not what it says now.
    [Fact]
    public async Task AReportOlderThanTheSyncLimit_KeepsItsVerdict_AndIsMarkedStale()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var readAt = Reported.AddMinutes(49);

        var report = Report.Build(
            capabilities, [State(FundAccountA, "PA-1", tradingBlocked: false, accountBlocked: false)], readAt, StaleAfter).Single();

        report.StaleAfterMinutes.Should().Be(30);
        report.Accounts.Should().ContainSingle().Which.Freshness.Should().Be(BrokerObservationFreshnessDto.Stale);
        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.Entitlement.Should().Be(Report.ReportedAllowed, "the institution did say so; its age is stated beside it");
        orders.StaleEvidence.Should().BeTrue();
        orders.EntitlementReason.Should().EndWith(
            "The report for account 'PA-1' is older than the sync's staleness limit or dated in the future, so this is what the institution last said and not what it says now.");
        report.Notes.Should().Contain(
            "1 of 1 account report is older than 30 minutes, or dated in the future. What the institution reports now may differ; sync the account to find out.");
        Row(report, ProviderCapabilityKind.AccountPositions).StaleEvidence.Should().BeFalse(
            "a read capability has no permission verdict to age");
    }

    [Fact]
    public async Task AReportWithinTheLimit_IsCurrent_AndCarriesNoStaleWarning()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();

        var report = Report.Build(
            capabilities, [State(FundAccountA, "PA-1", false, false)], Reported.AddMinutes(30), StaleAfter).Single();

        report.Accounts.Should().ContainSingle().Which.Freshness.Should().Be(BrokerObservationFreshnessDto.Current,
            "a report exactly at the limit is still within it");
        Row(report, ProviderCapabilityKind.OrderExecution).StaleEvidence.Should().BeFalse();
        report.Notes.Should().NotContain(note => note.Contains("older than"));
    }

    [Fact]
    public async Task OneStaleAccountAmongTwo_AgesTheVerdict_AndNamesOnlyThatAccount()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: null);
        var readAt = Reported.AddMinutes(40);

        var report = Report.Build(
            capabilities,
            [
                State(FundAccountA, "PA-1", false, false),
                State(FundAccountB, "PA-2", false, false) with { ReportedAt = readAt.AddMinutes(-2) }
            ],
            readAt, StaleAfter).Single();

        report.Accounts.Select(account => account.Freshness).Should().Equal(
            BrokerObservationFreshnessDto.Stale, BrokerObservationFreshnessDto.Current);
        var orders = Row(report, ProviderCapabilityKind.OrderExecution);
        orders.StaleEvidence.Should().BeTrue();
        orders.EntitlementReason.Should().Contain("The report for account 'PA-1' is older than").And.NotContain("'PA-2' is older than");
        report.Notes.Should().Contain(note => note.StartsWith("1 of 2 account reports is older than 30 minutes"));
    }

    [Fact]
    public async Task AReportDatedInTheFuture_IsNotCurrent_AndAFailedSyncIsNotReported()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync(externalAccountId: null);

        var report = Report.Build(
            capabilities,
            [
                State(FundAccountA, "PA-1", false, false) with { ReportedAt = Now.AddMinutes(6) },
                State(FundAccountB, "PA-2", null, null) with { ReportedAt = null }
            ],
            Now, StaleAfter).Single();

        report.Accounts.Select(account => account.Freshness).Should().Equal(
            BrokerObservationFreshnessDto.Stale, BrokerObservationFreshnessDto.NotReported);
        Row(report, ProviderCapabilityKind.OrderExecution).EntitlementReason.Should()
            .Contain("'PA-1' is older than").And.NotContain("'PA-2' is older than", "an account with no report has nothing to age");
    }

    [Fact]
    public async Task AStaleBlockedReport_KeepsItsBlockedVerdictAndItsConflict()
    {
        var capabilities = await PaperAlpacaBoundToOrdersAsync();
        var blocked = State(FundAccountA, "PA-1", tradingBlocked: true, accountBlocked: false);

        var fresh = Row(Report.Build(capabilities, [blocked], Now, StaleAfter).Single(), ProviderCapabilityKind.OrderExecution);
        var stale = Row(Report.Build(capabilities, [blocked], Reported.AddHours(3), StaleAfter).Single(), ProviderCapabilityKind.OrderExecution);

        stale.Entitlement.Should().Be(Report.ReportedBlocked);
        stale.Conflict.Should().BeTrue("an old block is still the last thing the institution said");
        stale.StaleEvidence.Should().BeTrue();
        fresh.StaleEvidence.Should().BeFalse();
        stale.EntitlementReason.Should().StartWith(fresh.EntitlementReason);
    }

    [Fact]
    public void ANonPositiveStalenessLimit_IsRefused()
    {
        var build = () => Report.Build([], [], Now, TimeSpan.Zero);

        build.Should().Throw<ArgumentOutOfRangeException>();
    }

    // ---- Fixtures ----

    private async Task<IReadOnlyList<ProviderConnectionCapabilityReportDto>> PaperAlpacaBoundToOrdersAsync(
        string? externalAccountId = "PA-1")
    {
        var store = await SaveAsync(
            [Connection("alpaca-paper", "alpaca", ProviderConnectionMode.Paper, externalAccountId)],
            [Bind(ProviderCapabilityKind.OrderExecution, "alpaca-paper")]);
        return await Service(store).GetReportsForTenantAsync(Tenant);
    }

    [Fact]
    public async Task ConnectionListingSeveralAccounts_UsesEachListedAccountsEvidence_AndNoOther()
    {
        var store = await SaveAsync(
            [Connection("alpaca-paper", "alpaca", ProviderConnectionMode.Paper, "PA-1") with { Accounts = [new("PA-1"), new("PA-2")] }], []);

        var report = Report.Build(await Service(store).GetReportsForTenantAsync(Tenant),
            [State(FundAccountA, "PA-1", false, false), State(FundAccountB, "PA-2", false, false), State(Guid.NewGuid(), "PA-9", false, false)],
            Now, StaleAfter).Should().ContainSingle().Subject;

        report.Accounts.Select(account => account.ExternalAccountId).Should().BeEquivalentTo("PA-1", "PA-2");
        report.UnmatchedAccounts.Should().ContainSingle().Which.Reason.Should().Contain("not one of the 2 accounts listed");
    }

    private static ProviderConnectionCapabilityEntitlementDto Row(
        ProviderConnectionEntitlementReportDto report, ProviderCapabilityKind capability)
        => report.Capabilities.Should().ContainSingle(row => row.Capability == capability.ToString()).Subject;

    private static BrokerReportedAccountStateDto State(
        Guid fundAccountId, string externalAccountId, bool? tradingBlocked, bool? accountBlocked)
        => new(
            fundAccountId, "alpaca", externalAccountId, "alpaca-paper", SyncedAt: Reported.AddSeconds(20), ReportedAt: Reported,
            Status: "active", MarginRegime: "RegulationT", TradingBlocked: tradingBlocked, AccountBlocked: accountBlocked,
            TransfersBlocked: null, ShortingEnabled: false, OptionsApprovedLevel: 2, OptionsTradingLevel: 1,
            Restrictions: ["pattern_day_trader"], Currency: "USD", Cash: 1_000m, Equity: 5_000m, BuyingPower: 10_000m,
            MarginDebit: null, MaintenanceMargin: null, ExcessLiquidity: null, IsComplete: true, CompletenessIssues: []);

    private static ProviderConnectionConfig Connection(string id, string family, ProviderConnectionMode mode, string? externalAccountId)
        => new(id, family, id, ProviderConnectionType.Brokerage, mode, ProductionReady: true, TenantId: Tenant,
            ExternalAccountId: externalAccountId);

    private static ProviderBindingConfig Bind(ProviderCapabilityKind capability, string connectionId)
        => new($"bind-{capability}", capability, connectionId, Target: new ProviderBindingTarget(AccountId: FundAccountA));

    private static ProviderConnectionCapabilityService Service(ConfigStore store) => new(store, new EmptyCatalog());

    private async Task<ConfigStore> SaveAsync(ProviderConnectionConfig[] connections, ProviderBindingConfig[] bindings)
    {
        var store = new ConfigStore(Path.Combine(_directory, "appsettings.json"));
        await store.SaveAsync(new AppConfig(ProviderConnections: new ProviderConnectionsConfig(
            Connections: connections, Bindings: bindings)));
        return store;
    }

    private sealed class EmptyCatalog : IProviderFamilyCatalogService
    {
        public IReadOnlyList<IProviderFamilyAdapter> GetFamilies() => [];

        public IProviderFamilyAdapter? GetFamily(string providerFamilyId) => null;
    }
}
