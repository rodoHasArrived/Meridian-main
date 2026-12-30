namespace Meridian.Storage.Ledger;

/// <summary>
/// Existing PostgreSQL numeric(38,s) boundaries. Journal amounts and FX share
/// scale 10. Lot quantities, unit cost, basis and factors use scale 12.
/// Compare before writing when a workflow promises exact values. Only round
/// for the existing journal balance and retained-value comparisons.
/// </summary>
internal static class LedgerDecimal
{
    internal const int JournalScale = 10;
    internal const int LotScale = 12;

    internal static decimal StoredJournalValue(decimal value)
        => decimal.Round(value, JournalScale, MidpointRounding.AwayFromZero);

    internal static bool FitsJournal(decimal value)
        => value is > -1e28m and < 1e28m && StoredJournalValue(value) == value;

    internal static bool FitsLot(decimal value)
        => value is > -1e26m and < 1e26m && decimal.Round(value, LotScale) == value;
}
