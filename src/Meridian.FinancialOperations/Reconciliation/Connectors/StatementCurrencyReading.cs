using Meridian.Contracts.SecurityMaster;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// Reads the currency a statement source states. A new import refuses a minor unit, because one code
/// covers several amounts. A replay of a retained source (<see cref="StatementSourceDocument.RetainedReplay"/>)
/// folds the case as it did when the source was imported, so its rows, hashes and receipts are unchanged.
/// </summary>
internal static class StatementCurrencyReading
{
    /// <summary>Reads a code that must be a major currency. Blank stays null.</summary>
    public static bool TryMajor(string? stated, bool retainedReplay, out string? currency, out string? refusal)
    {
        if (!retainedReplay)
            return ProviderCurrencyCodes.TryNormalizeMajorUnit(stated, out currency, out refusal);
        currency = Fold(stated);
        refusal = null;
        return true;
    }

    /// <summary>Labels a row with its stated unit. The import gate refuses a minor unit.</summary>
    public static string? Label(string? stated, bool retainedReplay)
        => retainedReplay ? Fold(stated) : ProviderCurrencyCodes.Canonicalize(stated);

    private static string? Fold(string? stated)
        => string.IsNullOrWhiteSpace(stated) ? null : stated.Trim().ToUpperInvariant();
}
