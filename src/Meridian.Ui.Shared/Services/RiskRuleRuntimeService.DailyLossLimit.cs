using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Logging;
using Meridian.Execution.Models;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Risk.Rules;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>Daily loss limit configuration and status for the risk controls panel.</summary>
public sealed partial class RiskRuleRuntimeService
{
    /// <summary>
    /// The daily loss limit as the host composes it: null options where the host does not compose
    /// the rule, and <c>Invalid</c> where the configured limit fails validation (which also fails
    /// composition of the rule, so it is not running). Reading it never throws.
    /// </summary>
    private (Meridian.Risk.Rules.DailyLossLimitOptions? Options, bool Invalid) ResolveDailyLossLimit()
    {
        try
        {
            return (Resolve<Meridian.Risk.Rules.DailyLossLimitOptions>(), false);
        }
        catch (InvalidOperationException)
        {
            return (null, true);
        }
    }

    /// <summary>
    /// Status for the account daily loss limit, measured the way the rule measures it. Reported only
    /// where the host composes the rule and a limit is configured (or configured but unenforceable):
    /// an unset limit is reported by <see cref="GetInactiveControls"/> instead, so a host that never
    /// set one is not told its readiness needs review. Unmeasurable with a limit set is Constrained,
    /// not breached: the rule refuses every opening order until the day can be measured.
    /// </summary>
    private RiskRuleStatusDto? BuildDailyLossLimitStatus(
        IReadOnlyList<ExecutionAuditEntry> auditEntries,
        DateTimeOffset asOf)
    {
        var (options, invalid) = ResolveDailyLossLimit();
        var violationEntries = FindViolationEntries(auditEntries, actionHint: "OrderRejected", textHint: "daily loss", asOf);
        var violations = DescribeViolations(violationEntries, "daily loss");
        if (invalid)
        {
            return new RiskRuleStatusDto(
                RuleName: "DailyLossLimit",
                State: "Observe",
                Summary: DailyLossLimitNotEnforceable,
                IsBreached: false,
                Threshold: "invalid",
                CurrentValue: "not enforced",
                AsOf: asOf,
                RecentViolations: violations,
                UtilizationPercent: null,
                Severity: "Error");
        }

        if (options?.MaxDailyLoss is not { } limit)
        {
            return null;
        }

        var threshold = limit.ToString("G29", CultureInfo.InvariantCulture);
        Meridian.Risk.Rules.DailyPnlMeasurement? measurement;
        try
        {
            measurement = Resolve<Meridian.Risk.Rules.IDailyPnlSource>()?.Measure();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Daily loss limit status could not measure the trading day's P&L.");
            measurement = null;
        }

        if (measurement?.DailyPnl is not { } dailyPnl)
        {
            return new RiskRuleStatusDto(
                RuleName: "DailyLossLimit",
                State: "Constrained",
                Summary: $"The trading day's P&L cannot be measured ({measurement?.UnmeasurableReason ?? "no daily P&L source is available"}); "
                    + "opening orders are refused and only reductions are accepted.",
                IsBreached: false,
                Threshold: threshold,
                CurrentValue: "unmeasurable",
                AsOf: asOf,
                RecentViolations: violations,
                UtilizationPercent: null,
                Severity: "Error");
        }

        // The same comparison the rule makes: a loss at the limit refuses opening orders.
        var loss = Math.Max(0m, -dailyPnl);
        var breached = loss >= limit;
        var utilization = ComputeUtilization(loss, limit);
        var state = breached ? "Constrained" : utilization >= 80m ? "Observe" : "Healthy";
        var summary = breached
            ? string.Create(CultureInfo.InvariantCulture,
                $"Daily loss limit reached: {loss:0.00} lost on {measurement.TradingDate:yyyy-MM-dd}; only orders that reduce a position are accepted until the next trading day.")
            : state == "Observe"
                ? "The day's loss is approaching the daily loss limit."
                : "The day's loss is inside the daily loss limit.";

        return new RiskRuleStatusDto(
            RuleName: "DailyLossLimit",
            State: state,
            Summary: summary,
            IsBreached: breached,
            Threshold: threshold,
            CurrentValue: loss.ToString("F2", CultureInfo.InvariantCulture),
            AsOf: asOf,
            RecentViolations: violations,
            UtilizationPercent: utilization,
            Severity: "Error");
    }
}
