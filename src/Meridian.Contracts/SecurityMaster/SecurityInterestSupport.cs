namespace Meridian.Contracts.SecurityMaster;

/// <summary>A calculation capability refusal, separate from the validity of the retained terms.</summary>
public sealed record SecurityCashFlowBlockerDto(string Code, string Reason);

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
