using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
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

        // Retained investment theses. Promotion reads which versions were retired and shows the
        // theses a run was researched under; no live authorization or order admission decides on them.
        services.TryAddSingleton<IInvestmentThesisStore>(sp => new JsonlInvestmentThesisStore(ResolveConfigDataRoot(sp)));
        services.TryAddSingleton(sp => new InvestmentThesisService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IInvestmentThesisStore>(),
            sp.GetService<TimeProvider>(),
            new StrategyRetirementChecks(
                sp.GetService<IOrderManager>(),
                sp.GetService<RiskEscalationQueueService>() is { } queue ? queue.GetUnresolved : null,
                sp.GetService<StrategyLiveAuthorizationService>(),
                sp.GetService<ILedgerJournalLogFactory>(),
                sp.GetService<IStrategyIdleRunCloser>())));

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
