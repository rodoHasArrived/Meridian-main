using Meridian.Core.Config;
using Meridian.Application.Scheduling;
using Meridian.Application.UI;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Registers archive maintenance and cleanup services.
/// </summary>
internal sealed class MaintenanceFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        // Maintenance history and schedule manager
        services.AddSingleton<MaintenanceExecutionHistory>(sp =>
        {
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            return new MaintenanceExecutionHistory(config.DataRoot);
        });

        services.AddSingleton<ArchiveMaintenanceScheduleManager>(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var logger = loggerFactory.CreateLogger<ArchiveMaintenanceScheduleManager>();
            var configStore = sp.GetRequiredService<ConfigStore>();
            var config = configStore.Load();
            var history = sp.GetRequiredService<MaintenanceExecutionHistory>();
            return new ArchiveMaintenanceScheduleManager(logger, config.DataRoot, history);
        });

        // Host-side preservation holds and dependency-aware disposal for market-data retention.
        // The workstation owns run history. A host without that feature must report incomplete
        // coverage even when its research working-set register can be read successfully.
        services.AddSingleton<IMarketDataPreservationHoldStore>(sp =>
            new FileMarketDataPreservationHoldStore(sp.GetRequiredService<StorageOptions>().RootPath));
        // Sealed research working sets: hash-identified local data for offline research. Active
        // working sets are dependents of the data they sealed, so retention preserves it.
        services.AddSingleton<IResearchWorkingSetStore>(sp =>
            new FileResearchWorkingSetStore(sp.GetRequiredService<StorageOptions>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMarketDataDependencySource, ResearchWorkingSetMarketDataDependencySource>());
        services.AddSingleton(sp => new MarketDataDispositionAssessor(
            sp.GetRequiredService<StorageOptions>(),
            sp.GetRequiredService<IMarketDataPreservationHoldStore>(),
            MarketDataDependencyCoverage.ForHost(sp.GetServices<IMarketDataDependencySource>())));

        services.AddSingleton<MarketDataScopedRetention>();
        services.AddSingleton<ScheduledArchiveMaintenanceService>(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var logger = loggerFactory.CreateLogger<ScheduledArchiveMaintenanceService>();
            var schedManager = sp.GetRequiredService<ArchiveMaintenanceScheduleManager>();
            var fileMaint = sp.GetRequiredService<IFileMaintenanceService>();
            var tierMigration = sp.GetRequiredService<ITierMigrationService>();
            var storageOpts = sp.GetRequiredService<StorageOptions>();
            return new ScheduledArchiveMaintenanceService(
                logger,
                schedManager,
                fileMaint,
                tierMigration,
                storageOpts,
                sp.GetRequiredService<MarketDataDispositionAssessor>());
        });
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<ScheduledArchiveMaintenanceService>());

        return services;
    }
}
