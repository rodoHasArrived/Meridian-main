using Meridian.Contracts.SecurityMaster;

namespace Meridian.Execution.Sdk;

/// <summary>One interpretation of the normalized three-level options approval scale.</summary>
public static class OptionsEntitlement
{
    public const int ClosingLevel = 1;
    public const int OpeningLongLevel = 2;
    public const int SpreadLevel = 3;

    public static int? EffectiveLevel(int? approved, int? trading) =>
        approved.HasValue && trading.HasValue ? Math.Min(approved.Value, trading.Value) : trading ?? approved;

    /// <summary>
    /// Level one covers a covered sale or closing order. A buy with no stated intent may
    /// open a long option and needs level two. A spread needs level three. A null result
    /// means there is no option requirement, never that a broker reported level zero.
    /// </summary>
    public static int? RequiredLevel(OrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Legs is { Count: > 1 } || IsSpread(request))
            return SpreadLevel;
        // A typed intent or an unclassified leg still needs the conservative admission check.
        if (!HasOptionIdentity(request) && !HasOptionHint(request) && !request.PositionIntent.HasValue && request.Legs is not { Count: > 0 })
            return null;
        return OpensLong(request.Side, PositionIntentMetadata.Resolve(request)) ||
            request.Legs?.Any(leg => OpensLong(leg.Side, leg.PositionIntent)) == true ? OpeningLongLevel : ClosingLevel;
    }

    public static bool HasOptionIdentity(OrderRequest request) =>
        request.OptionContract is not null || IsOcc(request.Symbol) ||
        request.Legs?.Any(leg => leg.OptionContract is not null || IsOcc(leg.Symbol)) == true;

    // Metadata can require an additional check, but provider-specific aliases can be
    // contradictory or ignored by a different gateway. They cannot relax equity checks.
    private static bool HasOptionHint(OrderRequest request) =>
        request.Metadata?.Any(pair => pair.Key.ToLowerInvariant() switch
        {
            "asset_class" or "assetclass" or "alpaca:asset_class" =>
                pair.Value?.Contains("option", StringComparison.OrdinalIgnoreCase) == true ||
                ProviderAssetClassCodeCatalog.NormalizeInput(ProviderAssetClassCodeProviders.Alpaca, pair.Value ?? "") ==
                    AlpacaAssetClassCodes.UsOption,
            "sec_type" or "security_type" => ProviderAssetClassCodeCatalog.IsCodeIgnoreCase(
                pair.Value?.Trim(), SecurityAssetClassNames.Option, ProviderAssetClassCodeProviders.InteractiveBrokers),
            "option_instrument_url" => !string.IsNullOrWhiteSpace(pair.Value),
            _ => false
        }) == true;

    private static bool IsSpread(OrderRequest request) =>
        request.Metadata?.Any(pair => (pair.Key.ToLowerInvariant() is "order_class" or "orderclass" or "alpaca:order_class") &&
            string.Equals(pair.Value?.Trim(), "mleg", StringComparison.OrdinalIgnoreCase)) == true;

    private static bool IsOcc(string symbol) =>
        SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol, out _);

    private static bool OpensLong(OrderSide side, PositionIntent? intent) =>
        intent == PositionIntent.BuyToOpen || (intent is null && side == OrderSide.Buy);
}
