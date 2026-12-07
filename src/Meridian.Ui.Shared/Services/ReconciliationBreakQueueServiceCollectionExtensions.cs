using Meridian.Application.Composition;
using Meridian.Storage;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Selects the reconciliation break queue's persistence. With
/// <c>MERIDIAN_RECONCILIATION_CONNECTION_STRING</c> (or, failing that, the ledger connection string)
/// the queue uses PostgreSQL per-break rows, which several hosts can work on at once. Without one it
/// keeps the file store under the workstation data directory, in production as well: the file store
/// is the queue's existing book of record, so leaving it in place does not weaken any guard.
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

        var connectionString = configuration[ConnectionStringSetting]
            ?? configuration.GetConnectionString("MERIDIAN_LEDGER_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var options = new ReconciliationBreakQueueStoreOptions
            {
                ConnectionString = MeridianDatabaseEnvironment.NormalizeToConnectionString(connectionString),
                Schema = configuration.GetSchema(SchemaSetting, ReconciliationBreakQueueStoreOptions.DefaultSchema)
            };
            services.TryAddSingleton<IReconciliationBreakQueueRepository>(sp =>
                new PostgresReconciliationBreakQueueRepository(
                    options,
                    sp.GetRequiredService<ILogger<PostgresReconciliationBreakQueueRepository>>(),
                    sp.GetService<IReconciliationSlaPolicyProvider>(),
                    sp.GetRequiredService<IReconciliationSlaCalendarResolver>(),
                    sp.GetRequiredService<Meridian.Contracts.Operations.IPreparerAttestationReferenceClassifier>()));
            return services;
        }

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
