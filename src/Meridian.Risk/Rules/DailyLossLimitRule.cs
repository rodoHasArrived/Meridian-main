using System.Globalization;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;

namespace Meridian.Risk.Rules;

/// <summary>
/// Host configuration for <see cref="DailyLossLimitRule"/>, bound from
/// <see cref="SectionName"/>. A <see langword="null"/> limit leaves the rule unconfigured, and an
/// unconfigured rule approves every order, which is the convention every pre-trade limit here
/// follows.
/// </summary>
public sealed class DailyLossLimitOptions
{
    /// <summary>Configuration section the composition root binds these options from.</summary>
    public const string SectionName = "Risk:DailyLossLimit";

    /// <summary>
    /// Largest loss, in the book's reporting currency, the account may take in one trading day
    /// before orders that open or increase exposure are refused. Measured as the change in the
    /// account's equity, with open positions at live marks, since the trading-day anchor: realized
    /// and marked P&amp;L net of commissions, fees and financing. <see langword="null"/> disables
    /// the rule.
    /// </summary>
    public decimal? MaxDailyLoss { get; set; }

    /// <summary>
    /// Refuses a limit no loss can reach. A zero or negative limit would read as armed while
    /// refusing every opening order from the first trade of the day, or never firing at all,
    /// depending on how the comparison is read; either way it is not the limit an operator meant
    /// to set.
    /// </summary>
    /// <returns>These options, so a composition root can validate where it binds.</returns>
    /// <exception cref="InvalidOperationException">The configured limit is not positive.</exception>
    public DailyLossLimitOptions Validate()
    {
        if (MaxDailyLoss is { } limit && limit <= 0m)
        {
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(MaxDailyLoss)} must be a positive amount when it is set; "
                + $"'{limit.ToString(CultureInfo.InvariantCulture)}' is not an enforceable loss limit. "
                + "Leave it unset to disable the rule.");
        }

        return this;
    }
}

/// <summary>
/// The account's P&amp;L since the start of the trading day, or the reason it could not be measured.
/// </summary>
public sealed record DailyPnlMeasurement
{
    /// <summary>The trading day the measurement belongs to.</summary>
    public required DateOnly TradingDate { get; init; }

    /// <summary>
    /// Realized plus marked P&amp;L since the trading-day anchor, net of trading costs. Null when
    /// unmeasurable.
    /// </summary>
    public decimal? DailyPnl { get; init; }

    /// <summary>When the trading-day anchor was taken. Null when unmeasurable.</summary>
    public DateTimeOffset? AnchoredAt { get; init; }

    /// <summary>Why the day's P&amp;L could not be measured. Null when it was.</summary>
    public string? UnmeasurableReason { get; init; }

    /// <summary>A measured day.</summary>
    public static DailyPnlMeasurement Measured(DateOnly tradingDate, decimal dailyPnl, DateTimeOffset anchoredAt) =>
        new() { TradingDate = tradingDate, DailyPnl = dailyPnl, AnchoredAt = anchoredAt };

    /// <summary>A day whose P&amp;L cannot be established.</summary>
    public static DailyPnlMeasurement Unmeasurable(DateOnly tradingDate, string reason) =>
        new()
        {
            TradingDate = tradingDate,
            UnmeasurableReason = string.IsNullOrWhiteSpace(reason) ? "Daily P&L is unavailable." : reason
        };
}

/// <summary>
/// Supplies <see cref="DailyLossLimitRule"/> with the account's P&amp;L since the trading-day
/// anchor. The host owns the day boundary and the anchor's durability; the rule owns only the
/// comparison.
/// </summary>
public interface IDailyPnlSource
{
    /// <summary>Measures the current trading day. Must not throw for missing data; report it instead.</summary>
    DailyPnlMeasurement Measure();
}

/// <summary>
/// Pre-trade daily loss limit. Once the account's loss since the trading-day anchor reaches the
/// configured <see cref="DailyLossLimitOptions.MaxDailyLoss"/>, orders that open or increase
/// exposure are refused with <see cref="LimitReachedCode"/>; orders the operator controls confirm
/// only reduce an existing position are still admitted, flagged, so the desk can de-risk.
/// <para>
/// Declared <see cref="RiskRuleSeverity.Error"/>, not Critical. A daily limit expires at the day
/// boundary: a Critical breach would latch the execution circuit breaker and sweep working orders,
/// including resting reductions, leaving a halt that outlives the day it was meant for and that only
/// an operator can clear. Rejecting each new opening order keeps the limit exactly as long as the
/// day's loss stands. The drawdown circuit breaker remains the desk-wide halt.
/// </para>
/// <para>
/// With the limit configured, a day whose P&amp;L cannot be measured (no portfolio state, a held
/// position without a live mark, no positive equity, incomplete broker evidence, an unreadable
/// anchor) refuses
/// opening orders as <see cref="RiskValidationResult.Unmeasurable"/> rather than approving them:
/// a loss limit an unmeasured book sails past is not a limit. Confirmed reductions still pass.
/// Unconfigured, the rule approves without measuring.
/// </para>
/// <para>
/// Per-run loss limits are not enforced here: the order request carries no run identity and the
/// live run's P&amp;L is held privately by its session, so this rule is account-level only.
/// </para>
/// </summary>
public sealed class DailyLossLimitRule : IRiskRule
{
    /// <summary>Rejection code for an opening order placed after the day's loss reached the limit.</summary>
    public const string LimitReachedCode = "DAILY_LOSS_LIMIT_REACHED";

