using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.Extensibility;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Storage.SecurityMaster;
using Meridian.Testing;
using Meridian.Ui.Shared.Extensibility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Meridian.Tests.Application.Composition;

[Collection("Sequential")]
public sealed class HostCapabilityPlanTests
{
    private const string Connection = "Host=private.invalid;Database=retained-database;Username=operator-x;Password=synthetic-secret";

    [Theory]
    [InlineData("minimal", false)]
    [InlineData("web", true)]
    [InlineData("child", true)]
    [InlineData("backfill", false)]
    public void CatalogUsesTheSelectedModulesAndReportsWorkerOwnershipWithoutResolvingWorkers(string profile, bool collection)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostCapabilityPlanTests));
        var options = profile switch
        {
            "minimal" => CompositionOptions.Minimal,
            "backfill" => CompositionOptions.BackfillOnly,
            "child" => CompositionOptions.WebDashboard with { EnableProcessWideHostedServices = false },
            _ => CompositionOptions.WebDashboard
        };
        var services = Compose(options, artifacts.RootPath);
        if (collection)
            services.Replace(ServiceDescriptor.Singleton<QuoteCollector>(_ => throw new InvalidOperationException("Must not resolve collectors.")));
        using var host = services.BuildServiceProvider();
        var plan = host.GetRequiredService<HostCapabilityPlan>();
        List<string> modules = ["configuration", "coordination", "storage", "ledger"];
        if (profile != "minimal")
        {
            modules.AddRange(["credentials", "providers", "provider-routing", "symbols", "backfill", "etl"]);
            if (profile != "backfill")
                modules.AddRange(["maintenance", "diagnostics"]);
            modules.Add("pipeline");
            if (collection)
                modules.AddRange(["collectors", "canonicalization"]);
            modules.Add("http-client");
        }
        plan.EnabledModules.Should().Equal(modules);
        var entries = Catalog(host);
        entries.Where(item => item.Key.StartsWith("module-", StringComparison.Ordinal))
            .Select(item => item.Key[7..]).Should().BeEquivalentTo(modules);
        entries["module-storage"].State.Should().Be(ExtensionCapabilityState.Configured);
        entries["market-data-collection"].State.Should().Be(collection
            ? ExtensionCapabilityState.Available : ExtensionCapabilityState.Disabled);
        entries["process-wide-workers"].State.Should().Be(profile == "child"
            ? ExtensionCapabilityState.Disabled : ExtensionCapabilityState.Configured);
        entries["process-wide-workers"].ReasonCode.Should().Be(profile == "child" ? "child-host" : "process-owner");
        entries["security-master-projection"].State.Should().Be(ExtensionCapabilityState.Disabled);
    }

    [Theory]
    [InlineData(false, false, ExtensionCapabilityState.Degraded)]
    [InlineData(true, false, ExtensionCapabilityState.Available)]
    [InlineData(true, true, ExtensionCapabilityState.Blocked)]
    public void BoundStorage_RequiresProjectionStoresAndRedactsHostConfiguration(
        bool fullHost, bool removeStore, ExtensionCapabilityState expected)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostCapabilityPlanTests));
        var options = fullHost ? CompositionOptions.WebDashboard : CompositionOptions.Minimal;
        var services = Compose(options, artifacts.RootPath, Connection);
        if (removeStore)
            services.RemoveAll<ISecurityMasterStore>();
        using var host = services.BuildServiceProvider();
        var entries = Catalog(host);
        var feature = entries["security-master-projection"];
        feature.State.Should().Be(expected);
        if (removeStore)
            feature.MissingPrerequisites.Should().Equal("security-projection-store");
        else if (!fullHost)
            feature.MissingPrerequisites.Should().Equal("corporate-action-fetcher");
        var diagnostics = JsonSerializer.Serialize(entries);
        foreach (var secret in new[] { "private.invalid", "retained-database", "operator-x", "synthetic-secret", artifacts.RootPath })
            diagnostics.Should().NotContain(secret);
    }

    [Theory]
    [InlineData(typeof(ISecurityMasterSnapshotStore), "security-snapshot-store")]
    [InlineData(typeof(SecurityMasterProjectionService), "security-projection-service")]
    [InlineData(typeof(SecurityMasterAggregateRebuilder), "security-aggregate-rebuilder")]
    [InlineData(typeof(ISecurityMasterEventStore), "security-event-store")]
    [InlineData(typeof(SecurityMasterProjectionCache), "security-projection-cache")]
    public void MissingProjectionDependency_BlocksTheReaderAndRefresh(Type dependency, string reason)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostCapabilityPlanTests));
        var services = Compose(CompositionOptions.WebDashboard, artifacts.RootPath, Connection);
        services.RemoveAll(dependency);
        using var host = services.BuildServiceProvider();
        var entries = Catalog(host);
        entries["security-master-projection"].State.Should().Be(ExtensionCapabilityState.Blocked);
        entries["security-master-projection"].MissingPrerequisites.Should().Equal(reason);
        entries["security-master-request-refresh"].State.Should().Be(ExtensionCapabilityState.Blocked);
    }

    [Theory]
    [InlineData(false, false, ExtensionCapabilityState.Disabled)]
    [InlineData(true, false, ExtensionCapabilityState.Available)]
    [InlineData(true, true, ExtensionCapabilityState.Blocked)]
    public void ChildHost_RequestRefreshIsSeparateFromProcessOwnership(bool enabled, bool removeQueue,
        ExtensionCapabilityState expected)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostCapabilityPlanTests));
        var options = CompositionOptions.WebDashboard with { EnableProcessWideHostedServices = false };
        var services = Compose(options, artifacts.RootPath, Connection, enabled);
        if (removeQueue)
            services.RemoveAll<ICorporateActionRefreshQueue>();
        using var host = services.BuildServiceProvider();
        var entries = Catalog(host);
        entries["process-wide-workers"].State.Should().Be(ExtensionCapabilityState.Disabled);
        entries["security-master-projection"].State.Should().Be(ExtensionCapabilityState.Available);
        var refresh = entries["security-master-request-refresh"];
        refresh.State.Should().Be(expected);
        if (removeQueue)
            refresh.MissingPrerequisites.Should().Equal("refresh-queue");
    }

    [Fact]
    public void MissingMandatoryPublisher_BlocksDiscoveryAndActualCollectorResolution()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostCapabilityPlanTests));
        var services = Compose(CompositionOptions.WebDashboard, artifacts.RootPath);
        services.RemoveAll<IMarketEventPublisher>();
        using var host = services.BuildServiceProvider();
        var feature = Catalog(host)["market-data-collection"];
        feature.State.Should().Be(ExtensionCapabilityState.Blocked);
        feature.MissingPrerequisites.Should().Equal("market-event-publisher");
        var resolve = () => host.GetRequiredService<QuoteCollector>();
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*IMarketEventPublisher*");
    }

    [Fact]
    public void InvalidStorageBinding_FailsBeforeAnAvailableCapabilityCanBeAdvertised()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(HostCapabilityPlanTests));
        var compose = () => Compose(CompositionOptions.Minimal, artifacts.RootPath, "Password=synthetic-secret;Database=missing-host");
        var failure = compose.Should().Throw<OptionsValidationException>().Which;
        failure.Message.Should().Contain(SecurityMasterStartup.ConnectionStringVariable);
        failure.ToString().Should().NotContain("synthetic-secret");
    }

    private static Dictionary<string, ExtensionCapabilityDto> Catalog(IServiceProvider host) =>
        host.GetRequiredService<ExtensibilityCatalogService>().GetCatalog(DateTimeOffset.UnixEpoch)
            .Capabilities.ToDictionary(item => item.CapabilityId, StringComparer.Ordinal);

    private static ServiceCollection Compose(CompositionOptions options, string root, string? connection = null, bool refresh = true)
    {
        var configPath = Path.Combine(root, "appsettings.json");
        var config = new AppConfig(DataRoot: root, Compress: false, Storage: new StorageConfig(),
            Backfill: new BackfillConfig(Enabled: false), Coordination: new CoordinationConfig(Enabled: false));
        File.WriteAllText(configPath, JsonSerializer.Serialize(config, AppConfigJsonOptions.Write));
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DOTNET_ENVIRONMENT"] = "Test",
            ["MERIDIAN_USE_INMEMORY_GOVERNANCE"] = "true",
            ["MERIDIAN_SECURITY_MASTER_CORPORATE_ACTION_REFRESH"] = refresh.ToString(),
            [SecurityMasterStartup.ConnectionStringVariable] = connection
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMarketDataServices(options with { ConfigPath = configPath, DataRoot = root, Configuration = settings });
        services.AddExtensibilityCatalog();
        return services;
    }
}
