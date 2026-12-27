using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.DirectLending;
using Meridian.Contracts.Tenancy;
using Meridian.Core.Config;
using Meridian.Storage;
using Meridian.Storage.Ledger;
using Meridian.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Application.Composition;

/// <summary>
/// Guards child and one-shot host graphs from duplicating process-wide coordination and database
/// workers while preserving the graph-local storage and symbol initialization they still own.
/// </summary>
[Collection("Sequential")]
public sealed class ProcessWideHostedServiceRegistrationTests
{
    private static readonly string[] ProcessWideHostedServiceNames =
    [
        "ScopedAccessAssignmentStoreMigrationHostedService",
        "PolygonCorporateActionFetcher",
        "DirectLendingOutboxDispatcher",
        "DailyAccrualWorker",
        "LedgerAuditCheckWorker",
        "ProjectionReconciliationHostedService",
        "ClusterCoordinatorService",
        "SplitBrainDetector"
    ];

    private static readonly string[] LocalInitializerHostedServiceNames =
    [
        "StorageCatalogInitializationHostedService",
        "SymbolRegistryInitializationHostedService",
        "CanonicalSymbolRegistryMigrationService"
    ];

    [Fact]
    public async Task AddMarketDataServices_ProcessWideWorkersDisabled_OmitsOnlyProcessOwnedHostedServices()
    {
        using var environment = CompositionRegistrationTestEnvironment.Enable();
        // Exercise every legacy worker when comparing process ownership; the strict-default cases
        // below separately prove that workers without per-unit authority remain withheld.
        environment.Set(TenantScopeEnforcementOptions.EnvironmentVariable, "deployment-boundary");
        using var artifacts = TestArtifactDirectory.Create(nameof(ProcessWideHostedServiceRegistrationTests));
        var configPath = WriteConfig(artifacts.RootPath);

        var processOwnerGraph = await ResolveHostedServiceNamesAsync(
            configPath,
            enableProcessWideHostedServices: true);
        var childGraph = await ResolveHostedServiceNamesAsync(
            configPath,
            enableProcessWideHostedServices: false);

        processOwnerGraph
            .Except(childGraph, StringComparer.Ordinal)
            .Should()
            .BeEquivalentTo(
                ProcessWideHostedServiceNames,
                "the ownership flag must gate every process-wide database and coordination worker");
        childGraph
            .Except(processOwnerGraph, StringComparer.Ordinal)
            .Should()
            .BeEmpty("disabling process-wide workers must not add a divergent child-only graph");

        foreach (var processWideServiceName in ProcessWideHostedServiceNames)
        {
            processOwnerGraph.Should().Contain(processWideServiceName);
            childGraph.Should().NotContain(processWideServiceName);
        }

        foreach (var localInitializerServiceName in LocalInitializerHostedServiceNames)
        {
            processOwnerGraph.Should().Contain(localInitializerServiceName);
            childGraph.Should().Contain(
                localInitializerServiceName,
                "child graphs retain their local catalog and symbol initialization");
        }
    }

