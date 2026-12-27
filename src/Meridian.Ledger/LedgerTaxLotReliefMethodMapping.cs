using Meridian.Contracts.Accounting.Lots;

namespace Meridian.Ledger;

/// <summary>
/// The one explicit mapping between <see cref="LedgerTaxLotReliefMethod"/> (persisted on ledger
/// account policies and disposal history) and the canonical <see cref="OpenLotReliefMethod"/>
/// vocabulary, with the support <see cref="LedgerTaxLotReliefProjector"/> declares for each
/// canonical method.
/// </summary>
/// <remarks>
/// Members are never renumbered. A new member on either enum fails the mapping (and its
/// architecture test) until it is mapped.
/// </remarks>
public static class LedgerTaxLotReliefMethodMapping
{
    /// <summary>The canonical method for a ledger relief method.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static OpenLotReliefMethod ToReliefMethod(this LedgerTaxLotReliefMethod method) => method switch
    {
        LedgerTaxLotReliefMethod.Fifo => OpenLotReliefMethod.Fifo,
        LedgerTaxLotReliefMethod.Lifo => OpenLotReliefMethod.Lifo,
        LedgerTaxLotReliefMethod.Hifo => OpenLotReliefMethod.Hifo,
        LedgerTaxLotReliefMethod.SpecificId => OpenLotReliefMethod.SpecificId,
        LedgerTaxLotReliefMethod.AverageCost => OpenLotReliefMethod.AverageCost,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Ledger relief method has no canonical relief mapping.")
    };

    /// <summary>
    /// The ledger relief method for a canonical method. The ledger vocabulary expresses every
    /// canonical method, so this returns <c>false</c> only for future canonical members that have
    /// no ledger decision yet; undefined values throw.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static bool TryFromReliefMethod(OpenLotReliefMethod method, out LedgerTaxLotReliefMethod result)
    {
        switch (method)
        {
            case OpenLotReliefMethod.Fifo:
                result = LedgerTaxLotReliefMethod.Fifo;
                return true;
            case OpenLotReliefMethod.Lifo:
                result = LedgerTaxLotReliefMethod.Lifo;
                return true;
            case OpenLotReliefMethod.Hifo:
                result = LedgerTaxLotReliefMethod.Hifo;
                return true;
            case OpenLotReliefMethod.SpecificId:
                result = LedgerTaxLotReliefMethod.SpecificId;
                return true;
            case OpenLotReliefMethod.AverageCost:
                result = LedgerTaxLotReliefMethod.AverageCost;
                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no ledger mapping decision.");
        }
    }

    /// <summary>
    /// How <see cref="LedgerTaxLotReliefProjector"/> honours <paramref name="method"/>. Specific
    /// identification is strict: no selected lot, a duplicate, or a lot that is not open throws
    /// rather than falling back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined member.</exception>
    public static LotReliefMethodSupport ProjectorSupport(OpenLotReliefMethod method) => method switch
    {
        OpenLotReliefMethod.Fifo or OpenLotReliefMethod.Lifo or OpenLotReliefMethod.Hifo
            or OpenLotReliefMethod.SpecificId or OpenLotReliefMethod.AverageCost => LotReliefMethodSupport.Supported,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Canonical relief method has no declared ledger projector support.")
    };
}
