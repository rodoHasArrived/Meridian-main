using Meridian.Application.Composition;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage;
using Meridian.Storage.Reconciliation;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Selects the reconciliation break queue's persistence. With
/// <c>MERIDIAN_RECONCILIATION_CONNECTION_STRING</c> the queue uses PostgreSQL per-break rows, which
/// several hosts can work on at once. Without it the queue keeps the file store under the workstation
/// data directory, in production as well: the file store is the queue's existing book of record. The
/// ledger connection string is deliberately not a fallback: existing file casework is not imported,
/// so switching stores must be an explicit operator decision rather than a side effect.
/// </summary>
public static class ReconciliationBreakQueueServiceCollectionExtensions
{
    public const string ConnectionStringSetting = "MERIDIAN_RECONCILIATION_CONNECTION_STRING";
    public const string SchemaSetting = "MERIDIAN_RECONCILIATION_SCHEMA";

    public static IServiceCollection AddReconciliationBreakQueueStorage(
        this IServiceCollection services,
        CompositionConfiguration configuration,
        Func<IServiceProvider, string> resolveDataDirectory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(resolveDataDirectory);

        services.TryAddSingleton<FinancialImportReader>();
        services.TryAddSingleton<IAcceptedFinancialPopulationReader>(sp => sp.GetRequiredService<FinancialImportReader>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFinancialCloseContributor, FinancialImportReader>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFinancialCloseContributor, StatementContinuityCheck>());

        var connectionString = configuration[ConnectionStringSetting];
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var options = new ReconciliationBreakQueueStoreOptions
            {
                ConnectionString = MeridianDatabaseEnvironment.NormalizeToConnectionString(connectionString),
                Schema = configuration.GetSchema(SchemaSetting, ReconciliationBreakQueueStoreOptions.DefaultSchema)
            };
            services.TryAddSingleton<IFinancialImportStore>(_ =>
                new PostgresFinancialImportStore(options.ConnectionString, options.Schema));
            services.TryAddSingleton<IReconciliationBreakQueueRepository>(sp =>
                new PostgresReconciliationBreakQueueRepository(
                    options,
                    sp.GetRequiredService<ILogger<PostgresReconciliationBreakQueueRepository>>(),
                    sp.GetService<IReconciliationSlaPolicyProvider>(),
                    sp.GetRequiredService<IReconciliationSlaCalendarResolver>(),
                    sp.GetRequiredService<Meridian.Contracts.Operations.IPreparerAttestationReferenceClassifier>()));
            return services;
        }

        services.TryAddSingleton<IFinancialImportStore>(sp => new FileFinancialImportStore(resolveDataDirectory(sp)));
        services.TryAddSingleton<IReconciliationBreakQueueRepository>(sp =>
            new FileReconciliationBreakQueueRepository(
                resolveDataDirectory(sp),
                sp.GetRequiredService<ILogger<FileReconciliationBreakQueueRepository>>(),
                sp.GetService<IReconciliationSlaPolicyProvider>(),
                slaCalendarResolver: sp.GetRequiredService<IReconciliationSlaCalendarResolver>(),
                preparerAttestationReferences: sp.GetRequiredService<Meridian.Contracts.Operations.IPreparerAttestationReferenceClassifier>()));
        return services;
    }
}
