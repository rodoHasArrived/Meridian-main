using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using Interop = Meridian.FSharp.Interop;

namespace Meridian.Risk.Rules;

/// <summary>
/// Gates per-order notional. Above the hard ceiling the order is rejected; at or above the
/// escalation band (but under the ceiling) the F# policy returns an escalate decision and
/// <see cref="CompositeRiskValidator"/> parks the order for governed approval instead of
/// routing it. With either threshold configured, an order the resolver cannot value is
/// REJECTED, not approved: an unmeasured order consumes no limit and still routes at
/// whatever the market gives it, so a ceiling it sails past is not a ceiling. The rejection
/// is reported as unmeasurable rather than as a breach, so a pricing gap does not trip the
/// circuit breaker. <see langword="null"/> thresholds disable the corresponding band, and an
/// entirely unconfigured rule approves without measuring anything.
/// </summary>
public sealed class OrderNotionalRule : IRiskRule
{
    private readonly IPortfolioExposureProvider _exposureProvider;
    private readonly Func<decimal?> _maxOrderNotional;
    private readonly Func<decimal?> _escalateOrderNotional;
    private readonly ILogger<OrderNotionalRule> _logger;

    public OrderNotionalRule(
        IPortfolioExposureProvider exposureProvider,
        Func<decimal?> maxOrderNotional,
        Func<decimal?> escalateOrderNotional,
        ILogger<OrderNotionalRule> logger)
    {
        _exposureProvider = exposureProvider ?? throw new ArgumentNullException(nameof(exposureProvider));
        _maxOrderNotional = maxOrderNotional ?? throw new ArgumentNullException(nameof(maxOrderNotional));
        _escalateOrderNotional = escalateOrderNotional ?? throw new ArgumentNullException(nameof(escalateOrderNotional));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RuleName => "OrderNotional";

    /// <summary>Code for an order above the notional ceiling.</summary>
    public const string ExceededCode = "ORDER_NOTIONAL_EXCEEDED";

    /// <summary>Code for an order in the band that needs approval.</summary>
    public const string EscalatedCode = "ORDER_NOTIONAL_ESCALATED";

    private const string NotionalMeasure = "order notional";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        var maxNotional = _maxOrderNotional();
        var escalateAt = _escalateOrderNotional();
        if (maxNotional is null or <= 0m && escalateAt is null or <= 0m)
        {
            return Task.FromResult(RiskValidationResult.NotApplicable());
        }

        var context = OrderNotionalResolver.CreateContext(
            request, _exposureProvider, incremental: false, maxOrderNotional: maxNotional, escalateOrderNotional: escalateAt);
        if (context is null)
        {
            _logger.LogWarning("Order notional rule rejected an order it cannot value against the configured limits");
            return Task.FromResult(RiskValidationResult.Unmeasurable(OrderNotionalResolver.UnmeasurableReason));
        }

        var decision = Interop.RiskInterop.EvaluateOrderNotional(context);

        if (decision.Approved)
        {
            // The nearer of the two thresholds is the one the order stayed under.
            var ceiling = maxNotional is > 0m ? maxNotional : null;
            var band = escalateAt is > 0m ? escalateAt : null;
            var nearest = ceiling is { } c && band is { } b ? Math.Min(c, b) : ceiling ?? band;
            return Task.FromResult(RiskValidationResult.ApprovedMeasured(
                context.OrderNotional is { } notional ? notional.Value : null,
                nearest,
                NotionalMeasure));
        }

        var reason = decision.Reasons.FirstOrDefault() ?? "Order notional limit breached.";
        if (string.Equals(decision.DecisionKind, "escalate", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Order notional rule escalated the order into the governed-approval band");
            return Task.FromResult(RiskValidationResult.Escalated(reason) with
            {
                Code = EscalatedCode,
                ObservedValue = context.OrderNotional is { } banded ? banded.Value : null,
                LimitValue = escalateAt,
                Measure = NotionalMeasure,
            });
        }

        _logger.LogWarning("Order notional rule rejected the order; the notional exceeds the configured ceiling");
        return Task.FromResult(RiskValidationResult.Rejected(reason) with
        {
            Code = ExceededCode,
            ObservedValue = context.OrderNotional is { } refused ? refused.Value : null,
            LimitValue = maxNotional,
            Measure = NotionalMeasure,
        });
    }
}
