using Meridian.Contracts.SecurityMaster;

namespace Meridian.Ledger;

/// <summary>
/// Which instruments the daily mark can value. It computes quantity times price, which is wrong by a
/// factor of 100 for a percent-of-par quote and by the contract size for a contract, so those are
/// refused. A class sized by a contract term is marked only when the Security Master records a size of
/// exactly 1, such as a spot commodity counted and quoted in one unit; a missing size is not assumed
/// to be 1, as the quoted-price valuation does not assume it either. A fair-value-through-P&amp;L class
/// (StructuredNote) converts its own quote convention in <see cref="StructuredNoteAccountingTemplate"/>.
/// </summary>
public static class DailyMarkInstrumentSupport
{
    /// <summary>
    /// Why a daily mark of <paramref name="instrumentType"/> is refused, or null when it is not. A
    /// type that names no single catalog class is unclassified and keeps the per-unit reading.
    /// </summary>
    /// <param name="instrumentType">The asset class or label of the held instrument.</param>
    /// <param name="contractMultiplier">Its recorded contract size or multiplier; null when none is recorded.</param>
    public static string? RefusalFor(string? instrumentType, decimal? contractMultiplier = null)
    {
        if (StructuredNoteAccountingTemplate.AppliesTo(instrumentType)
            || !SecurityAssetClassCatalog.TryResolveLabel(instrumentType, out var descriptor))
        {
            return null;
        }

        if (descriptor.SettlesDailyVariationMargin)
            return $"{descriptor.AssetClass} gains and losses are paid daily as variation margin, so its contract multiplier gives notional, not a market value the daily mark can post.";

        if (descriptor.LotMultiplierTermKey is not null || descriptor.LotUnit == SecurityLotUnitKind.Contracts)
        {
            var term = descriptor.LotMultiplierTermKey ?? "multiplier";
            if (contractMultiplier is null)
                return $"{descriptor.AssetClass} lots scale by a contract multiplier and the Security Master records no '{term}'. Record it; a {descriptor.AssetClass} held and quoted per single unit has a '{term}' of 1.";
            if (contractMultiplier != 1m)
                return FormattableString.Invariant($"{descriptor.AssetClass} lots scale by a contract multiplier ('{term}' is {contractMultiplier.Value:G29}), which the daily mark does not apply; quantity times price is not their market value.");
        }

        return descriptor.QuoteConvention == SecurityQuoteConvention.PercentOfPar
            ? $"{descriptor.AssetClass} is quoted in percent of par, which the daily mark does not convert; face times price would be 100 times too large. Use the bond position valuation."
            : null;
    }
}
