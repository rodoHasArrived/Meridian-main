using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

/// <summary>Compose the same reviewed strategy catalog in the workstation and extension contract tests.</summary>
public static class StrategyDefinitionServiceCollectionExtensions
{
    public static IServiceCollection AddWorkstationStrategyDefinitions(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Full hosts register this earlier for the Designer. Standalone review hosts also need it.
        services.TryAddSingleton<StrategyDesignService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStrategyEngineDefinitionProvider, CoveredCallStrategyDefinitionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStrategyEngineDefinitionProvider, SmaStrategyDefinitionProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStrategyEngineDefinitionProvider, DesignerStrategyDefinitionProvider>());
        services.TryAddSingleton<StrategyEngineRegistry>();
        services.TryAddSingleton<StrategyEngineValidationService>();
        return services;
    }
}
