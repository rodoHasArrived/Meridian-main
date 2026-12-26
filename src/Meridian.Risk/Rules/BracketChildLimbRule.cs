using System.Globalization;
using Meridian.Execution;
using Meridian.Execution.Logging;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Risk;
using Microsoft.Extensions.Logging;

namespace Meridian.Risk.Rules;

/// <summary>
/// Price-sanity gate for bracket/OCO child limbs — the take-profit and stop-loss prices an
/// order carries in metadata and the gateway routes as broker-side child legs the moment the
/// parent is accepted. Without this rule those prices reach the broker having passed no risk
/// decision at all: <see cref="FatFingerRule"/> and <see cref="PriceCollarRule"/> measure only
/// the parent's own typed prices.
/// <para>
/// Each limb is measured with exactly the machinery the parent's prices are measured with —
/// <see cref="BracketRules"/> selects the reference and evaluation order, the shared F#
/// band evaluates it, and the operator's one fat-finger deviation tolerance is the band. The
/// limbs are the exit legs of the entry, so each is evaluated as the child order it becomes:
/// the opposite side of the parent, the take-profit as a limit against the touch, the stop-loss
/// trigger against the matcher's trigger reference with the mirrored orientation, and a
/// stop-loss limit against its own trigger. A limb that is individually plausible can still be
/// structurally absurd as a pair — a long exit whose take-profit sits at or below its stop-loss
/// can never bracket the market — so the pair's ordering is checked too, first and without
/// needing market data, for the same reason the fat-finger quantity limb is settled before the
/// price limbs: a definitive breach must not be downgraded to a pricing-data gap.
/// </para>
/// <para>
/// <b>Deliberate boundary: price sanity only — the child limbs reserve no notional or
/// gross-exposure capacity at the parent's check, because they need none there.</b> A bracket or
/// OTO limb is the mirror side of the parent and executes no more than the parent filled. After a
/// parent fill of <c>x</c> of <c>Q</c> and a limb fill of <c>y &lt;= x</c>, the position
/// <c>P + d(x - y)</c> lies between the book the order found (<c>P</c>) and the book the parent's
/// own check projected (<c>P + dQ</c>), so its absolute exposure never exceeds the larger of the
/// two — and the gross-exposure and concentration rules admit the parent only when that larger
/// figure is within their ceiling or is the book's existing exposure. A limb can raise exposure
/// relative to the post-fill book (the exit of a parent that covered an opposite position re-opens
/// it), but never beyond the book the order found. An OCO submission is itself the exit: both limbs
/// share the request's side and quantity and at most one executes, so the request's own check
/// bounds either. Once the broker acknowledges the bracket, the OMS registers the limbs as working
/// orders under the parent, and the exposure snapshot reserves them for every later order — both
/// siblings, without OCO netting, which over-reserves rather than under. <c>BracketChildLegExposureTests</c>
/// pins all three facts.
/// </para>
/// <para>
/// The bound rests on limbs being fill-bounded, the sizing the backtest's contingent orders use. A
/// broker that left full-size limbs working against a partially filled and cancelled parent would
/// break it for a covering parent (short 100, cover 50, fill 0, exit sells 50: short 150), and this
/// rule does not model that venue behavior; the registered-limb reservation is what then constrains
/// later orders.
/// </para>
/// <para>
/// Fail-closed to match the parent bands: with the deviation band configured, a bracket whose
/// symbol has no reference price is refused as unmeasurable rather than approved — a band an
/// unpriceable limb sails past is not a band — and the refusal is reported as unmeasurable so
/// a pricing gap cannot trip the circuit breaker. A <see langword="null"/> or non-positive band
/// (the first-run defaults model) disarms the rule entirely, so the limbs pass exactly as the
/// parent's own prices would. Orders carrying no bracket metadata are untouched, and a
/// multi-leg package is excluded for the same reason <see cref="OrderPriceLimbs.AppliesTo"/>
/// excludes it: its prices belong to the combination, not the top-level symbol. A limb price
/// the gateway would route but that is not positive is skipped exactly as the parent's own
/// non-positive prices are — the broker refuses that shape loudly on its own.
/// </para>
/// </summary>
public sealed class BracketChildLimbRule : IRiskRule
{
    /// <summary>
    /// Breach code for a take-profit/stop-loss pair that cannot bracket the market: on a long
    /// exit the take-profit does not sit above the stop-loss trigger, or the mirror on a short
    /// exit. Distinct from the band codes because the pair, not either price alone, is the
    /// mistake.
    /// </summary>
    public const string InvertedCode = "BRACKET_LIMB_INVERTED";

    /// <summary>Breach code for a child limb priced beyond the fat-finger deviation band.</summary>
    public const string PriceDeviationCode = "BRACKET_LIMB_PRICE_DEVIATION_EXCEEDED";

    /// <summary>Breach code for a stop-loss trigger on the wrong side of the market, which
    /// would fire the exit the moment the broker accepts the bracket.</summary>
    public const string StopTriggerCode = "BRACKET_LIMB_STOP_TRIGGER_WRONG_SIDE";

    /// <summary>Rejection code for a bracket whose limbs have no reference price to be
    /// measured against.</summary>
    public const string UnmeasurableCode = "BRACKET_LIMB_UNMEASURABLE";

