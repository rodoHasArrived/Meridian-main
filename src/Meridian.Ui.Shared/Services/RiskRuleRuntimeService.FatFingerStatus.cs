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

/// <summary>Fat-finger rule status for the risk controls panel.</summary>
public sealed partial class RiskRuleRuntimeService
{
    private RiskRuleStatusDto BuildFatFingerStatus(
        IReadOnlyList<ExecutionAuditEntry> auditEntries,
        DateTimeOffset asOf)
    {
        // One reading of both limbs, for the same reason enforcement takes one: two separately
        // locked reads can straddle a two-field update and observe a pair that never existed.
        // Here the consequence is a status claim rather than an approval — the panel would report
        // the rule unconfigured while both the old and the new configuration enforce a rail — and
        // a guardrail that misreports itself is the failure this whole status surface exists to
        // prevent.
        var (maxQuantity, maxDeviationPercent) = FatFingerThresholds;

        // An unmeasurable refusal is not a breach: the rule refused an order it could not price
        // rather than measuring one past a band. Both rejections carry "fat-finger" text, so
        // without this split the dashboard would report a measured band violation for an hour
        // whenever a quote went missing - the exact claim the unmeasurable outcome exists to avoid.
        //
        // The split runs over the FULL audit set, before any truncation. FindViolationEntries keeps
        // only the five most recent matches, so classifying afterwards would let five fresh
        // missing-quote refusals push a real breach out of the window entirely and drop the rule
        // from Constrained back to Observe while the breach was still live.
        var unmeasurable = auditEntries.Where(IsUnmeasurableRefusal).ToList();
        var measured = auditEntries.Except(unmeasurable).ToList();

        // Both actions: the rule gates amendments as well as submissions, and a refused amendment
        // is audited as OrderModifyRejected. Matching only OrderRejected reported the rule healthy
        // while it was actively refusing aggressive modifications.
        string[] rejectionActions = ["OrderRejected", "OrderModifyRejected"];
        var violationEntries = FindViolationEntries(measured, rejectionActions, textHint: "fat-finger", asOf);
        var unmeasurableEntries = FindViolationEntries(unmeasurable, rejectionActions, textHint: "fat-finger", asOf);

        var violations = DescribeViolations(violationEntries, "fat-finger");
        var configured = maxQuantity.HasValue || maxDeviationPercent.HasValue;
        var breached = HasLiveViolation(violationEntries, asOf);
        var pricingGap = !breached && HasLiveViolation(unmeasurableEntries, asOf);
        var state = breached
            ? "Constrained"
            : pricingGap
                ? "Observe"
                : configured ? "Healthy" : "Observe";
        var summary = breached
            ? "Recent orders were rejected by the fat-finger quantity ceiling, price-deviation band, or wrong-side stop trigger."
            : pricingGap
                ? "Recent priced orders were refused because no reference price was available to measure them; no band was breached."
                : configured
                    ? "Fat-finger bands are configured and no recent breaches were detected."
                    : "No fat-finger bands are configured; the rule approves all orders.";

        var threshold = (maxQuantity, maxDeviationPercent) switch
        {
            (not null, not null) =>
                $"reject > {maxQuantity.Value.ToString("G29", CultureInfo.InvariantCulture)} qty, "
                + $"reject > {maxDeviationPercent.Value.ToString("G29", CultureInfo.InvariantCulture)}% through market",
            (not null, null) => $"reject > {maxQuantity.Value.ToString("G29", CultureInfo.InvariantCulture)} qty",
            (null, not null) => $"reject > {maxDeviationPercent.Value.ToString("G29", CultureInfo.InvariantCulture)}% through market",
            _ => "unconfigured"
        };

        return new RiskRuleStatusDto(
            RuleName: "FatFinger",
            State: state,
            Summary: summary,
            IsBreached: breached,
            Threshold: threshold,
            // The gate measures each order on its own, so there is no standing value to report
            // between orders. Saying so beats printing a zero that reads like measured headroom.
            CurrentValue: configured ? "per-order" : "not enforced",
            AsOf: asOf,
            RecentViolations: violations.Count > 0
                ? violations
                : pricingGap
                    ? DescribeViolations(unmeasurableEntries, "fat-finger")
                    : violations,
            UtilizationPercent: null,
            Severity: "Error");
    }
}
