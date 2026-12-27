using Meridian.Contracts.Treasury;

namespace Meridian.Instruments.MoneyMarketFunds;

internal static class MmfSearchRules
{
    internal static string? NormalizeFamily(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToUpperInvariant();

    internal static IOrderedEnumerable<T> Order<T>(
        IEnumerable<T> funds, Func<T, string> name, Func<T, Guid> securityId) =>
        funds.OrderBy(name, StringComparer.Ordinal).ThenBy(securityId);

    internal static bool MatchesReference(
        MmfSearchQuery query,
        string? normalizedFamily,
        string? fundFamily,
        bool isActive,
        bool isSweepEligible,
        bool hasLiquidityFee) =>
        (!query.ActiveOnly || isActive)
        && (query.FundFamily is null || string.Equals(fundFamily, normalizedFamily, StringComparison.Ordinal))
        && (!query.IsSweepEligible.HasValue || isSweepEligible == query.IsSweepEligible.Value)
        && (!query.HasLiquidityFee.HasValue || hasLiquidityFee == query.HasLiquidityFee.Value);
}
