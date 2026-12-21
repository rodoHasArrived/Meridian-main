using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// Which measured economic component (principal, interest, accrued interest, commission, fee,
/// withholding tax) each line of a posted journal carries, and who measured it.
/// </summary>
/// <remarks>
/// <para>
/// Stored on <see cref="JournalEntryMetadata.EconomicComponentLineage"/>, so it persists with the
/// journal's metadata and is immutable once posted. <see cref="SchemaVersion"/> is the lineage format
/// the journal was posted with (<see cref="AccountingEconomicComponents.LineageSchemaVersion"/>); a reader
/// interprets each journal under its own version and never upgrades it in place.
/// </para>
/// <para>
/// Only lines whose component is known are listed. A settlement line (cash) or a line from a rule that
/// does not use components has no entry. Journals posted before this field existed carry none, and none
/// is reconstructed for them: absence means "not recorded", never "no component".
/// </para>
/// </remarks>
public sealed record JournalEconomicComponentLineage(
    int SchemaVersion,
    IReadOnlyList<JournalLineEconomicComponent> Lines)
{
    /// <summary>
    /// Checks the lineage against the journal it describes: a supported schema version, supported
    /// component ids, one entry per line at most, and each entry's side and amount equal to its line's.
    /// </summary>
    /// <exception cref="LedgerValidationException">The lineage does not describe this journal.</exception>
    public void Validate(IReadOnlyList<LedgerEntry> journalLines)
    {
        ArgumentNullException.ThrowIfNull(journalLines);
        if (SchemaVersion != AccountingEconomicComponents.LineageSchemaVersion)
            throw new LedgerValidationException(
                $"Economic component lineage schema version {SchemaVersion} is not supported; expected {AccountingEconomicComponents.LineageSchemaVersion}.");
        if (Lines is null || Lines.Count == 0)
            throw new LedgerValidationException("Economic component lineage must list at least one line; omit it when no line carries a component.");

        var seen = new HashSet<int>();
        foreach (var line in Lines)
        {
            if (line is null)
                throw new LedgerValidationException("Economic component lineage contains an empty entry.");
            if (line.LineIndex < 0 || line.LineIndex >= journalLines.Count || !seen.Add(line.LineIndex))
                throw new LedgerValidationException($"Economic component lineage line index {line.LineIndex} does not identify exactly one journal line.");
            if (!string.Equals(AccountingEconomicComponents.Canonicalize(line.ComponentId), line.ComponentId, StringComparison.Ordinal))
                throw new LedgerValidationException($"Economic component lineage names unsupported component '{line.ComponentId}'.");
            if (string.IsNullOrWhiteSpace(line.MeasuredBy))
                throw new LedgerValidationException("Economic component lineage must say which calculation or rule formula measured each line.");

            var journalLine = journalLines[line.LineIndex];
            var isDebit = journalLine.Debit != 0m;
            // Components are measured in the event's transaction currency; a translated line keeps that
            // amount on its currency record, so compare against it rather than the functional amount.
            var transactionAmount = journalLine.Currency is { } currency
                ? (isDebit ? currency.TransactionDebit : currency.TransactionCredit)
                : (isDebit ? journalLine.Debit : journalLine.Credit);
            if (line.IsDebit != isDebit || line.Amount != transactionAmount)
                throw new LedgerValidationException(
                    $"Economic component lineage for line {line.LineIndex} ({line.ComponentId}) does not match that line's side and amount.");
        }
    }
}

/// <summary>One journal line's component.</summary>
/// <param name="LineIndex">Zero-based position of the line in the journal.</param>
/// <param name="ComponentId">An <see cref="AccountingEconomicComponents"/> id.</param>
/// <param name="IsDebit">The line's side, retained so the entry cannot be re-pointed at another line silently.</param>
/// <param name="Amount">The line's amount in the event's transaction currency, as measured.</param>
/// <param name="MeasuredBy">Who measured the amount and how it reached the line: for a rule line,
/// <c>{source} via rule:{ruleId}/{version}</c>, where the source is a calculation model (for example
/// <c>bond-settlement-consideration:bond-analytics-v1</c>) or <c>event-supplied</c>; for a line a calculation
/// produced itself, that calculation's model version (for example <c>bond-coupon-recognition-v1</c>).</param>
public sealed record JournalLineEconomicComponent(
    int LineIndex,
    string ComponentId,
    bool IsDebit,
    decimal Amount,
    string MeasuredBy);
