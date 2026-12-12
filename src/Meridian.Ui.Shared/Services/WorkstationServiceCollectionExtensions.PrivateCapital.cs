using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddPrivateCapitalWorkstationServices(this IServiceCollection services)
    {
        services.TryAddSingleton<CapitalPostingWorkpaperService>(sp =>
            sp.GetService<ILedgerJournalStore>() is { } journals
                ? new CapitalPostingWorkpaperService(sp.GetRequiredService<IManualJournalEntryDraftStore>(), journals)
                : null!);
        services.TryAddSingleton<PrivateCapitalLifecycleService>(sp =>
            sp.GetService<IPrivateCapitalStore>() is { } store
                ? new PrivateCapitalLifecycleService(store, sp.GetRequiredService<TimeProvider>()) : null!);
        services.TryAddSingleton<PrivateCapitalBankObservationService>(sp =>
        {
            var ledger = sp.GetService<LedgerJournalStoreOptions>();
            var banking = sp.GetService<Meridian.Storage.Banking.BankingStoreOptions>();
            var vault = sp.GetService<Meridian.Ui.Shared.Evidence.IEvidenceArtifactStore>();
            if (ledger is null || banking is null || vault is null
                || sp.GetService<Meridian.Storage.Banking.IBankingStore>() is not Meridian.Storage.Banking.PostgresBankingStore store)
                return null!;
            // A different banking database cannot participate in the final journal/source lock.
            var ledgerConnection = new Npgsql.NpgsqlConnectionStringBuilder(ledger.ConnectionString);
            var bankConnection = new Npgsql.NpgsqlConnectionStringBuilder(banking.ConnectionString);
            if (!string.Equals(ledgerConnection.Host, bankConnection.Host, StringComparison.OrdinalIgnoreCase)
                || ledgerConnection.Port != bankConnection.Port
                || !string.Equals(ledgerConnection.Database, bankConnection.Database, StringComparison.Ordinal)
                || !string.Equals(ledger.PrivateCapitalBankingSchema, banking.Schema, StringComparison.Ordinal))
                return null!;
            return new PrivateCapitalBankObservationService(vault, store, sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton<CapitalCallNoticeSourceValidator>(sp =>
            sp.GetService<IPrivateCapitalStore>() is { } store
                ? new CapitalCallNoticeSourceValidator(store,
                    sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()?
                        .GetSection("PrivateCapital:NoticeRecipients")
                        .Get<CapitalCallNoticeRecipientBinding[]>()) : null!);
        services.TryAddSingleton<CapitalCallNoticeReportingService>(sp =>
            sp.GetService<CapitalCallNoticeSourceValidator>() is { } source &&
            sp.GetService<ILedgerJournalStore>() is { } journals &&
            sp.GetService<ReportingRunCommandService>() is { } reporting
                ? new CapitalCallNoticeReportingService(source, journals, reporting,
                    sp.GetService<Meridian.Reporting.IReportingRunStore>(),
                    sp.GetService<Meridian.Reporting.IReportingGovernanceRepository>(),
                    sp.GetService<Meridian.Reporting.IReportingDeliveryStore>(),
                    sp.GetService<IReportingAuthoritativeSource>(),
                    sp.GetService<Meridian.Reporting.IReportingReconciliationEvidenceRetentionStore>()) : null!);
    }
}
