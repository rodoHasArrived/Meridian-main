using Meridian.Application.Monitoring;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    /// <summary>
    /// Services that live as long as the workstation host whatever else is composed: the replay scan
    /// owner and the loop that evaluates the service objectives and publishes their alerts.
    /// </summary>
    private static void AddHostLifetimeServices(this IServiceCollection services)
    {
        services.TryAddSingleton<ReplayScanLifetime>();
        services.AddHostedService(static sp => sp.GetRequiredService<ReplayScanLifetime>());
        services.AddServiceObjectiveMonitoring();
    }
}
