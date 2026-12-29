using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.FinancialOperations.Ledger.Exchange;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    /// <summary>
    /// The staged file exchanges: holdings snapshots, account activity, open tax lots, and the profiles
    /// and receipts of journal file imports.
    /// </summary>
    private static void AddHoldingsMigrationExchangeServices(this IServiceCollection services)
    {
        services.TryAddSingleton<HoldingsMigrationService>();
        services.TryAddSingleton<AccountActivityExchangeService>();
        services.TryAddSingleton<LotExchangeService>();
        services.TryAddSingleton(sp => new JournalFileImportRegistry(
            Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "journal-file-import")));
    }
}
