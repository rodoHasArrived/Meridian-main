using Meridian.Domain.Collectors;
using Meridian.Execution.Adapters;
using Meridian.Execution.Models;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Risk.Rules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Execution.PreTradeRisk;

/// <summary>
/// Composes the enforced pre-trade risk path without any UI assembly: the exposure feed, the
/// governed-approval queue, the on-trip kill switch and the <see cref="IRiskValidator"/> the OMS
/// invokes before routing an order.
/// </summary>
public static class PreTradeRiskServiceCollectionExtensions
{
    /// <summary>
    /// Registers the pre-trade risk rules and the services they read. Every registration is a
    /// <c>TryAdd</c>, so a host may pre-register any of them.
    /// <para>
    /// The host supplies the seams: <see cref="IPreTradeRiskLimits"/> (required by the validator),
    /// <see cref="IExposurePositionSource"/> (required by the exposure feed),
    /// <see cref="IDailyPnlSource"/> with <see cref="DailyLossLimitOptions"/> (required by the
    /// daily loss rule), and optionally the portfolio state, collectors, operator controls and
    /// position tracker.
    /// </para>
    /// <para>
    /// <see cref="IBrokerageExposureSource"/> is required whenever the composed
    /// <see cref="IExecutionGateway"/> is an <see cref="IBrokerageGateway"/>. Without it the
    /// composition fails closed: every order is rejected with <c>BROKER_PORTFOLIO_BLOCKED</c>
    /// instead of being measured against local projections. Its only implementation today is the
    /// workstation's brokerage portfolio synchronization in Meridian.Ui.Shared, so a headless host
    /// can compose live brokerage routing only by supplying its own source.
    /// </para>
    /// </summary>
    public static IServiceCollection AddPreTradeRiskRules(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Exposure feed for the portfolio-aware rules: sourced from the host's position source,
        // which on the workstation is the aggregation service the Portfolio workspace reports, so
        // enforcement and display agree.
        services.TryAddSingleton<IPortfolioExposureProvider>(sp =>
            new AggregatePortfolioExposureProvider(
                sp.GetRequiredService<IExposurePositionSource>(),
                sp.GetService<IPortfolioState>(),
                sp.GetService<PortfolioRegistry>(),
                sp.GetService<QuoteCollector>(),
                sp.GetService<TradeDataCollector>(),
                // Lazy accessor, not a constructor dependency: the OMS depends on the risk
                // validator that consumes this provider, so resolving it eagerly would
                // close a DI cycle. Working orders still reserve their exposure.
                orderManagerAccessor: sp.GetService<IOrderManager>,
                // The stop-trigger reference is read from the matcher's own observation rather
                // than rebuilt from the collectors, so the guard that refuses wrong-side stops and
                // the engine that fires them cannot disagree about what a stop triggers on. Lazy
                // for the same DI-cycle reason as the order manager above.
                liveFeedAccessor: sp.GetService<ILiveFeedAdapter>,
                // Only a paper composition may use the matcher's unfiltered observation for stop
                // triggers. Against a live broker no matcher decides the fill, and the feed cache
                // keeps prints indefinitely, so preferring a print there can measure a trigger
                // against a price the market left hours ago.
                // The OMS routes through IExecutionGateway; IOrderGateway is only a read-only view.
                paperMatchingIsAuthoritative: () =>
                    sp.GetService<IExecutionGateway>() is PaperTradingGateway,
                // A brokerage gateway makes broker holdings the exposure authority. Without a
                // host-supplied synchronization source the broker evidence is missing, so the
                // snapshot must say so and block rather than fall back to local projections,
                // which would turn the broker buying-power and entitlement gates into passes.
                livePortfolioAccessor: () => ResolveBrokerageExposureSource(sp),
                // The same freshness window the paper gateways match under, built from the same
                // options instance, so the guard drops exactly the observations the matcher drops.
                paperObservationFreshness: PaperObservationFreshnessPolicy.From(
                    sp.GetService<PaperTradingGatewayOptions>())));
        // Governed-approval queue for escalated orders (severity outcome: Escalate parks).
        // Queue transitions persist atomically so parked approvals survive restarts.
        services.TryAddSingleton<RiskEscalationQueueService>(sp => new RiskEscalationQueueService(
            sp.GetRequiredService<ILogger<RiskEscalationQueueService>>(),
            sp.GetService<ExecutionAuditTrailService>(),
            sp.GetService<RiskEscalationQueueOptions>()));
        services.TryAddSingleton<IRiskEscalationQueue>(sp =>
            sp.GetRequiredService<RiskEscalationQueueService>());
        // On-trip kill switch: when a Critical rule trips the circuit breaker automatically,
        // the same cancel-all sweep the operator breaker endpoint performs must empty the open
        // book — a halt that only blocks new submissions leaves resting orders filling. The
        // order manager is reached through a lazy accessor, not a constructor dependency: the
        // OMS depends on the risk validator that holds this handler, so resolving it eagerly
        // would close a DI cycle (same pattern as orderManagerAccessor above).
        services.TryAddSingleton<ICircuitBreakerTripHandler>(sp =>
            new KillSwitchSweepTripHandler(
                orderManagerAccessor: sp.GetService<IOrderManager>,
                logger: sp.GetRequiredService<ILogger<KillSwitchSweepTripHandler>>(),
                auditTrail: sp.GetService<ExecutionAuditTrailService>()));
        // Enforced pre-trade risk path: Meridian.Risk's CompositeRiskValidator is the
        // IRiskValidator the OMS invokes before routing an order, composed of the operator-tuned
        // guardrails (thresholds sourced live from the host's IPreTradeRiskLimits and the operator
        // controls, so the dashboard and the enforcement can never disagree) plus any additional
        // IRiskRule registrations a host contributes. Rules run in registration order: drawdown
        // circuit breaker, daily loss limit, order-rate throttle, the position-limit back-stop (position
        // limits are also enforced upstream by the operator-controls gate with its
        // manual-override semantics), then the portfolio-aware gross-exposure,
        // symbol-concentration, and order-notional rules fed from the aggregate portfolio.
        // Severities map to real outcomes: Warning flags, Error rejects, Escalate parks the
        // order in the governed-approval queue, Critical also trips the execution circuit breaker.
        services.TryAddSingleton<IRiskValidator>(sp =>
        {
            var rules = CreateRules(sp, out var operatorControls);
            return new CompositeRiskValidator(
                rules,
                sp.GetRequiredService<ILogger<CompositeRiskValidator>>(),
                operatorControls,
                sp.GetService<RiskEscalationQueueService>(),
                // Safe to resolve here: the handler defers its own IOrderManager lookup to trip
                // time, so constructing it does not re-enter the OMS -> validator DI chain.
                tripHandler: sp.GetService<ICircuitBreakerTripHandler>());
        });

        return services;
    }

