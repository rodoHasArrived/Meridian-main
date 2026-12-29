using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using Interop = Meridian.FSharp.Interop;

namespace Meridian.Risk.Rules;

/// <summary>
/// Rejects orders whose notional would push portfolio-wide gross exposure past the
/// configured ceiling. Declared <see cref="RiskRuleSeverity.Critical"/>: a breach of the
/// book-level exposure cap is systemic, so <see cref="CompositeRiskValidator"/> also trips
/// the execution circuit breaker, halting further routing until an operator intervenes.
/// A <see langword="null"/> ceiling means the rule is not configured and approves.
/// </summary>
public sealed class GrossExposureRule : IRiskRule
{
    private readonly IPortfolioExposureProvider _exposureProvider;
    private readonly Func<decimal?> _maxGrossExposure;
    private readonly ILogger<GrossExposureRule> _logger;

    public GrossExposureRule(
        IPortfolioExposureProvider exposureProvider,
        Func<decimal?> maxGrossExposure,
        ILogger<GrossExposureRule> logger)
    {
        _exposureProvider = exposureProvider ?? throw new ArgumentNullException(nameof(exposureProvider));
        _maxGrossExposure = maxGrossExposure ?? throw new ArgumentNullException(nameof(maxGrossExposure));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RuleName => "GrossExposure";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Critical;

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        var maxGrossExposure = _maxGrossExposure();
        if (maxGrossExposure is null or <= 0m)
        {
            return Task.FromResult(RiskValidationResult.NotApplicable());
        }

        var context = OrderNotionalResolver.CreateContext(
            request, _exposureProvider, incremental: true, maxGrossExposure: maxGrossExposure);
        if (context is null)
        {
            _logger.LogWarning("Gross exposure rule rejected an order it cannot value against the configured limits");
            return Task.FromResult(RiskValidationResult.Unmeasurable(OrderNotionalResolver.UnmeasurableReason));
        }

        var decision = Interop.RiskInterop.EvaluateGrossExposure(context);

        if (!decision.Approved)
        {
            var reason = decision.Reasons.FirstOrDefault() ?? "Gross exposure limit exceeded.";
            _logger.LogWarning("Gross exposure rule rejected the order; the projected book exceeds the configured ceiling");
            return Task.FromResult(RiskValidationResult.Rejected(reason) with
            {
                Code = "GROSS_EXPOSURE_EXCEEDED",
                ObservedValue = Interop.RiskInterop.ProjectGrossExposure(context),
                LimitValue = maxGrossExposure.Value,
                Measure = "projected gross exposure",
            });
        }

        // Null when the book's gross exposure is not measured: the policy admits the order, and the
        // evidence says no figure stood behind that.
        // An order that reduces a book already over the ceiling is admitted so the book can be
        // unwound, and its figure is then above the limit. The evidence says so in words.
        var projected = Interop.RiskInterop.ProjectGrossExposure(context);
        return Task.FromResult(RiskValidationResult.ApprovedMeasured(
            projected,
            maxGrossExposure.Value,
            projected > maxGrossExposure.Value
                ? "projected gross exposure; above the limit, admitted because the order does not increase it"
                : "projected gross exposure"));
    }
}
