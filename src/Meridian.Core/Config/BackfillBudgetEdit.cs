using System.Text.Json.Serialization;

namespace Meridian.Core.Config;

/// <summary>Only operational controls are writable here. Equivalent-provider approvals have separate review requirements.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BackfillBudgetEdit(
    [property: JsonRequired] int ReserveHeadroomPercent,
    int? MaxConcurrentRequests,
    [property: JsonRequired] bool EnforceDailyAllowance)
{
    public static BackfillBudgetEdit Read(BackfillConfig? config, string provider)
    {
        var policy = Find(config, provider).Value ?? new();
        return new(policy.ReserveHeadroomPercent, policy.MaxConcurrentRequests, policy.EnforceDailyAllowance);
    }

    public BackfillConfig Apply(BackfillConfig? config, string provider)
    {
        if (ReserveHeadroomPercent is < 0 or > 99 || MaxConcurrentRequests is <= 0)
            throw new ArgumentException("Reserve 0–99% and specify a positive concurrency cap or leave it blank.");

        config ??= new();
        var entry = Find(config, provider);
        var budgets = new Dictionary<string, BackfillOperationalBudgetConfig>(config.OperationalBudgets ?? []);
        budgets[entry.Key ?? provider] = new(ReserveHeadroomPercent, MaxConcurrentRequests,
            entry.Value?.ApprovedEquivalentProviders, EnforceDailyAllowance);
        return config with { OperationalBudgets = budgets };
    }

    private static KeyValuePair<string, BackfillOperationalBudgetConfig> Find(BackfillConfig? config, string provider)
        => config?.OperationalBudgets?.FirstOrDefault(pair =>
            string.Equals(pair.Key, provider, StringComparison.OrdinalIgnoreCase)) ?? default;
}
