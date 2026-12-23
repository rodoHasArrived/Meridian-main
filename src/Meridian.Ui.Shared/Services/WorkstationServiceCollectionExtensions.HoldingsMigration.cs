using Meridian.Application.Subscriptions.HoldingsMigration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    /// <summary>
    /// The staged file exchanges: holdings snapshots, account activity, and open tax lots.
    /// </summary>
    private static void AddHoldingsMigrationExchangeServices(this IServiceCollection services)
    {
        services.TryAddSingleton<HoldingsMigrationService>();
        services.TryAddSingleton<AccountActivityExchangeService>();
        services.TryAddSingleton<LotExchangeService>();
    }
}
