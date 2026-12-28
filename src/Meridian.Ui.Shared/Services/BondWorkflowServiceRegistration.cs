using Meridian.Application.FixedIncome;
using Meridian.Application.Integrations;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments.FixedIncome;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Infrastructure.Adapters.OpenFigi;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage;
using Meridian.Storage.FixedIncome;
using Meridian.Storage.SecurityMaster;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

internal static class BondWorkflowServiceRegistration
{
    internal static void AddBondWorkflowServices(this IServiceCollection services)
    {
        services.TryAddSingleton<IBondMarketDataStore>(sp =>
            new FileBondMarketDataStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<IBondMarketDataService, BondMarketDataService>();
        services.TryAddSingleton(sp => new BondMarketCsvImportService(sp.GetRequiredService<IBondMarketDataService>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IBondProviderResponseStore>(sp =>
            new FileBondProviderResponseStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<OpenFigiClient>();
        services.TryAddSingleton<FredHistoricalDataProvider>();
        services.TryAddSingleton<BondProviderIntakeService>();
        // The delegate reads the current AsyncLocal request on every call; no tenant is captured in a singleton.
        services.TryAddSingleton<BondMarketWorkflowObservationSource>(sp => new(
            sp.GetRequiredService<IBondMarketDataService>(),
            () => sp.GetRequiredService<IWorkstationTenantContextAccessor>() is var request && request.TryGetCurrent(out _)
                ? request.GetRequired().TenantId!
                // Out of request, only the tenant a background job declared it is acting for; otherwise this throws.
                : FundScopeTenantAuthority.CurrentTenantId ?? request.GetRequired().TenantId!));
        services.TryAddSingleton<IBondWorkflowObservationSource>(sp => sp.GetRequiredService<BondMarketWorkflowObservationSource>());
        services.TryAddSingleton<IBondWorkflowQuoteSource>(sp => sp.GetRequiredService<BondMarketWorkflowObservationSource>());
        services.TryAddSingleton<IBondWorkflowService, BondWorkflowService>();
        // A reporting-only host can read securities without an account authority. Resolve the
        // default lazily so late account registrations and explicit holdings providers still work.
        services.TryAddSingleton<IAccountBondHoldingsSource>(sp =>
            sp.GetService<IAccountQueryService>() is { } accounts ? new AccountBondHoldingsSource(accounts) : null!);
        services.TryAddSingleton<BondHoldingImportService>();
        services.TryAddSingleton<IBondMonitoringStore>(sp => new BondMonitoringFileStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<IBondMonitoringService, BondMonitoringService>();
        services.TryAddSingleton<IAccountBondIncomePlanningService, AccountBondIncomePlanningService>();
        services.TryAddSingleton<IBondComparisonService, BondComparisonService>();
        services.TryAddSingleton<IBondPortfolioRiskService, BondPortfolioRiskService>();
        services.TryAddSingleton<IAssetLiabilityAnalysisService, AssetLiabilityAnalysisService>();
        services.TryAddSingleton<IAssetLiabilityAlternativeService, AssetLiabilityAlternativeService>();
        services.TryAddScoped<LiabilityFinancingCheckService>(sp => new(sp));
        // Dedicated funding proposals solve on the governed HiGHS seam; a missing native runtime reports SolverUnavailable.
        services.TryAddSingleton<IAssetLiabilityDedicationService>(sp => new AssetLiabilityDedicationService(
            sp.GetRequiredService<IBondPortfolioRiskService>(), sp.GetRequiredService<IBondWorkflowService>(),
            Meridian.Optimization.OptimizationEngine.CreateDefault(), sp.GetService<IBondReferenceService>()));
        services.TryAddSingleton(sp => new AssetLiabilityScenarioMatchingService(
            sp.GetRequiredService<IBondAnalyticsService>(), Meridian.Optimization.OptimizationEngine.CreateDefault(),
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IBondScreeningService, BondScreeningService>();
        services.TryAddSingleton<IBondOpportunityService, BondOpportunityService>();
        services.TryAddSingleton<IBondOpportunityStudyStore>(sp =>
            new FileBondOpportunityStudyStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<IBondOpportunityMonitorStore>(sp =>
            new FileBondOpportunityMonitorStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<BondOpportunityMonitorService>();
        services.TryAddSingleton<IBondHoldingsOverlapService>(sp => new BondHoldingsOverlapService(
            sp.GetRequiredService<IBondReferenceService>(), sp.GetService<IAccountBondHoldingsSource>()));
        services.TryAddSingleton<IBondPerformanceTransactionPopulationStore>(sp =>
            new FileBondPerformanceTransactionStore(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<BondPerformanceTransactionSource>();
        services.TryAddSingleton<IBondPerformanceTransactionSource>(sp => sp.GetRequiredService<BondPerformanceTransactionSource>());
        services.TryAddSingleton<IBondPerformanceSourceVerifier, BondPerformanceSourceVerifier>();
        services.TryAddSingleton<IBondCouponRecognitionEvidenceVerifier, BondCouponRecognitionEvidenceVerifier>();
        services.TryAddSingleton<IBondIncomePreparationEvidenceStore>(sp =>
            new FileBondIncomePreparationEvidenceStore(Path.Combine(sp.GetRequiredService<StorageOptions>().RootPath,
                "bond-income", "prepared-evidence")));
        services.TryAddSingleton<IBondPerformanceService, BondPerformanceService>();
        services.TryAddSingleton<BondWorkspaceSnapshotStore>(sp => new(sp.GetRequiredService<StorageOptions>().RootPath));
        services.TryAddSingleton<BondWorkflowConnectionReadinessService>();
        services.TryAddSingleton<BondCollectionCaseworkProjection>();
        if (services.Any(descriptor => descriptor.ServiceType == typeof(ILedgerJournalStore))
            && services.Any(descriptor => descriptor.ServiceType == typeof(ISecurityMasterStore))
            && services.Any(descriptor => descriptor.ServiceType == typeof(Meridian.Storage.AssetOperations.IInstrumentPositionProjectionStore))
            && services.Any(descriptor => descriptor.ServiceType == typeof(IAccountingPolicyService)))
        {
            services.TryAddSingleton<IBondIncomeService, BondIncomeService>();
            services.TryAddSingleton<BondIncomePreparationService>(sp =>
                sp.GetService<IAssetAccountingEventSpineService>() is { } spine
                    ? new BondIncomePreparationService(sp.GetRequiredService<IBondIncomeService>(),
                        sp.GetRequiredService<ILedgerJournalStore>(),
                        sp.GetRequiredService<Meridian.Storage.AssetOperations.IInstrumentPositionProjectionStore>(),
                        sp.GetRequiredService<IAccountingPolicyService>(), spine,
                        sp.GetRequiredService<IBondIncomePreparationEvidenceStore>()) : null!);
            services.TryAddSingleton<IBondIncomePreparationService>(sp => sp.GetService<BondIncomePreparationService>()!);
        }
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IBondCouponRecognitionStore))
            && services.Any(descriptor => descriptor.ServiceType == typeof(IBondIncomeService)))
            services.TryAddSingleton<IBondCouponRecognitionService, BondCouponRecognitionService>();
    }
}
