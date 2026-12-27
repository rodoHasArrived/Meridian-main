using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

/// <summary>Shared registration for the browser and Windows reconciliation hosts.</summary>
public static class StrategyReconciliationRegistration
{
    public static IServiceCollection AddStrategyReconciliationChecks(this IServiceCollection services)
    {
        foreach (var contributor in ReconciliationProjectionService.BuiltIns)
            services.TryAddEnumerable(ServiceDescriptor.Singleton(contributor));

        services.TryAddSingleton(sp =>
            new ReconciliationProjectionService(sp.GetServices<IReconciliationCheckContributor>().ToArray()));
        return services;
    }
}
