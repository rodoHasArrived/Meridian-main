using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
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
        // Opening books needs a durable ledger; without one the route answers 501.
        services.TryAddSingleton<AccountOpeningService>(sp =>
            sp.GetService<ILedgerJournalStore>() is { } journals and ILedgerAccountOpeningStore openings
            && sp.GetService<IAccountQueryService>() is { } accounts
            && sp.GetService<ISecurityMasterQueryService>() is { } securities
            && sp.GetService<ISecurityResolver>() is { } resolver
            && sp.GetService<IInstrumentPositionProjectionStore>() is { } positions
                ? new AccountOpeningService(journals, openings, accounts, sp.GetRequiredService<LotExchangeService>(),
                    securities, resolver, positions, sp.GetService<TimeProvider>())
                : null!);
        services.TryAddSingleton(sp => new JournalFileImportRegistry(
            Path.Combine(ResolveWorkstationDataDirectory(sp), "accounting", "journal-file-import")));
    }
}
