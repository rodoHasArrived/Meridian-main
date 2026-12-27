using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Features;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using Meridian.Storage;
using Meridian.Storage.Integrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using ManifestConnection = Meridian.Contracts.Integrations.ProviderConnectionDto;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// A bank or custodian set up through an integration manifest appears in the same reports as a
/// routed connection, in the same capability words, without ever reading as routable.
/// </summary>
public sealed class ManifestConnectionReportTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-manifest-reports-{Guid.NewGuid():N}");
    private readonly FileProviderIntegrationManifestStore _manifests;

    public ManifestConnectionReportTests()
    {
        Directory.CreateDirectory(_root);
        _manifests = new(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Every name is decided here on purpose: a new manifest capability fails this test until it is
    // given a canonical kind or recorded as having none.
    [Fact]
    public void EveryManifestCapability_HasACanonicalKind_OrIsRecordedAsHavingNone()
    {
        var expected = new Dictionary<ProviderCapabilityKindDto, ProviderCapabilityKind?>
        {
            [ProviderCapabilityKindDto.Accounts] = null,
            [ProviderCapabilityKindDto.Balances] = ProviderCapabilityKind.AccountBalances,
            [ProviderCapabilityKindDto.Positions] = ProviderCapabilityKind.AccountPositions,
            [ProviderCapabilityKindDto.Holdings] = ProviderCapabilityKind.AccountPositions,
            [ProviderCapabilityKindDto.Transactions] = ProviderCapabilityKind.CashTransactions,
            [ProviderCapabilityKindDto.TaxLots] = ProviderCapabilityKind.TaxLots,
            [ProviderCapabilityKindDto.SecurityReferenceData] = ProviderCapabilityKind.ReferenceData,
            [ProviderCapabilityKindDto.MarketPrices] = null,
            [ProviderCapabilityKindDto.CorporateActions] = ProviderCapabilityKind.CorporateActions,
            [ProviderCapabilityKindDto.Documents] = ProviderCapabilityKind.Documents,
            [ProviderCapabilityKindDto.Alerts] = null,
            [ProviderCapabilityKindDto.Events] = null,
            [ProviderCapabilityKindDto.OrderPreview] = ProviderCapabilityKind.OrderPreview,
            [ProviderCapabilityKindDto.OrderPlacement] = ProviderCapabilityKind.OrderExecution,
            [ProviderCapabilityKindDto.OrderCancellation] = ProviderCapabilityKind.OrderCancellation,
            [ProviderCapabilityKindDto.OrderStatus] = ProviderCapabilityKind.OrderStatus,
            [ProviderCapabilityKindDto.Executions] = ProviderCapabilityKind.ExecutionHistory
        };

        Enum.GetValues<ProviderCapabilityKindDto>().ToDictionary(name => name, IntegrationCapabilityMap.ToCanonical)
            .Should().BeEquivalentTo(expected);
    }

    // The new kinds must not change what an existing connection offers.
    [Theory]
    [InlineData(ProviderCapabilityKind.TaxLots)]
    [InlineData(ProviderCapabilityKind.Documents)]
    [InlineData(ProviderCapabilityKind.OrderPreview)]
    [InlineData(ProviderCapabilityKind.OrderCancellation)]
    [InlineData(ProviderCapabilityKind.OrderStatus)]
    public void NewKinds_AreNotAssumedForAnyConnectionType(ProviderCapabilityKind capability)
    {
        foreach (var type in Enum.GetValues<ProviderConnectionType>())
        {
            var connection = new ProviderConnectionConfig("c", "some-family", "c", type, ProviderConnectionMode.Live, TenantId: Tenant);
            ProviderConnectionCapabilitySupport.Evaluate(connection, adapter: null, capability).IsSupported.Should().BeFalse($"{type}");
        }

        ProviderSafetyModes.IsAccountCapability(capability).Should().BeTrue();
        ProviderConnectionCapabilitySupport.IsInstructionCapability(capability)
            .Should().Be(capability is ProviderCapabilityKind.OrderCancellation);
    }

    [Fact]
    public async Task ManifestBank_AppearsInBothReports_InCanonicalWords_AndIsNeverRouted()
    {
        await SaveManifestConnectionAsync(Bank());
        var store = await ConfigAsync();

        var report = (await Capabilities(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Subject;
        report.Source.Should().Be("IntegrationManifest");
        report.Capabilities.Select(row => row.Capability).Should().Equal("AccountBalances", "AccountPositions");
        report.Capabilities.Should().OnlyContain(row => row.State == "NotRouted" && row.Support == "DeclaredByManifest" && row.EnabledBindingCount == 0);
        report.Capabilities[1].DeclaredBy.Should().Contain("Positions, Holdings");
        report.Notes.Should().Contain(note => note.Contains("Accounts, MarketPrices"));
        (report.ConnectionType, report.ConnectionMode, report.ProductionReady).Should().Be(("NotStated", "NotStated", false));

        var institution = (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle().Subject;
        institution.InstitutionStated.Should().BeFalse("a manifest names a provider, not an institution");
        institution.Connections.Should().ContainSingle(row => row.ConnectionId == "bank" && row.Source == "IntegrationManifest");
        institution.Capabilities.Single(row => row.Capability == "AccountBalances").Sources
            .Should().ContainSingle(source => source.State == "NotRouted" && source.Source == "IntegrationManifest");
        institution.Notes.Should().Contain(ProviderInstitutionRelationshipService.ManifestNote);
    }

    [Fact]
    public async Task ManifestConnections_LeaveRoutedConnectionsAndTheirInstitutionsUnchanged()
    {
        var store = await ConfigAsync(Broker("desk", "Broker One"));
        var before = JsonSerializer.Serialize((await Capabilities(store).GetReportsForTenantAsync(Tenant)).Single());
        var institutionBefore = JsonSerializer.Serialize((await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Single());
        await SaveManifestConnectionAsync(Bank());

        JsonSerializer.Serialize((await Capabilities(store).GetReportsForTenantAsync(Tenant)).Single(row => row.Source is null)).Should().Be(before);
        var institutions = await Institutions(store).GetRelationshipsForTenantAsync(Tenant);
        institutions.Should().HaveCount(2);
        JsonSerializer.Serialize(institutions[0]).Should().Be(institutionBefore);
    }

    [Fact]
    public async Task OtherTenantsAndUnownedManifestConnections_AreNotReported()
    {
        await _manifests.ForTenant("tenant-b").SaveConnectionAsync(Bank());
        await _manifests.SaveConnectionAsync(Bank() with { ConnectionId = "unowned" });
        var store = await ConfigAsync();

        (await Capabilities(store).GetReportsForTenantAsync(Tenant)).Should().BeEmpty();
        (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().BeEmpty();
    }

    // Connection identifiers are chosen separately in the two places, so they can be equal.
    [Fact]
    public async Task SameIdentifierOnBothKinds_AccountEvidenceStaysWithTheRoutedConnection()
    {
        await SaveManifestConnectionAsync(Bank() with { ConnectionId = "desk", ProviderId = "broker-family" });
        var store = await ConfigAsync(Broker("desk", null));
        var reports = await Capabilities(store).GetReportsForTenantAsync(Tenant);
        var now = DateTimeOffset.Parse("2026-12-23T12:00:00Z");
        var state = new BrokerReportedAccountStateDto(Guid.NewGuid(), "broker-family", "ACC-1", "desk", now, now, "ACTIVE", null,
            TradingBlocked: false, AccountBlocked: false, TransfersBlocked: false, ShortingEnabled: null, OptionsApprovedLevel: null,
            OptionsTradingLevel: null, Restrictions: [], Currency: "USD", Cash: 1m, Equity: 1m, BuyingPower: 1m, MarginDebit: null,
            MaintenanceMargin: null, ExcessLiquidity: null, IsComplete: true, CompletenessIssues: []);

        var entitlements = ProviderConnectionEntitlementReportBuilder.Build(reports, [state], now, TimeSpan.FromHours(1));

        entitlements.Single(row => row.Source is null).Accounts.Should().ContainSingle();
        var manifest = entitlements.Single(row => row.Source == "IntegrationManifest");
        manifest.Accounts.Should().BeEmpty();
        manifest.UnmatchedAccounts.Should().BeEmpty();
    }

    [Fact]
    public async Task UnreadableManifestRecord_IsSaid_AndTheRoutedReportsStillLoad()
    {
        await SaveManifestConnectionAsync(Bank());
        var file = Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories).Single(path => path.Contains("connections"));
        await File.WriteAllTextAsync(file, "{ not json");
        var store = await ConfigAsync(Broker("desk", "Broker One"));

        var reports = await Capabilities(store).GetReportsForTenantAsync(Tenant);
        reports.Should().ContainSingle().Which.Notes.Should().Contain(ManifestConnectionReports.UnreadableNote);
        ProviderConnectionEntitlementReportBuilder.Build(reports, [], DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1)).Should().ContainSingle()
            .Which.Notes.Should().Contain(ManifestConnectionReports.UnreadableNote);
        (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle()
            .Which.Notes.Should().Contain(ManifestConnectionReports.UnreadableNote);

        // With no routed connection to carry the note, an empty answer would read as "none exist".
        var empty = await ConfigAsync();
        await FluentActions.Awaiting(() => Capabilities(empty).GetReportsForTenantAsync(Tenant)).Should().ThrowAsync<JsonException>();
        await FluentActions.Awaiting(() => Institutions(empty).GetRelationshipsForTenantAsync(Tenant)).Should().ThrowAsync<JsonException>();
    }

    [Fact]
    public async Task LinkedConnection_JoinsTheRoutedConnectionsInstitution_AndNothingElseChanges()
    {
        await SaveManifestConnectionAsync(Bank());
        var store = await ConfigAsync(Broker("desk", "Broker One"));
        var configuration = await File.ReadAllTextAsync(Path.Combine(_root, "appsettings.json"));

        var link = await Links(store).SetForTenantAsync("bank", Tenant, "DESK", "operator");

        link.Should().Match<ManifestConnectionLinkDto>(value => value.RoutingConnectionId == "desk" && value.ChangedBy == "operator");
        (await File.ReadAllTextAsync(Path.Combine(_root, "appsettings.json"))).Should().Be(configuration);
        (await _manifests.ForTenant(Tenant).GetConnectionAsync("bank")).Should().BeEquivalentTo(Bank());
        var institution = (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle().Subject;
        institution.InstitutionLabel.Should().Be("Broker One");
        institution.Connections.Should().HaveCount(2).And.ContainSingle(row => row.RoutingConnectionId == "desk");
        institution.ExternalAccounts.Should().ContainSingle().Which.ConnectionIds.Should().Equal("desk");
        var report = (await Capabilities(store).GetReportsForTenantAsync(Tenant)).Single(row => row.Source is not null);
        report.RoutingConnectionId.Should().Be("desk");
        report.Capabilities.Should().OnlyContain(row => row.State == "NotRouted");

        (await Links(store).SetForTenantAsync("bank", Tenant, " ", "operator"))!.RoutingConnectionId.Should().BeNull();
        (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().HaveCount(2);
    }

    // Setup resets an active import to Draft, so the link must survive it without being part of it.
    [Fact]
    public async Task Link_SurvivesTheConnectionBeingSavedAgain()
    {
        await SaveManifestConnectionAsync(Bank());
        var store = await ConfigAsync(Broker("desk", null));
        await Links(store).SetForTenantAsync("bank", Tenant, "desk", "operator");

        await SaveManifestConnectionAsync(Bank() with { State = ProviderIntegrationActivationStateDto.Draft });

        var report = (await Capabilities(store).GetReportsForTenantAsync(Tenant)).Single(row => row.Source is not null);
        (report.Enabled, report.RoutingConnectionId).Should().Be((false, "desk"));
        var institution = (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle().Subject;
        institution.InstitutionStated.Should().BeFalse("the routed connection states none, so the link supplies none");
        institution.Connections.Should().HaveCount(2);
    }

    [Fact]
    public async Task Link_RefusesTargetsTheTenantDoesNotHave_InTheSameWords()
    {
        await SaveManifestConnectionAsync(Bank());
        var store = await ConfigAsync(Broker("foreign", null) with { TenantId = "tenant-b" }, Broker("twice", null), Broker("twice", null));

        var refusals = new List<string>();
        foreach (var target in new[] { "foreign", "twice", "missing" })
            refusals.Add((await FluentActions.Awaiting(() => Links(store).SetForTenantAsync("bank", Tenant, target, "operator"))
                .Should().ThrowAsync<InvalidOperationException>()).Which.Message);

        refusals.Distinct().Should().ContainSingle();
        (await _manifests.ForTenant(Tenant).ListConnectionLinksAsync()).Should().BeEmpty();
        (await Links(store).SetForTenantAsync("bank", "tenant-b", "foreign", "operator")).Should().BeNull("the manifest connection belongs to another tenant");
    }

    [Fact]
    public async Task LinkToAConnectionThatIsGone_IsSaid_AndSuppliesNoInstitution()
    {
        await SaveManifestConnectionAsync(Bank());
        await Links(await ConfigAsync(Broker("desk", "Broker One"))).SetForTenantAsync("bank", Tenant, "desk", "operator");
        var store = await ConfigAsync();

        var report = (await Capabilities(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Subject;
        report.RoutingConnectionId.Should().BeNull();
        report.LinkTargetUnavailable.Should().BeTrue();
        report.Notes.Should().Contain(note => note.Contains("'desk', which is no longer available"));
        (await Institutions(store).GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle().Which.InstitutionStated.Should().BeFalse();

        await Links(store).SetForTenantAsync("bank", Tenant, null, "operator");
        (await Capabilities(store).GetReportsForTenantAsync(Tenant)).Should().ContainSingle().Which.LinkTargetUnavailable.Should().BeFalse("the link was removed");
    }

    // The store is an optional dependency, so a host that failed to supply it would report nothing.
    [Fact]
    public async Task ComposedHost_SuppliesTheManifestStoreToBothReports()
    {
        await SaveManifestConnectionAsync(Bank());
        var services = new ServiceCollection();
        services.AddLogging();
        var options = CompositionOptions.Minimal with
        {
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DOTNET_ENVIRONMENT"] = "Test",
                ["MERIDIAN_USE_INMEMORY_GOVERNANCE"] = "true"
            }).Build()
        };
        services.AddSingleton(await ConfigAsync());
        new StorageFeatureRegistration().Register(services, options);
        new ProviderRoutingFeatureRegistration().Register(services, options);
        services.Replace(ServiceDescriptor.Singleton(new StorageOptions { RootPath = _root }));
        services.Replace(ServiceDescriptor.Singleton<IProviderFamilyCatalogService>(new NoFamilies()));
        await using var provider = services.BuildServiceProvider();

        (await provider.GetRequiredService<ProviderConnectionCapabilityService>().GetReportsForTenantAsync(Tenant)).Should().ContainSingle();
        (await provider.GetRequiredService<ProviderInstitutionRelationshipService>().GetRelationshipsForTenantAsync(Tenant)).Should().ContainSingle();
        (await provider.GetRequiredService<ManifestConnectionLinkService>().SetForTenantAsync("bank", Tenant, null, "operator")).Should().NotBeNull();
    }

    private static ManifestConnection Bank() => new("bank", "first-bank", "manifest-first-bank", "First Bank operating", "production",
        ProviderIntegrationActivationStateDto.Active, "vault://first-bank",
        [
            ProviderCapabilityKindDto.Accounts, ProviderCapabilityKindDto.Balances, ProviderCapabilityKindDto.Positions,
            ProviderCapabilityKindDto.Holdings, ProviderCapabilityKindDto.MarketPrices
        ],
        "operator", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    private static ProviderConnectionConfig Broker(string id, string? institution) => new(id, "broker-family", id,
        ProviderConnectionType.Brokerage, ProviderConnectionMode.ReadOnly, InstitutionId: institution, ExternalAccountId: "ACC-1", TenantId: Tenant);

    private Task SaveManifestConnectionAsync(ManifestConnection connection) => _manifests.ForTenant(Tenant).SaveConnectionAsync(connection);

    private ProviderConnectionCapabilityService Capabilities(ConfigStore store) => new(store, new NoFamilies(), manifests: _manifests);

    private ManifestConnectionLinkService Links(ConfigStore store) => new(store, _manifests);

    private ProviderInstitutionRelationshipService Institutions(ConfigStore store) => new(store, new NoFamilies(), manifests: _manifests);

    private async Task<ConfigStore> ConfigAsync(params ProviderConnectionConfig[] connections)
    {
        var store = new ConfigStore(Path.Combine(_root, "appsettings.json"));
        await store.SaveAsync(new AppConfig(ProviderConnections: new ProviderConnectionsConfig(Connections: connections)));
        return store;
    }

    private sealed class NoFamilies : IProviderFamilyCatalogService
    {
        public IReadOnlyList<IProviderFamilyAdapter> GetFamilies() => [];
        public IProviderFamilyAdapter? GetFamily(string providerFamilyId) => null;
    }
}
