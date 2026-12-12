using System.Globalization;

namespace Meridian.Execution.Sdk;

/// <summary>
/// Reads the contract multiplier an order's option identity declares. Order admission sizing and
/// the pre-trade notional rules both measure contracts through this one reading, so an order
/// cannot be sized under one multiplier and limited under another.
/// </summary>
public static class OptionContractSizing
{
    /// <summary>
    /// Multiplier assumed when a broker adapter did not stamp a usable one. Equity options are
    /// 100 across every venue Meridian routes to, and assuming 1 would under-measure a contract
    /// order by two orders of magnitude.
    /// </summary>
    public const decimal DefaultContractMultiplier = 100m;

    /// <summary>
    /// Units of the underlying per contract: 1 when there is no option identity (an outright),
    /// the declared multiplier when it parses as a positive invariant-culture number, otherwise
    /// <see cref="DefaultContractMultiplier"/>.
    /// </summary>
    public static decimal ResolveMultiplier(OptionContractIdentity? contract)
    {
        if (contract is null)
        {
            return 1m;
        }

        return decimal.TryParse(
            contract.Multiplier,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var parsed) && parsed > 0m
            ? parsed
            : DefaultContractMultiplier;
    }
}
