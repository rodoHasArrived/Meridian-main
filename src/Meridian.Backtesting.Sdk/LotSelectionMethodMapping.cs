using Meridian.Contracts.Accounting.Lots;
using Meridian.Ledger;

namespace Meridian.Backtesting.Sdk;

/// <summary>
/// The one explicit mapping between <see cref="LotSelectionMethod"/> and the canonical
/// <see cref="OpenLotReliefMethod"/> vocabulary, with the support the native backtest portfolio
/// declares for each canonical method.
/// </summary>
/// <remarks>
/// <see cref="LotSelectionMethod"/> values travel in serialized account rules, so its members are
/// never renumbered; this mapping is how it lines up with the other lot vocabularies. A new member
/// on either enum fails the mapping (and its architecture test) until it is mapped.
/// </remarks>
public static class LotSelectionMethodMapping
{
    /// <summary>The canonical method for a backtest lot-selection method.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static OpenLotReliefMethod ToReliefMethod(this LotSelectionMethod method) => method switch
    {
        LotSelectionMethod.Fifo => OpenLotReliefMethod.Fifo,
        LotSelectionMethod.Lifo => OpenLotReliefMethod.Lifo,
        LotSelectionMethod.Hifo => OpenLotReliefMethod.Hifo,
        LotSelectionMethod.SpecificId => OpenLotReliefMethod.SpecificId,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Lot selection method has no canonical relief mapping.")
    };

    /// <summary>
    /// The backtest lot-selection method for a canonical method, or <c>false</c> when the backtest
    /// vocabulary cannot express it (<see cref="OpenLotReliefMethod.AverageCost"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static bool TryFromReliefMethod(OpenLotReliefMethod method, out LotSelectionMethod result)
    {
        switch (method)
        {
            case OpenLotReliefMethod.Fifo:
                result = LotSelectionMethod.Fifo;
                return true;
            case OpenLotReliefMethod.Lifo:
                result = LotSelectionMethod.Lifo;
                return true;
            case OpenLotReliefMethod.Hifo:
                result = LotSelectionMethod.Hifo;
                return true;
            case OpenLotReliefMethod.SpecificId:
                result = LotSelectionMethod.SpecificId;
                return true;
            case OpenLotReliefMethod.AverageCost:
                result = default;
                return false;
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no backtest mapping decision.");
        }
    }

    /// <summary>
    /// How the native backtest portfolio honours <paramref name="method"/>. Specific
    /// identification relieves the nominated lot first; a close that names no open lot is relieved
    /// FIFO and disclosed on the result as <c>lot-specific-id-fallback-fifo</c>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static LotReliefMethodSupport BacktestSupport(OpenLotReliefMethod method) => method switch
    {
        OpenLotReliefMethod.Fifo or OpenLotReliefMethod.Lifo or OpenLotReliefMethod.Hifo => LotReliefMethodSupport.Supported,
        OpenLotReliefMethod.SpecificId => LotReliefMethodSupport.FifoFallback,
        OpenLotReliefMethod.AverageCost => LotReliefMethodSupport.Unsupported,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no declared backtest support.")
    };
}
