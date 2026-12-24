using System.Globalization;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using Interop = Meridian.FSharp.Interop;

namespace Meridian.Risk.Rules;

/// <summary>
/// Rejects orders that would concentrate a single symbol beyond the configured percentage
/// of portfolio value. Inside the observe band (at or above
/// <see cref="ObserveBandFraction"/> of the cap) the order still routes but carries a
/// warning flag so the breach surfaces on the risk dashboard before it becomes blocking.
/// A <see langword="null"/> cap means the rule is not configured and approves.
/// </summary>
public sealed class SymbolConcentrationRule : IRiskRule
{
    /// <summary>Fraction of the cap at which an approved order starts carrying a warning flag.</summary>
    public const decimal ObserveBandFraction = 0.8m;

    private readonly IPortfolioExposureProvider _exposureProvider;
    private readonly Func<decimal?> _maxConcentrationPercent;
    private readonly ILogger<SymbolConcentrationRule> _logger;

    public SymbolConcentrationRule(
        IPortfolioExposureProvider exposureProvider,
        Func<decimal?> maxConcentrationPercent,
        ILogger<SymbolConcentrationRule> logger)
    {
        _exposureProvider = exposureProvider ?? throw new ArgumentNullException(nameof(exposureProvider));
        _maxConcentrationPercent = maxConcentrationPercent ?? throw new ArgumentNullException(nameof(maxConcentrationPercent));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RuleName => "SymbolConcentration";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    /// <summary>Code for an order that would take one name above its share of the portfolio.</summary>
    public const string ExceededCode = "SYMBOL_CONCENTRATION_EXCEEDED";

    /// <summary>
    /// Code for an order refused because there is no portfolio value left to measure a share of, when no
    /// smaller order on the same side would reduce the position either.
    /// </summary>
    public const string PortfolioValueExhaustedCode = "SYMBOL_CONCENTRATION_PORTFOLIO_VALUE_EXHAUSTED";

    private const string ConcentrationMeasure = "projected share of portfolio value, percent";

    // A reducing order is admitted while the name is still over its cap, so a pass can carry a
    // share above the limit. The evidence says so in words.
    private static string Measure(decimal? share, decimal cap) => share > cap
        ? $"{ConcentrationMeasure}; above the cap, admitted because the order reduces the position"
        : ConcentrationMeasure;

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        var maxPercent = _maxConcentrationPercent();
        if (maxPercent is null or <= 0m)
        {
            return Task.FromResult(RiskValidationResult.NotApplicable());
        }

        var context = OrderNotionalResolver.CreateContext(
            request, _exposureProvider, incremental: true, maxSymbolConcentrationPercent: maxPercent);
        if (context is null)
        {
            _logger.LogWarning("Symbol concentration rule rejected an order it cannot value against the configured limits");
            return Task.FromResult(RiskValidationResult.Unmeasurable(OrderNotionalResolver.UnmeasurableReason));
        }

        var decision = Interop.RiskInterop.EvaluateSymbolConcentration(context);

        if (!decision.Approved)
        {
            var reason = decision.Reasons.FirstOrDefault() ?? "Symbol concentration limit exceeded.";
            _logger.LogWarning("Concentration rule rejected the order; the projected single-name share exceeds the configured cap");
            // Null when portfolio value is not positive: there is no share to report.
            var projected = Interop.RiskInterop.ConcentrationWarning(context, 0m);
            // An order that crosses through the held position is refused for its size: a smaller one reduces.
            var opposesPosition = context.SignedSymbolExposure?.Value is { } held && context.SignedOrderNotional?.Value is { } order
                && Math.Sign(held) * Math.Sign(order) < 0;
            return Task.FromResult(RiskValidationResult.Rejected(reason) with
            {
                Code = projected is null && !opposesPosition ? PortfolioValueExhaustedCode : ExceededCode,
                ObservedValue = projected,
                LimitValue = maxPercent.Value,
                Measure = ConcentrationMeasure,
            });
        }

        if (Interop.RiskInterop.ConcentrationWarning(context, ObserveBandFraction) is { } projectedPercent)
        {
            var warning = string.Create(
                CultureInfo.InvariantCulture,
                $"SymbolConcentration: {request.Symbol} at {projectedPercent:F2}% of portfolio value is approaching the {maxPercent.Value:F2}% cap.");
            return Task.FromResult(RiskValidationResult.ApprovedWithWarnings(warning) with
            {
                ObservedValue = projectedPercent,
                LimitValue = maxPercent.Value,
                Measure = Measure(projectedPercent, maxPercent.Value),
            });
        }

        // A zero band asks for the projected share whenever portfolio value is measured and
        // positive; otherwise there is no percentage to report and the figure stays null.
        var share = Interop.RiskInterop.ConcentrationWarning(context, 0m);
        return Task.FromResult(RiskValidationResult.ApprovedMeasured(share, maxPercent.Value, Measure(share, maxPercent.Value)));
    }
}
