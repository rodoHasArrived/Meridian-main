using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// The host owns the durable projection and the optional fallback. The module supplies
/// calculated schedules only. Security Master validation and ledger authority stay upstream.
/// </summary>
internal static class BondInstrumentRegistration
{
    internal static void AddProjectionStore(IServiceCollection services)
    {
        services.AddSingleton<IBondReferenceProjectionStore, PostgresBondReferenceProjectionStore>();
    }

    internal static void AddReference(IServiceCollection services)
    {
        services.AddSingleton<IBondReferenceService, BondProjectionService>();
    }

    internal static void AddCalculation(IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInstrumentProjectionModule, BondInstrumentModule>());
        services.TryAddSingleton<FileBondExerciseNoticeStore>();
        services.TryAddSingleton<Meridian.Contracts.CashFlows.IBondExerciseNoticeStore>(sp => sp.GetRequiredService<FileBondExerciseNoticeStore>());
        services.TryAddSingleton<Meridian.Contracts.CashFlows.IExerciseNoticeVerifier>(sp => sp.GetRequiredService<FileBondExerciseNoticeStore>());
    }

    internal static void AddDefaults(IServiceCollection services)
    {
        services.TryAddSingleton<IBondReferenceService, NullBondReferenceService>();
        // Opt-in per request (independentCheck=true); never changes or blocks the Meridian figures.
        services.TryAddSingleton<IBondPricingIndependentCheck, Meridian.Instruments.FixedIncome.Verification.QlNetBondPricingCheck>();
        services.TryAddSingleton<IBondScheduleIndependentCheck, Meridian.Instruments.FixedIncome.Verification.QlNetBondScheduleCheck>();
        services.TryAddSingleton<IBondAnalyticsService, BondAnalyticsService>();
        services.TryAddSingleton<IBondObservedFixingStore, FileBondObservedFixingStore>();
        services.TryAddSingleton<IBondSettlementConsiderationService, BondSettlementConsiderationService>();
        services.TryAddSingleton<FileBondCalculationPolicy>(sp => new FileBondCalculationPolicy(
            Path.Combine(sp.GetRequiredService<StorageOptions>().RootPath, "bonds", "cutover.json"),
            sp.GetService<IBusinessDayCalendarSource>()));
        services.TryAddSingleton<IBondCalculationPolicy>(sp => sp.GetRequiredService<FileBondCalculationPolicy>());
        services.TryAddSingleton<ISecurityCashFlowReceiptStore>(sp => new FileSecurityCashFlowReceiptStore(
            Path.Combine(sp.GetRequiredService<StorageOptions>().RootPath, "bonds", "calculations")));
        services.TryAddSingleton<IBondMigrationService>(sp =>
            sp.GetService<ISecurityMasterStore>() is { } store
                ? new BondMigrationService(store, sp.GetRequiredService<ISecurityMasterCashFlowService>(),
                    sp.GetRequiredService<FileBondCalculationPolicy>(), sp.GetService<IBusinessDayCalendarSource>())
                : new UnavailableBondMigrationService());
    }
}
