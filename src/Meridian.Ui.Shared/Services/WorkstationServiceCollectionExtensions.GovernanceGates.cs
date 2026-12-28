using Meridian.Application.UI;
using Meridian.Execution.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddGovernanceRecords(IServiceCollection services)
    {
        // Walk-forward reports the live promotion gate resolves by id; every figure is derived server-side.
        services.TryAddSingleton<IWalkForwardReportStore>(sp => new JsonlWalkForwardReportStore(
            ResolveConfigDataRoot(sp), sp.GetService<ILogger<JsonlWalkForwardReportStore>>()));
        services.TryAddSingleton(sp => new WalkForwardReportService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IWalkForwardReportStore>(),
            sp.GetService<TimeProvider>()));
        // Broker reconciliation reports the hosted check retains for each account.
        services.TryAddSingleton<IReconciliationReportStore>(sp =>
            new JsonlReconciliationReportStore(ResolveConfigDataRoot(sp)));
    }

    private static string ResolveWorkstationDataDirectory(IServiceProvider services)
        => Path.Combine(ResolveConfigDataRoot(services), "workstation");
}
