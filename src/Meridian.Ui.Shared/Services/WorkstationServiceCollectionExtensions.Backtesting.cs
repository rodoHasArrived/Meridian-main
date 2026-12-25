using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Interfaces;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services.CoveredCall;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddCoveredCallBacktestServices(this IServiceCollection services)
    {
        services.AddOptions<CoveredCallBacktestOptions>()
            .BindConfiguration(CoveredCallBacktestOptions.SectionName);

        services.TryAddSingleton<ICoveredCallChainProviderFactory, CoveredCallChainProviderFactory>();

        // The engine factory and preflight service now compose from the Backtesting module itself
        // rather than being assembled here. Registration is identical: AddMeridianBacktesting uses
        // TryAdd throughout, and ContractSecurityMasterQueryService is a using alias for the same
        // ISecurityMasterQueryService the extension resolves.
        services.AddMeridianBacktesting();

        services.AddMeridianStrategyBuilder(ResolveConfigDataRoot, sp =>
        {
            var accessor = sp.GetRequiredService<IWorkstationTenantContextAccessor>();
            return accessor.TryGetCurrent(out var scope) && !string.IsNullOrWhiteSpace(scope.TenantId)
                && !string.IsNullOrWhiteSpace(scope.CompanyId) ? (scope.TenantId, scope.CompanyId) : null;
        }).AddMeridianStrategyBuilderDiscoveryMonitor().AddMeridianStrategyBuilderStudyRuns();
        services.AddHostedService<Meridian.Instruments.FixedIncome.BondOpportunityMonitorHostedService>();

        services.TryAddSingleton<CoveredCallBacktestService>(sp => new CoveredCallBacktestService(
            engineFactory: sp.GetRequiredService<Func<BacktestRequest, BacktestEngine>>(),
            chainFactory: sp.GetRequiredService<ICoveredCallChainProviderFactory>(),
            runRepository: sp.GetRequiredService<IStrategyRepository>(),
            options: sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<CoveredCallBacktestOptions>>(),
            resultCache: sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            loggerFactory: sp.GetRequiredService<ILoggerFactory>(),
            evidenceArtifactStore: sp.GetRequiredService<IEvidenceArtifactStore>(),
            strategyArtifacts: sp.GetRequiredService<Meridian.Strategies.Artifacts.StrategyArtifactRegistry>()));
        services.TryAddSingleton<ICoveredCallBacktestService>(sp => sp.GetRequiredService<CoveredCallBacktestService>());
        services.AddHostedService(sp => sp.GetRequiredService<CoveredCallBacktestService>());
    }
}
