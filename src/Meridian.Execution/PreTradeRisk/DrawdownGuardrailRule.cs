using Meridian.Execution.Sdk;
using Meridian.Risk;

namespace Meridian.Execution.PreTradeRisk;

/// <summary>
/// Meridian.Risk rule adapter for the operator-tuned drawdown circuit breaker. Evaluates the
/// live portfolio drawdown from its persisted equity high-water mark (not the loss since
/// inception) against the threshold managed (and, on the workstation, dashboard-reported) by the
/// host's <see cref="IPreTradeRiskLimits"/>, so the enforced <see cref="CompositeRiskValidator"/>
/// and the risk dashboard can never disagree about the guardrail.
/// </summary>
public sealed class DrawdownGuardrailRule : IRiskRule
{
    private readonly IPreTradeRiskLimits _runtime;

    public DrawdownGuardrailRule(IPreTradeRiskLimits runtime)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    /// <inheritdoc />
    public string RuleName => "DrawdownCircuitBreaker";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Critical;

    /// <inheritdoc />
    public RiskValidationResult? TryEvaluate(OrderRequest request) => Evaluate(request);

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default) =>
        Task.FromResult(Evaluate(request));

    /// <summary>
    /// A breached drawdown refuses new risk, not the orders that take risk off. An order is let
    /// through only when the operator controls confirm it moves an existing position toward flat,
    /// the same test the open circuit breaker applies; anything unproven is refused and halts the desk.
    /// </summary>
    private RiskValidationResult Evaluate(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var guardrail = _runtime.EvaluateDrawdownGuardrail();
        return guardrail.IsApproved || !_runtime.IsConfirmedReduction(request)
            ? guardrail
            : RiskValidationResult.ApprovedWithWarnings(
                $"{guardrail.RejectReason} Admitted because the order only reduces an existing position.") with
            {
                Code = "DRAWDOWN_REDUCTION_ADMITTED"
            };
    }
}
