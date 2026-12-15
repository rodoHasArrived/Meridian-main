using System.Globalization;
using Meridian.Contracts.Backfill;
using Meridian.Core.Config;

namespace Meridian.Application.Backfill;

/// <summary>
/// Models the monetary cost of a proposed acquisition under an operator-declared pricing plan.
/// </summary>
/// <remarks>
/// <para>Methodology, in the plan's usage unit (requests or credits):</para>
/// <list type="bullet">
/// <item><description>Proposed units = requests × units per request. Requests and units are never interchanged.</description></item>
/// <item><description>Included units remaining = max(0, included − used before the acquisition).</description></item>
/// <item><description>Units beyond the allowance = proposed − min(proposed, remaining). Only these are priced.</description></item>
/// <item><description>Incremental charge = units beyond × overage price. The fixed fee is never part of it.</description></item>
/// <item><description>Modeled period total = fixed fee + max(0, used + proposed − included) × overage price.</description></item>
/// </list>
/// <para>Unknown allowance, usage, overage price, or fee are not treated as zero: the result carries a
/// lower bound, an upper bound where one exists, the count of unpriced units, and <c>IsComplete = false</c>.
/// A plan that refuses overage models no charge for refused units and flags the allowance breach.
/// Results are modeled estimates, never invoices.</para>
/// </remarks>
public static class AcquisitionCostModel
{
    public const string UsageOperatorEntered = "operator-entered";
    public const string UsageHostObserved = "host-observed";
    public const string UsageUnknown = "unknown";

    private static readonly HashSet<string> Units = new(StringComparer.Ordinal) { "requests", "credits" };
    private static readonly HashSet<string> Periods = new(StringComparer.Ordinal) { "monthly", "daily", "annual" };
    private static readonly HashSet<string> Verifications = new(StringComparer.Ordinal)
        { "verified", "user-configured", "vendor-documented", "estimated", "unverified" };

    /// <summary>
    /// Selects the single plan revision effective on <paramref name="date"/>. Returns null with a reason
    /// when none applies, several overlap, or the applicable revision is invalid.
    /// </summary>
    public static ProviderPricingPlanConfig? SelectPlan(
        IReadOnlyCollection<ProviderPricingPlanConfig>? plans, DateOnly date, out string? unavailableReason)
    {
        unavailableReason = null;
        if (plans is not { Count: > 0 })
        {
            unavailableReason = "No pricing plan is declared for this provider.";
            return null;
        }

        var effective = plans.Where(plan => plan is not null &&
            (plan.EffectiveFrom is null || plan.EffectiveFrom <= date) &&
            (plan.EffectiveTo is null || plan.EffectiveTo >= date)).ToArray();
        if (effective.Length == 0)
        {
            unavailableReason = $"No declared pricing plan is effective on {date:yyyy-MM-dd}.";
            return null;
        }

        if (effective.Length > 1)
        {
            unavailableReason = $"{effective.Length} declared pricing plans overlap on {date:yyyy-MM-dd}; correct their effective dates.";
            return null;
        }

        var problem = Validate(effective[0]);
        if (problem is not null)
        {
            unavailableReason = $"The pricing plan '{effective[0].PlanName}' is invalid: {problem}";
            return null;
        }

        return effective[0];
    }

