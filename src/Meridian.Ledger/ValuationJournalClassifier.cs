namespace Meridian.Ledger;

/// <summary>
/// Tells a journal that only moves a holding's fair value from one that moves its cost. A period-end
/// mark reversal posts under its own activity type, so the activity type alone is not enough.
/// </summary>
public static class ValuationJournalClassifier
{
    /// <summary>
    /// True for a fair-value mark, and for any correction or reversal whose securities lines are
    /// offset only by unrealized gain or loss.
    /// </summary>
    public static bool IsFairValueOnly(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Metadata.ActivityType == "fair-value-mark"
            || ValuationMarkEvidenceGuard.IsValuation(entry.Metadata.IdempotencyKey))
            return true;

        var offsets = entry.Lines.Where(static line => line.Account.Name != LedgerAccounts.SecuritiesAccountName).ToArray();
        return offsets.Length > 0 && offsets.Length < entry.Lines.Count && offsets.All(static line =>
            line.Account.Name == LedgerAccounts.UnrealizedGain.Name || line.Account.Name == LedgerAccounts.UnrealizedLoss.Name);
    }
}
