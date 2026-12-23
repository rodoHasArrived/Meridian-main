using System;
using System.IO;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Wpf.Features.Accounting;

/// <summary>
/// Composes the shared source-coverage stack for the desktop close lane, mirroring
/// <c>WorkstationServiceCollectionExtensions</c>: the file-backed statement reconciliation stores, the
/// statement intake authority that binds a declared source to its accounting scope, and
/// <see cref="StatementCoverageService"/> as the <see cref="ISourceCoverageReader"/> that close
/// readiness consults. Every store reads the data root the server's <c>StorageOptions</c> is built from,
/// so the desktop evaluates the same retained declarations, imports and dispositions instead of a fork.
/// All registrations are first-wins, so a host or test that composes its own seam keeps it.
/// </summary>
internal static class DesktopSourceCoverageRegistration
{
    public static IServiceCollection AddDesktopSourceCoverage(
        this IServiceCollection services, Func<IServiceProvider, string> resolveDataRoot)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolveDataRoot);

        services.AddStatementReconciliationServices(resolveDataRoot);
        // Same dependencies as the workstation host. A desktop without a seam the authority needs (for
        // example the server-owned ledger book service) fails the binding closed, so coverage reports
        // the source as unbound rather than complete.
        services.TryAddSingleton<IStatementReconciliationIntakeAuthority>(sp =>
            new StatementReconciliationIntakeAuthority(
                sp.GetService<IAccountQueryService>(),
                sp.GetService<IFundProfileTenancyRegistry>(),
                sp.GetService<ILedgerBookService>(),
                sp.GetService<IOperationsContinuityWorkflowService>(),
                sp.GetService<IStatementRunWorkflowService>(),
                sp.GetService<Meridian.Contracts.Reconciliation.IReconciliationApiService>(),
                sp.GetService<IReconciliationBreakQueueRepository>(),
                sp.GetRequiredService<Meridian.DataIntegration.Reconciliation.ICanonicalStatementStore>(),
                sp.GetRequiredService<Meridian.DataIntegration.Reconciliation.IStatementRunMatchArtifactStore>(),
                sp.GetRequiredService<IStatementRunRecoveryRepository>()));
        services.TryAddSingleton(sp => StatementReconciliationIntakeAuthority.CoverageSourceAuthorization(
            sp.GetRequiredService<IStatementReconciliationIntakeAuthority>()));
        services.TryAddSingleton<StatementCoverageService>();
        services.TryAddSingleton<ISourceCoverageReader>(sp => sp.GetRequiredService<StatementCoverageService>());
        return services;
    }

    /// <summary>
    /// The desktop's configured data root. Startup primes <see cref="Meridian.Wpf.Services.ConfigService"/> before the
    /// host is built; compositions without it (standalone module tests) use the default local root.
    /// </summary>
    public static string ResolveConfiguredDataRoot(IServiceProvider services)
        => services.GetService<Meridian.Wpf.Services.ConfigService>()?.ConfiguredDataRoot
           ?? Path.Combine(
               Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
               "Meridian",
               "Data");
}
