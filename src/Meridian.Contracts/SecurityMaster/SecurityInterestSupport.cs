namespace Meridian.Contracts.SecurityMaster;

/// <summary>A calculation capability refusal, separate from the validity of the retained terms.</summary>
public sealed record SecurityCashFlowBlockerDto(string Code, string Reason);

/// <summary>Labels that the vanilla bond models cannot represent with the available terms.</summary>
public static class SecurityBondCalculationSupport
{
    public static SecurityCashFlowBlockerDto? UnsupportedStructure(SecurityDetailDto security)
    {
        if (!SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).CarriesBondCouponStructure)
            return null;

        var label = SecurityTermReader.ReadString(StructuredCashFlowTermsResolver.EnumerateTermSources(security), "subclass");
        return label?.Trim().ToUpperInvariant() switch
        {
            "FIXEDTOFLOAT" or "FIXEDTORESET" => new("BondResetTermsRequired",
                "A fixed-to-floating bond requires a reset date and terms for both coupon regimes. A level coupon would misstate its cash flows."),
            "CONVERTIBLE" => new("BondConversionTermsRequired",
                "A convertible bond requires conversion terms and a supported exercise model before calculating yield, risk or future cash flows."),
            _ => null
        };
    }

    public static SecurityCashFlowBlockerDto? LegacyObligationBlocker(SecurityDetailDto security)
    {
        if (!SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).CarriesBondCouponStructure)
            return null;
        if (UnsupportedStructure(security) is { } refusal)
            return refusal;
        var coupon = SecurityTermReader.ReadString(StructuredCashFlowTermsResolver.EnumerateTermSources(security), "couponType");
        return coupon?.Trim().ToUpperInvariant() is "FLOATING" or "STEP" or "INFLATIONLINKED"
            ? new("BondCouponScheduleRequired",
                $"A {coupon} coupon requires a supported schedule and rate evidence. No principal-only forecast was generated.")
            : null;
    }
}

/// <summary>Shared refusal for readers whose cash and posting models cannot represent signed interest.</summary>
public static class SecurityInterestSupport
{
    public const string NegativeInterestUnsupported = "NegativeInterestUnsupported";
    public const string NegativeInterestReason = "Negative interest requires a supported signed-interest model; no cash flows or accruals were generated.";

    public static SecurityCashFlowBlockerDto NegativeInterestBlocker { get; } =
        new(NegativeInterestUnsupported, NegativeInterestReason);
}

/// <summary>
/// Shared refusal for the legacy leg projection, whose schedules carry amounts without a currency:
/// legs in different currencies cannot be netted or posted without an FX rate, and none is inferred.
/// </summary>
public static class SecurityLegCurrencySupport
{
    public const string MixedCurrencyLegs = "MixedCurrencyLegs";

    /// <summary>Names each leg's currency so the operator can see which legs disagree.</summary>
    public static SecurityCashFlowBlockerDto MixedCurrencyLegsBlocker(IEnumerable<(string LegId, string Currency)> legs)
        => new(MixedCurrencyLegs,
            "Cash-flow legs are in different currencies ("
            + string.Join(", ", legs.Select(static leg => $"'{leg.LegId}' is in {leg.Currency}"))
            + "); amounts in different currencies cannot be netted and no FX conversion is inferred. No cash flows were generated.");
}
