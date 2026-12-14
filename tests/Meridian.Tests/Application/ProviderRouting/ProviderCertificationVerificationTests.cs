using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Core.Config;
using Meridian.ProviderSdk;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Application.ProviderRouting;

/// <summary>
/// Certification marks a connection production ready only when the vendor confirmed that
/// connection's own credentials; anything short of that is Unverified or Failed.
/// </summary>
public sealed class ProviderCertificationVerificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "certification", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FamilyWithoutTester_CertifiesAsUnverifiedAndNotProductionReady()
    {
        var (store, _) = await CreateStoreAsync();
        var adapter = new MutableProviderFamilyAdapter("alpaca", "Alpaca", "test");
        var service = new ProviderCertificationService(store, Catalog(adapter), new DefaultProviderCertificationRunner());

        var result = await service.RunAsync("owned");

        result!.Status.Should().Be("Unverified");
        result.ProductionReady.Should().BeFalse();
        SingleConnection(store).ProductionReady.Should().BeFalse();
    }

    [Fact]
    public async Task StreamingOnlyFamilyWhoseTestReportsLegacySuccess_CertifiesAsUnverified()
    {
        var (store, _) = await CreateStoreAsync();
        var adapter = Substitute.For<IProviderFamilyAdapter>();
        adapter.ProviderFamilyId.Returns("alpaca");
        // The legacy streaming tester shape: Success=true without stating that the vendor was contacted.
        adapter.TestConnectionAsync("owned", Arg.Any<CancellationToken>())
            .Returns(new ProviderConnectionTestResult(true, ["Streaming factory is registered."], DateTimeOffset.UtcNow, "registered"));
        var service = new ProviderCertificationService(store, Catalog(adapter), new DefaultProviderCertificationRunner());

        var result = await service.RunAsync("owned");

        result!.Status.Should().Be("Unverified");
        result.ProductionReady.Should().BeFalse();
    }

    [Fact]
    public async Task UnverifiedCertification_AppearsAsTrustSignal()
    {
        var (store, _) = await CreateStoreAsync();
        var service = new ProviderCertificationService(
            store,
            Catalog(new MutableProviderFamilyAdapter("alpaca", "Alpaca", "test")),
            new DefaultProviderCertificationRunner());
        await service.RunAsync("owned");
        var trust = new ProviderTrustScoringService(store, new DefaultProviderConnectionHealthSource(store));

        var snapshot = (await trust.GetTrustSnapshotsForTenantAsync("tenant-a")).Single();

        snapshot.IsProductionReady.Should().BeFalse();
        snapshot.Decision!.Reasons.Should().Contain(reason => reason.ReasonCode == "CERTIFICATION_UNVERIFIED");
        snapshot.Signals.Should().Contain(signal => signal.StartsWith("Unverified", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ProviderVerificationOutcome.Verified, true, "Verified")]
    [InlineData(ProviderVerificationOutcome.Unverified, false, "Unverified")]
    [InlineData(ProviderVerificationOutcome.Failed, false, "Failed")]
    public async Task ConnectionVerifier_IsPreferredAndOnlyVerifiedIsProductionReady(
        ProviderVerificationOutcome outcome,
        bool productionReady,
        string status)
    {
        var (store, _) = await CreateStoreAsync();
        var runner = Substitute.For<IProviderCertificationRunner>();
        var verifier = new FixedVerifier(outcome);
        var service = new ProviderCertificationService(store, Substitute.For<IProviderFamilyCatalogService>(), runner, [verifier]);

        var result = await service.RunAsync("owned");

        result!.Status.Should().Be(status);
        result.ProductionReady.Should().Be(productionReady);
        SingleConnection(store).ProductionReady.Should().Be(productionReady);
        verifier.VerifiedConnectionIds.Should().Equal("owned");
        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
    }

    [Fact]
    public async Task ConnectionUpsert_CannotAssertProductionReadiness()
    {
        var (store, connections) = await CreateStoreAsync();

        await connections.UpsertForTenantAsync(
            new CreateProviderConnectionRequest("asserted", "alpaca", "Asserted", ExternalAccountId: "account-b", ProductionReady: true),
            "tenant-a",
            "paper");

        ProviderRoutingConfigExtensions.GetSection(store.LoadRequired()).Connections!
            .Single(connection => connection.ConnectionId == "asserted").ProductionReady.Should().BeFalse();
    }

    [Theory]
    [InlineData("HealthAwareFailover")]
    [InlineData("healthawarefailover")]
    public async Task BindingOverride_ThatRelaxesAnAccountCapabilityPolicy_IsRejected(string relaxingOverride)
    {
        var (store, _) = await CreateStoreAsync();
        var bindings = new ProviderBindingService(store);

        var act = () => bindings.UpsertAsync(new UpdateProviderBindingRequest(
            BindingId: null,
            Capability: nameof(ProviderCapabilityKind.OrderExecution),
            ConnectionId: "owned",
            SafetyModeOverride: relaxingOverride));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*would relax*");
        ProviderRoutingConfigExtensions.GetSection(store.LoadRequired()).Bindings.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task BindingOverride_ThatTightensAnAccountCapabilityPolicy_IsAccepted()
    {
        var (store, _) = await CreateStoreAsync();
        var bindings = new ProviderBindingService(store);

        var binding = await bindings.UpsertAsync(new UpdateProviderBindingRequest(
            BindingId: null,
            Capability: nameof(ProviderCapabilityKind.OrderExecution),
            ConnectionId: "owned",
            SafetyModeOverride: nameof(ProviderSafetyMode.ManualApprovalRequired)));

        binding.SafetyModeOverride.Should().Be(nameof(ProviderSafetyMode.ManualApprovalRequired));
    }

    [Fact]
    public async Task BindingOverride_MayRelaxAMarketDataPolicy()
    {
        var (store, _) = await CreateStoreAsync();
        var bindings = new ProviderBindingService(store);

        var binding = await bindings.UpsertAsync(new UpdateProviderBindingRequest(
            BindingId: null,
            Capability: nameof(ProviderCapabilityKind.HistoricalBars),
            ConnectionId: "owned",
            SafetyModeOverride: nameof(ProviderSafetyMode.HealthAwareFailover)));

        binding.SafetyModeOverride.Should().Be(nameof(ProviderSafetyMode.HealthAwareFailover));
    }

    [Theory]
    [InlineData("OrderExecution", "NotAMode")]
    [InlineData("OrderExecution", "0")]
    [InlineData("NotACapability", null)]
    [InlineData("99", null)]
    public async Task Binding_WithUnparseableEnum_IsRejectedInsteadOfFallingBack(string capability, string? safetyOverride)
    {
        var (store, _) = await CreateStoreAsync();
        var bindings = new ProviderBindingService(store);

        var act = () => bindings.UpsertAsync(new UpdateProviderBindingRequest(
            BindingId: null,
            Capability: capability,
            ConnectionId: "owned",
            SafetyModeOverride: safetyOverride));

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*is not a valid*");
    }

    [Fact]
    public void SafetyModes_OverrideRules()
    {
        ProviderSafetyModes.IsOverrideAllowed(ProviderCapabilityKind.OrderExecution, ProviderSafetyMode.NoAutomaticFailover, ProviderSafetyMode.HealthAwareFailover)
            .Should().BeFalse();
        ProviderSafetyModes.IsOverrideAllowed(ProviderCapabilityKind.BankStatements, ProviderSafetyMode.ManualApprovalRequired, ProviderSafetyMode.NoAutomaticFailover)
            .Should().BeFalse();
        ProviderSafetyModes.IsOverrideAllowed(ProviderCapabilityKind.OrderExecution, ProviderSafetyMode.NoAutomaticFailover, ProviderSafetyMode.SameInstitutionOnly)
            .Should().BeFalse("SameInstitutionOnly can activate a same-institution backup, which NoAutomaticFailover never does");
        ProviderSafetyModes.IsOverrideAllowed(ProviderCapabilityKind.RealtimeMarketData, ProviderSafetyMode.NoAutomaticFailover, ProviderSafetyMode.HealthAwareFailover)
            .Should().BeTrue();
    }

    private async Task<(ConfigStore Store, ProviderConnectionService Connections)> CreateStoreAsync()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        await File.WriteAllTextAsync(path, "{}");
        var store = new ConfigStore(path);
        var connections = new ProviderConnectionService(store);
        await connections.UpsertForTenantAsync(
            new CreateProviderConnectionRequest("owned", "alpaca", "Owned", ExternalAccountId: "account-a"),
            "tenant-a",
            "paper");
        return (store, connections);
    }

    private static ProviderConnectionConfig SingleConnection(ConfigStore store)
        => ProviderRoutingConfigExtensions.GetSection(store.LoadRequired()).Connections!.Single(connection => connection.ConnectionId == "owned");

    private static IProviderFamilyCatalogService Catalog(IProviderFamilyAdapter adapter)
    {
        var catalog = Substitute.For<IProviderFamilyCatalogService>();
        catalog.GetFamily("alpaca").Returns(adapter);
        return catalog;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedVerifier(ProviderVerificationOutcome outcome) : IProviderConnectionVerifier
    {
        public List<string> VerifiedConnectionIds { get; } = [];

        public bool CanVerify(ProviderConnectionConfig connection) => true;

        public Task<ProviderConnectionTestResult> VerifyAsync(ProviderConnectionConfig connection, CancellationToken ct = default)
        {
            VerifiedConnectionIds.Add(connection.ConnectionId);
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(outcome switch
            {
                ProviderVerificationOutcome.Verified => ProviderConnectionTestResult.Verified(["vendor confirmed"], now),
                ProviderVerificationOutcome.Unverified => ProviderConnectionTestResult.Unverified(["no vendor contact"], now),
                _ => ProviderConnectionTestResult.Failed(["vendor rejected"], now)
            });
        }
    }
}
