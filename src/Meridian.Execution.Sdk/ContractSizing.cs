namespace Meridian.Execution.Sdk;

/// <summary>
/// Contract-multiplier rule shared by every valuation that reads a multiplier already stamped on
/// an order, fill or position.
/// </summary>
public static class ContractSizing
{
    /// <summary>
    /// The stamped multiplier when it is positive, otherwise 1. Zero or a negative value means no
    /// multiplier was recorded (the default of an unset <see langword="decimal"/>), and such a
    /// row is valued as an outright: one unit of the instrument per unit of quantity.
    /// </summary>
    /// <remarks>
    /// This is only the floor. It does not choose a multiplier for an option whose contract
    /// identity is known but unsized (<see cref="OptionContractSizing.ResolveMultiplier"/> assumes
    /// 100 there), and it is not for the booking paths that refuse a non-positive multiplier
    /// rather than value through it.
    /// </remarks>
    public static decimal MultiplierOrOne(decimal contractMultiplier) =>
        contractMultiplier > 0m ? contractMultiplier : 1m;
}
