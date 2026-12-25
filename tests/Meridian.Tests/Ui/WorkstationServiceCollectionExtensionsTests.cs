using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Meridian.Execution.Services;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Identity;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Reporting;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage.Reporting;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;
using IReportingScheduleStore = Meridian.Reporting.IReportingScheduleStore;

namespace Meridian.Tests.Ui;

[Collection("Sequential")]
public sealed class WorkstationServiceCollectionExtensionsTests
{
    [Theory]
    [InlineData("reporting")]
    [InlineData("dated")]
    [InlineData("late-accounts")]
    [InlineData("custom")]
    public async Task AccountingPreview_OptionalHoldingsRespectHostComposition(string host)
    {
        var services = CreateMinimalWorkstationServices();
        var custom = Substitute.For<IAccountBondHoldingsSource>();
        if (host == "custom")
            services.AddSingleton(custom);
        if (host != "reporting")
        {
            services.AddSingleton(Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>());
            services.AddSingleton(Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityTermsValidTimeReader>());
            services.AddSingleton(Substitute.For<IBondWorkflowService>());
        }
        services.AddWorkstationSharedServices();
        if (host == "late-accounts")
            services.AddSingleton(Substitute.For<IAccountQueryService>());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ISecurityMasterAccountingEventSourceAdapter>()
            .Should().BeOfType<SecurityMasterAccountingEventSourceAdapter>();
        var source = provider.GetService<IAccountBondHoldingsSource>();
        if (host == "custom")
            source.Should().BeSameAs(custom);
        else if (host == "late-accounts")
            source.Should().BeOfType<AccountBondHoldingsSource>();
        else
            source.Should().BeNull();
    }

    [Fact]
    public async Task ExecutionWorkflows_ReadOnlyCompositionRemainsDormantWithoutGateway()
    {
        var services = CreateMinimalWorkstationServices();
        services.AddWorkstationSharedServices();
        await using var provider = services.BuildServiceProvider();
        provider.GetService<Meridian.Execution.Sdk.IOrderPreviewService>().Should().BeNull();
        var worker = provider.GetRequiredService<ExecutionWorkflowWorker>();
        worker.Scope.Should().BeNull();
        await worker.TickAsync();
    }

    [Fact]
    public void AddUiSharedServices_DefaultProviderCatalog_ResolvesEveryProviderAndAliasExactlyOnce()
    {
        using var quietProductionEnvironment =
            new Meridian.Tests.Application.Composition.ProductionEnvironmentQuietScope();
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        using var inMemoryGovernance = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_USE_INMEMORY_GOVERNANCE",
            "true");
        var expectedHandlers = DefaultProviderSetupHandlers.Create();
        var services = CreateMinimalWorkstationServices();

        services.AddUiSharedServices();

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IProviderSetupRegistry>();
        registry.Handlers
            .Select(static handler => handler.Descriptor.ProviderId)
            .Should()
            .Equal(expectedHandlers.Select(static handler => handler.Descriptor.ProviderId));