    /// <summary>
    /// The enforced rule set, resolved in the same order the workstation composition always used,
    /// so a resolution failure surfaces from the same dependency it always did.
    /// </summary>
    private static List<IRiskRule> CreateRules(
        IServiceProvider sp,
        out ExecutionOperatorControlService? operatorControls)
    {
        var runtime = sp.GetRequiredService<IPreTradeRiskLimits>();
        var orderRateThrottle = new OrderRateThrottle(
            () => runtime.MaxOrdersPerMinute,
            sp.GetRequiredService<ILogger<OrderRateThrottle>>());

        // Point the dashboard at the instance that enforces, so the reported rate is the number
        // the gate will compare against the ceiling rather than a reconstruction from audit
        // history that cannot see in-flight reservations.
        runtime.OrderRateUsageProbe = () => orderRateThrottle.CurrentUsage;

        var rules = new List<IRiskRule>
        {
            new DrawdownGuardrailRule(runtime),
            // Account daily loss limit, beside the drawdown breaker it complements: it refuses
            // opening orders once the day's loss reaches the configured limit, admits confirmed
            // reductions through the same close-only test, and lifts at the day boundary.
            new DailyLossLimitRule(
                sp.GetRequiredService<IDailyPnlSource>(),
                sp.GetRequiredService<DailyLossLimitOptions>(),
                runtime.IsConfirmedReduction,
                sp.GetRequiredService<ILogger<DailyLossLimitRule>>()),
            orderRateThrottle,
            CreateRequiredLiveLimitsRule(sp, runtime),
        };

        var controls = operatorControls = sp.GetService<ExecutionOperatorControlService>();
        if (sp.GetService<IPositionTracker>() is { } positionTracker)
        {
            rules.Add(new PositionLimitRule(
                positionTracker,
                () => controls?.GetSnapshot().DefaultMaxPositionSize,
                sp.GetRequiredService<ILogger<PositionLimitRule>>(),
                // Resolved per evaluation: the order manager depends on this validator.
                () => sp.GetService<IOrderManager>()));
        }

        var exposureProvider = sp.GetRequiredService<IPortfolioExposureProvider>();
        rules.Add(new BrokeragePortfolioStateRule(exposureProvider));
        // Account entitlements (short, options, margin) come from the same broker snapshot.
        rules.Add(new AccountEntitlementRule(exposureProvider));
        // Fat-finger runs ahead of the portfolio-aware rules (Priority -10) so a mistyped
        // order is attributed to the mistake rather than to whichever exposure ceiling its
        // inflated size happened to breach.
        rules.Add(new FatFingerRule(
            exposureProvider,
            () => runtime.FatFingerThresholds,
            sp.GetRequiredService<ILogger<FatFingerRule>>()));
        // Immediately behind the fat-finger band (Priority -9) and over the same shared price
        // limbs, so an order that is both mistyped and beyond the collar is refused as the typo
        // rather than offered a release for an order nobody meant to send.
        rules.Add(new PriceCollarRule(
            exposureProvider,
            () => runtime.PriceCollarThresholds,
            sp.GetRequiredService<ILogger<PriceCollarRule>>()));
        // Directly behind the parent price bands (Priority -8): bracket take-profit/stop-loss
        // child prices ride in metadata past both parent price rules, so this focused rule
        // runs the same fat-finger band over each child limb before dispatch. Price sanity
        // only — fill-bounded exit limbs cannot take the book past what the parent's own
        // exposure checks admitted, and once registered as working orders the exposure
        // snapshot reserves them for later orders (see the rule's remarks).
        rules.Add(new BracketChildLimbRule(
            exposureProvider,
            () => runtime.FatFingerThresholds,
            sp.GetRequiredService<ILogger<BracketChildLimbRule>>()));
        rules.Add(new GrossExposureRule(
            exposureProvider,
            () => runtime.MaxGrossExposure,
            sp.GetRequiredService<ILogger<GrossExposureRule>>()));
        rules.Add(new SymbolConcentrationRule(
            exposureProvider,
            () => runtime.MaxSymbolConcentrationPercent,
            sp.GetRequiredService<ILogger<SymbolConcentrationRule>>()));
        rules.Add(new OrderNotionalRule(
            exposureProvider,
            () => runtime.MaxOrderNotional,
            () => runtime.EscalateOrderNotional,
            sp.GetRequiredService<ILogger<OrderNotionalRule>>()));

        // Each run's own share of the account, beside the account-wide limits above.
        if (sp.GetService<Meridian.Execution.Sdk.IStrategyRunBudgetSource>() is { } runBudgets)
        {
            rules.Add(new StrategyRunBudgetRule(
                runBudgets,
                exposureProvider,
                sp.GetService<Meridian.Execution.Sdk.IOrderManager>,
                sp.GetRequiredService<ILogger<StrategyRunBudgetRule>>()));
        }

        rules.AddRange(sp.GetServices<IRiskRule>());
        return rules;
    }

