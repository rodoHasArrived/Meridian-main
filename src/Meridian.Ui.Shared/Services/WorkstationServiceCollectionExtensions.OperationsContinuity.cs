using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddOperationsContinuityWorkflow(IServiceCollection services)
    {
        services.TryAddSingleton<IOperationsContinuityWorkflowService>(sp =>
            new OperationsContinuityWorkflowService(
                sp.GetRequiredService<IOperationsContinuityRepository>(),
                sp.GetRequiredService<IOperationsWorkflowAuditStore>(),
                sp.GetRequiredService<IOperationsStatusDerivationService>(),
                sp.GetService<ILedgerJournalStore>(),
                sp.GetService<IOperationsContinuityTransactionalCommitStore>(),
                sp.GetService<ISecurityMasterQueryService>(),
                closeReadinessGuard: sp.GetService<IClosePublicationReadinessGuard>(),
                revisionWorkflowAuthority: sp.GetService<ISecurityMasterRevisionWorkflowAuthority>(),
                configurationService: sp.GetService<IAccountingConfigurationService>(),
                tenancyRegistry: sp.GetService<IFundProfileTenancyRegistry>()));
    }
}