    private readonly IPortfolioExposureProvider _exposureProvider;
    private readonly Func<FatFingerThresholds> _thresholds;
    private readonly ILogger<BracketChildLimbRule> _logger;

    /// <param name="thresholds">
    /// The fat-finger thresholds, shared deliberately: an operator who says "no price more than
    /// 10% through the market" is stating one tolerance, and a child limb 10% through is the
    /// same class of slip as a parent limit 10% through. Only the deviation limb is read — the
    /// quantity limb already gated the parent, whose size the children inherit.
    /// </param>
    public BracketChildLimbRule(
        IPortfolioExposureProvider exposureProvider,
        Func<FatFingerThresholds> thresholds,
        ILogger<BracketChildLimbRule> logger)
    {
        _exposureProvider = exposureProvider ?? throw new ArgumentNullException(nameof(exposureProvider));
        _thresholds = thresholds ?? throw new ArgumentNullException(nameof(thresholds));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RuleName => "BracketChildLimbs";

    /// <summary>
    /// Rejects, exactly as <see cref="FatFingerRule"/> does: an absurd exit price is a mistake,
    /// not a decision awaiting sign-off, and offering an operator a release would offer to
    /// confirm a typo.
    /// </summary>
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    /// <summary>
    /// Directly behind the parent price bands (fat-finger at -10, collar at -9) and still ahead
    /// of the portfolio-aware ceilings: a parent-price mistake is attributed to the parent
    /// first, and a child-limb mistake to the limb rather than to whichever exposure ceiling
    /// the order happened to breach.
    /// </summary>
    public int Priority => -8;

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var maximum = _thresholds().MaxPriceDeviationPercent.GetValueOrDefault();
        var childSide = OrderPriceLimbs.Mirror(request.Side);
        foreach (var check in BracketRules.Plan(request, maximum))
        {
            if (check.IsInverted)
                return Task.FromResult(Inverted(request, childSide, check.Profit, check.Stop));

            // Request only the observation needed for this check. A definitive failure
            // must not be hidden by a later missing quote or a failed provider call.
            var reference = check.IsStopTrigger
                ? _exposureProvider.TryGetTriggerReferencePrice(request.Symbol, childSide)
                : check.IsStopLimit
                    ? check.StopReference
                    : _exposureProvider.TryGetTouchPrice(request.Symbol, childSide);
            if (reference is not > 0m)
            {
                var label = check.IsStopTrigger ? "the stop-loss trigger"
                    : check.IsStopLimit ? "the stop-loss limit" : "the take-profit limit";
                return Task.FromResult(Unmeasurable(request, label));
            }

            var band = BracketRules.Evaluate(check, request.Symbol, childSide, reference.Value, maximum);
            if (band.IsBreach)
            {
                var leg = check.IsTakeProfit ? "take-profit" : "stop-loss";
                _logger.LogWarning(
                    "Bracket child-limb rule rejected an order on {Symbol}; its {LegName} leg is priced beyond the configured band",
                    LogSanitizer.Sanitize(request.Symbol), leg);
                return Task.FromResult(RiskValidationResult.Rejected($"Bracket {leg} leg: {band.Reason}") with
                {
                    Code = check.IsStopTrigger ? StopTriggerCode : PriceDeviationCode,
                    ObservedValue = band.Deviation,
                    LimitValue = maximum
                });
            }
        }

        return Task.FromResult(RiskValidationResult.Approved());
    }

    private RiskValidationResult Inverted(OrderRequest request, OrderSide childSide, decimal profit, decimal stop)
    {
        _logger.LogWarning(
            "Bracket child-limb rule rejected an order on {Symbol}; its take-profit and stop-loss cannot bracket the market",
            LogSanitizer.Sanitize(request.Symbol));
        var orientation = childSide is OrderSide.Sell ? "above" : "below";
        var exit = childSide is OrderSide.Sell ? "long" : "short";
        var takeProfitText = profit.ToString("0.####", CultureInfo.InvariantCulture);
        var stopLossText = stop.ToString("0.####", CultureInfo.InvariantCulture);
        return RiskValidationResult.Rejected(
            $"Bracket limbs inverted: {request.Symbol} take-profit at {takeProfitText} "
                + $"must sit {orientation} the stop-loss trigger at {stopLossText} "
                + $"for a {exit} exit; this pair can never bracket the market.") with
        {
            Code = InvertedCode,
            ObservedValue = profit,
            LimitValue = stop
        };
    }

    /// <summary>
    /// Refuses a bracket whose limbs this rule cannot measure, matching the fat-finger rule's
    /// posture exactly: with a band configured, approving what it could not price would leave a
    /// band an unpriceable limb sails past, and reporting it as unmeasurable rather than a
    /// breach keeps a pricing gap out of the circuit breaker.
    /// </summary>
    private RiskValidationResult Unmeasurable(OrderRequest request, string measuredPrice)
    {
        _logger.LogWarning(
            "Bracket child-limb rule rejected a bracket order it cannot measure: no reference price for {Symbol}",
            LogSanitizer.Sanitize(request.Symbol));

        return RiskValidationResult.Unmeasurable(
            $"Bracket limb band: {request.Symbol} has no reference price to measure {measuredPrice} against.") with
        {
            Code = UnmeasurableCode
        };
    }
}
