using Meridian.FinancialOperations.Banking;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.PortfolioRecords.PrivateCapital;
using Meridian.Storage;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static class PrivateCapitalRecordServiceCollectionExtensions
{
    /// <summary>Uses the existing account database or durable, partitioned local record authority.</summary>
    public static IServiceCollection AddPrivateCapitalRecords(this IServiceCollection services)
    {
        services.TryAddSingleton<IPrivateCapitalRecordStore>(provider =>
            provider.GetService<FundAccountStoreOptions>() is { ConnectionString.Length: > 0 } options
                ? new PostgresPrivateCapitalRecordStore(options)
                : new FilePrivateCapitalRecordStore(provider.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<IPrivateCapitalRecordAuthority, PrivateCapitalRecordAuthority>();
        services.TryAddSingleton<PrivateCapitalRecordService>();
        // Private valuations share the partition; their documents live in the evidence vault.
        services.TryAddSingleton<IPrivateAssetValuationDocuments, Evidence.PrivateAssetValuationDocuments>();
        services.TryAddSingleton(provider => new PrivateAssetValuationService(provider.GetRequiredService<IPrivateCapitalRecordStore>(),
            provider.GetRequiredService<IPrivateAssetValuationDocuments>(), provider.GetService<TimeProvider>()));
        // Unit registers share the append-only partition; the ledger is optional and only read to tie out.
        services.TryAddSingleton(provider => new FundUnitRegisterService(provider.GetRequiredService<IPrivateCapitalRecordStore>(),
            provider.GetService<ILedgerJournalStore>(), provider.GetService<TimeProvider>()));
        services.TryAddSingleton(provider => new Meridian.FinancialOperations.FundAdministration.FundNavReviewService(provider.GetService<ILedgerJournalStore>()));
        services.TryAddSingleton(provider => new FundCapitalLiquidityService(provider.GetRequiredService<FundUnitRegisterService>(),
            provider.GetService<Meridian.Ledger.IPrivateCapitalStore>()));
        // Outside borrowing is retained in the same append-only partition; it never reaches the ledger.
        services.TryAddSingleton(provider => new ExternalLiabilityService(
            provider.GetRequiredService<IPrivateCapitalRecordStore>(), provider.GetService<TimeProvider>()));
        return services;
    }
}