        foreach (var expectedHandler in expectedHandlers)
        {
            var expectedProviderId = expectedHandler.Descriptor.ProviderId;
            var supportedLookups = expectedHandler.Descriptor.Aliases
                .Prepend(expectedProviderId);

            foreach (var lookup in supportedLookups)
            {
                registry.Find(lookup)?.Descriptor.ProviderId
                    .Should()
                    .Be(expectedProviderId, $"'{lookup}' must resolve to its advertised provider setup handler");
            }
        }
    }

    [Fact]
    public void ReportingAuthoritativeSource_NonPostgresDependencies_ShouldNotClaimDurableConfiguration()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ILedgerJournalStore>());
        services.AddSingleton(Substitute.For<IFundProfileTenancyRegistry>());
        services.AddSingleton(Substitute.For<IFundStructureService>());
        using var provider = services.BuildServiceProvider();

        var source = new ServiceProviderReportingAuthoritativeSource(provider);

        source.IsConfigured.Should().BeFalse(
            "in-memory or file compatibility services are not a durable certified-reporting authority");
    }

    [Fact]
    public void AddWorkstationSharedServices_UsesConfiguredDataRootForStrategyStores()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        var configuredDataRoot = Path.Combine(root, "persistent-data");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, $$"""{"DataRoot":"{{configuredDataRoot.Replace("\\", "\\\\")}}"}""");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));

        services.AddWorkstationSharedServices(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<PromotionRecordStoreOptions>().RootDirectory
            .Should()
            .Be(Path.Combine(configuredDataRoot, "strategies", "promotions"));
        provider.GetRequiredService<StrategyDesignStoreOptions>().RootDirectory
            .Should()
            .Be(Path.Combine(configuredDataRoot, "strategies", "designer"));
        provider.GetRequiredService<ReportingRunStoreOptions>().RootDirectory
            .Should()
            .Be(Path.Combine(configuredDataRoot, "workstation", "reporting", "runs"));
        provider.GetService<IReportPackWorkflowRecordStore>().Should().BeNull(
            "the retired report-pack workflow must not retain a second lifecycle authority");
        provider.GetService<IReportPackDeliveryRecordStore>().Should().BeNull(
            "canonical secure distribution owns delivery jobs and immutable receipts");
        provider.GetRequiredService<IRestatementCandidateResolver>().Should()
            .BeOfType<IndeterminateRestatementCandidateResolver>(
                "the retired report-pack workflow cannot authoritatively clear soft-closed restatement exposure");
        provider.GetRequiredService<ReportTemplateGovernanceStoreOptions>().SnapshotPath
            .Should()
            .Be(Path.Combine(configuredDataRoot, "workstation", "reporting", "report-templates.json"));
        provider.GetRequiredService<IReportTemplateGovernanceStore>()
            .Should().BeOfType<FileReportTemplateGovernanceStore>();
        provider.GetRequiredService<IReportingStarterKitStore>()
            .Should().BeOfType<FileReportingStarterKitStore>();
        provider.GetRequiredService<IGovernanceReportPackRepository>()
            .Should().BeOfType<FileGovernanceReportPackRepository>();
    }

    [Fact]
    public void AddWorkstationSharedServices_DoesNotRegisterRetiredQueryTokenDeliveryService()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));

        services.AddWorkstationSharedServices();

        using var provider = services.BuildServiceProvider();
        provider.GetService<ReportPackDeliveryService>().Should().BeNull(
            "legacy delivery generated deterministic query-token links and is no longer production-reachable");
    }

    [Fact]
    public void AddWorkstationSharedServices_RegistersSharedLiveOrderReadinessGate()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));

        services.AddWorkstationSharedServices();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ILiveOrderReadinessGate>()
            .Should()
            .BeOfType<TradingOperatorLiveOrderReadinessGate>();
        provider.GetRequiredService<ITradingOperatorReadinessProvider>()
            .Should()
            .BeSameAs(provider.GetRequiredService<TradingOperatorReadinessService>());
    }

    [Fact]
    public void AddWorkstationSharedServices_ResolvesAccountingEvidenceServicesThroughInterfaces()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));

        services.AddWorkstationSharedServices();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAutomatedJournalCapitalAccountReconciliationResolver>()
            .Should()
            .BeOfType<LedgerCapitalAccountReconciliationResolver>();
        provider.GetRequiredService<IAccountingPositionSnapshotCaptureService>()
            .Should()
            .BeOfType<AccountingPositionSnapshotCaptureService>();
    }

    [Fact]
    public void AddWorkstationSharedServices_AliasesAssetOperationsInterfacesToSameInMemoryStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));

        services.AddWorkstationSharedServices();

        using var provider = services.BuildServiceProvider();
        var legacyStore = provider.GetRequiredService<IAssetOperationsProjectionStore>();
        legacyStore.Should().BeOfType<InMemoryAssetOperationsProjectionStore>();
        provider.GetRequiredService<IInstrumentPositionProjectionStore>()
            .Should()
            .BeSameAs(legacyStore);
    }

    [Fact]
    public void AddWorkstationSharedServices_PreservesPreRegisteredDualAssetOperationsStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");
        var customStore = Substitute.For<IAssetOperationsProjectionStore, IInstrumentPositionProjectionStore>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));
        services.AddSingleton<IAssetOperationsProjectionStore>(customStore);

        services.AddWorkstationSharedServices();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAssetOperationsProjectionStore>()
            .Should()
            .BeSameAs(customStore);
        provider.GetRequiredService<IInstrumentPositionProjectionStore>()
            .Should()
            .BeSameAs(customStore);
        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(InMemoryAssetOperationsProjectionStore));
    }

    [Fact]
    public void AddWorkstationSharedServices_WhenEnvironmentIsProduction_OmitsProcessLocalOperatorInbox()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Production");
        using var reporting = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_REPORTING_CONNECTION_STRING",
            "Host=127.0.0.1;Port=1;Database=meridian;Username=test;Password=test;Timeout=30");
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));

        services.AddWorkstationSharedServices();

        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(IOperatorInboxService));
    }

    [Fact]
    public void AddWorkstationSharedServices_WhenProductionReportingAuthorityIsMissing_FailsClosed()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Production");
        using var unified = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable,
            null);
        using var reporting = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_REPORTING_CONNECTION_STRING",
            null);
        using var ledger = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_LEDGER_CONNECTION_STRING",
            null);
        var services = CreateMinimalWorkstationServices();

        Action act = () => services.AddWorkstationSharedServices();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Production reporting authority requires*");
    }

    [Fact]
    public void AddWorkstationSharedServices_WhenProductionReportingIsConfigured_OmitsFileBackedReportingAuthorities()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Production");
        using var unified = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable,
            null);
        using var reporting = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_REPORTING_CONNECTION_STRING",
            "Host=127.0.0.1;Port=1;Database=meridian;Username=test;Password=test;Timeout=30");
        using var ledger = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_LEDGER_CONNECTION_STRING",
            null);
        var services = CreateMinimalWorkstationServices();

        services.AddWorkstationSharedServices();

        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(IReportTemplateGovernanceStore));
        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(IReportingStarterKitStore));
        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(IGovernanceReportPackRepository));
        using var provider = services.BuildServiceProvider();
        provider.GetService<IReportTemplateGovernanceStore>().Should().BeNull();
        provider.GetService<IReportingStarterKitStore>().Should().BeNull();
        provider.GetService<IGovernanceReportPackRepository>().Should().BeNull();
        provider.GetRequiredService<ReportTemplateRegistryService>()
            .List(includeSuperseded: true)
            .Should().NotBeEmpty()
            .And.OnlyContain(static template => template.IsBuiltIn);
        provider.GetRequiredService<IReportingTemplateCatalog>()
            .ListTemplates()
            .Should().NotBeEmpty(
                "production canonical reporting keeps the built-in template catalog when custom mutation is unavailable");
    }

    [Fact]
    public async Task AddWorkstationSharedServices_ConfiguredReportingRegistersCancellableStartupAndHostedFallback()
    {
        using var unified = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable,
            null);
        using var reporting = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_REPORTING_CONNECTION_STRING",
            "Host=127.0.0.1;Port=1;Database=meridian;Username=test;Password=test;Timeout=30");
        using var ledger = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_LEDGER_CONNECTION_STRING",
            null);
        using var destinations = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_REPORTING_RECIPIENT_DESTINATIONS_JSON",
            """
            [
              {
                "tenantId": "tenant-test",
                "companyId": "tenant-test",
                "principalId": "client-1",
                "transportId": "secure-portal",
                "destination": "client-1"
              }
            ]
            """);
        var services = CreateMinimalWorkstationServices();

        services.AddWorkstationSharedServices();

        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(WorkstationReportingMigrationHostedService));
        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(ReportingScheduleHostedService));
        services.Count(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                descriptor.ImplementationType == typeof(ReportingSecureDistributionHostedService))
            .Should().Be(1, "one server-owned delivery worker owns each process readiness receipt");
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IReportingMigrationStartup>()
            .Should().NotBeNull(
                "the host must be able to complete reporting migration before hosted-service construction");
        provider.GetRequiredService<IReportingArtifactStore>()
            .Should().BeOfType<PostgresReportingArtifactStore>(
                "resolving a store must not synchronously open a database connection");
        provider.GetRequiredService<IReportingRunStore>()
            .Should().BeOfType<PostgresReportingRunStore>();
        provider.GetRequiredService<IReportingReleaseConsistencyGate>()
            .Should().BeOfType<PostgresReportingReleaseConsistencyGate>(
                "final release must share the PostgreSQL accounting-period fence");
        var canonicalScheduleStore = provider.GetRequiredService<IReportingScheduleStore>();
        canonicalScheduleStore
            .Should().BeOfType<PostgresReportingScheduleStore>();
        provider.GetService<IReportPackWorkflowRecordStore>().Should().BeNull();
        provider.GetService<IReportPackDeliveryRecordStore>().Should().BeNull();
        var capability = provider.GetRequiredService<IReportingDeploymentReadinessService>()
            .Evaluate();
        capability.IsReady
            .Should()
            .BeFalse(
                "registered PostgreSQL adapters are not deployment proof until migrations complete and the authority is reachable");
        capability.Components
            .Single(static component => component.ComponentId == "reconciliation-casework")
            .IsReady.Should().BeFalse(
                "registration alone is not proof that the canonical queue passed its startup integrity check");
        provider.GetRequiredService<IReconciliationBreakQueueRepository>()
            .Should().BeAssignableTo<IReconciliationBreakQueueAuthorityProbe>();
        capability.Components
            .Single(static component => component.ComponentId == "scheduling-worker")
            .IsReady.Should().BeFalse(
                "durable schedules are not operational until the configured server-owned worker starts");
        provider.GetRequiredService<ReportingScheduleWorkerOptions>()
            .PollInterval.Should().BeGreaterThan(TimeSpan.Zero);
        capability.Components
            .Single(static component => component.ComponentId == "delivery-worker")
            .IsReady.Should().BeFalse(
                "durable delivery is not operational until the configured server-owned worker starts");
        var distributionOptions =
            provider.GetRequiredService<SecureReportingDistributionOptions>();
        distributionOptions.WorkerId.Should().NotBeNullOrWhiteSpace();
        distributionOptions.WorkerPollInterval
            .Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250));
        distributionOptions.WorkerPollInterval
            .Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
        var migration = ActivatorUtilities.CreateInstance<WorkstationReportingMigrationHostedService>(
            provider);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        var start = () => migration.StartAsync(canceled.Token);

        await start.Should().ThrowAsync<OperationCanceledException>(
            "the host startup token must reach reporting migrations");
    }

    [Fact]
    public void ReportingDeploymentReadiness_MissingCaseworkAuthority_FailsClosed()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Production");
        using var unified = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable,
            null);
        using var reporting = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_REPORTING_CONNECTION_STRING",
            "Host=127.0.0.1;Port=1;Database=meridian;Username=test;Password=test;Timeout=1");
        var services = CreateMinimalWorkstationServices();
        services.AddWorkstationSharedServices();
        services.RemoveAll<IReconciliationBreakQueueRepository>();
        using var provider = services.BuildServiceProvider();

        var capability = provider.GetRequiredService<IReportingDeploymentReadinessService>()
            .Evaluate();

        capability.IsReady.Should().BeFalse();
        capability.Components
            .Single(static component => component.ComponentId == "reconciliation-casework")
            .IsReady.Should().BeFalse();
        capability.BlockingReasons.Should().Contain(reason =>
            reason.Contains("casework authority", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddWorkstationSharedServices_ConfiguredScopedAccess_DefersMigrationToCancellableHostedService()
    {
        using var unified = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable,
            null);
        using var scopedAccess = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING",
            "Host=127.0.0.1;Port=1;Database=meridian;Username=test;Password=test;Timeout=30");
        var services = CreateMinimalWorkstationServices();

        services.AddWorkstationSharedServices();

        services.Should().Contain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(WorkstationScopedAccessMigrationHostedService));
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IScopedAccessAssignmentStore>()
            .Should().BeOfType<PostgresScopedAccessAssignmentStore>(
                "resolving a store must not synchronously open a database connection");
        var migration = ActivatorUtilities.CreateInstance<WorkstationScopedAccessMigrationHostedService>(
            provider);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        var start = () => migration.StartAsync(canceled.Token);

        await start.Should().ThrowAsync<OperationCanceledException>(
            "the host startup token must reach scoped-access migrations");
    }

    [Fact]
    public void ResolvePersistentDataRoot_UsesConfiguredDataRootFromConfigFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "config", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, """{"DataRoot":"../portable-data"}""");

        UiServer.ResolvePersistentDataRoot(configPath)
            .Should()
            .Be(Path.GetFullPath(Path.Combine(root, "..", "portable-data")));
    }

    /// <summary>
    /// The price collar has to reach the validator the OMS actually invokes, reading the threshold
    /// the operator set. A rule that is configurable but uncomposed, or composed but reading a
    /// threshold nothing writes, approves every order while the risk panel reports a control in
    /// place — worse than no collar at all, because the desk believes it has one.
    /// <para>
    /// Proven through an outcome only a wired collar can produce. The graph has no market data, so
    /// a configured collar must refuse a priced order it cannot measure; an uncomposed rule, or one
    /// whose threshold never received the update, would approve it. The fat-finger band is left
    /// unconfigured so it approves and cannot be the source of the refusal.
    /// </para>
    /// </summary>
    [Fact]
    public async Task AddWorkstationSharedServices_ComposesThePriceCollarAgainstTheOperatorThreshold()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var services = CreateMinimalWorkstationServices();
        // Registered before composition so the TryAdd inside leaves it alone: without this the
        // service writes its snapshot to the operator's real LocalApplicationData profile.
        var snapshotRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        services.AddSingleton(new RiskRuleRuntimeOptions(Path.Combine(snapshotRoot, "risk-rules.json")));
        // The drawdown breaker fails closed without portfolio state, as the real host registers it.
        services.AddSingleton(new Meridian.Execution.Services.PaperTradingPortfolio(100_000m));
        services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(sp =>
            sp.GetRequiredService<Meridian.Execution.Services.PaperTradingPortfolio>());

        services.AddWorkstationSharedServices();

        try
        {
            // Async disposal: the graph holds services that implement only IAsyncDisposable, and
            // a synchronous Dispose throws rather than tearing the container down.
            await using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<RiskRuleRuntimeService>().UpdateConfigAsync(
                "PriceCollar",
                new RiskRuleConfigUpdateRequest(PriceCollarPercent: 3m, Reason: "composition check"),
                actor: "test");

            var result = await provider.GetRequiredService<Meridian.Execution.IRiskValidator>()
                .ValidateOrderAsync(new Meridian.Execution.Sdk.OrderRequest
                {
                    Symbol = "AAPL",
                    Side = Meridian.Execution.Sdk.OrderSide.Buy,
                    Type = Meridian.Execution.Sdk.OrderType.Limit,
                    Quantity = 10m,
                    LimitPrice = 500m
                });

            result.IsApproved.Should().BeFalse("a configured collar must reach the enforced validator");
            result.Violations.Should().ContainSingle()
                .Which.RuleName.Should().Be(
                    "PriceCollar",
                    "the refusal must come from the collar rather than from another rule");
        }
        finally
        {
            try
            {
                Directory.Delete(snapshotRoot, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory must not fail the test run.
            }
        }
    }

    [Fact]
    public async Task AddWorkstationSharedServices_HoldsAStrategyRunToTheBudgetTheEngineTracks()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var services = CreateMinimalWorkstationServices();
        var snapshotRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        services.AddSingleton(new RiskRuleRuntimeOptions(Path.Combine(snapshotRoot, "risk-rules.json")));
        services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(
            new Meridian.Execution.Services.PaperTradingPortfolio(100_000m));
        services.AddSingleton<Meridian.Execution.Sdk.IOrderManager>(sp =>
            new Meridian.Execution.OrderManagementSystem(
                new Meridian.Execution.PaperTradingGateway(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<Meridian.Execution.PaperTradingGateway>.Instance),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Meridian.Execution.OrderManagementSystem>.Instance,
                riskValidator: sp.GetRequiredService<Meridian.Execution.IRiskValidator>()));
        services.AddWorkstationSharedServices();

        try
        {
            await using var provider = services.BuildServiceProvider();
            var tracker = new Meridian.Strategies.Live.StrategyRunBudgetTracker(new(MaxGrossNotional: 1_000m, MaxLoss: 100m));
            tracker.MarkRead();
            provider.GetRequiredService<Meridian.Strategies.Live.StrategyRunBudgetRegistry>().Track("run-1", tracker);
            var validator = provider.GetRequiredService<Meridian.Execution.IRiskValidator>();
            Task<Meridian.Execution.RiskValidationResult> CheckAsync(decimal quantity) => validator.ValidateOrderAsync(
                new Meridian.Execution.Sdk.OrderRequest
                {
                    Symbol = "AAPL",
                    Side = Meridian.Execution.Sdk.OrderSide.Buy,
                    Type = Meridian.Execution.Sdk.OrderType.Limit,
                    Quantity = quantity,
                    LimitPrice = 100m,
                    Metadata = new Dictionary<string, string> { ["runId"] = "run-1" }
                });

            (await CheckAsync(10m)).IsApproved.Should().BeTrue();
            (await CheckAsync(11m)).Violations.Should().ContainSingle().Which.Code.Should().Be("SLEEVE_BUDGET_EXHAUSTED");
        }
        finally
        {
            if (Directory.Exists(snapshotRoot))
                Directory.Delete(snapshotRoot, recursive: true);
        }
    }

    /// <summary>
    /// The daily loss limit has to reach the validator the OMS invokes, with the limit bound from
    /// host configuration. Proven through an outcome only a wired rule can produce: the first order
    /// of the day anchors the book and is admitted, and once the book has lost more than the
    /// configured limit the next opening order is refused by the daily loss rule.
    /// </summary>
    [Fact]
    public async Task AddWorkstationSharedServices_ComposesTheDailyLossLimitFromHostConfiguration()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var services = CreateMinimalWorkstationServices();
        var snapshotRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        services.AddSingleton(new RiskRuleRuntimeOptions(Path.Combine(snapshotRoot, "risk-rules.json")));
        var equity = 100_000m;
        var portfolio = Substitute.For<Meridian.Execution.Models.IPortfolioState>();
        portfolio.PortfolioValue.Returns(_ => equity);
        portfolio.RealisedPnl.Returns(0m);
        portfolio.UnrealisedPnl.Returns(0m);
        portfolio.Positions.Returns(new Dictionary<string, Meridian.Execution.Sdk.IPosition>(StringComparer.OrdinalIgnoreCase));
        services.AddSingleton(portfolio);
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{Meridian.Risk.Rules.DailyLossLimitOptions.SectionName}:MaxDailyLoss"] = "1000"
            })
            .Build();

        services.AddWorkstationSharedServices(configuration);

        try
        {
            await using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<Meridian.Risk.Rules.DailyLossLimitOptions>().MaxDailyLoss.Should().Be(1_000m);
            var validator = provider.GetRequiredService<Meridian.Execution.IRiskValidator>();
            var order = new Meridian.Execution.Sdk.OrderRequest
            {
                Symbol = "AAPL",
                Side = Meridian.Execution.Sdk.OrderSide.Buy,
                Type = Meridian.Execution.Sdk.OrderType.Market,
                Quantity = 10m
            };

            (await validator.ValidateOrderAsync(order)).IsApproved.Should().BeTrue("the day's first order anchors the book");
            provider.GetRequiredService<RiskRuleRuntimeService>().GetInactiveControls()
                .Should().NotContain(static control => control.RuleName == "DailyLossLimit", "the limit is set");

            equity = 98_500m;
            var refused = await validator.ValidateOrderAsync(order);

            refused.IsApproved.Should().BeFalse("a configured daily loss limit must reach the enforced validator");
            refused.Violations.Should().ContainSingle()
                .Which.Code.Should().Be(Meridian.Risk.Rules.DailyLossLimitRule.LimitReachedCode);

            // The risk-rule surface reports what the enforced rule measured.
            var runtime = provider.GetRequiredService<RiskRuleRuntimeService>();
            var status = (await runtime.GetAllStatusesAsync()).Should()
                .ContainSingle(static rule => rule.RuleName == "DailyLossLimit").Subject;
            status.State.Should().Be("Constrained");
            status.IsBreached.Should().BeTrue();
            status.Threshold.Should().Be("1000");
            runtime.GetConfig("dailyLossLimit")!.MaxDailyLoss.Should().Be(1_000m);
        }
        finally
        {
            try
            {
                Directory.Delete(snapshotRoot, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory must not fail the test run.
            }
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-250")]
    public async Task AddWorkstationSharedServices_RefusesADailyLossLimitNoLossCanReach(string configured)
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var services = CreateMinimalWorkstationServices();
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{Meridian.Risk.Rules.DailyLossLimitOptions.SectionName}:MaxDailyLoss"] = configured
            })
            .Build();

        services.AddWorkstationSharedServices(configuration);
        await using var provider = services.BuildServiceProvider();

        provider.Invoking(p => p.GetRequiredService<Meridian.Risk.Rules.DailyLossLimitOptions>())
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*MaxDailyLoss*");
    }

    [Fact]
    public async Task AddWorkstationSharedServices_LeavesTheDailyLossLimitUnsetByDefault()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var services = CreateMinimalWorkstationServices();

        services.AddWorkstationSharedServices(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<Meridian.Risk.Rules.DailyLossLimitOptions>().MaxDailyLoss.Should().BeNull(
            "an existing host must keep its behavior until it configures a limit");
        provider.GetRequiredService<RiskRuleRuntimeService>().GetInactiveControls().Should().ContainSingle(
                static control => control.RuleName == "DailyLossLimit",
                "an unset limit approves every order, so readiness has to say so")
            .Which.RequiredForLive.Should().BeFalse("live routing is not gated on the daily loss limit");
        (await provider.GetRequiredService<RiskRuleRuntimeService>().GetAllStatusesAsync())
            .Should().NotContain(static rule => rule.RuleName == "DailyLossLimit",
                "an unset limit is reported as inactive, not as a rule whose readiness needs review");
        provider.GetRequiredService<RiskRuleRuntimeService>().GetConfig("DailyLossLimit")!.MaxDailyLoss.Should().BeNull();
        services.Should().ContainSingle(
            static descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                && descriptor.ImplementationType == typeof(DailyPnlAnchorSampler),
            "the day is sampled from its start once a limit is set");
    }

    /// <summary>
    /// The position limit has to see working orders through the order manager the host actually
    /// composes. The rule resolves <c>IOrderManager</c> lazily (the order manager depends on the
    /// validator, so it cannot be injected), which makes the wiring easy to break silently: a rule
    /// that never reaches the open book approves every resting order on its own.
    /// <para>
    /// Proven end to end through a real order manager: with the book flat and a limit of 100, one
    /// resting buy of 80 is admitted, a second buy of 80 is refused by the position limit because
    /// the two would reach 160 once filled, and a buy that still fits is admitted.
    /// </para>
    /// </summary>
    [Fact]
    public async Task AddWorkstationSharedServices_PositionLimitCountsOrdersRestingInTheComposedOrderManager()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var services = CreateMinimalWorkstationServices();
        var snapshotRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        services.AddSingleton(new RiskRuleRuntimeOptions(Path.Combine(snapshotRoot, "risk-rules.json")));

        // A flat paper book behind the production position tracker, and an order manager whose
        // paper gateway accepts limit orders without filling them, so they rest as working orders.
        var operatorControls = new ExecutionOperatorControlService();
        await operatorControls.SetDefaultPositionLimitAsync(100m, changedBy: "test", reason: "composition check");
        services.AddSingleton(operatorControls);
        services.AddSingleton(new Meridian.Execution.Services.PaperTradingPortfolio(100_000m));
        services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(sp =>
            sp.GetRequiredService<Meridian.Execution.Services.PaperTradingPortfolio>());
        services.AddSingleton<Meridian.Execution.Sdk.IPositionTracker>(sp =>
            new PortfolioStatePositionTracker(sp.GetRequiredService<Meridian.Execution.Models.IPortfolioState>()));
        services.AddSingleton<Meridian.Execution.Sdk.IOrderManager>(sp =>
            new Meridian.Execution.OrderManagementSystem(
                new Meridian.Execution.PaperTradingGateway(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<Meridian.Execution.PaperTradingGateway>.Instance),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Meridian.Execution.OrderManagementSystem>.Instance,
                riskValidator: sp.GetRequiredService<Meridian.Execution.IRiskValidator>()));

        services.AddWorkstationSharedServices();

        try
        {
            await using var provider = services.BuildServiceProvider();
            var orderManager = (Meridian.Execution.OrderManagementSystem)provider
                .GetRequiredService<Meridian.Execution.Sdk.IOrderManager>();
            await orderManager.StartAsync();

            static Meridian.Execution.Sdk.OrderRequest RestingBuy(decimal quantity) => new()
            {
                Symbol = "AAPL",
                Side = Meridian.Execution.Sdk.OrderSide.Buy,
                Type = Meridian.Execution.Sdk.OrderType.Limit,
                Quantity = quantity,
                LimitPrice = 150m
            };

            var first = await orderManager.PlaceOrderAsync(RestingBuy(80m));
            first.Success.Should().BeTrue(first.ErrorMessage);
            orderManager.GetOpenOrders().Should().ContainSingle("the first buy must be resting, not filled");

            var second = await orderManager.PlaceOrderAsync(RestingBuy(80m));
            second.Success.Should().BeFalse("80 working plus 80 more would reach 160 against a limit of 100");
            second.RiskDecision!.Violations.Should().Contain(violation => violation.RuleName == "PositionLimit");

            var fits = await orderManager.PlaceOrderAsync(RestingBuy(20m));
            fits.Success.Should().BeTrue(fits.ErrorMessage);
        }
        finally
        {
            try
            {
                Directory.Delete(snapshotRoot, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp directory must not fail the test run.
            }
        }
    }

    private static ServiceCollection CreateMinimalWorkstationServices()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "Meridian.Tests",
            Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(root, "appsettings.json");
        Directory.CreateDirectory(root);
        File.WriteAllText(configPath, "{}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));
        return services;
    }
}
