using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using Xunit;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// One institution is often reached through several connections: a gateway and a statement service,
/// a paper and a live login, two accounts. These tests hold what "the same institution" may and may
/// not stand for. A backup under <see cref="ProviderSafetyMode.SameInstitutionOnly"/> must reach the
/// same account at the same stated institution in the same environment, the operator's institution
/// view must show exactly what the router decides, and nothing is ever inferred from a provider
/// family or a matching account number.
/// </summary>
public sealed class ProviderInstitutionRelationshipTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string Institution = "Interactive Brokers";
    private const ProviderCapabilityKind Feed = ProviderCapabilityKind.ReconciliationFeed;

    private readonly string _directory;
    private readonly string _configPath;

    public ProviderInstitutionRelationshipTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"meridian-institution-relationships-{Guid.NewGuid():N}");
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

    // ---- The label ----

    [Theory]
    [InlineData("Interactive Brokers", "INTERACTIVE BROKERS")]
    [InlineData("  interactive   brokers ", "INTERACTIVE BROKERS")]
    [InlineData("ins_109508", "INS_109508")]
    public void NormalizeKey_IgnoresOnlyCaseAndSpacing(string stated, string expected)
        => ProviderInstitutionIdentity.NormalizeKey(stated).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeKey_NothingStated_IsNotAnInstitution(string? stated)
        => ProviderInstitutionIdentity.NormalizeKey(stated).Should().BeNull();

    [Fact]
    public void NormalizeKey_DoesNotMatchApproximately()
    {
        // "IBKR" and "Interactive Brokers LLC" may be the same firm. Only the operator can say so.
        var key = ProviderInstitutionIdentity.NormalizeKey(Institution);

        ProviderInstitutionIdentity.NormalizeKey("IBKR").Should().NotBe(key);
        ProviderInstitutionIdentity.NormalizeKey("Interactive Brokers LLC").Should().NotBe(key);
        ProviderInstitutionIdentity.NormalizeKey("Interactive-Brokers").Should().NotBe(key);
    }

    // ---- The same-institution rule ----

    [Fact]
    public void SameInstitution_SameAccountAndEnvironment_IsEligible()
    {
        var evaluation = ProviderInstitutionIdentity.EvaluateSameInstitutionFailover(
            Gateway(), Statements() with { InstitutionId = "  interactive   BROKERS" });

        evaluation.IsEligible.Should().BeTrue();
        evaluation.Outcome.Should().Be(SameInstitutionFailoverOutcome.Eligible);
    }

    [Fact]
    public void SameInstitution_RefusesEachDifferenceForItsOwnReason()
    {
        var primary = Gateway();

        Outcome(primary, Statements() with { InstitutionId = "Alpaca" })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentInstitution);
        Outcome(primary, Statements() with { InstitutionId = null })
            .Should().Be(SameInstitutionFailoverOutcome.BackupInstitutionNotStated);
        Outcome(primary with { InstitutionId = " " }, Statements())
            .Should().Be(SameInstitutionFailoverOutcome.PrimaryInstitutionNotStated);
        Outcome(primary, Statements() with { ExternalAccountId = "U-200" })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentExternalAccount);
        // Institutions issue case-sensitive identifiers; "u-100" is not known to be "U-100".
        Outcome(primary, Statements() with { ExternalAccountId = "u-100" })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentExternalAccount);
        Outcome(primary, Statements() with { ExternalAccountId = null })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentExternalAccount);
        Outcome(primary, Statements() with { CredentialEnvironment = "paper" })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentEnvironment);
        Outcome(primary, Statements() with { CredentialEnvironment = null })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentEnvironment);
        Outcome(primary, Statements() with { TenantId = "tenant-b" })
            .Should().Be(SameInstitutionFailoverOutcome.DifferentOwner);
    }

    [Fact]
    public void SameInstitution_PaperNeverStandsInForLive_EvenWithMatchingLabels()
    {
        var live = Gateway() with { ConnectionMode = ProviderConnectionMode.Live, CredentialEnvironment = null };
        var paper = Statements() with { ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = null };

        Outcome(live, paper).Should().Be(SameInstitutionFailoverOutcome.DifferentEnvironment);
        Outcome(paper, live).Should().Be(SameInstitutionFailoverOutcome.DifferentEnvironment);
    }

    [Fact]
    public void SameInstitution_NoStatedEnvironment_PaperStandsInOnlyForPaper()
    {
        // Legacy rows carry no credential environment. A read-only login could be reading either
        // environment, so it is never matched with a paper connection on the label alone.
        var readOnly = Gateway() with { CredentialEnvironment = null };
        var paper = Statements() with { ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = null };
        var otherPaper = Gateway() with { ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = null };
        var otherReadOnly = Statements() with { CredentialEnvironment = null };

        Outcome(readOnly, paper).Should().Be(SameInstitutionFailoverOutcome.DifferentEnvironment);
        Outcome(paper, readOnly).Should().Be(SameInstitutionFailoverOutcome.DifferentEnvironment);
        Outcome(otherPaper, paper).Should().Be(SameInstitutionFailoverOutcome.Eligible);
        Outcome(readOnly, otherReadOnly).Should().Be(SameInstitutionFailoverOutcome.Eligible);
    }

    [Fact]
    public void SameInstitution_PaperTradingAndPaperStatements_ShareTheirStatedEnvironment()
    {
        var trading = Gateway() with { ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = "paper" };
        var statements = Statements() with { CredentialEnvironment = "Paper" };

        Outcome(trading, statements).Should().Be(SameInstitutionFailoverOutcome.Eligible);
    }

    [Fact]
    public void SameInstitution_NeitherNamesAnAccount_IsEligible()
    {
        // Two data logins at one vendor reach no financial account; there is no account to change.
        var first = Gateway() with { ExternalAccountId = null };
        var second = Statements() with { ExternalAccountId = " " };

        Outcome(first, second).Should().Be(SameInstitutionFailoverOutcome.Eligible);
    }

    // ---- Strictness ----

    [Fact]
    public void Strictness_SameInstitutionOnly_SitsBetweenHealthAwareAndNoFailover()
    {
        ProviderSafetyModes.Strictness(ProviderSafetyMode.SameInstitutionOnly)
            .Should().BeGreaterThan(ProviderSafetyModes.Strictness(ProviderSafetyMode.HealthAwareFailover))
            .And.BeLessThan(ProviderSafetyModes.Strictness(ProviderSafetyMode.NoAutomaticFailover));
        ProviderSafetyModes.AllowsAutomaticFailover(ProviderSafetyMode.SameInstitutionOnly).Should().BeTrue();
        ProviderSafetyModes.AllowsAutomaticFailover(ProviderSafetyMode.NoAutomaticFailover).Should().BeFalse();
        ProviderSafetyModes.AllowsAutomaticFailover(ProviderSafetyMode.ManualApprovalRequired).Should().BeFalse();
        ProviderSafetyModes.AllowsAutomaticFailover(ProviderSafetyMode.ResearchOnly).Should().BeFalse();
    }

    [Theory]
    [InlineData(ProviderCapabilityKind.OrderExecution)]
    [InlineData(ProviderCapabilityKind.AccountBalances)]
    [InlineData(ProviderCapabilityKind.BankStatements)]
    public void Override_ToSameInstitutionOnly_CannotRelaxNoFailoverOnAnAccountCapability(ProviderCapabilityKind capability)
    {
        ProviderSafetyModes.IsOverrideAllowed(capability, ProviderSafetyMode.NoAutomaticFailover, ProviderSafetyMode.SameInstitutionOnly)
            .Should().BeFalse("a mode that can activate a backup is weaker than one that never does");
        ProviderSafetyModes.IsOverrideAllowed(capability, ProviderSafetyMode.SameInstitutionOnly, ProviderSafetyMode.NoAutomaticFailover)
            .Should().BeTrue("a binding may always tighten");
        ProviderFailoverEligibility.ResolveEffectiveMode(capability, ProviderSafetyMode.NoAutomaticFailover, ProviderSafetyMode.SameInstitutionOnly)
            .Should().Be(ProviderSafetyMode.NoAutomaticFailover);
    }

    // ---- The router ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Route_UnhealthyPrimary_FailsOverToTheSameAccountAtTheSameInstitution(bool scored)
    {
        var store = await SaveAsync(
            [Gateway(), Statements()],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored);

        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ConnectionId.Should().Be("ib-flex");
        result.SelectedDecision.SafetyMode.Should().Be(ProviderSafetyMode.SameInstitutionOnly);
        result.SelectedDecision.FailoverForConnectionId.Should().Be("ib-gateway");
        result.SkippedCandidates.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Route_HealthyPrimary_NeverSelectsItsBackup(bool scored)
    {
        var store = await SaveAsync(
            [Gateway(), Statements()],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);

        var result = await RouteAsync(store, new HealthSource(), Feed, scored);

        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ConnectionId.Should().Be("ib-gateway");
        result.SelectedDecision.FallbackConnectionIds.Should().Equal("ib-flex");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Route_HealthyPrimaryRefusedForReadiness_DoesNotFallThroughToItsBackup(bool scored)
    {
        // The primary is reachable; it is refused because it is not production ready. A backup
        // stands in for an outage, not for a control the primary did not pass.
        var store = await SaveAsync(
            [Gateway() with { ProductionReady = false }, Statements()],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);

        var result = await RouteAsync(store, new HealthSource(), Feed, scored, requireProductionReady: true);

        result.IsSuccess.Should().BeFalse();
        result.SelectedDecision.Should().BeNull();
        result.PolicyGate.Should().Be("Connection 'ib-gateway' is not production ready.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Route_UnhealthyPrimary_RefusesEveryBackupThatIsNotTheSameRelationship(bool scored)
    {
        var store = await SaveAsync(
            [
                Gateway(),
                Statements() with { ConnectionId = "other-account", ExternalAccountId = "U-200" },
                Statements() with { ConnectionId = "other-institution", InstitutionId = "Alpaca" },
                Statements() with { ConnectionId = "unlabelled", InstitutionId = null },
                Statements() with { ConnectionId = "paper", ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = "paper" }
            ],
            [Bind("feed", Feed, "ib-gateway", "other-account", "other-institution", "unlabelled", "paper")]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored);

        result.IsSuccess.Should().BeFalse();
        result.SelectedDecision.Should().BeNull();
        result.Candidates.Select(candidate => candidate.ConnectionId).Should().Equal("ib-gateway");
        result.Candidates.Single().FallbackConnectionIds.Should().BeEmpty();
        result.PolicyGate.Should().Be(
            "Primary connection 'ib-gateway' is unhealthy and no healthy backup reaches the same account at the same institution.");
        result.SkippedCandidates.Should().BeEquivalentTo(
        [
            "Same-institution failover refused: Backup connection 'other-account' names a different external account than 'ib-gateway'.",
            "Same-institution failover refused: Backup connection 'other-institution' is at 'Alpaca', not 'Interactive Brokers'.",
            "Same-institution failover refused: Backup connection 'unlabelled' does not state its institution.",
            "Same-institution failover refused: Backup connection 'paper' is in a different environment than 'ib-gateway'; paper and live evidence are never substituted for each other."
        ]);
    }

    [Fact]
    public async Task Route_PrimaryWithNoStatedInstitution_HasNoBackupHoweverAlikeTheConnectionsLook()
    {
        // Same family, same account number, same environment: still not shown to be one institution.
        var store = await SaveAsync(
            [Gateway() with { InstitutionId = null }, Statements() with { InstitutionId = null }],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored: false);

        result.IsSuccess.Should().BeFalse();
        result.Candidates.Should().NotContain(candidate => candidate.ConnectionId == "ib-flex");
        result.SkippedCandidates.Should().ContainSingle().Which.Should().Be(
            "Same-institution failover refused: Connection 'ib-gateway' does not state its institution, so no backup can be shown to be the same institution.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Route_UnhealthyPrimaryAndUnhealthyBackup_SelectsNothing(bool scored)
    {
        var store = await SaveAsync(
            [Gateway(), Statements()],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway", "ib-flex"), Feed, scored);

        result.IsSuccess.Should().BeFalse();
        result.SelectedDecision.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Route_BackupThatIsAlsoAnotherBindingsPrimary_IsNotBorrowedAcrossAccounts(bool scored)
    {
        // "other-account" is a healthy primary of its own binding for account U-200. It is listed as a
        // backup for U-100 and refused; its own candidacy must not satisfy that listing.
        var account = Guid.Parse("5f0c0f5e-6a5e-4b7c-9d5f-0a8b7c6d5e41");
        var store = await SaveAsync(
            [Gateway(), Statements() with { ConnectionId = "other-account", ExternalAccountId = "U-200" }],
            [
                Bind("feed-100", Feed, "ib-gateway", "other-account") with { Target = new ProviderBindingTarget(AccountId: account) },
                Bind("feed-200", Feed, "other-account") with { Priority = 500 }
            ]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored, accountId: account);

        // The account-scoped binding outranks the general one, and it has no usable backup. The
        // general binding is a separate, lower-ranked route the operator configured deliberately.
        result.Candidates.First(candidate => candidate.ConnectionId == "ib-gateway").FallbackConnectionIds.Should().BeEmpty();
        result.Candidates.Where(candidate => candidate.ConnectionId == "other-account")
            .Should().OnlyContain(candidate => candidate.FailoverForConnectionId == null);
        result.SkippedCandidates.Should().Contain(
            "Same-institution failover refused: Backup connection 'other-account' names a different external account than 'ib-gateway'.");
    }

    [Fact]
    public async Task Route_NoFailoverPolicyWithASameInstitutionOverride_StillActivatesNoBackup()
    {
        // Configuration saved before the modes were ordered may carry this override. It is ignored.
        var account = Guid.Parse("0b0c7c7e-0f5b-4c0d-8a55-7f1f4f8e2a11");
        var store = await SaveAsync(
            [Gateway(), Statements()],
            [Bind("balances", ProviderCapabilityKind.AccountBalances, "ib-gateway", "ib-flex") with
            {
                Target = new ProviderBindingTarget(AccountId: account),
                SafetyModeOverride = ProviderSafetyMode.SameInstitutionOnly
            }]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway"), ProviderCapabilityKind.AccountBalances, scored: false, accountId: account);

        result.IsSuccess.Should().BeFalse();
        result.Candidates.Select(candidate => candidate.ConnectionId).Should().Equal("ib-gateway");
        result.Candidates.Single().SafetyMode.Should().Be(ProviderSafetyMode.NoAutomaticFailover);
        result.Candidates.Single().ReasonCodes.Should().Contain(reason => reason.StartsWith("Ignored binding safety override 'SameInstitutionOnly'"));
    }

    [Fact]
    public async Task Route_AccountBalancesUnderAConfiguredSameInstitutionPolicy_KeepsTheAccount()
    {
        var account = Guid.Parse("3a1d4c2b-8e7f-4a6b-9c0d-1e2f3a4b5c6d");
        var store = await SaveAsync(
            [Gateway(), Statements(), Statements() with { ConnectionId = "other-account", ExternalAccountId = "U-200" }],
            [Bind("balances", ProviderCapabilityKind.AccountBalances, "ib-gateway", "other-account", "ib-flex") with
            {
                Target = new ProviderBindingTarget(AccountId: account)
            }],
            [new ProviderPolicyConfig("balances-policy", ProviderCapabilityKind.AccountBalances,
                ProviderSafetyMode.SameInstitutionOnly, RequireExplicitBinding: true)]);

        var result = await RouteAsync(store, new HealthSource("ib-gateway"), ProviderCapabilityKind.AccountBalances, scored: false, accountId: account);

        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ConnectionId.Should().Be("ib-flex");
        var connections = store.Load().ProviderConnections!.Connections!.ToDictionary(connection => connection.ConnectionId);
        connections[result.SelectedDecision.ConnectionId].ExternalAccountId
            .Should().Be(connections["ib-gateway"].ExternalAccountId, "failover must not change whose balances are read");
    }

    [Theory]
    [InlineData(true, true, "ib-flex")]
    [InlineData(false, false, null)]
    public async Task Route_AsLedgerReconciliationAsksForTheFeed_UsesOnlyAProductionReadyBackup(
        bool backupProductionReady, bool expectedSuccess, string? expectedConnection)
    {
        // Provider-ledger reconciliation routes the feed for one fund account in the accounting
        // workspace and requires production readiness. A backup is held to the same requirement.
        var fundAccount = Guid.Parse("6d2f1b7a-43c9-4e0e-9a51-0c4d5e6f7a8b");
        var store = await SaveAsync(
            [Gateway(), Statements() with { ProductionReady = backupProductionReady }],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);
        var router = new ProviderRoutingService(store, new HealthSource("ib-gateway"), new NoAdapterCatalog());

        var result = await router.RouteForTenantAsync(
            new ProviderRouteContext(Feed, Workspace: "accounting", AccountId: fundAccount, RequireProductionReady: true), Tenant);

        result.IsSuccess.Should().Be(expectedSuccess);
        result.SelectedDecision?.ConnectionId.Should().Be(expectedConnection);
    }

    [Fact]
    public async Task Route_HealthAwareFailover_IsUnchangedAndCrossesInstitutions()
    {
        // Market data is the same observation from any vendor the operator listed.
        var store = await SaveAsync(
            [
                Vendor("bars-a", "Vendor A"),
                Vendor("bars-b", "Vendor B")
            ],
            [Bind("bars", ProviderCapabilityKind.HistoricalBars, "bars-a", "bars-b")]);

        var result = await RouteAsync(store, new HealthSource("bars-a"), ProviderCapabilityKind.HistoricalBars, scored: false);

        result.IsSuccess.Should().BeTrue();
        result.SelectedDecision!.ConnectionId.Should().Be("bars-b");
        result.SelectedDecision.IsSameInstitutionStandby.Should().BeFalse();
    }

    // ---- The institution view ----

    [Fact]
    public async Task Relationships_GroupConnectionsByStatedInstitutionAndCountAnAccountOnce()
    {
        var store = await SaveAsync(
            [
                Gateway(),
                Statements() with { InstitutionId = "interactive  brokers" },
                Statements() with { ConnectionId = "ib-second", DisplayName = "IB second account", ExternalAccountId = "U-200" },
                Bank("bank", "First Bank", "DDA-1"),
                Vendor("bars-a", null),
                Gateway() with { ConnectionId = "foreign", TenantId = "tenant-b" }
            ],
            []);

        var relationships = await Service(store).GetRelationshipsForTenantAsync(Tenant);

        relationships.Select(relationship => relationship.InstitutionLabel)
            .Should().Equal("First Bank", "Interactive Brokers", "Institution not stated");
        var broker = relationships[1];
        broker.InstitutionStated.Should().BeTrue();
        broker.InstitutionKey.Should().Be("INTERACTIVE BROKERS");
        broker.LabelVariants.Should().Equal("Interactive Brokers", "interactive brokers");
        broker.Connections.Select(connection => connection.ConnectionId).Should().BeEquivalentTo(["ib-gateway", "ib-flex", "ib-second"]);
        // Three connections, two accounts: the gateway and the statement service reach the same one.
        broker.ExternalAccounts.Should().HaveCount(2);
        broker.ExternalAccounts[0].ExternalAccountId.Should().Be("U-100");
        broker.ExternalAccounts[0].CredentialEnvironment.Should().Be("live");
        broker.ExternalAccounts[0].ConnectionIds.Should().BeEquivalentTo(["ib-gateway", "ib-flex"]);
        broker.ExternalAccounts[1].ConnectionIds.Should().Equal("ib-second");
        broker.Observations.Should().Contain(observation =>
            observation.StartsWith("Account 'U-100' is reached through 2 connections") && observation.EndsWith("It is one account, not 2."));
        broker.Observations.Should().Contain(observation => observation.StartsWith("The institution is written 2 ways"));
        broker.Notes.Should().Contain(ProviderInstitutionRelationshipService.ScopeNote);
        relationships.SelectMany(relationship => relationship.Connections)
            .Should().NotContain(connection => connection.ConnectionId == "foreign");
    }

    [Fact]
    public async Task Relationships_ConnectionsStatingNoInstitution_AreNeverMergedIntoOneCounterparty()
    {
        var store = await SaveAsync(
            [
                Gateway() with { InstitutionId = null },
                Statements() with { InstitutionId = "  " }
            ],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle().Subject;

        relationship.InstitutionStated.Should().BeFalse();
        relationship.InstitutionKey.Should().BeNull();
        relationship.InstitutionLabel.Should().Be("Institution not stated");
        relationship.LabelVariants.Should().BeEmpty();
        // Both name account U-100, but without an institution that is not known to be one account.
        relationship.ExternalAccounts.Should().BeEmpty();
        relationship.Observations.Should().BeEmpty();
        relationship.Notes.Should().Contain(ProviderInstitutionRelationshipService.NotStatedNote);
        var backup = relationship.Backups.Should().ContainSingle().Subject;
        backup.Outcome.Should().Be("PrimaryInstitutionNotStated");
        backup.WouldBeUsed.Should().BeFalse();
    }

    [Fact]
    public async Task Relationships_ShowWhichConnectionProvidesEachCapability()
    {
        var account = Guid.Parse("9c8b7a6d-5e4f-4321-8a9b-0c1d2e3f4a5b");
        var store = await SaveAsync(
            [
                Gateway() with { ConnectionMode = ProviderConnectionMode.Live },
                Statements()
            ],
            [
                Bind("orders", ProviderCapabilityKind.OrderExecution, "ib-gateway") with { Target = new ProviderBindingTarget(AccountId: account) },
                Bind("feed", Feed, "ib-flex")
            ]);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single();

        var orders = relationship.Capabilities.Single(capability => capability.Capability == "OrderExecution");
        orders.SendsInstructions.Should().BeTrue();
        orders.IsAccountCapability.Should().BeTrue();
        orders.Sources.Should().BeEquivalentTo(
        [
            new ProviderInstitutionCapabilitySourceDto("ib-gateway", "U-100", "AssumedFromConnectionType", "Configured"),
            // The statement service is read-only: the same institution, but no instruction path.
            new ProviderInstitutionCapabilitySourceDto("ib-flex", "U-100", "RefusedByConnectionMode", "BlockedByConnectionMode")
        ]);
        var feed = relationship.Capabilities.Single(capability => capability.Capability == "ReconciliationFeed");
        feed.SendsInstructions.Should().BeFalse();
        feed.Sources.Single(source => source.ConnectionId == "ib-flex").State.Should().Be("Configured");
        feed.Sources.Single(source => source.ConnectionId == "ib-gateway").State.Should().Be("NotBound");
        relationship.Observations.Should().NotContain(observation => observation.StartsWith("Paper and live"));
    }

    [Fact]
    public async Task Relationships_AConnectionThatDoesNotReadAFact_IsNotListedAsASourceOfIt()
    {
        var store = await SaveAsync(
            [
                Gateway() with { ProviderFamilyId = "ibkr" },
                Statements() with { ProviderFamilyId = "ib-flex" }
            ],
            []);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single();

        relationship.Capabilities.Single(capability => capability.Capability == nameof(ProviderCapabilityKind.SecuritiesBorrow))
            .Sources.Should().ContainSingle().Which.ConnectionId.Should().Be("ib-flex", "the gateway reads no stock-borrow terms");
        relationship.Capabilities.Single(capability => capability.Capability == nameof(ProviderCapabilityKind.MarginAndFinancing))
            .Sources.Should().HaveCount(2);
    }

    [Fact]
    public async Task Relationships_BackupDecisions_AreTheRoutersOwn()
    {
        var connections = new[]
        {
            Gateway(),
            Statements(),
            Statements() with { ConnectionId = "other-account", ExternalAccountId = "U-200" },
            Statements() with { ConnectionId = "other-institution", InstitutionId = "Alpaca" },
            Statements() with { ConnectionId = "unlabelled", InstitutionId = null },
            Statements() with { ConnectionId = "paper", ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = "paper" },
            Statements() with { ConnectionId = "disabled", Enabled = false },
            // A bank at the same institution name and account would still not offer a brokerage feed
            // it was never typed for; a data vendor offers no reconciliation feed at all.
            Vendor("vendor", Institution) with { ExternalAccountId = "U-100", CredentialEnvironment = "live" },
            Gateway() with { ConnectionId = "foreign", TenantId = "tenant-b" }
        };
        var store = await SaveAsync(connections,
            [Bind("feed", Feed, "ib-gateway", "ib-flex", "other-account", "other-institution", "unlabelled", "paper", "disabled", "vendor", "foreign", "missing")]);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant))
            .Single(candidate => candidate.InstitutionKey == "INTERACTIVE BROKERS");
        var outcomes = relationship.Backups.ToDictionary(backup => backup.BackupConnectionId, backup => backup.Outcome);

        outcomes.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["ib-flex"] = "Eligible",
            ["other-account"] = "DifferentExternalAccount",
            ["other-institution"] = "DifferentInstitution",
            ["unlabelled"] = "BackupInstitutionNotStated",
            ["paper"] = "DifferentEnvironment",
            ["disabled"] = "BackupDisabled",
            ["vendor"] = "BackupDoesNotOfferCapability"
        });
        // Another owner's connection and one that does not exist are both simply absent: the view
        // never confirms an identifier that is not this tenant's.
        outcomes.Should().NotContainKeys("foreign", "missing");
        relationship.Backups.Should().OnlyContain(backup => backup.SafetyMode == "SameInstitutionOnly" && backup.PrimaryConnectionId == "ib-gateway");
        relationship.Notes.Should().Contain(ProviderInstitutionRelationshipService.BackupNote);

        // The view may not promise a backup the router would not take, nor hide one it would.
        var routed = await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored: false);
        var used = relationship.Backups.Where(backup => backup.WouldBeUsed).Select(backup => backup.BackupConnectionId);
        used.Should().Equal("ib-flex");
        routed.SelectedDecision!.ConnectionId.Should().Be("ib-flex");
        routed.Candidates.Where(candidate => candidate.FailoverForConnectionId is not null)
            .Select(candidate => candidate.ConnectionId).Should().BeEquivalentTo(used);
    }

    [Fact]
    public async Task Route_WithoutATenant_RejectsSameInstitutionFallbackScopedToAnotherAccount()
    {
        var store = await SaveAsync(
            [Gateway() with { ExternalAccountId = null },
             Statements() with { ExternalAccountId = null, Scope = new ProviderConnectionScope(AccountId: Guid.NewGuid()) }],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);
        var router = new ProviderRoutingService(store, new HealthSource("ib-gateway"), new NoAdapterCatalog());

        var result = await router.RouteAsync(new ProviderRouteContext(Feed, AccountId: Guid.NewGuid()));
        result.IsSuccess.Should().BeFalse();
        result.Candidates.Should().NotContain(candidate => candidate.ConnectionId == "ib-flex");
        result.SkippedCandidates.Should().Contain(reason => reason.Contains("scope does not match"));
    }

    [Fact]
    public async Task Route_WithoutATenant_NeverUsesAnotherOwnersConnectionAsABackup()
    {
        // The host-level route sees every owner's connections. Matching labels and accounts across
        // owners are still two relationships.
        var store = await SaveAsync(
            [Gateway(), Statements() with { TenantId = "tenant-b" }],
            [Bind("feed", Feed, "ib-gateway", "ib-flex")]);
        var router = new ProviderRoutingService(store, new HealthSource("ib-gateway"), new NoAdapterCatalog());

        var result = await router.RouteAsync(new ProviderRouteContext(Feed));

        result.IsSuccess.Should().BeFalse();
        result.Candidates.Should().NotContain(candidate => candidate.ConnectionId == "ib-flex");
        result.SkippedCandidates.Should().Contain(
            "Same-institution failover refused: Backup connection 'ib-flex' is not retained for the same owner as 'ib-gateway'.");
    }

    [Fact]
    public async Task Relationships_NeverPromiseABackupTheRouterSkipsForEveryRequest()
    {
        var account = Guid.Parse("2b6f7d0c-1a3e-4f5b-8c9d-0e1f2a3b4c5d");
        var store = await SaveAsync(
            [
                Gateway(),
                Statements() with { ProductionReady = false },
                Gateway() with { ConnectionId = "off", DisplayName = "Disabled primary", Enabled = false },
                Vendor("vendor", Institution) with { ExternalAccountId = "U-100", CredentialEnvironment = "live" }
            ],
            [
                Bind("balances", ProviderCapabilityKind.AccountBalances, "ib-gateway", "ib-flex") with { Target = new ProviderBindingTarget(AccountId: account) },
                Bind("feed-off", Feed, "off", "ib-flex"),
                Bind("feed-vendor", Feed, "vendor", "ib-flex")
            ],
            [new ProviderPolicyConfig("balances-policy", ProviderCapabilityKind.AccountBalances,
                ProviderSafetyMode.SameInstitutionOnly, RequireExplicitBinding: true, RequireProductionReady: true)]);

        var backups = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single().Backups
            .ToDictionary(backup => backup.BindingId);

        // The policy itself requires readiness, so this is true of every request, not of one.
        backups["balances"].Outcome.Should().Be("BackupNotProductionReady");
        backups["feed-off"].Outcome.Should().Be("PrimaryDisabled");
        backups["feed-vendor"].Outcome.Should().Be("PrimaryDoesNotOfferCapability");
        backups.Values.Should().OnlyContain(backup => !backup.WouldBeUsed);
        (await RouteAsync(store, new HealthSource("ib-gateway", "off", "vendor"), Feed, scored: false))
            .Candidates.Should().NotContain(candidate => candidate.FailoverForConnectionId != null);
    }

    [Fact]
    public async Task Relationships_BackupListedUnderANoFailoverPolicy_IsShownAsUnused()
    {
        var account = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var store = await SaveAsync(
            [Gateway(), Statements()],
            [Bind("balances", ProviderCapabilityKind.AccountBalances, "ib-gateway", "ib-flex") with { Target = new ProviderBindingTarget(AccountId: account) }]);

        var backup = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single().Backups.Should().ContainSingle().Subject;

        backup.SafetyMode.Should().Be("NoAutomaticFailover");
        backup.Outcome.Should().Be("FailoverNotAllowedByMode");
        backup.WouldBeUsed.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("shared-label")]
    public async Task Relationships_ConflictingModesCannotIdentifyOneAccount(string? label)
    {
        var store = await SaveAsync(
            [
                Gateway() with { ConnectionMode = ProviderConnectionMode.Live, CredentialEnvironment = label },
                Gateway() with { ConnectionId = "ib-paper", ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = label }
            ], []);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single();
        relationship.ExternalAccounts.Should().HaveCount(2);
        relationship.Observations.Should().NotContain(message => message.Contains("It is one account"));
    }

    [Fact]
    public async Task Relationships_PaperAndLiveAtOneInstitution_AreSeparateAccountsAndNamedAsSuch()
    {
        var store = await SaveAsync(
            [
                Gateway() with { ConnectionMode = ProviderConnectionMode.Live },
                Gateway() with { ConnectionId = "ib-paper", ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = "paper" },
                Gateway() with { ConnectionId = "ib-data", ExternalAccountId = null }
            ],
            []);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single();

        // The same account number in paper and in live is two rows: simulated and production evidence.
        relationship.ExternalAccounts.Select(account => (account.ExternalAccountId, account.CredentialEnvironment))
            .Should().Equal(("U-100", "live"), ("U-100", "paper"));
        relationship.Observations.Should().Contain("Paper and live connections are both configured here. They are never backups for each other.");
        relationship.Observations.Should().Contain("One connection names no external account, so it is not known which account it reaches.");
    }

    [Fact]
    public async Task Relationships_PaperAndLiveWithNoStatedEnvironment_AreStillSeparateAccounts()
    {
        // Legacy rows carry no credential environment. The mode alone still says one is simulated.
        var store = await SaveAsync(
            [
                Gateway() with { ConnectionMode = ProviderConnectionMode.Live, CredentialEnvironment = null },
                Gateway() with { ConnectionId = "ib-paper", ConnectionMode = ProviderConnectionMode.Paper, CredentialEnvironment = null },
                Statements() with { CredentialEnvironment = null }
            ],
            []);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single();

        relationship.ExternalAccounts.Should().HaveCount(2);
        var unstated = relationship.ExternalAccounts.Single(account => account.CredentialEnvironment is null);
        unstated.ConnectionIds.Should().BeEquivalentTo(["ib-gateway", "ib-flex"]);
        relationship.ExternalAccounts.Single(account => account.CredentialEnvironment == "paper")
            .ConnectionIds.Should().Equal("ib-paper");
        relationship.Observations.Should().NotContain(observation => observation.Contains("ib-paper") && observation.Contains("one account"));
    }

    [Fact]
    public async Task Relationships_RetiredConnections_AreCountedAndNotListed()
    {
        var store = await SaveAsync([Gateway(), Statements()], []);
        var connections = new ProviderConnectionService(store);
        (await connections.RetireForTenantAsync("ib-flex", Tenant, "operator")).Should().BeTrue();

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single();

        relationship.Connections.Select(connection => connection.ConnectionId).Should().Equal("ib-gateway");
        relationship.RetiredConnectionCount.Should().Be(1);
    }

    [Fact]
    public async Task Relationships_NoConnections_IsEmptyAndCancellationIsHonoured()
    {
        var store = await SaveAsync([Gateway() with { TenantId = "tenant-b" }], []);
        var service = Service(store);

        (await service.GetRelationshipsForTenantAsync(Tenant)).Should().BeEmpty();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var act = () => service.GetRelationshipsForTenantAsync(Tenant, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Stating the institution ----

    [Fact]
    public async Task SetInstitution_ChangesOnlyTheLabel_AndTheBackupBecomesEligible()
    {
        var gateway = Gateway() with { InstitutionId = null, Tags = ["primary"], Description = "TWS", ProductionReady = true };
        var store = await SaveAsync([gateway, Statements()], [Bind("feed", Feed, "ib-gateway", "ib-flex")]);
        var connections = new ProviderConnectionService(store);
        (await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored: false)).IsSuccess.Should().BeFalse();

        var updated = await connections.SetInstitutionForTenantAsync("IB-GATEWAY", Tenant, "  interactive   brokers ");

        updated!.InstitutionId.Should().Be("interactive brokers");
        var retained = store.Load().ProviderConnections!.Connections!.Single(connection => connection.ConnectionId == "ib-gateway");
        retained.Should().BeEquivalentTo(gateway with { InstitutionId = "interactive brokers" },
            options => options.ComparingRecordsByMembers());
        var routed = await RouteAsync(store, new HealthSource("ib-gateway"), Feed, scored: false);
        routed.IsSuccess.Should().BeTrue();
        routed.SelectedDecision!.ConnectionId.Should().Be("ib-flex");
    }

    [Fact]
    public async Task SetInstitution_Blank_ClearsTheLabel()
    {
        var store = await SaveAsync([Gateway()], []);

        var updated = await new ProviderConnectionService(store).SetInstitutionForTenantAsync("ib-gateway", Tenant, "  ");

        updated!.InstitutionId.Should().BeNull();
        (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Single().InstitutionStated.Should().BeFalse();
    }

    [Fact]
    public async Task SetInstitution_AnotherOwnersConnection_IsReportedAsMissingAndLeftUnchanged()
    {
        var store = await SaveAsync([Gateway() with { TenantId = "tenant-b" }], []);

        var updated = await new ProviderConnectionService(store).SetInstitutionForTenantAsync("ib-gateway", Tenant, "Alpaca");

        updated.Should().BeNull();
        store.Load().ProviderConnections!.Connections!.Single().InstitutionId.Should().Be(Institution);
        (await new ProviderConnectionService(store).SetInstitutionForTenantAsync("no-such-connection", Tenant, "Alpaca")).Should().BeNull();
    }

    [Fact]
    public async Task SetInstitution_IdentifierDuplicatedAmongOtherOwners_IsReportedAsMissing()
    {
        // An ambiguous identifier that is not this tenant's must look exactly like an unknown one.
        var store = await SaveAsync(
            [Gateway() with { TenantId = "tenant-b" }, Gateway() with { ConnectionId = "IB-GATEWAY", TenantId = "tenant-c" }], []);

        var updated = await new ProviderConnectionService(store).SetInstitutionForTenantAsync("ib-gateway", Tenant, "Alpaca");

        updated.Should().BeNull();
    }

    [Fact]
    public async Task SetInstitution_InvisibleFormattingCharacter_IsRefused()
    {
        // A zero-width space would make two labels that look identical compare as different.
        var store = await SaveAsync([Gateway()], []);

        var act = () => new ProviderConnectionService(store).SetInstitutionForTenantAsync("ib-gateway", Tenant, "Interactive\u200BBrokers");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SetInstitution_RetiredConnection_IsRefused()
    {
        var store = await SaveAsync([Gateway()], []);
        var connections = new ProviderConnectionService(store);
        await connections.RetireForTenantAsync("ib-gateway", Tenant, "operator");

        var act = () => connections.SetInstitutionForTenantAsync("ib-gateway", Tenant, "Alpaca");

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*retired*");
        store.Load().ProviderConnections!.RetiredConnections!.Single().InstitutionId.Should().Be(Institution);
    }

    [Theory]
    [InlineData("bell\u0007char")]
    [InlineData("\u0001")]
    public async Task SetInstitution_ControlCharacters_AreRefused(string label)
    {
        var store = await SaveAsync([Gateway()], []);

        var act = () => new ProviderConnectionService(store).SetInstitutionForTenantAsync("ib-gateway", Tenant, label);

        await act.Should().ThrowAsync<ArgumentException>();
        store.Load().ProviderConnections!.Connections!.Single().InstitutionId.Should().Be(Institution);
    }

    [Fact]
    public async Task SetInstitution_OverlongLabel_IsRefused()
    {
        var store = await SaveAsync([Gateway()], []);

        var act = () => new ProviderConnectionService(store).SetInstitutionForTenantAsync("ib-gateway", Tenant, new string('x', 121));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Upsert_RetainsTheInstitutionWithoutSurroundingWhitespace()
    {
        var store = await SaveAsync([], []);

        var created = await new ProviderConnectionService(store).UpsertForTenantAsync(
            new CreateProviderConnectionRequest("new-broker", "broker-family", "New broker", "Brokerage",
                InstitutionId: "  First   Prime ", ExternalAccountId: "A-1"),
            Tenant, "paper");

        created.InstitutionId.Should().Be("First Prime");
    }

    [Fact]
    public async Task ConnectionListingSeveralAccounts_ReachesEachOfThem()
    {
        var store = await SaveAsync([Gateway() with { Accounts = [new("U-100"), new("U-200")] }, Statements()], []);

        var relationship = (await Service(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle().Subject;

        relationship.ExternalAccounts.Select(account => (account.ExternalAccountId, string.Join(',', account.ConnectionIds.Order())))
            .Should().Equal(("U-100", "ib-flex,ib-gateway"), ("U-200", "ib-gateway"));
    }

    // ---- Helpers ----

    private static SameInstitutionFailoverOutcome Outcome(ProviderConnectionConfig primary, ProviderConnectionConfig backup)
        => ProviderInstitutionIdentity.EvaluateSameInstitutionFailover(primary, backup).Outcome;

    /// <summary>A read-only brokerage gateway to account U-100 in the live environment.</summary>
    private static ProviderConnectionConfig Gateway()
        => new("ib-gateway", "broker-family", "IB gateway", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
            InstitutionId: Institution, ExternalAccountId: "U-100", ProductionReady: true, TenantId: Tenant, CredentialEnvironment: "live");

    /// <summary>The same institution's statement service for the same account, a different adapter.</summary>
    private static ProviderConnectionConfig Statements()
        => new("ib-flex", "broker-statement-family", "IB statements", ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly,
            InstitutionId: Institution, ExternalAccountId: "U-100", ProductionReady: true, TenantId: Tenant, CredentialEnvironment: "live");

    private static ProviderConnectionConfig Bank(string id, string institution, string account)
        => new(id, "bank-family", id, ProviderConnectionType.Bank, ProviderConnectionMode.ReadOnly,
            InstitutionId: institution, ExternalAccountId: account, ProductionReady: true, TenantId: Tenant, CredentialEnvironment: "live");

    private static ProviderConnectionConfig Vendor(string id, string? institution)
        => new(id, "vendor-family", id, ProviderConnectionType.DataVendor, ProviderConnectionMode.ReadOnly,
            InstitutionId: institution, ProductionReady: true, TenantId: Tenant);

    private static ProviderBindingConfig Bind(string id, ProviderCapabilityKind capability, string connectionId, params string[] backups)
        => new(id, capability, connectionId, FailoverConnectionIds: backups.Length == 0 ? null : backups);

    private static ProviderInstitutionRelationshipService Service(ConfigStore store)
        => new(store, new NoAdapterCatalog());

    private async Task<ConfigStore> SaveAsync(
        ProviderConnectionConfig[] connections,
        ProviderBindingConfig[] bindings,
        ProviderPolicyConfig[]? policies = null)
    {
        var store = new ConfigStore(_configPath);
        await store.SaveAsync(new AppConfig(ProviderConnections: new ProviderConnectionsConfig(
            Connections: connections, Bindings: bindings, Policies: policies)));
        return store;
    }

    private static async Task<ProviderRouteResult> RouteAsync(
        ConfigStore store,
        HealthSource health,
        ProviderCapabilityKind capability,
        bool scored,
        bool requireProductionReady = false,
        Guid? accountId = null)
    {
        var router = new ProviderRoutingService(store, health, new NoAdapterCatalog());
        var context = new ProviderRouteContext(capability, AccountId: accountId, RequireProductionReady: requireProductionReady);
        return scored
            ? await new BestOfBreedProviderSelector(router, health, store).SelectForTenantAsync(context, Tenant)
            : await router.RouteForTenantAsync(context, Tenant);
    }

    /// <summary>No family registers an adapter, so capabilities follow the connection type alone.</summary>
    private sealed class NoAdapterCatalog : IProviderFamilyCatalogService
    {
        public IReadOnlyList<IProviderFamilyAdapter> GetFamilies() => [];

        public IProviderFamilyAdapter? GetFamily(string providerFamilyId) => null;
    }

    private sealed class HealthSource(params string[] unhealthy) : IProviderConnectionHealthSource
    {
        public ValueTask<ProviderConnectionHealthSnapshot> GetHealthAsync(string connectionId, string providerFamilyId, CancellationToken ct = default)
        {
            var down = unhealthy.Contains(connectionId, StringComparer.OrdinalIgnoreCase);
            return ValueTask.FromResult(new ProviderConnectionHealthSnapshot(
                connectionId, providerFamilyId, IsHealthy: !down, Status: down ? "unreachable" : "healthy",
                Score: down ? 0 : 100, CheckedAt: DateTimeOffset.UnixEpoch));
        }
    }
}
