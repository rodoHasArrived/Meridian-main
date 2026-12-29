using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    /// <summary>
    /// Close-readiness read seams: verified source coverage for statement-backed accounts, the
    /// close-readiness subject source, the publication readiness guard and the command-center read
    /// service that consumes them.
    /// </summary>
    private static void AddCloseReadinessReadServices(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => StatementReconciliationIntakeAuthority.CoverageSourceAuthorization(
            sp.GetRequiredService<IStatementReconciliationIntakeAuthority>()));
        services.TryAddSingleton<OperationsCloseSubjectReader>();
        services.TryAddSingleton<StatementCoverageService>();
        services.TryAddSingleton<ISourceCoverageReader>(sp => sp.GetRequiredService<StatementCoverageService>());
        services.TryAddSingleton<ICloseReadinessSubjectSource, CloseReadinessSubjectSource>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFinancialCloseContributor, LedgerPeriodCloseControl>());
        services.TryAddSingleton<IOperationsReportPackAuthority, OperationsReportPackAuthority>();
        services.TryAddSingleton<IClosePublicationReadinessGuard>(sp => new ClosePublicationReadinessGuard(
            () => sp.GetService<IFinancialOperationsCommandCenterReadService>(),
            sp.GetService<IWorkstationTenantContextAccessor>(),
            () => sp.GetService<IOperationsReportPackAuthority>(),
            () => sp.GetService<IBookOfRecordGuard>()));
        services.TryAddSingleton<IFinancialOperationsCommandCenterReadService>(sp =>
            new FinancialOperationsCommandCenterReadService(
                sp.GetRequiredService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IOperationsCloseCalendarService>(),
                sp.GetService<IPrivateCapitalCloseCockpitService>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<IAccountingCloseManagementService>(),
                sp.GetService<ICloseReadinessSubjectSource>(),
                sp.GetService<IIntercompanyCloseAdvisorySource>(),
                () => sp.GetService<IBookOfRecordGuard>(),
                sp.GetService<IIntercompanyConfirmationCloseGate>(),
                sp.GetService<ISourceCoverageReader>(),
                financialChecks: sp.GetServices<IFinancialCloseContributor>()));
    }
}
