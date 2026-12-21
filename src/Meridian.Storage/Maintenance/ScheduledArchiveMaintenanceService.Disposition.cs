using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Maintenance;

/// <summary>
/// Dependency-aware retention enforcement: assess, retain intent, revalidate each file, delete,
/// retain outcome.
/// </summary>
public sealed partial class ScheduledArchiveMaintenanceService
{
    private readonly MarketDataRetentionSweep? _retentionSweep;

    /// <summary>
    /// True when retention enforcement consults preservation holds and retained dependents before
    /// deleting, revalidates each file, and retains receipts. Without a guard the operation is unavailable.
    /// </summary>
    public bool IsRetentionDispositionGuarded => _retentionSweep is not null;

    /// <summary>
    /// Creates the service with a disposition assessor, so retention enforcement preserves held and
    /// depended-on market data and retains a receipt for every disposal. Without an assessor
    /// the service refuses retention while keeping other maintenance available.
    /// </summary>
    public ScheduledArchiveMaintenanceService(
        ILogger<ScheduledArchiveMaintenanceService> logger,
        ArchiveMaintenanceScheduleManager scheduleManager,
        IFileMaintenanceService fileMaintenanceService,
        ITierMigrationService tierMigrationService,
        StorageOptions storageOptions,
        MarketDataDispositionAssessor? dispositionAssessor)
        : this(logger, scheduleManager, fileMaintenanceService, tierMigrationService, storageOptions)
    {
        _retentionSweep = dispositionAssessor is null ? null
            : new MarketDataRetentionSweep(storageOptions, dispositionAssessor, logger);
    }
}
