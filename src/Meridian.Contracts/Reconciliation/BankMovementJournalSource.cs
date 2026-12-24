using System.Globalization;
using Meridian.Contracts.Ledger;

namespace Meridian.Contracts.Reconciliation;

/// <summary>
/// The verified bank movement a reconciliation draft records. Server-retained: written once from the
/// reviewed proposal, so the statement line, bank line, case and journal stay linked. Never posting authority.
/// </summary>
public sealed record BankMovementJournalSource(
    string ProposalFingerprint,
    Guid StatementLineId,
    Guid BankLineId,
    Guid FinancialAccountId,
    string ExternalTransactionId,
    string TransactionType,
    DateOnly BookingDate,
    DateOnly ValueDate,
    string SignedAmount,
    string Currency,
    string CashAccountPath)
{
    /// <summary>Posting tag that lets a later comparison use the statement's own transaction type.</summary>
    public const string TransactionTypeTag = "statementTransactionType";

    /// <summary>
    /// The statement's own key for the bank account. A posted journal may name the account this way
    /// instead of by <see cref="FinancialAccountId"/>, and the statement comparison accepts both.
    /// </summary>
    public string? ExternalAccountId { get; init; }

    /// <summary>
    /// Another journal in the same ledger book that already records this bank transaction and can still
    /// post, or has posted. A renewed comparison opens a new case for the same movement, so the case
    /// identity alone cannot stop a second entry.
    /// </summary>
    public ManualJournalEntryDraftDto? FindDuplicate(IEnumerable<ManualJournalEntryDraftDto> bookDrafts, Guid journalEntryId)
    {
        ArgumentNullException.ThrowIfNull(bookDrafts);
        return bookDrafts.FirstOrDefault(other => other.JournalEntryId != journalEntryId &&
            other.BankMovement is { } recorded && recorded.FinancialAccountId == FinancialAccountId &&
            string.Equals(recorded.ExternalTransactionId, ExternalTransactionId, StringComparison.OrdinalIgnoreCase) &&
            // A draft that needs a fix cannot post, and is checked again when it is saved or submitted.
            other.Status is not (ManualJournalEntryStatusDto.NeedsFix or ManualJournalEntryStatusDto.Rejected
                or ManualJournalEntryStatusDto.Reversed));
    }

    /// <summary>
    /// Why the journal no longer records this movement, or null when it does. The offset side may be
    /// re-coded or split; the cash leg, dates and bank identity must stay as the bank reported them.
    /// </summary>
    public string? FindDifference(ManualJournalEntryDraftDto draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!decimal.TryParse(SignedAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var signed) || signed == 0m)
            return "The retained bank movement has no readable amount.";
        if (draft.AccountingDate != BookingDate || (draft.TreasuryContext?.EffectiveDate ?? BookingDate) != BookingDate)
            return "The journal date must be the bank booking date.";
        if (!string.Equals(draft.TreasuryContext?.SettlementReference, ExternalTransactionId, StringComparison.Ordinal))
            return "The settlement reference must be the bank transaction ID.";
        if (draft.Currency != Currency || draft.Lines.Any(line => line.Currency != Currency || line.TransactionCurrency is not null))
            return "Every line must use the bank movement currency.";

        // One cash leg on the bank's side for the full amount; everything else offsets it.
        var side = signed > 0m ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit;
        var amount = Math.Abs(signed);
        if (draft.Lines.Where(line => line.Side == side).ToArray() is not [var cash] || cash.Amount != amount ||
            cash.AccountPath != CashAccountPath || !string.IsNullOrWhiteSpace(cash.LedgerAccountSymbol) ||
            !Guid.TryParse(cash.LedgerAccountFinancialAccountId, out var account) || account != FinancialAccountId)
            return "The cash line must keep the bank account, direction and exact amount of the movement.";
        var offsets = draft.Lines.Where(line => line.Side != side).ToArray();
        if (offsets.Any(line => line.Amount <= 0m || line.Amount > amount || line.AccountPath == CashAccountPath) ||
            offsets.Sum(line => line.Amount) != amount)
            return "The offset lines must equal the bank movement and use another account.";
        return null;
    }
}
