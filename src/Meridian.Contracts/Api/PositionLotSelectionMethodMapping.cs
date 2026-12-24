using Meridian.Contracts.Accounting.Lots;

namespace Meridian.Contracts.Api;

/// <summary>
/// The one explicit mapping between <see cref="PositionLotSelectionMethod"/> and the canonical
/// <see cref="OpenLotReliefMethod"/> vocabulary. Engine support for each canonical method is
/// declared by the engine that consumes the selection.
/// </summary>
/// <remarks>
/// Members are never renumbered. A new member on either enum fails the mapping (and its
/// architecture test) until it is mapped.
/// </remarks>
public static class PositionLotSelectionMethodMapping
{
    /// <summary>The canonical method for a position lot-selection method.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static OpenLotReliefMethod ToReliefMethod(this PositionLotSelectionMethod method) => method switch
    {
        PositionLotSelectionMethod.Fifo => OpenLotReliefMethod.Fifo,
        PositionLotSelectionMethod.Lifo => OpenLotReliefMethod.Lifo,
        PositionLotSelectionMethod.Hifo => OpenLotReliefMethod.Hifo,
        PositionLotSelectionMethod.SpecificId => OpenLotReliefMethod.SpecificId,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Position lot selection method has no canonical relief mapping.")
    };

    /// <summary>
    /// The position lot-selection method for a canonical method, or <c>false</c> when the
    /// position vocabulary cannot express it (<see cref="OpenLotReliefMethod.AverageCost"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static bool TryFromReliefMethod(OpenLotReliefMethod method, out PositionLotSelectionMethod result)
    {
        switch (method)
        {
            case OpenLotReliefMethod.Fifo:
                result = PositionLotSelectionMethod.Fifo;
                return true;
            case OpenLotReliefMethod.Lifo:
                result = PositionLotSelectionMethod.Lifo;
                return true;
            case OpenLotReliefMethod.Hifo:
                result = PositionLotSelectionMethod.Hifo;
                return true;
            case OpenLotReliefMethod.SpecificId:
                result = PositionLotSelectionMethod.SpecificId;
                return true;
            case OpenLotReliefMethod.AverageCost:
                result = default;
                return false;
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no position mapping decision.");
        }
    }
}
