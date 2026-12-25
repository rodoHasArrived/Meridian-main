using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddStrategyLifecycleRecordServices(IServiceCollection services)
    {
        AddGovernanceRecords(services);

        // Retained investment theses. A research record only: the promotion review shows the
        // theses a run was researched under, but no gate, live authorization or order admission
        // decides on them.
        services.TryAddSingleton<IInvestmentThesisStore>(sp => new JsonlInvestmentThesisStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new InvestmentThesisService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IInvestmentThesisStore>(),
            sp.GetService<TimeProvider>()));

        // Retirement post-mortems. Retiring an open run stops it through the lifecycle manager's
        // run-scoped stop first, which refuses when the strategy holds another run; without a
        // manager, an open run is refused rather than marked retired while trading. A live grant
        // bound to the run is revoked, with the retirement reason, before the post-mortem is kept.
        // The manager treats the run as retired from before the stop until the post-mortem is kept,
        // so no lifecycle recovery starts it again in between.
        services.TryAddSingleton<IStrategyRetirementStore>(sp => new JsonlStrategyRetirementStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp =>
        {
            var lifecycle = sp.GetService<StrategyLifecycleManager>();
            return new StrategyRetirementService(
                sp.GetRequiredService<IStrategyRepository>(),
                sp.GetRequiredService<IStrategyRetirementStore>(),
                sp.GetService<IPromotionRecordStore>(),
                sp.GetService<InvestmentThesisService>(),
                lifecycle is null ? null : (strategyId, runId, ct) => lifecycle.StopRunAsync(strategyId, runId, ct),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<StrategyRetirementService>>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<StrategyLiveAuthorizationService>(),
                lifecycle is null ? null : lifecycle.HoldRetirement);
        });

        // Cross-engine reconciliations linked to runs. The promotion review shows the latest as a
        // reproduction badge; no gate, approval or order admission reads it.
        services.TryAddSingleton<ICrossEngineReproductionStore>(sp => new JsonlCrossEngineReproductionStore(ResolveConfigDataRoot(sp)));

        // Retained deployment drafts. A draft approves, starts and reserves nothing; the promotion
        // service reads a cited draft through IDeploymentDraftPromotionEvidence. The gate is
        // resolved when a draft is read, so neither service is constructed from the other.
        services.TryAddSingleton<IStrategyDeploymentDraftStore>(sp => new JsonlStrategyDeploymentDraftStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyDeploymentDraftService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IStrategyDeploymentDraftStore>(),
            sp.GetService<IPromotionRecordStore>(),
            async (run, scope, ct) =>
            {
                if (sp.GetService<PromotionService>() is not { } promotion)
                    return null;
                var evaluation = await promotion.EvaluateAsync(run.RunId, scope, criteria: null, ct).ConfigureAwait(false);
                return evaluation.Found
                    ? new DeploymentDraftGateReading(evaluation.IsEligible, evaluation.Reason, evaluation.BlockingReasons ?? [])
                    : null;
            },
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IDeploymentDraftPromotionEvidence>(sp => sp.GetRequiredService<StrategyDeploymentDraftService>());

        // What running strategies had done at each day close. The trading engine writes it and the
        // monitoring reading reads it; order checks, promotions and ledgers do not.
        services.TryAddSingleton<IStrategyRunObservationStore>(sp => new JsonlStrategyRunObservationStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new StrategyRunMonitoringService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IStrategyRunObservationStore>(),
            sp.GetService<StrategyDeploymentDraftService>(),
            sp.GetService<IStrategyRunActivitySource>(),
            sp.GetService<TimeProvider>()));
    }
}