    /// <summary>Flag code for a confirmed reduction admitted past a reached or unmeasurable limit.</summary>
    public const string ReductionAdmittedCode = "DAILY_LOSS_REDUCTION_ADMITTED";

    /// <summary>Rejection code for an opening order on a day whose P&amp;L cannot be measured.</summary>
    public const string UnmeasurableCode = "DAILY_LOSS_UNMEASURABLE";

    private readonly IDailyPnlSource _source;
    private readonly DailyLossLimitOptions _options;
    private readonly Func<OrderRequest, bool> _isConfirmedReduction;
    private readonly ILogger<DailyLossLimitRule> _logger;

    /// <param name="source">The trading day's P&amp;L.</param>
    /// <param name="options">The configured limit. Validated here, so an unenforceable limit fails composition.</param>
    /// <param name="isConfirmedReduction">
    /// The close-only test the operator controls apply while the circuit breaker is open. It must
    /// return false for anything it cannot establish as a reduction.
    /// </param>
    /// <param name="logger">Diagnostics.</param>
    public DailyLossLimitRule(
        IDailyPnlSource source,
        DailyLossLimitOptions options,
        Func<OrderRequest, bool> isConfirmedReduction,
        ILogger<DailyLossLimitRule> logger)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Validate();
        _isConfirmedReduction = isConfirmedReduction ?? throw new ArgumentNullException(nameof(isConfirmedReduction));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RuleName => "DailyLossLimit";

    /// <inheritdoc />
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    /// <inheritdoc />
    public RiskValidationResult? TryEvaluate(OrderRequest request) => Evaluate(request);

    /// <inheritdoc />
    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Evaluate(request));
    }

    private RiskValidationResult Evaluate(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_options.MaxDailyLoss is not { } limit)
        {
            return RiskValidationResult.NotApplicable();
        }

        var measurement = _source.Measure();
        if (measurement.DailyPnl is not { } dailyPnl)
        {
            var reason = $"Daily loss limit: {measurement.UnmeasurableReason ?? "daily P&L is unavailable."}";
            if (_isConfirmedReduction(request))
            {
                return RiskValidationResult.ApprovedWithWarnings(
                    $"{reason} Admitted because the order only reduces an existing position.") with
                {
                    Code = ReductionAdmittedCode,
                    LimitValue = limit
                };
            }

            _logger.LogWarning(
                "Daily loss limit rule refused an opening order; the trading day {TradingDate} P&L cannot be measured",
                measurement.TradingDate);
            return RiskValidationResult.Unmeasurable(reason) with
            {
                Code = UnmeasurableCode,
                LimitValue = limit
            };
        }

        // Losses are reported as a positive amount so the evidence compares like with like.
        var loss = Math.Max(0m, -dailyPnl);
        if (loss < limit)
        {
            return RiskValidationResult.ApprovedMeasured(loss, limit, "loss since the trading-day anchor");
        }

        var breach = string.Create(
            CultureInfo.InvariantCulture,
            $"Daily loss limit reached: {loss:0.00} lost on {measurement.TradingDate:yyyy-MM-dd} against a {limit:0.00} limit.");
        if (_isConfirmedReduction(request))
        {
            return RiskValidationResult.ApprovedWithWarnings(
                $"{breach} Admitted because the order only reduces an existing position.") with
            {
                Code = ReductionAdmittedCode,
                ObservedValue = loss,
                LimitValue = limit
            };
        }

        _logger.LogWarning(
            "Daily loss limit rule refused an opening order; trading day {TradingDate} loss {DailyLoss} reached the {DailyLossLimit} limit",
            measurement.TradingDate,
            loss,
            limit);
        return RiskValidationResult.Rejected($"{breach} Only orders that reduce an existing position are accepted until the next trading day.") with
        {
            Code = LimitReachedCode,
            ObservedValue = loss,
            LimitValue = limit
        };
    }
}
