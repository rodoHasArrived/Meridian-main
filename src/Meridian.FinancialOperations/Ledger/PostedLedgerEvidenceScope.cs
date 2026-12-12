using Meridian.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>Retained amount identity shared by journal proof and posted change explanations.</summary>
public static class PostedLedgerEvidenceScope
{
    public const string AmountSubjectType = "ledger-amount";

    public static string CreateRetainedSubjectId(string subjectId, string fundProfileId,
        Guid ledgerBookId, Guid periodId)
        => $"{Uri.EscapeDataString(fundProfileId)}:{ledgerBookId:D}:{periodId:D}:{subjectId}";

    public static string CreateLineSubjectId(string fundProfileId, Guid ledgerBookId, Guid periodId,
        LedgerEntry line)
        => CreateRetainedSubjectId(
            $"{line.JournalEntryId:D}:{line.EntryId:D}:{(line.Debit > 0m ? "debit" : "credit")}",
            fundProfileId, ledgerBookId, periodId);

    /// <summary>
    /// General journal references remain unverified pointers. An amount-bound reference belongs
    /// only to its exact fund, book, period, journal, line and side; it cannot support a sibling.
    /// </summary>
    public static bool AppliesToLine(JournalEvidenceReference reference, string retainedSubjectId)
        => !string.Equals(reference.SubjectType, AmountSubjectType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(reference.SubjectId, retainedSubjectId, StringComparison.Ordinal);
}