    [Fact]
    public async Task AddMarketDataServices_FailClosedPosture_WithholdsOnlyTheUnattributedAccrualWorker()
    {
        using var environment = CompositionRegistrationTestEnvironment.Enable();
        environment.Set(TenantScopeEnforcementOptions.EnvironmentVariable, "fail-closed");
        using var artifacts = TestArtifactDirectory.Create(nameof(ProcessWideHostedServiceRegistrationTests));

        var hostedServices = await ResolveHostedServiceNamesAsync(
            WriteConfig(artifacts.RootPath),
            enableProcessWideHostedServices: true);

        hostedServices.Should().Contain("DirectLendingOutboxDispatcher", "each outbox message retains its own tenant");
        hostedServices.Should().NotContain("DailyAccrualWorker");
        hostedServices.Should().Contain(
            "ProjectionReconciliationHostedService",
            "strict tenancy should withhold only workers that lack per-unit tenant attribution");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddMarketDataServices_LateStrictOverride_WithholdsWorkersWithoutRetainedTenants(bool useFactory)
    {
        using var environment = CompositionRegistrationTestEnvironment.Enable();
        using var artifacts = TestArtifactDirectory.Create(nameof(ProcessWideHostedServiceRegistrationTests));
        var workers = await ResolveHostedServiceNamesAsync(WriteConfig(artifacts.RootPath), true, services =>
        {
            if (useFactory)
                services.AddSingleton(_ => TenantScopeEnforcementOptions.FailClosed);
            else
                services.AddSingleton(TenantScopeEnforcementOptions.FailClosed);
        });
        workers.Should().NotContain("DailyAccrualWorker");
        workers.Should().Contain("DirectLendingOutboxDispatcher", "each outbox message retains its own tenant");
        workers.Should().Contain("ProjectionReconciliationHostedService");
    }

    [Theory]
    [InlineData(true, null, LedgerPostingAuditCheck.NewestLink)]
    [InlineData(true, "wholeledger", LedgerPostingAuditCheck.WholeLedger)]
    [InlineData(false, null, LedgerPostingAuditCheck.WholeLedger)]
    public void ShorterPostingCheck_IsUsedOnlyWhereFullChecksRun(bool runsWorkers, string? configured, LedgerPostingAuditCheck expected)
    {
        using var environment = CompositionRegistrationTestEnvironment.Enable();
        environment.Set("MERIDIAN_LEDGER_POSTING_AUDIT_CHECK", configured);
        using var artifacts = TestArtifactDirectory.Create(nameof(ProcessWideHostedServiceRegistrationTests));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMarketDataServices(CompositionOptions.Default with
        {
            ConfigPath = WriteConfig(artifacts.RootPath),
            EnableProcessWideHostedServices = runsWorkers
        });

        var options = services.Single(descriptor => descriptor.ServiceType == typeof(LedgerJournalStoreOptions)).ImplementationInstance;

        options.Should().BeOfType<LedgerJournalStoreOptions>().Which.PostingAuditCheck.Should().Be(expected);
    }

    private static async Task<HashSet<string>> ResolveHostedServiceNamesAsync(
        string configPath,
        bool enableProcessWideHostedServices,
        Action<IServiceCollection>? configureLast = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMarketDataServices(
            CompositionOptions.Default with
            {
                ConfigPath = configPath,
                EnableProcessWideHostedServices = enableProcessWideHostedServices
            });

        configureLast?.Invoke(services);
        await using var provider = services.BuildServiceProvider();

        // Resolve registrations to expose factory-backed hosted-service types (Polygon and the
        // coordinator), but deliberately never start an IHost or call any worker's StartAsync.
        var registered = provider
            .GetServices<IHostedService>()
            .Select(service => service switch
            {
                TenantPostureHostedService<DailyAccrualWorker> gate => gate.ActiveWorkerType?.Name,
                _ => service.GetType().Name
            })
            .OfType<string>()
            .ToArray();
        foreach (var name in ProcessWideHostedServiceNames)
            registered.Count(service => service == name).Should().BeLessThanOrEqualTo(1, $"{name} has one process owner");
        return registered.ToHashSet(StringComparer.Ordinal);
    }

    private static string WriteConfig(string dataRoot)
    {
        var configPath = Path.Combine(dataRoot, "appsettings.json");
        var config = new AppConfig(
            DataRoot: dataRoot,
            Compress: false,
            Storage: new StorageConfig(),
            Backfill: new BackfillConfig(Enabled: false),
            Coordination: new CoordinationConfig(Enabled: false));
        File.WriteAllText(
            configPath,
            JsonSerializer.Serialize(config, AppConfigJsonOptions.Write));
        return configPath;
    }

    private sealed class CompositionRegistrationTestEnvironment : IDisposable
    {
        private const string ScopedAccessConnectionStringVariable =
            "MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING";
        private const string ScopedAccessSchemaVariable = "MERIDIAN_SCOPED_ACCESS_SCHEMA";
        private const string DummyPostgresConnectionString =
            "Host=registration-test.invalid;Port=5432;Database=meridian;Username=test;Password=test";

        private static readonly string[] VariableNames =
        [
            "DOTNET_ENVIRONMENT",
            "ASPNETCORE_ENVIRONMENT",
            "MERIDIAN_ENVIRONMENT",
            "MERIDIAN_DEPLOYMENT_ENVIRONMENT",
            "MERIDIAN_MODE",
            "MERIDIAN_API_DEPLOYMENT_MODE",
            "MERIDIAN_USE_INMEMORY_GOVERNANCE",
            TenantScopeEnforcementOptions.EnvironmentVariable,
            MeridianDatabaseEnvironment.UnifiedVariable,
            .. MeridianDatabaseEnvironment.PropagatedConnectionStringVariables,
            ScopedAccessConnectionStringVariable,
            DirectLendingStartup.ConnectionStringVariable,
            SecurityMasterStartup.SchemaVariable,
            AssetOperationsStartup.SchemaVariable,
            DirectLendingStartup.SchemaVariable,
            LedgerStartup.SchemaVariable,
            "MERIDIAN_LEDGER_POSTING_AUDIT_CHECK",
            ScopedAccessSchemaVariable
        ];

        private readonly IReadOnlyDictionary<string, string?> _originalValues;

        private CompositionRegistrationTestEnvironment()
        {
            _originalValues = VariableNames
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    variableName => variableName,
                    Environment.GetEnvironmentVariable,
                    StringComparer.OrdinalIgnoreCase);

            foreach (var variableName in _originalValues.Keys)
            {
                Environment.SetEnvironmentVariable(variableName, null);
            }

            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", Environments.Development);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Development);
            Environment.SetEnvironmentVariable("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true");
            Environment.SetEnvironmentVariable(
                SecurityMasterStartup.ConnectionStringVariable,
                DummyPostgresConnectionString);
            Environment.SetEnvironmentVariable(
                LedgerStartup.ConnectionStringVariable,
                DummyPostgresConnectionString);
            Environment.SetEnvironmentVariable(
                ScopedAccessConnectionStringVariable,
                DummyPostgresConnectionString);
            Environment.SetEnvironmentVariable(ScopedAccessSchemaVariable, "identity_access_test");
        }

        public static CompositionRegistrationTestEnvironment Enable() => new();

        public CompositionRegistrationTestEnvironment Set(string name, string? value)
        {
            Environment.SetEnvironmentVariable(name, value);
            return this;
        }

        public void Dispose()
        {
            foreach (var (variableName, value) in _originalValues)
            {
                Environment.SetEnvironmentVariable(variableName, value);
            }
        }
    }
}
