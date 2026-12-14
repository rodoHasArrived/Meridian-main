using Meridian.Execution.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

/// <summary>Registers the paper stock-split adjustment job.</summary>
public static class PaperStockSplitServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="PaperStockSplitOptions"/> from <see cref="PaperStockSplitOptions.SectionKey"/>
    /// and registers the job as a singleton and hosted service. It stays idle unless enabled.
    /// </summary>
    public static IServiceCollection AddPaperStockSplits(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<PaperStockSplitOptions>(configuration.GetSection(PaperStockSplitOptions.SectionKey));
        services.TryAddSingleton<PaperStockSplitService>();
        services.AddHostedService(sp => sp.GetRequiredService<PaperStockSplitService>());
        return services;
    }
}
