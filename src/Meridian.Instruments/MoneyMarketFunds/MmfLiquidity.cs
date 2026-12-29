using Meridian.Contracts.Treasury;

namespace Meridian.Instruments.MoneyMarketFunds;

/// <summary>Operational liquidity decisions shared by both money market fund stores.</summary>
internal static class MmfLiquidity
{
    private const int LiquidWamThresholdDays = 60;

    internal static MmfLiquidityState Classify(
        Guid securityId,
        bool isActive,
        int? wamDays,
        IReadOnlyDictionary<Guid, MmfLiquidityState> overrides)
    {
        if (!isActive)
            return MmfLiquidityState.Inactive;

        if (overrides.TryGetValue(securityId, out var state))
            return state;

        // Preserve the operational default for funds with no reported maturity.
        return wamDays > LiquidWamThresholdDays ? MmfLiquidityState.Restricted : MmfLiquidityState.Liquid;
    }

    internal static bool Matches(
        MmfSearchQuery query,
        Guid securityId,
        bool isActive,
        int? wamDays,
        IReadOnlyDictionary<Guid, MmfLiquidityState> overrides)
    {
        // A maturity cap requires an observed WAM, even for an explicit Liquid override.
        if (query.MaxWamDays is int cap && (wamDays is null || wamDays > cap))
            return false;

        return query.LiquidityState is not { } requested
            || Classify(securityId, isActive, wamDays, overrides) == requested;
    }
}
