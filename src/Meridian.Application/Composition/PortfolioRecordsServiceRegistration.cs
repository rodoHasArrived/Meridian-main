using Meridian.Application.Integrations;
using Meridian.Application.Tenancy;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Contracts.Tenancy;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage;
using Meridian.Storage.FundAccounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Application.Composition;

/// <summary>Shares account authority and local migration posture across runtime and command graphs.</summary>
internal static class PortfolioRecordsServiceRegistration
{
    internal static IServiceCollection AddPortfolioRecordServices(
        this IServiceCollection services,
        CompositionConfiguration configuration)
    {
        services.TryAddSingleton(sp => new LocalTenantMigrationGate(
            sp.GetService<TenantScopeEnforcementOptions>() ?? TenantScopeEnforcementOptions.FailClosed));

        // Command discovery and ordinary cash reads also use custom account stores
        // without statement support. Resolve the capability only for a scoped bank read.
        services.TryAddSingleton<Func<IBankReconciliationStore?>>(sp =>
            () => sp.GetService<IBankReconciliationStore>() ?? sp.GetService<IFundAccountStore>() as IBankReconciliationStore);

        if (configuration.IsConfigured(FundAccountsStartup.ConnectionStringVariable))
        {
            if (configuration.UsesEnvironment)
                FundAccountsStartup.EnsureEnvironmentDefaults();
            services.TryAddSingleton(new FundAccountStoreOptions
            {
                ConnectionString = configuration.GetConnectionString(FundAccountsStartup.ConnectionStringVariable)!,
                Schema = configuration.GetSchema(FundAccountsStartup.SchemaVariable, FundAccountsStartup.DefaultSchema)
            });
            services.TryAddSingleton<IFundAccountStore, PostgresFundAccountStore>();
            services.TryAddSingleton<IFinancialSyncStore>(sp =>
                (IFinancialSyncStore)sp.GetRequiredService<IFundAccountStore>());
            services.TryAddSingleton<IStatementPublicationStore>(sp =>
                (IStatementPublicationStore)sp.GetRequiredService<IFundAccountStore>());
            services.TryAddSingleton<StatementPublicationCoordinator>();
            services.TryAddSingleton<IStatementPublicationSink>(sp => sp.GetRequiredService<StatementPublicationCoordinator>());
            services.TryAddSingleton<PostgresFundAccountService>();
            services.TryAddSingleton<IFundAccountService>(sp => sp.GetRequiredService<PostgresFundAccountService>());
            services.TryAddSingleton<IAccountManagementService>(sp => sp.GetRequiredService<PostgresFundAccountService>());
            services.TryAddSingleton<IAccountQueryService>(sp => sp.GetRequiredService<PostgresFundAccountService>());
        }
        else
        {
            services.TryAddSingleton<IFundAccountService>(sp =>
            {
                var persistencePath = Path.Combine(sp.GetRequiredService<StorageOptions>().RootPath,
                    "governance", "fund-accounts.json");
                return new TenantGuardedLocalFundAccountService(new InMemoryFundAccountService(persistencePath),
                    sp.GetRequiredService<LocalTenantMigrationGate>());
            });
            services.TryAddSingleton<IAccountManagementService>(sp =>
                (IAccountManagementService)sp.GetRequiredService<IFundAccountService>());
            services.TryAddSingleton<IAccountQueryService>(sp =>
                (IAccountQueryService)sp.GetRequiredService<IFundAccountService>());
        }

        return services;
    }
}
