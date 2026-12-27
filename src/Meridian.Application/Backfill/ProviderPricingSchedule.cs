using System.Text.Json;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Integrity;
using Meridian.Core.Config;

namespace Meridian.Application.Backfill;

public sealed record PricingDraft(string Revision, int? EditIndex, ProviderPricingPlanConfig Terms,
    long SampleRequests, DateOnly SampleDate);

public sealed record PricingComparison(AcquisitionCostEstimate? Current, AcquisitionCostEstimate Proposed,
    string? IncompleteReason);

public sealed class PricingConflictException() : Exception(
    "Another editor changed this schedule. Reload the periods and review your draft before saving.");

/// <summary>Edits the same provider plans used by preview and submission. Receipts own their snapshots.</summary>
public sealed record ProviderPricingSchedule(string Provider, string Revision, ProviderPricingPlanConfig[] Periods)
{
    public static ProviderPricingSchedule Read(AppConfig config, string provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var matches = config.Backfill?.PricingPlans?
            .Where(pair => pair.Key.Equals(provider, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
        if (matches.Length > 1)
            throw new ArgumentException("Duplicate provider keys in the pricing configuration must be resolved first.");
        var key = matches.Length == 0 ? provider : matches[0].Key;
        var periods = matches.Length == 0 ? [] : matches[0].Value ?? [];
        var revision = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(periods));
        return new(key, revision, periods);
    }

    public static (AppConfig Config, PricingComparison Result) Evaluate(
        AppConfig config, string provider, PricingDraft draft, DateTimeOffset now, bool save)
    {
        var schedule = Read(config, provider);
        if (draft.Revision != schedule.Revision ||
            draft.EditIndex is { } index && (index < 0 || index >= schedule.Periods.Length))
            throw new PricingConflictException();

        var terms = draft.Terms ?? throw new ArgumentException("Enter pricing terms.");
        if (AcquisitionCostModel.Validate(terms) is { } error)
            throw new ArgumentException($"Check the pricing terms. {error}");
        if (terms.EffectiveFrom is null || terms.EffectiveTo is null)
            throw new ArgumentException("Enter both effective dates.");
        if (draft.SampleDate < terms.EffectiveFrom || draft.SampleDate > terms.EffectiveTo || draft.SampleRequests < 0)
            throw new ArgumentException("Enter a nonnegative request count and a sample date within the period.");

        var periods = schedule.Periods.Where((_, i) => i != draft.EditIndex).Append(terms)
            .OrderBy(p => p.EffectiveFrom).ToArray();
        for (var i = 1; i < periods.Length; i++)
        {
            if ((periods[i - 1].EffectiveTo ?? DateOnly.MaxValue) >= (periods[i].EffectiveFrom ?? DateOnly.MinValue))
                throw new ArgumentException("Pricing periods overlap. End the earlier period before the next one starts.");
        }

        var at = draft.SampleDate == DateOnly.FromDateTime(now.UtcDateTime)
            ? now : new DateTimeOffset(draft.SampleDate.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var original = AcquisitionCostModel.SelectPlan(schedule.Periods, draft.SampleDate, out _);
        var current = original is null ? null : AcquisitionCostModel.Estimate(provider, original, draft.SampleRequests, at);
        var proposed = AcquisitionCostModel.Estimate(provider, terms, draft.SampleRequests, at);
        var missing = new List<string>();
        if (terms.FixedFeePerPeriod is null)
            missing.Add("fixed fee");
        if (terms.IncludedUnitsPerPeriod is null)
            missing.Add("included units");
        if (proposed.UnitsUsedBeforeAcquisition is null)
            missing.Add("usage and a timestamp in the sample billing period, no later than the sample");
        if (terms.OverageAllowed && terms.OverageUnitPrice is null)
            missing.Add("overage price");
        var reason = missing.Count == 0 ? null : $"Incomplete estimate. Enter {string.Join(", ", missing)}.";
        var comparison = new PricingComparison(current, proposed, reason);
        if (!save)
            return (config, comparison);
        if (reason is not null)
            throw new ArgumentException(reason);

        var backfill = config.Backfill ?? new BackfillConfig();
        var plans = new Dictionary<string, ProviderPricingPlanConfig[]>(backfill.PricingPlans ?? [])
        {
            [schedule.Provider] = periods
        };
        return (config with { Backfill = backfill with { PricingPlans = plans } }, comparison);
    }
}
