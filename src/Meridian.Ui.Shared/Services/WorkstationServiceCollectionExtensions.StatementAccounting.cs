using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Accounting.MonthClose;
using Meridian.Application.Accounting.StatementTrades;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddStatementAccountingServices(this IServiceCollection services)
    {
        services.TryAddSingleton<IClassificationStore>(sp => sp.GetService<LedgerJournalStoreOptions>() is { } options
            && !string.IsNullOrWhiteSpace(options.ConnectionString) ? new PostgresClassificationStore(options) : null!);
        services.TryAddSingleton<IClassificationPopulationSource>(sp =>
            sp.GetService<IClassificationStore>() is not null && sp.GetService<ILedgerJournalStore>() is not null
                ? ActivatorUtilities.CreateInstance<ClassificationPopulationSource>(sp) : null!);
        services.TryAddSingleton<ClassificationProjectionService>(sp =>
        {
            if (sp.GetService<IClassificationPopulationSource>() is not { } source)
                return null!;
            var securityMaster = sp.GetService<ISecurityMasterQueryService>();
            var drafts = sp.GetRequiredService<IManualJournalEntryDraftStore>();
            return new(sp.GetRequiredService<ILedgerJournalStore>(), sp.GetRequiredService<IAccountingConfigurationService>(),
                drafts, source, new StatementJournalPreview(sp.GetService<IAutomatedJournalDividendPositionResolver>(),
                securityMaster is null ? null : new CorporateActionDividendEventProducer(securityMaster),
                DividendSettlementEventProducer.CreateOrNull(drafts, securityMaster)));
        });
        services.TryAddSingleton<ClassificationDraftGuard>(sp => sp.GetService<IClassificationPopulationSource>() is { } source
            ? new(source, sp.GetRequiredService<ClassificationProjectionService>(), sp.GetRequiredService<TimeProvider>()) : null!);
        services.TryAddSingleton<IStatementClassificationDraftGuard>(sp => sp.GetService<ClassificationDraftGuard>()!);
        services.TryAddSingleton<IStatementDraftIntake, StatementDraftIntake>();
        services.TryAddSingleton<IStatementReturnEvidenceReader>(sp =>
            sp.GetService<IClassificationPopulationSource>() is not null && sp.GetService<FinancialImportReader>() is not null
                && sp.GetService<Meridian.FinancialOperations.Reconciliation.Connectors.StatementHoldingEvidenceReader>() is not null
                ? ActivatorUtilities.CreateInstance<StatementReturnEvidenceReader>(sp) : null!);
        services.TryAddSingleton<StatementAccountingService>(sp => sp.GetService<IClassificationPopulationSource>() is not null
            ? ActivatorUtilities.CreateInstance<StatementAccountingService>(sp) : null!);
        // Posting trades needs a durable ledger and the Security Master; without them the route answers 501.
        services.TryAddSingleton<StatementTradeService>(sp =>
            sp.GetService<IClassificationPopulationSource>() is { } statements
            && sp.GetService<ILedgerJournalStore>() is { } journals and ILedgerPurchaseSetStore purchases and IAtomicTaxLotJournalStore sales
            && sp.GetService<ICanonicalStatementStore>() is { } imports
            && sp.GetService<IAccountQueryService>() is { } accounts
            && sp.GetService<ISecurityMasterQueryService>() is { } securities
            && sp.GetService<ISecurityResolver>() is { } resolver
            && sp.GetService<IInstrumentPositionProjectionStore>() is { } positions
                ? new StatementTradeService(journals, purchases, sales, statements, imports, accounts, securities, resolver, positions, sp.GetService<TimeProvider>())
                : null!);
        services.TryAddSingleton<ExpectedStatementService>(sp =>
            sp.GetService<IStatementRunWorkflowService>() is { } imports
            && sp.GetService<IAccountQueryService>() is { } accounts
            && sp.GetService<ILedgerBookService>() is { } books
                ? new ExpectedStatementService(sp.GetRequiredService<StatementCoverageService>(), imports, accounts, books, sp.GetService<TimeProvider>())
                : null!);
        services.TryAddSingleton<MonthCloseReadService>(sp =>
            sp.GetService<StatementTradeService>() is { } trades
            && sp.GetService<ILedgerJournalStore>() is { } journals
            && sp.GetService<IAccountQueryService>() is { } accounts
            && sp.GetService<ISecurityResolver>() is { } resolver
            && sp.GetService<ILedgerBookService>() is { } books
            && sp.GetService<IManualJournalEntryDraftStore>() is { } drafts
            && sp.GetService<IOperationsContinuityWorkflowService>() is { } workflows
                ? new MonthCloseReadService(books, accounts, drafts, workflows, sp.GetRequiredService<IFinancialOperationsCommandCenterReadService>(),
                    sp.GetRequiredService<ISourceCoverageReader>(), sp.GetServices<IFinancialCloseContributor>(), new PostedAccountOpeningReader(journals),
                    trades, new StatementAgreementService(journals, accounts, resolver), sp.GetRequiredService<ILogger<MonthCloseReadService>>(), sp.GetService<TimeProvider>())
                : null!);
        services.AddSingleton<IFinancialCloseContributor>(sp => new ClassificationCloseContributor(
            sp.GetService<IClassificationPopulationSource>(), sp.GetService<ILedgerJournalStore>(),
            sp.GetService<IManualJournalEntryDraftStore>(), sp.GetService<ICanonicalStatementStore>(),
            sp.GetService<IAcceptedFinancialPopulationReader>(), sp.GetService<IClassificationStore>() is not null,
            sp.GetRequiredService<TimeProvider>()));
    }
}
