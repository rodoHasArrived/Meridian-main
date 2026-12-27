namespace Meridian.Contracts.SecurityMaster;

public enum MarkFreshness { Blocked, Fresh, Stale }

/// <summary>Observation age in elapsed whole days under the source limit effective at the valuation instant.</summary>
public sealed record StaleMarkDecision(
    string PolicyId, int Version, Guid SecurityId, string? AccountId, string SourceId,
    DateTimeOffset EffectiveFrom, DateTimeOffset AsOf, DateTimeOffset PriceAsOf,
    int? MaximumDays, int? AgeDays, MarkFreshness Outcome, string Reason);

/// <summary>
/// Evaluates a single observation. Source selection, fallback, entitlement and close approval
/// belong to their callers. A scenario supplies its own immutable hierarchy and cannot retain a price.
/// </summary>
public static class StaleMarkPolicy
{
    public const string Id = "pricing-hierarchy-stale-mark";
    public const int Version = 1;

    /// <summary>Reject incomplete source rows before sorting or looking up any retained marks.</summary>
    public static bool HasSourceKeys(SecurityPricingHierarchyDto? hierarchy)
        => hierarchy?.Entries is { Count: > 0 } entries
            && entries.All(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.SourceId));

    public static StaleMarkDecision Evaluate(Guid securityId, string? accountId, SecurityPricingHierarchyDto? hierarchy,
        string? sourceId, DateTimeOffset priceAsOf, DateTimeOffset asOf)
        => EvaluateV1(securityId, accountId, hierarchy, sourceId, priceAsOf, asOf);

    private static StaleMarkDecision EvaluateV1(Guid securityId, string? accountId, SecurityPricingHierarchyDto? hierarchy,
        string? sourceId, DateTimeOffset priceAsOf, DateTimeOffset asOf)
    {
        var account = Normalize(accountId);
        var source = sourceId?.Trim() ?? string.Empty;
        StaleMarkDecision Blocked(string reason) => new(Id, 1, securityId, account, source, hierarchy?.AsOf ?? default,
            asOf, priceAsOf, null, null, MarkFreshness.Blocked, reason);

        if (securityId == Guid.Empty || source.Length == 0 || priceAsOf == default || asOf == default
            || hierarchy is null || hierarchy.AsOf == default || !HasSourceKeys(hierarchy))
            return Blocked("MissingMarkInput");
        if (hierarchy.SecurityId != securityId || Normalize(hierarchy.AccountId) != account)
            return Blocked("HierarchyScopeMismatch");
        if (hierarchy.AsOf > asOf || priceAsOf > asOf)
            return Blocked("NotYetEffective");

        var entries = hierarchy.Entries.Where(entry => string.Equals(entry.SourceId?.Trim(), source,
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (entries.Length != 1 || entries[0].MaxDaysStale < 0)
            return Blocked("InvalidSourceLimit");
        var limit = entries[0].MaxDaysStale;
        var age = (asOf - priceAsOf).Days;
        var fresh = age <= limit;
        return new(Id, 1, securityId, account, source, hierarchy.AsOf, asOf, priceAsOf, limit, age,
            fresh ? MarkFreshness.Fresh : MarkFreshness.Stale, fresh ? "WithinSourceLimit" : "SourceLimitExceeded");
    }

    /// <summary>Verify an additive decision without re-reading today's hierarchy or reclassifying a legacy receipt.</summary>
    public static bool MatchesReceipt(SecurityPriceGoldenCopyDto selection, string? accountId)
    {
        if (selection.Freshness is not { } retained)
            return true;
        if (retained.PolicyId != Id || retained.Version != 1 || selection.EvaluatedAsOf is not { } asOf)
            return false;
        var decision = EvaluateV1(selection.SecurityId, accountId, selection.HierarchySnapshot,
            selection.SelectedSource, selection.PriceAsOf, asOf);
        return decision.Outcome != MarkFreshness.Blocked && retained == decision
            && selection.HierarchyAsOf == decision.EffectiveFrom && selection.DaysStale == decision.AgeDays
            && selection.IsStaleFallback == (decision.Outcome == MarkFreshness.Stale);
    }

    private static string? Normalize(string? account) => string.IsNullOrWhiteSpace(account) ? null : account.Trim();
}
