using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Api;
using Meridian.Ledger;

namespace Meridian.Execution.TaxLotAccounting;

/// <summary>
/// The one explicit mapping between <see cref="TaxLotAccountingMethod"/> and the canonical
/// <see cref="OpenLotReliefMethod"/> vocabulary, with the support <see cref="TaxLotSelectors"/>
/// declares for each canonical method.
/// </summary>
/// <remarks>
/// Members are never renumbered. A new member on either enum fails the mapping (and its
/// architecture test) until it is mapped.
/// </remarks>
public static class TaxLotAccountingMethodMapping
{
    /// <summary>The canonical method for a tax-lot accounting method.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static OpenLotReliefMethod ToReliefMethod(this TaxLotAccountingMethod method) => method switch
    {
        TaxLotAccountingMethod.Fifo => OpenLotReliefMethod.Fifo,
        TaxLotAccountingMethod.Lifo => OpenLotReliefMethod.Lifo,
        TaxLotAccountingMethod.Hifo => OpenLotReliefMethod.Hifo,
        TaxLotAccountingMethod.SpecificId => OpenLotReliefMethod.SpecificId,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Tax-lot accounting method has no canonical relief mapping.")
    };

    /// <summary>
    /// The tax-lot accounting method for a canonical method, or <c>false</c> when the tax-lot
    /// vocabulary cannot express it (<see cref="OpenLotReliefMethod.AverageCost"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static bool TryFromReliefMethod(OpenLotReliefMethod method, out TaxLotAccountingMethod result)
    {
        switch (method)
        {
            case OpenLotReliefMethod.Fifo:
                result = TaxLotAccountingMethod.Fifo;
                return true;
            case OpenLotReliefMethod.Lifo:
                result = TaxLotAccountingMethod.Lifo;
                return true;
            case OpenLotReliefMethod.Hifo:
                result = TaxLotAccountingMethod.Hifo;
                return true;
            case OpenLotReliefMethod.SpecificId:
                result = TaxLotAccountingMethod.SpecificId;
                return true;
            case OpenLotReliefMethod.AverageCost:
                result = default;
                return false;
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no tax-lot mapping decision.");
        }
    }

    /// <summary>
    /// How <see cref="TaxLotSelectors"/> honours <paramref name="method"/>. Specific
    /// identification is strict: an unknown lot id or an uncovered quantity throws rather than
    /// falling back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static LotReliefMethodSupport SelectorSupport(OpenLotReliefMethod method) => method switch
    {
        OpenLotReliefMethod.Fifo or OpenLotReliefMethod.Lifo or OpenLotReliefMethod.Hifo or OpenLotReliefMethod.SpecificId
            => LotReliefMethodSupport.Supported,
        OpenLotReliefMethod.AverageCost => LotReliefMethodSupport.Unsupported,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no declared tax-lot selector support.")
    };
}

/// <summary>
/// The support the paper-trading position book (<c>PaperPosition.ConsumeLots</c>) declares for
/// each canonical <see cref="OpenLotReliefMethod"/>. The mapping itself is
/// <see cref="PositionLotSelectionMethodMapping"/>.
/// </summary>
public static class PaperPositionLotReliefSupport
{
    /// <summary>
    /// How the paper position book honours <paramref name="method"/>. Its relief takes no lot
    /// instruction, so specific identification is relieved FIFO.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static LotReliefMethodSupport For(OpenLotReliefMethod method) => method switch
    {
        OpenLotReliefMethod.Fifo or OpenLotReliefMethod.Lifo or OpenLotReliefMethod.Hifo => LotReliefMethodSupport.Supported,
        OpenLotReliefMethod.SpecificId => LotReliefMethodSupport.FifoFallback,
        OpenLotReliefMethod.AverageCost => LotReliefMethodSupport.Unsupported,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no declared paper position support.")
    };
}
