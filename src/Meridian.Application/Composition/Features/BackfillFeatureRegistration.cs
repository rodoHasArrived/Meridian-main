using Meridian.Application.Backfill;
using Meridian.Core.Config;
using Meridian.Core.IO;
using Meridian.DataIntegration.Credentials;
using Meridian.Storage.Backfill;
using Meridian.Storage.Archival;
using Meridian.Contracts.Coordination;
using Meridian.Application.Pipeline;
using Meridian.Application.Scheduling;
using Meridian.Application.Subscriptions.Services;
using Meridian.Application.UI;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Registers backfill and scheduling services.
/// </summary>
/// <remarks>
/// Requires provider services to be registered first to ensure
/// <see cref="ProviderRegistry"/> and <see cref="ProviderFactory"/> are available.
/// </remarks>
internal sealed class BackfillFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        services.TryAddSingleton<IAtomicFileWriter, AtomicFileWriterAdapter>();
        services.TryAddSingleton<BackfillRoutingRuntime>();
        services.AddHostedService(sp => sp.GetRequiredService<BackfillRoutingRuntime>());

        // The background-worker stack is created by this factory outside the normal
        // BackfillCoordinator path. Resolve it from DI so it receives the same canonical,
        // provider-scoped symbol resolver as the coordinator and ProviderFactory.
        services.AddSingleton<BackfillServiceFactory>(sp =>
            new BackfillServiceFactory(
                sp.GetRequiredService<IAtomicFileWriter>(),
                dataRoot => new JsonlBackfillBarWriter(dataRoot),
                symbolResolver: sp.GetService<ISymbolResolver>(),
                captureRouting: sp.GetService<ConfigStore>() is null ? null : () => sp.GetRequiredService<BackfillRoutingRuntime>().Current,
                retainReceiptAsync: (dataRoot, job, ct) => new BackfillStatusStore(dataRoot).WriteRetainedResultAsync(
                    new(job.ProviderProvenance!, job.Status == BackfillJobStatus.Completed,
                        job.Statistics.TotalBarsRetrieved, job.ProvenanceAccess), ct))
            {
                ResolveSessionsAsync = new Meridian.Platform.Scheduling.HistoricalSessionScheduleResolver(
                    sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityIdentityQueryService>()).ResolveAsync
            });

        // BackfillCoordinator - uses ProviderRegistry for unified provider discovery and
        // the canonical-registry symbol resolution spine when registered.
        services.AddSingleton<BackfillCoordinator>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var registry = sp.GetService<ProviderRegistry>();
            var factory = sp.GetService<ProviderFactory>();
            var symbolResolver = sp.GetService<Meridian.Infrastructure.Adapters.Core.SymbolResolution.ISymbolResolver>();
            var symbolTimelineResolver = sp.GetService<Meridian.Contracts.SecurityMaster.IHistoricalSymbolTimelineResolver>();
            return new BackfillCoordinator(
                configStore,
                registry,
                factory,
                symbolResolver: symbolResolver,
                symbolTimelineResolver: symbolTimelineResolver,
                providerCatalog: sp.GetService<Meridian.Contracts.Api.IProviderCatalog>(),
                cloneCredentials: sp.GetService<IProviderCredentialStore>() as IScopedProviderCredentialStore,
                routingRuntime: sp.GetRequiredService<BackfillRoutingRuntime>(),
                loggerFactory: sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>())
            {
                ResolveSessionsAsync = new Meridian.Platform.Scheduling.HistoricalSessionScheduleResolver(
                    sp.GetService<Meridian.Contracts.SecurityMaster.ISecurityIdentityQueryService>()).ResolveAsync,
                CaptureInputEvidence = symbol => sp.GetService<Meridian.Infrastructure.Adapters.Core.DataQualityMonitor>()?.GetCachedInputEvidence(symbol)
            };
        });
        services.AddSingleton<IBackfillExecutionGateway, BackfillCoordinatorExecutionGateway>();

        // SchedulingService - symbol subscription scheduling
        services.AddSingleton<SchedulingService>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            return new SchedulingService(configStore);
        });

        // Backfill execution history and schedule manager. Persist the bounded history below the
        // resolved DataRoot so typed remediation SLA evidence survives host restarts.
        services.AddSingleton<BackfillExecutionHistory>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var dataRoot = configStore.GetDataRoot(configStore.Load());
            var historyPath = Path.Combine(dataRoot, "_status", "backfill-execution-history.json");
            return new BackfillExecutionHistory(historyPath);
        });
        services.AddSingleton<IngestionJobService>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            var persistenceDir = Path.Combine(config.DataRoot, "_ingestion_jobs");
            var ownershipService = sp.GetService<IScheduledWorkOwnershipService>();
            return new IngestionJobService(persistenceDir, ownershipService);
        });
        services.AddSingleton<BackfillScheduleManager>(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var logger = loggerFactory.CreateLogger<BackfillScheduleManager>();
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            var history = sp.GetRequiredService<BackfillExecutionHistory>();
            return new BackfillScheduleManager(logger, configStore.GetDataRoot(config), history);
        });
        services.AddHostedService<BackfillScheduleStartup>();

        var scheduleConfig = new ConfigStore(options.ConfigPath).Load().Backfill?.Jobs?.Scheduling;
        if (options.EnableProcessWideHostedServices && options.EnableCollectorServices && options.EnableProviderServices &&
            scheduleConfig is { Enabled: true })
        {
            services.AddSingleton(sp =>
            {
                var store = sp.GetRequiredService<ConfigStore>();
                var config = store.Load();
                var active = sp.GetRequiredService<BackfillRoutingRuntime>().Current
                    ?? throw new InvalidOperationException("Scheduled backfill requires an active historical routing runtime.");
                return sp.GetRequiredService<BackfillServiceFactory>().CreateServices(config, config.Backfill ?? new(),
                    store.GetDataRoot(config), active.Providers.Select(provider => provider.Provider));
            });
            services.AddSingleton(sp =>
            {
                var worker = sp.GetRequiredService<BackfillServices>();
                var config = sp.GetRequiredService<ConfigStore>().Load();
                return new ScheduledBackfillService(sp.GetRequiredService<ILogger<ScheduledBackfillService>>(),
                    sp.GetRequiredService<BackfillScheduleManager>(), worker.JobManager, worker.Worker, worker.GapAnalyzer,
                    sp.GetService<IScheduledWorkOwnershipService>(),
                    new ScheduledBackfillOptions
                    {
                        ScheduleCheckInterval = TimeSpan.FromSeconds(scheduleConfig.ScheduleCheckIntervalSeconds),
                        MaxExecutionDuration = TimeSpan.FromHours(scheduleConfig.MaxExecutionDurationHours),
                        CatchUpMissedSchedules = scheduleConfig.CatchUpMissedSchedules,
                        CatchUpWindow = TimeSpan.FromHours(scheduleConfig.CatchUpWindowHours),
                        MaxConcurrentExecutions = scheduleConfig.MaxConcurrentExecutions,
                        PauseDuringMarketHours = scheduleConfig.PauseDuringMarketHours
                    },
                    config.Backfill?.Symbols ?? config.Symbols?.Select(symbol => symbol.Symbol).ToArray());
            });
        }
        services.AddSingleton<IOptions<AutoGapRemediationPolicy>>(sp =>
        {
            var config = sp.GetRequiredService<ConfigStore>().Load().Backfill?.AutoRemediation;
            return Options.Create(CreateAutoGapRemediationPolicy(config));
        });
        services.AddSingleton<AutoGapRemediationService>(sp =>
        {
            var gateway = sp.GetRequiredService<IBackfillExecutionGateway>();
            var history = sp.GetRequiredService<BackfillExecutionHistory>();
            var quality = sp.GetService<DataQualityMonitoringService>();
            var policy = sp.GetRequiredService<IOptions<AutoGapRemediationPolicy>>().Value;
            // Optional: sub-threshold reconnect gaps that are skipped without remediation are
            // disclosed on the market-event tape when the pipeline publisher is registered.
            var integrityPublisher = sp.GetService<Meridian.Domain.Events.IMarketEventPublisher>();
            return new AutoGapRemediationService(
                gateway, history, quality, policy, integrityPublisher: integrityPublisher);
        });
        services.AddSingleton<IDataQualityGapRemediationService>(sp =>
            sp.GetRequiredService<AutoGapRemediationService>());

        return services;
    }

    private sealed class BackfillScheduleStartup(BackfillScheduleManager manager, IServiceProvider services) : IHostedService
    {
        private ScheduledBackfillService? _scheduler;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await manager.LoadSchedulesAsync(cancellationToken).ConfigureAwait(false);
            _scheduler = services.GetService<ScheduledBackfillService>();
            if (_scheduler is not null)
            {
                await services.GetRequiredService<BackfillServices>().InitializeAsync(cancellationToken).ConfigureAwait(false);
                await _scheduler.StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
            => _scheduler?.StopAsync(cancellationToken) ?? Task.CompletedTask;
    }

    internal static AutoGapRemediationPolicy CreateAutoGapRemediationPolicy(
        AutoGapRemediationConfig? config)
    {
        if (config is null)
            return AutoGapRemediationPolicy.Default;

        return AutoGapRemediationPolicy.Create(
            minimumGapDuration: TimeSpan.FromSeconds(Math.Max(0, config.MinimumGapDurationSeconds)),
            minimumGapSize: Math.Max(1, config.MinimumGapSize),
            symbolCooldown: TimeSpan.FromSeconds(Math.Max(0, config.SymbolCooldownSeconds)),
            providerCooldown: TimeSpan.FromSeconds(Math.Max(0, config.ProviderCooldownSeconds)),
            maxConcurrentRemediations: Math.Max(1, config.MaxConcurrentRemediations),
            defaultProvider: string.IsNullOrWhiteSpace(config.DefaultProvider)
                ? AutoGapRemediationPolicy.Default.DefaultProvider
                : config.DefaultProvider.Trim(),
            enabled: config.Enabled);
    }
}
