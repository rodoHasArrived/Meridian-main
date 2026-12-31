using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Ledger;
using Meridian.Storage.Services;
using Meridian.Strategies.Artifacts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting;

/// <summary>
/// Extensions for registering the Meridian backtesting engine with a host's DI container.
/// </summary>
/// <remarks>
/// Backtesting previously had no registration extension of its own, so hosts wired the preflight
/// service and the engine factory inline. That put the engine's composition in a UI-layer file and
/// left no single place to keep correct as the engine's dependencies change. This mirrors
/// <c>AddMeridianQuantScript</c> so both research modules compose the same way.
/// </remarks>
public static class BacktestingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the backtesting preflight service and the per-request engine factory.
    /// </summary>
    /// <remarks>
    /// Uses <c>TryAdd</c> throughout, so a host that has already registered its own preflight
    /// service or engine factory keeps it. The engine factory is per-request rather than a single
    /// engine instance because each run's data root determines its storage catalog.
    /// </remarks>
    public static IServiceCollection AddMeridianBacktesting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<BacktestInstrumentSupportService>();
        services.TryAddSingleton<IBacktestPreflightService, BacktestPreflightService>();
        services.TryAddSingleton<Func<BacktestRequest, BacktestEngine>>(static sp =>
        {
            BacktestEngine CreateEngine(BacktestRequest request)
            {
                var storageOptions = new StorageOptions { RootPath = request.DataRoot };
                var catalogService = new StorageCatalogService(request.DataRoot, storageOptions);
                var aggregate = sp.GetService<ISecurityMasterQueryService>();
                var identity = sp.GetService<ISecurityIdentityQueryService>() ?? aggregate;
                var actions = sp.GetService<ISecurityCorporateActionsQueryService>() ?? aggregate;
                // Both population modes read through one source, so they bind the security the engine does.
                var stored = sp.GetService<IBacktestAssetEventSource>() ??
                    (identity is not null && actions is not null
                        ? new SecurityMasterBacktestAssetEventSource(identity, actions, aggregate)
                        : null);
                return new BacktestEngine(
                    sp.GetRequiredService<ILogger<BacktestEngine>>(),
                    catalogService,
                    sp.GetService<ISecurityTradingParametersQueryService>()
                        ?? sp.GetService<ISecurityMasterQueryService>(),
                    sp.GetService<ICorporateActionAdjustmentService>() ?? CreateSecurityMasterAdjustment(sp),
                    sp.GetService<IBacktestPreflightService>(),
                    identity,
                    stored ?? CreateSecurityMasterAssetEventSource(sp))
                {
                    CanonicalCorporateActionQueries = actions,
                    LedgerJournals = sp.GetService<ILedgerJournalLogFactory>(),
                    AssetEventSource = stored
                };
            }

            return CreateEngine;
        });

        return services;
    }

    internal static IBacktestAssetEventSource? CreateSecurityMasterAssetEventSource(IServiceProvider sp)
    {
        var corporateActions = sp.GetService<ISecurityCorporateActionsQueryService>()
            ?? sp.GetService<ISecurityMasterQueryService>();
        var resolver = sp.GetService<ISecurityResolver>();
        return corporateActions is null || resolver is null
            ? null
            : new SecurityMasterAssetEventSource(
                corporateActions,
                resolver,
                sp.GetRequiredService<ILogger<SecurityMasterAssetEventSource>>(),
                sp.GetService<ISecurityMasterQueryService>()
                    ?? sp.GetService<ISecurityIdentityQueryService>() as ISecurityMasterQueryService);
    }

    /// <summary>
    /// Builds the Security Master backed adjustment service for hosts that register the Security
    /// Master but no <see cref="ICorporateActionAdjustmentService"/> of their own. Without this a
    /// request with <c>AdjustForCorporateActions</c> ran unadjusted on those hosts. Returns
    /// <c>null</c> when the Security Master is not configured, which keeps the engine's existing
    /// "corporate actions not applied" reporting.
    /// </summary>
    internal static ICorporateActionAdjustmentService? CreateSecurityMasterAdjustment(IServiceProvider sp)
    {
        var corporateActions = sp.GetService<ISecurityCorporateActionsQueryService>()
            ?? sp.GetService<ISecurityMasterQueryService>();
        var resolver = sp.GetService<ISecurityResolver>();
        if (corporateActions is null || resolver is null)
        {
            return null;
        }

        return new CorporateActionAdjustmentService(
            corporateActions,
            resolver,
            sp.GetRequiredService<ILogger<CorporateActionAdjustmentService>>(),
            sp.GetService<IFactorPaydownProjectionService>());
    }

    /// <summary>
    /// Registers the Strategy Builder: saved definitions, imported dividends, Security Master
    /// reference data, the research backtest and studies, discovery screens and research populations,
    /// retained research evidence, and the parameter sweeps kept for saved definitions.
    /// </summary>
    /// <param name="services">The container to add to.</param>
    /// <param name="resolveDataRoot">Resolves the data root the builder stores under and reads bars from.</param>
    /// <remarks>
    /// Uses <c>TryAdd</c> throughout. Requires the engine factory from
    /// <see cref="AddMeridianBacktesting"/>. The Security Master and a <see cref="TimeProvider"/>
    /// are used when the host registers them and left out otherwise.
    /// </remarks>
    public static IServiceCollection AddMeridianStrategyBuilder(
        this IServiceCollection services, Func<IServiceProvider, string> resolveDataRoot,
        Func<IServiceProvider, (string TenantId, string CompanyId)?>? resolveEconomicScope = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolveDataRoot);

        services.TryAddSingleton(sp => new FileFredEconomicDatasetStore(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyDefinitionStore(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderDividendStore(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderBarVersionService(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderReferenceService(sp.GetService<ISecurityMasterQueryService>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderBacktestService(
            sp.GetRequiredService<Func<BacktestRequest, BacktestEngine>>(),
            resolveDataRoot(sp),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderReferenceService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderDividendStore>(),
            sp.GetRequiredService<FileFredEconomicDatasetStore>(),
            resolveEconomicScope is null ? null : () => resolveEconomicScope(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderResearchService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderBacktestService>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderStudyRunStore(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.ResearchProjectService(
            sp.GetRequiredService<StrategyBuilder.StrategyDefinitionStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderEvidenceStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderEvidenceService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderBacktestService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderTrialService>(),
            sp.GetRequiredService<StrategyArtifactRegistry>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<Meridian.Strategies.Interfaces.IStrategyRepository>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderStudyRunService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderStudyRunStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderResearchService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderBacktestService>(),
            sp.GetRequiredService<ILogger<StrategyBuilder.StrategyBuilderStudyRunService>>(),
            sp.GetService<TimeProvider>(),
            sp.GetRequiredService<StrategyBuilder.ResearchProjectService>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderTrialLedger(resolveDataRoot(sp), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderSweepExperimentStore(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderTrialService(
            sp.GetRequiredService<StrategyBuilder.StrategyDefinitionStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderTrialLedger>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderBacktestService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderResearchService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderSweepExperimentStore>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<StrategyBuilder.StrategyBuilderTrialService>>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderSavedScanStore(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderScanService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderBacktestService>(),
            resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderReportedFactSource(
            sp.GetService<Meridian.Contracts.EntityMaster.IEntityMasterStore>(),
            sp.GetService<Meridian.Storage.SecurityMaster.IEdgarReferenceDataStore>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderDiscoveryService(
            resolveDataRoot(sp),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderReferenceService>(),
            sp.GetService<TimeProvider>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderReportedFactSource>()));
        services.TryAddSingleton(sp => new HoldingsRisk.HoldingsLossStudyService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderDiscoveryService>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new HoldingsRisk.HoldingsScenarioService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderDiscoveryService>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new HoldingsRisk.HoldingsScenarioRecordService(
            sp.GetRequiredService<HoldingsRisk.HoldingsScenarioService>(), resolveDataRoot(sp), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new HoldingsRisk.HoldingsPeriodReplayService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderDiscoveryService>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new HoldingsRisk.HoldingsReplayRecordService(
            sp.GetRequiredService<HoldingsRisk.HoldingsPeriodReplayService>(), resolveDataRoot(sp), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderDiscoveryStore(resolveDataRoot(sp), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderDiscoveryMonitorService(
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderDiscoveryService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderDiscoveryStore>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<StrategyBuilder.StrategyBuilderDiscoveryMonitorService>>()));
        services.TryAddSingleton(sp => new StrategyArtifactRegistry(resolveDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderEvidenceStore(resolveDataRoot(sp)));
        // Retained Strategy Builder research re-runs against stored market data: retention preserves it.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Meridian.Storage.Lifecycle.IMarketDataDependencySource,
            StrategyBuilder.StrategyBuilderResearchMarketDataDependencySource>());
        services.TryAddSingleton(sp => new PriceChanges.ResearchUsingPriceService(
            sp.GetServices<Meridian.Storage.Lifecycle.IMarketDataDependencySource>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderEvidenceStore>(),
            sp.GetService<Meridian.Strategies.Services.StrategyRunReadService>()));
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderEvidenceService(
            sp.GetRequiredService<StrategyBuilder.StrategyDefinitionStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderEvidenceStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderBacktestService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderResearchService>(),
            sp.GetService<TimeProvider>(),
            sp.GetRequiredService<StrategyArtifactRegistry>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderTrialService>()));
        services.TryAddSingleton<Meridian.Strategies.Interfaces.IStrategyBuilderTrialCounts>(sp =>
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderTrialLedger>());
        // Needs the host's strategy-run repository. A factory keeps a host without run history valid at build.
        services.TryAddSingleton(sp => new StrategyBuilder.StrategyBuilderRunPublisher(
            sp.GetRequiredService<StrategyBuilder.StrategyDefinitionStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderEvidenceStore>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderEvidenceService>(),
            sp.GetRequiredService<StrategyBuilder.StrategyBuilderTrialLedger>(),
            sp.GetRequiredService<StrategyArtifactRegistry>(),
            sp.GetRequiredService<Meridian.Strategies.Interfaces.IStrategyRepository>(),
            sp.GetRequiredService<ILogger<StrategyBuilder.StrategyBuilderRunPublisher>>()));
        return services;
    }

    /// <summary>
    /// Runs monitored discovery screens daily on the host's clock (see
    /// <see cref="StrategyBuilder.StrategyBuilderDiscoveryMonitorHostedService"/>). Only the
    /// workstation host calls this; it needs <c>AddMeridianStrategyBuilder</c> first.
    /// </summary>
    public static IServiceCollection AddMeridianStrategyBuilderDiscoveryMonitor(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddHostedService<StrategyBuilder.StrategyBuilderDiscoveryMonitorHostedService>();
        return services;
    }

    /// <summary>
    /// Runs background walk-forward studies on this host (see
    /// <see cref="StrategyBuilder.StrategyBuilderStudyRunService"/>). Needs
    /// <see cref="AddMeridianStrategyBuilder"/> first; without this call the studies can be read
    /// and none can be started.
    /// </summary>
    public static IServiceCollection AddMeridianStrategyBuilderStudyRuns(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService(static sp => sp.GetRequiredService<StrategyBuilder.StrategyBuilderStudyRunService>());
        return services;
    }
}
