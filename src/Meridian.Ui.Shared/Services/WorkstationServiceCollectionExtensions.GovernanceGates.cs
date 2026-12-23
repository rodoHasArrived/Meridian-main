using Meridian.Application.UI;
using Meridian.Execution.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public static partial class WorkstationServiceCollectionExtensions
{
    private static void AddGovernanceRecords(IServiceCollection services)
    {
        // Walk-forward reports the live promotion gate resolves by id; every figure is derived server-side.
        services.TryAddSingleton<IWalkForwardReportStore>(sp => new JsonlWalkForwardReportStore(
            ResolveConfigDataRoot(sp), sp.GetService<ILogger<JsonlWalkForwardReportStore>>()));
        services.TryAddSingleton(sp => new WalkForwardReportService(
            sp.GetRequiredService<IStrategyRepository>(),
            sp.GetRequiredService<IWalkForwardReportStore>(),
            sp.GetService<TimeProvider>()));
        // Broker reconciliation reports the hosted check retains for each account.
        services.TryAddSingleton<IReconciliationReportStore>(sp =>
            new JsonlReconciliationReportStore(ResolveConfigDataRoot(sp)));
    }

    /// <summary>
    /// The limit rules approve when unset. On a live gateway that must not read as a pass, so the
    /// limits live trading depends on are required here.
    /// </summary>
    private static Meridian.Risk.Rules.RequiredLiveLimitsRule CreateRequiredLiveLimitsRule(
        IServiceProvider sp, RiskRuleRuntimeService runtime) => new(
            () => IsLiveExecution(sp),
            () => runtime.GetInactiveControls()
                .Where(static control => control.RequiredForLive)
                .Select(static control => control.RuleName)
                .ToArray(),
            runtime.IsConfirmedReduction,
            sp.GetRequiredService<ILogger<Meridian.Risk.Rules.RequiredLiveLimitsRule>>());

    /// <summary>
    /// The mode the order manager resolves: the gateway's own statement, else the configured gateway.
    /// </summary>
    private static bool IsLiveExecution(IServiceProvider services)
    {
        var gateway = services.GetService<Meridian.Execution.Sdk.IExecutionGateway>();
        var mode = gateway is Meridian.Execution.Sdk.IExecutionGatewayModeProvider provider
            ? provider.ExecutionMode
            : Meridian.Execution.Sdk.BrokerageOrderPlacementGate.ResolveExecutionMode(
                services.GetService<Meridian.Execution.Sdk.BrokerageConfiguration>(), gateway?.GatewayId);
        return mode == Meridian.Execution.Sdk.ExecutionMode.Live;
    }

    private static string ResolveWorkstationDataDirectory(IServiceProvider services)
        => Path.Combine(ResolveConfigDataRoot(services), "workstation");
}
