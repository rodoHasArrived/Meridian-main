using Meridian.Execution;
using Meridian.Execution.Logging;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using Interop = Meridian.FSharp.Interop;

namespace Meridian.Risk.Rules;

/// <summary>
/// Rejects orders that would exceed a maximum position size per symbol.
/// </summary>
public sealed class PositionLimitRule : IRiskRule
{
    private readonly IPositionTracker _positionTracker;
    private readonly Func<decimal?> _maxPositionSize;
    private readonly Func<IOrderManager?>? _orderManagerAccessor;
    private readonly ILogger<PositionLimitRule> _logger;

    public PositionLimitRule(
        IPositionTracker positionTracker,
        decimal maxPositionSize,
        ILogger<PositionLimitRule> logger)
        : this(positionTracker, () => maxPositionSize, logger)
    {
    }

    /// <summary>
    /// Creates a rule whose limit is read per evaluation, so operator-tuned limits take
    /// effect without rebuilding the rule. A <see langword="null"/>, zero or negative limit
    /// means no limit is configured and the rule approves.
    /// </summary>
    /// <param name="orderManagerAccessor">
    /// Optional accessor for the order book. When supplied, the limit is measured against the
    /// filled position plus the remaining quantity of working orders on the same side, so a
    /// series of resting orders cannot together breach a limit each passes alone. It is an
    /// accessor rather than an instance because the order manager itself depends on the risk
    /// validator that owns this rule.
    /// </param>
    public PositionLimitRule(
        IPositionTracker positionTracker,
        Func<decimal?> maxPositionSize,
        ILogger<PositionLimitRule> logger,
        Func<IOrderManager?>? orderManagerAccessor = null)
    {
        _positionTracker = positionTracker ?? throw new ArgumentNullException(nameof(positionTracker));
        _maxPositionSize = maxPositionSize ?? throw new ArgumentNullException(nameof(maxPositionSize));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _orderManagerAccessor = orderManagerAccessor;
    }

    /// <inheritdoc />
    public string RuleName => "PositionLimit";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        // Zero or negative means "no limit configured", as in every other rule and in the
        // operator control service, which already normalizes such limits to null.
        var maxPositionSize = _maxPositionSize();
        if (maxPositionSize is null or <= 0m)
        {
            return Task.FromResult(RiskValidationResult.NotApplicable());
        }

        // The tracker contract returns an empty position for unknown symbols, but guard
        // against nullable-oblivious implementations so the pre-trade gate cannot crash.
        var currentPosition = _positionTracker.GetPosition(request.Symbol);
        // Worst-case base position: the filled quantity plus every working order on the same
        // side as this request. Five resting 90-share buys against a 100-share limit used to
        // pass one by one because only filled positions were counted.
        var reservingOrders = _orderManagerAccessor?.Invoke()?.GetUnitReservingOrders();
        var working = reservingOrders is null ? 0m : Interop.RiskInterop.WorkingQuantity(request, reservingOrders);
        var baseQuantity = (currentPosition?.Quantity ?? 0m) + working;
        var context = Interop.RiskInterop.CreateContext(
            request,
            baseQuantity,
            maxPositionSize.Value,
            portfolioValue: default);
        var decision = Interop.RiskInterop.EvaluatePositionLimit(context);

        if (!decision.Approved)
        {
            // The interop returns an array of reasons and a decision kind. Keep both: joining the
            // reasons stops the tail being silently dropped, and the kind distinguishes a policy
            // rejection from one flagged for manual review.
            var reason = decision.Reasons.Length > 0
                ? string.Join(" ", decision.Reasons)
                : "Position limit exceeded.";
            var escalated = string.Equals(decision.DecisionKind, "escalate", StringComparison.OrdinalIgnoreCase);
            _logger.LogWarning(
                "Position limit rule rejected order for {Symbol}: {Reason}",
                LogSanitizer.Sanitize(request.Symbol),
                LogSanitizer.Sanitize(reason));

            return Task.FromResult(RiskValidationResult.Rejected(reason) with
            {
                Code = escalated ? "POSITION_LIMIT_ESCALATED" : "POSITION_LIMIT_EXCEEDED",
                ObservedValue = Interop.RiskInterop.ProjectPosition(context),
                LimitValue = maxPositionSize.Value,
                RequiresApproval = escalated,
                Measure = "projected position, units",
            });
        }

        // The limit is on the size of the position, long or short, so the size is what is
        // reported. A reducing order is admitted while the position is still over the limit.
        var size = Math.Abs(Interop.RiskInterop.ProjectPosition(context));
        return Task.FromResult(RiskValidationResult.ApprovedMeasured(
            size,
            maxPositionSize.Value,
            size > maxPositionSize.Value
                ? "projected position size, units; above the limit, admitted because the order reduces the position"
                : "projected position size, units"));
    }
}
