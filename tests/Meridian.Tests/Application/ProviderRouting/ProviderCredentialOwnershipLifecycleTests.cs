using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Operations;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;

namespace Meridian.Tests.Application.ProviderRouting;

public sealed class ProviderCredentialOwnershipLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-ownership-lifecycle", Guid.NewGuid().ToString("N"));
    private ConfigStore Config => new(Path.Combine(_root, "appsettings.json"));
    private static readonly ProviderCredentialScope OwnerA = new("tenant-a", "connection-a", "account-a", "paper");
    private static readonly ProviderCredentialScope OwnerB = new("tenant-b", "connection-b", "account-b", "paper");

    [Fact]
    public async Task TwoTenants_SetupSelectionRotationCancellationRestartAndRemovalKeepExactOwners()
    {
        await InitializeAsync();
        var vault = new FileProviderCredentialStore(_root);
        var setup = new ProviderSetupService(Config, vault, new ProviderSetupRegistry(DefaultProviderSetupHandlers.Create()));
        foreach (var owner in new[] { OwnerA, OwnerB })
            (await setup.ConfigureForConnectionAsync(SetupRequest(owner.ExternalAccountId), owner.ConnectionId,
                owner.TenantId, "operator")).Success.Should().BeTrue();
        var fallback = Substitute.For<IProviderCredentialResolver>();
        var runtime = new ProviderRuntimeCredentialService(Config, vault);
        await runtime.BindAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId);
        var selected = new StoredProviderCredentialResolver(vault, fallback, Config);
        selected.CreateContext(typeof(AlpacaHistoricalDataProvider)).Get("ALPACA_KEY_ID").Should().Be("account-a-key");
        var foreignSelection = () => runtime.BindAsync("alpaca", OwnerB.ConnectionId, OwnerB.TenantId);
        await foreignSelection.Should().ThrowAsync<UnauthorizedAccessException>();
        var foreignSetup = () => setup.ConfigureForConnectionAsync(SetupRequest("foreign"), OwnerA.ConnectionId,
            OwnerB.TenantId, "operator");
        await foreignSetup.Should().ThrowAsync<UnauthorizedAccessException>();

        var beforeRotation = (await vault.ReadScopedAsync("alpaca", OwnerA))!;
        var otherBefore = (await vault.ReadScopedAsync("alpaca", OwnerB))!;
        await vault.SaveScopedRotatedCredentialsAsync(Credentials("rotated-a"), OwnerA, beforeRotation);
        var staleRotation = () => vault.SaveScopedRotatedCredentialsAsync(Credentials("stale-a"), OwnerA, beforeRotation);
        await staleRotation.Should().ThrowAsync<ProviderCredentialConflictException>();
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var cancelledSetup = () => setup.ConfigureForConnectionAsync(SetupRequest("cancelled"), OwnerA.ConnectionId,
                OwnerA.TenantId, "operator", cancelled.Token);
            await cancelledSetup.Should().ThrowAsync<OperationCanceledException>();
        }

        // Reconstruct the vault and all credential consumers, as setup and execution do on restart.
        vault = new FileProviderCredentialStore(_root);
        selected = new StoredProviderCredentialResolver(vault, fallback, Config);
        selected.CreateContext(typeof(AlpacaHistoricalDataProvider)).Get("ALPACA_KEY_ID").Should().Be("rotated-a");
        (await vault.ReadScopedAsync("alpaca", OwnerB))!.CredentialGeneration.Should().Be(otherBefore.CredentialGeneration);
        new StoredProviderCredentialResolver(vault, fallback, OwnerB)
            .CreateContext(typeof(AlpacaHistoricalDataProvider)).Get("ALPACA_KEY_ID").Should().Be("account-b-key");
        await vault.DeleteScopedAsync("alpaca", OwnerA, "operator");
        selected.CreateContext(typeof(AlpacaHistoricalDataProvider)).IsConfigured("ALPACA_KEY_ID").Should().BeFalse();
        await new ProviderConnectionService(Config).DeleteForTenantAsync(OwnerA.ConnectionId, OwnerA.TenantId);
        Action removedSelection = () => selected.CreateContext(typeof(AlpacaHistoricalDataProvider));
        removedSelection.Should().Throw<UnauthorizedAccessException>();
        (await vault.ReadScopedAsync("alpaca", OwnerB))!.Get("KeyId").Should().Be("account-b-key");
        fallback.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("replacement-account", "paper")]
    [InlineData("account-a", "live")]
    [InlineData("account-a", "paper")]
    public async Task RetiredConnectionId_CannotBeRecreatedOrRetargeted(string account, string environment)
    {
        await InitializeAsync();
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveScopedAsync(Credentials("original"), OwnerA);
        await new ProviderRuntimeCredentialService(Config, vault).BindAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId);
        var connections = new ProviderConnectionService(Config);
        (await connections.DeleteForTenantAsync(OwnerA.ConnectionId, OwnerA.TenantId)).Should().BeTrue();
        var retained = await File.ReadAllTextAsync(Config.ConfigPath);

        var recreate = () => connections.UpsertForTenantAsync(new(OwnerA.ConnectionId, "alpaca", "Replacement", ExternalAccountId: account),
            OwnerA.TenantId, environment);
        await recreate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*retired*");
        var caseVariant = () => connections.UpsertForTenantAsync(new(OwnerA.ConnectionId.ToUpperInvariant(), "alpaca", "Replacement",
            ExternalAccountId: account), OwnerA.TenantId, environment);
        await caseVariant.Should().ThrowAsync<InvalidOperationException>().WithMessage("*retired*");
        (await File.ReadAllTextAsync(Config.ConfigPath)).Should().Be(retained);

        var rebind = () => new ProviderRuntimeCredentialService(Config, vault).BindAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId);
        await rebind.Should().ThrowAsync<Exception>();
        Action resolve = () => new StoredProviderCredentialResolver(new FileProviderCredentialStore(_root),
            Substitute.For<IProviderCredentialResolver>(), Config).CreateContext(typeof(AlpacaHistoricalDataProvider));
        resolve.Should().Throw<Exception>();
    }

    [Fact]
    public async Task RetiringAConnection_KeepsItsIdentityWithoutRoutingOrCredentials()
    {
        await InitializeAsync();
        var vault = new FileProviderCredentialStore(_root);
        await vault.SaveScopedAsync(Credentials("original"), OwnerA);
        await new ProviderRuntimeCredentialService(Config, vault).BindAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId);
        var retiredAt = new DateTimeOffset(2026, 12, 6, 15, 30, 0, TimeSpan.Zero);
        var connections = new ProviderConnectionService(Config, timeProvider: new FixedTime(retiredAt));
        await connections.UpsertForTenantAsync(new(OwnerA.ConnectionId, "alpaca", "Primary", Description: "kept",
            ExternalAccountId: OwnerA.ExternalAccountId), OwnerA.TenantId, OwnerA.Environment);

        var foreign = () => connections.RetireForTenantAsync(OwnerA.ConnectionId, OwnerB.TenantId, "intruder");
        await foreign.Should().ThrowAsync<InvalidOperationException>("a foreign tenant cannot retire the connection");
        (await connections.RetireForTenantAsync(OwnerA.ConnectionId, OwnerA.TenantId, " operator ")).Should().BeTrue();
        (await connections.RetireForTenantAsync(OwnerA.ConnectionId, OwnerA.TenantId)).Should().BeFalse("it is already retired");

        var section = Config.LoadRequired().ProviderConnections!;
        section.Connections!.Select(c => c.ConnectionId).Should().Equal(OwnerB.ConnectionId);
        var tombstone = section.RetiredConnections.Should().ContainSingle().Subject;
        tombstone.ConnectionId.Should().Be(OwnerA.ConnectionId);
        tombstone.ProviderFamilyId.Should().Be("alpaca");
        tombstone.TenantId.Should().Be(OwnerA.TenantId);
        tombstone.ExternalAccountId.Should().Be(OwnerA.ExternalAccountId);
        tombstone.CredentialEnvironment.Should().Be(OwnerA.Environment);
        tombstone.Description.Should().Be("kept");
        tombstone.Enabled.Should().BeFalse();
        tombstone.ProductionReady.Should().BeFalse();
        tombstone.CredentialReference.Should().BeNull();
        tombstone.RetiredAt.Should().Be(retiredAt);
        tombstone.RetiredBy.Should().Be("operator");
        tombstone.IsRetired.Should().BeTrue();
        (await connections.GetConnectionAsync(OwnerA.ConnectionId)).Should().BeNull();
        (await connections.GetConnectionsForTenantAsync(OwnerA.TenantId)).Should().BeEmpty();
        (await connections.GetRetiredConnectionsForTenantAsync(OwnerA.TenantId)).Should().ContainSingle()
            .Which.ConnectionId.Should().Be(OwnerA.ConnectionId);
        (await connections.GetRetiredConnectionsForTenantAsync(OwnerB.TenantId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ReceiptLabelsResolveThroughRetirement()
    {
        await InitializeAsync();
        var label = ProviderProvenanceLabels.ConnectionId("alpaca", OwnerA.TenantId, OwnerA.ConnectionId);
        var source = new ProviderProvenanceSource("alpaca", label, "Paper", "iex", "basic", "bars");

        var active = ProviderConnectionHistoryResolver.Resolve(Config.LoadRequired().ProviderConnections, "alpaca", label);
        active.Should().NotBeNull();
        active!.Retired.Should().BeFalse();
        BackfillCoordinator.RetiredConnectionReason(Config.LoadRequired(), [source]).Should().BeNull();

        await new ProviderConnectionService(Config).RetireForTenantAsync(OwnerA.ConnectionId, OwnerA.TenantId, "operator");
        var retired = ProviderConnectionHistoryResolver.Resolve(Config.LoadRequired().ProviderConnections, "alpaca", label);
        retired.Should().BeEquivalentTo(new
        {
            OwnerA.ConnectionId,
            ProviderFamilyId = "alpaca",
            OwnerA.TenantId,
            OwnerA.ExternalAccountId,
            CredentialEnvironment = OwnerA.Environment,
            Retired = true
        });
        BackfillCoordinator.RetiredConnectionReason(Config.LoadRequired(), [source]).Should().Contain("was retired");

        ProviderConnectionHistoryResolver.Resolve(Config.LoadRequired().ProviderConnections, "polygon", label)
            .Should().BeNull("the label is bound to the provider it was recorded for");
        ProviderConnectionHistoryResolver.Resolve(Config.LoadRequired().ProviderConnections, "alpaca",
            ProviderProvenanceLabels.ConnectionId("alpaca", OwnerB.TenantId, OwnerA.ConnectionId)).Should().BeNull();
    }

    [Fact]
    public async Task LegacyUnpinnedSelection_RequiresExplicitRebindBeforeReadingSecrets()
    {
        await InitializeAsync();
        await Config.UpdateAsync(config => config with
        {
            ProviderConnections = config.ProviderConnections! with
            {
                RuntimeCredentials = [new("alpaca", OwnerA.TenantId, OwnerA.ConnectionId)]
            }
        });
        var vault = Substitute.For<IScopedProviderCredentialStore>();
        var resolver = new StoredProviderCredentialResolver(vault, new EnvironmentCredentialResolver(), Config);
        Action resolve = () => resolver.CreateContext(typeof(AlpacaHistoricalDataProvider));
        resolve.Should().Throw<InvalidDataException>();
        vault.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyingOldSelection_CannotMarkANewerSelectionAppliedEvenWhenItReturnsToTheSameAccount(bool selectOriginalAgain)
    {
        await InitializeAsync();
        await new ProviderConnectionService(Config).UpsertForTenantAsync(new("alternative", "alpaca", "Alternative",
            ExternalAccountId: "alternative-account"), OwnerA.TenantId, "paper");
        var applier = new DelayedApplier();
        var runtime = new ProviderRuntimeCredentialService(Config, new FileProviderCredentialStore(_root), applier: applier);
        var original = await runtime.BindAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId);
        var pending = runtime.ApplyAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId, "operator");
        await applier.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runtime.BindAsync("alpaca", "alternative", OwnerA.TenantId);
        if (selectOriginalAgain)
            await runtime.BindAsync("alpaca", OwnerA.ConnectionId, OwnerA.TenantId);
        applier.Release.SetResult();
        var applied = () => pending;
        await applied.Should().ThrowAsync<ProviderCredentialConflictException>();
        var currentConnection = selectOriginalAgain ? OwnerA.ConnectionId : "alternative";
        var status = runtime.GetApplicationStatus("alpaca", currentConnection, OwnerA.TenantId);
        status.PendingRestart.Should().BeTrue();
        status.AppliedAt.Should().BeNull();
        Config.LoadRequired().ProviderConnections!.RuntimeCredentials!.Single().SelectionId.Should().NotBe(original.SelectionId);
    }

    private async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        await Config.SaveAsync(new AppConfig(DataRoot: _root));
        var connections = new ProviderConnectionService(Config);
        foreach (var owner in new[] { OwnerA, OwnerB })
            await connections.UpsertForTenantAsync(new(owner.ConnectionId, "alpaca", owner.ExternalAccountId,
                ExternalAccountId: owner.ExternalAccountId), owner.TenantId, owner.Environment);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static ProviderSetupRequest SetupRequest(string account)
        => new("alpaca", "Synthetic account", account + "-key", account + "-secret", null, ["streaming"], "paper");
    private static ProviderCredentialSaveRequest Credentials(string key)
        => new("alpaca", new Dictionary<string, string?> { ["KeyId"] = key, ["SecretKey"] = key + "-secret" }, "paper", "operator");

    private sealed class DelayedApplier : IProviderRuntimeCredentialApplier
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProviderRuntimeCredentialApplyOutcome> ApplyAsync(ProviderRuntimeCredentialBinding binding, string actor, CancellationToken ct = default)
        {
            Started.SetResult();
            await Release.Task.WaitAsync(ct);
            return ProviderRuntimeCredentialApplyOutcome.Applied;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