    /// <summary>
    /// The host's broker exposure source; when a brokerage gateway is composed without one, a
    /// source that blocks every order until synchronization exists (fail closed).
    /// </summary>
    private static IBrokerageExposureSource? ResolveBrokerageExposureSource(IServiceProvider sp) =>
        sp.GetService<IBrokerageExposureSource>()
        ?? (sp.GetService<IExecutionGateway>() is IBrokerageGateway
            ? UnsynchronizedBrokerageExposureSource.Instance
            : null);

    /// <summary>
    /// The limit rules approve when unset. On a live gateway that must not read as a pass, so the
    /// limits live trading depends on are required here.
    /// </summary>
    private static RequiredLiveLimitsRule CreateRequiredLiveLimitsRule(
        IServiceProvider sp, IPreTradeRiskLimits runtime) => new(
            () => IsLiveExecution(sp),
            () => runtime.GetInactiveControls()
                .Where(static control => control.RequiredForLive)
                .Select(static control => control.RuleName)
                .ToArray(),
            runtime.IsConfirmedReduction,
            sp.GetRequiredService<ILogger<RequiredLiveLimitsRule>>());

    /// <summary>
    /// The mode the order manager resolves: the gateway's own statement, else the configured gateway.
    /// </summary>
    private static bool IsLiveExecution(IServiceProvider services)
    {
        var gateway = services.GetService<IExecutionGateway>();
        var mode = gateway is IExecutionGatewayModeProvider provider
            ? provider.ExecutionMode
            : BrokerageOrderPlacementGate.ResolveExecutionMode(
                services.GetService<BrokerageConfiguration>(), gateway?.GatewayId);
        return mode == ExecutionMode.Live;
    }
}
