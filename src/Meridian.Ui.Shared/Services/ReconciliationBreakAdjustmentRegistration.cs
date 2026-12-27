using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Host composition for <see cref="ReconciliationBreakAdjustmentService"/>: binds the domain
/// service to this host's trusted workbench save and its authoritative casework handoff.
/// </summary>
public static class ReconciliationBreakAdjustmentRegistration
{
    public static IServiceCollection AddReconciliationBreakAdjustment(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => new BankJournalReviewAdapter(
            sp.GetService<IStatementRunWorkflowService>(),
            sp.GetService<IStatementReconciliationIntakeAuthority>(),
            sp.GetService<IAccountingConfigurationService>(),
            sp.GetService<IReconciliationBreakQueueRepository>(),
            sp.GetService<IAccountQueryService>() ?? sp.GetService<IFundAccountService>() as IAccountQueryService,
            sp.GetService<IPrivateCapitalStore>(),
            WorkstationServiceCollectionExtensions.FindPrivateCapitalBankStore(sp),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILedgerJournalStore>()));
        services.TryAddSingleton(sp =>
        {
            var workbench = sp.GetRequiredService<IManualJournalEntryWorkbenchService>();
            var bank = sp.GetRequiredService<BankJournalReviewAdapter>();
            var casework = sp.GetService<IStatementReconciliationCaseworkHandoffService>();
            return new ReconciliationBreakAdjustmentService(
                sp.GetRequiredService<IReconciliationBreakQueueRepository>(),
                sp.GetRequiredService<IManualJournalEntryDraftStore>(),
                // Only the trusted automated-intake save may state the server-retained break link.
                workbench is ManualJournalEntryWorkbenchService trusted
                    ? trusted.SaveAutomatedDraftAsync
                    : workbench.SaveDraftAsync,
                casework is null ? null : casework.ApplyAsync,
                bank.ReviewProposalAsync,
                bank.PrepareSettlementAsync);
        });
        return services;
    }
}