    /// <summary>Returns a description of the first invalid field, or null when the plan is usable.</summary>
    public static string? Validate(ProviderPricingPlanConfig plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(plan.PlanName))
            return "a plan name is required.";
        if (plan.Currency is not { Length: 3 } || !plan.Currency.All(char.IsAsciiLetterUpper))
            return "the currency must be a three-letter upper-case ISO 4217 code.";
        if (!Periods.Contains(plan.BillingPeriod))
            return "the billing period must be monthly, daily, or annual.";
        if (!Units.Contains(plan.UsageUnit))
            return "the usage unit must be requests or credits.";
        if (!Verifications.Contains(plan.Verification))
            return "the verification status must be verified, user-configured, vendor-documented, estimated, or unverified.";
        if (plan.UnitsPerHistoricalRequest < 1)
            return "units per historical request must be at least 1.";
        if (plan.UsageUnit == "requests" && plan.UnitsPerHistoricalRequest != 1)
            return "a request-metered plan consumes exactly one unit per request.";
        if (plan.FixedFeePerPeriod is < 0 || plan.OverageUnitPrice is < 0)
            return "monetary amounts cannot be negative.";
        if (plan.IncludedUnitsPerPeriod is < 0 || plan.UnitsUsedThisPeriod is < 0)
            return "unit counts cannot be negative.";
        if (plan.EffectiveFrom is { } from && plan.EffectiveTo is { } to && to < from)
            return "the effective end date precedes the start date.";
        return null;
    }

    /// <summary>
    /// Models the cost of <paramref name="proposedRequests"/> historical requests under <paramref name="plan"/>.
    /// </summary>
    /// <param name="observedUnitsThisPeriod">
    /// Host-observed usage for the current billing period in the plan's unit, used only when the operator
    /// has not entered current usage. Other clients sharing the account are not included.
    /// </param>
    public static AcquisitionCostEstimate Estimate(
        string providerId, ProviderPricingPlanConfig plan, long proposedRequests, DateTimeOffset now,
        long? observedUnitsThisPeriod = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegative(proposedRequests);
        var problem = Validate(plan);
        if (problem is not null)
            throw new ArgumentException($"The pricing plan is invalid: {problem}", nameof(plan));

        var assumptions = new List<string>
        {
            $"Modeled from the {plan.Verification} plan '{plan.PlanName}'; not a vendor invoice or quote.",
            "Every dispatched request is assumed billable, including retries and failed requests."
        };
        if (plan.UsageUnit == "credits")
            assumptions.Add($"Each historical request consumes {plan.UnitsPerHistoricalRequest.ToString(CultureInfo.InvariantCulture)} credit(s).");

        long? used = null;
        var usageSource = UsageUnknown;
        DateTimeOffset? usageAsOf = null;
        if (plan.UnitsUsedThisPeriod is { } entered)
        {
            if (plan.UsageAsOf is not { } readAt)
            {
                assumptions.Add("Entered usage has no recorded date and is ignored.");
            }
            else if (readAt > now || !SamePeriod(plan.BillingPeriod, readAt, now))
            {
                assumptions.Add($"Entered usage was read on {readAt:yyyy-MM-dd}, outside the current billing period, and is ignored.");
            }
            else
            {
                used = entered;
                usageSource = UsageOperatorEntered;
                usageAsOf = readAt;
                assumptions.Add($"Usage to date was entered for {readAt:yyyy-MM-dd HH:mm} UTC; later usage is not included.");
            }
        }

        if (used is null && observedUnitsThisPeriod is >= 0)
        {
            used = observedUnitsThisPeriod;
            usageSource = UsageHostObserved;
            usageAsOf = now;
            assumptions.Add("Usage to date is this host's observation; other clients sharing the account are not included.");
        }

        if (used is null)
            assumptions.Add("Usage to date in this billing period is unknown, so the allowance position is a range.");

        return Compute(new Terms(providerId, plan.PlanName, plan.Currency, plan.BillingPeriod, plan.UsageUnit,
            plan.Verification, plan.SourceUrl, plan.EffectiveFrom, plan.EffectiveTo, plan.UnitsPerHistoricalRequest,
            plan.IncludedUnitsPerPeriod, used, usageSource, usageAsOf, plan.OverageAllowed, plan.FixedFeePerPeriod,
            plan.OverageUnitPrice), proposedRequests, assumptions);
    }

    /// <summary>
    /// Re-applies a retained estimate's snapshotted terms to an observed request count, so a receipt is
    /// priced with the plan in force at submission rather than whatever is configured today.
    /// </summary>
    public static AcquisitionCostEstimate Reprice(AcquisitionCostEstimate estimate, long actualRequests)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentOutOfRangeException.ThrowIfNegative(actualRequests);
        var assumptions = estimate.Assumptions
            .Where(assumption => !assumption.StartsWith("Repriced", StringComparison.Ordinal))
            .Append("Repriced from the observed request count with the terms retained at submission.")
            .ToList();
        return Compute(new Terms(estimate.ProviderId, estimate.PlanName, estimate.Currency, estimate.BillingPeriod,
            estimate.UsageUnit, estimate.Verification, estimate.SourceUrl, estimate.PlanEffectiveFrom, estimate.PlanEffectiveTo,
            estimate.UnitsPerRequest, estimate.IncludedUnitsPerPeriod, estimate.UnitsUsedBeforeAcquisition,
            estimate.UsageSource, estimate.UsageAsOf, estimate.OverageAllowed, estimate.FixedFeePerPeriod,
            estimate.OverageUnitPrice), actualRequests, assumptions);
    }

    private static AcquisitionCostEstimate Compute(Terms terms, long requests, List<string> assumptions)
    {
        var units = checked(requests * terms.UnitsPerRequest);
        long? remaining = terms.Included is { } included && terms.Used is { } used
            ? Math.Max(0, included - used)
            : null;

        // Units beyond the allowance: exact when both allowance and usage are known; otherwise a range.
        long beyondMin, beyondMax;
        if (remaining is { } left)
        {
            beyondMin = beyondMax = units - Math.Min(units, left);
        }
        else if (terms.Included is { } allowance)
        {
            beyondMin = Math.Max(0, units - allowance);
            beyondMax = units;
        }
        else
        {
            beyondMin = 0;
            beyondMax = units;
            assumptions.Add("The included allowance is unknown.");
        }

        decimal? incremental;
        decimal lower;
        decimal? upper;
        long unpriced = 0;
        if (!terms.OverageAllowed)
        {
            incremental = 0m;
            lower = 0m;
            upper = 0m;
            if (beyondMax > 0)
                assumptions.Add("The plan refuses usage beyond its allowance; refused units are not billed and will not be served.");
        }
        else if (terms.OveragePrice is { } price)
        {
            lower = beyondMin * price;
            upper = beyondMax * price;
            incremental = beyondMin == beyondMax ? lower : null;
        }
        else
        {
            lower = 0m;
            upper = beyondMax == 0 ? 0m : null;
            incremental = beyondMax == 0 ? 0m : null;
            unpriced = beyondMax;
            if (beyondMax > 0)
                assumptions.Add("The overage price is unknown; units beyond the allowance are unpriced, not free.");
        }

        // Whole-period total: fixed fee plus every unit beyond the allowance this period.
        long? periodBeyond = terms.Included is { } periodAllowance && terms.Used is { } periodUsed
            ? checked(Math.Max(0, periodUsed - periodAllowance) + beyondMin)
            : null;
        var periodBeyondMin = periodBeyond ?? beyondMin;
        var overageKnown = terms.OverageAllowed && terms.OveragePrice is { } knownPrice ? periodBeyondMin * knownPrice : 0m;
        var knownPortion = (terms.FixedFee ?? 0m) + overageKnown;
        decimal? periodTotal = terms.FixedFee is not null && periodBeyond is { } exactBeyond &&
            (exactBeyond == 0 || !terms.OverageAllowed || terms.OveragePrice is not null)
                ? knownPortion
                : null;
        if (terms.FixedFee is null)
            assumptions.Add("The fixed subscription fee is unknown and excluded from the known period total.");

        return new AcquisitionCostEstimate(
            terms.ProviderId, terms.PlanName, terms.Currency, terms.BillingPeriod, terms.UsageUnit, terms.Verification,
            terms.SourceUrl, terms.EffectiveFrom, terms.EffectiveTo, requests, terms.UnitsPerRequest, units, terms.Included,
            terms.Used, terms.UsageSource, terms.UsageAsOf, remaining, beyondMin, beyondMax, terms.OverageAllowed,
            terms.FixedFee, terms.OveragePrice, incremental, lower, upper, unpriced, periodTotal, knownPortion,
            ExceedsPlanAllowance: beyondMin > 0,
            MayExceedPlanAllowance: beyondMax > 0,
            IsComplete: incremental is not null && periodTotal is not null &&
                (!terms.OverageAllowed || terms.OveragePrice is not null),
            Assumptions: assumptions.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static bool SamePeriod(string period, DateTimeOffset a, DateTimeOffset b)
    {
        var x = a.UtcDateTime;
        var y = b.UtcDateTime;
        return period switch
        {
            "daily" => x.Date == y.Date,
            "annual" => x.Year == y.Year,
            _ => x.Year == y.Year && x.Month == y.Month
        };
    }

    private sealed record Terms(
        string ProviderId, string PlanName, string Currency, string BillingPeriod, string UsageUnit, string Verification,
        string? SourceUrl, DateOnly? EffectiveFrom, DateOnly? EffectiveTo, int UnitsPerRequest, long? Included, long? Used,
        string UsageSource, DateTimeOffset? UsageAsOf, bool OverageAllowed, decimal? FixedFee, decimal? OveragePrice);
}
