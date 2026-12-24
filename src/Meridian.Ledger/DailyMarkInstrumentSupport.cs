using Meridian.Contracts.SecurityMaster;

namespace Meridian.Ledger;

/// <summary>
/// Which instruments the daily mark can value. It computes quantity times price, which is wrong by a
/// factor of 100 for a percent-of-par quote and by the contract multiplier for a contract, so those
/// classes are refused. A fair-value-through-P&amp;L class (StructuredNote) converts its own quote
/// convention in <see cref="StructuredNoteAccountingTemplate"/> and stays supported.
/// </summary>
public static class DailyMarkInstrumentSupport
{
    /// <summary>
    /// Why a daily mark of <paramref name="instrumentType"/> is refused, or null when it is not. A
    /// type that names no single catalog class is unclassified and keeps the per-unit reading.
    /// </summary>
    public static string? RefusalFor(string? instrumentType)
    {
        if (StructuredNoteAccountingTemplate.AppliesTo(instrumentType)
            || !SecurityAssetClassCatalog.TryResolveLabel(instrumentType, out var descriptor))
        {
            return null;
        }

        if (descriptor.LotMultiplierTermKey is not null || descriptor.LotUnit == SecurityLotUnitKind.Contracts)
            return $"{descriptor.AssetClass} lots scale by a contract multiplier, which the daily mark does not apply; quantity times price is not their market value.";

        return descriptor.QuoteConvention == SecurityQuoteConvention.PercentOfPar
            ? $"{descriptor.AssetClass} is quoted in percent of par, which the daily mark does not convert; face times price would be 100 times too large. Use the bond position valuation."
            : null;
    }
}
