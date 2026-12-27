using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;

namespace Meridian.Risk.Rules;

/// <summary>
/// Refuses a live order while a limit that live trading depends on has no value. The limit rules
/// approve when they are unconfigured, so without this check an unset limit reads as a passed one.
/// Paper orders are not affected, and an order confirmed to only reduce a position is still admitted.
/// </summary>
public sealed class RequiredLiveLimitsRule : IRiskRule
{
    public const string RejectionCode = "LIVE_LIMIT_NOT_CONFIGURED";

    private readonly Func<bool> _isLive;
    private readonly Func<IReadOnlyList<string>> _missingLimits;
    private readonly Func<OrderRequest, bool> _isConfirmedReduction;
    private readonly ILogger<RequiredLiveLimitsRule> _logger;

    public RequiredLiveLimitsRule(
        Func<bool> isLive,
        Func<IReadOnlyList<string>> missingLimits,
        Func<OrderRequest, bool> isConfirmedReduction,
        ILogger<RequiredLiveLimitsRule> logger)
    {
        _isLive = isLive ?? throw new ArgumentNullException(nameof(isLive));
        _missingLimits = missingLimits ?? throw new ArgumentNullException(nameof(missingLimits));
        _isConfirmedReduction = isConfirmedReduction ?? throw new ArgumentNullException(nameof(isConfirmedReduction));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RuleName => "RequiredLiveLimits";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (!_isLive())
            return Task.FromResult(RiskValidationResult.NotApplicable());

        var missing = _missingLimits();
        if (missing.Count == 0 || _isConfirmedReduction(request))
            return Task.FromResult(RiskValidationResult.Approved());

        var names = string.Join(", ", missing);
        _logger.LogWarning("Live order refused because required limits are not configured: {MissingLimits}", names);
        return Task.FromResult(RiskValidationResult.Rejected(
            $"Live orders need these limits to be set first: {names}.") with
        {
            Code = RejectionCode
        });
    }
}
