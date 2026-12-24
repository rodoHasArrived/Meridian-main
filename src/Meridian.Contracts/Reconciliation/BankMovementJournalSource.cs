using System.Globalization;
using System.Text.Json.Serialization;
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

    /// <summary>The case this movement came from, when one journal records two cases.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReconciliationBreakId { get; init; }

    /// <summary>
    /// The receiving side of a transfer between two of the fund's own accounts. The sending side is
    /// always the outer record, so either case leads to the same journal. Never nested further.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BankMovementJournalSource? Counterpart { get; init; }

    /// <summary>The posted accrual this payment settles. Set once by the server; posting checks what is still owed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BankPayableSource? Payable { get; init; }

    /// <summary>The recorded loan activity whose cash this is. Set once by the server; posting checks what is left to place.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BankLoanCashSource? LoanCash { get; init; }

    /// <summary>The open item the reviewer chose, as the proposal identified it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettlementId { get; init; }

    /// <summary>Every bank movement the journal records: one, or both sides of a transfer.</summary>
    [JsonIgnore]
    public IReadOnlyList<BankMovementJournalSource> Sides => Counterpart is { } other ? [this, other] : [this];

    /// <summary>
    /// Posting tag for one account's own bank terms. A transfer has two transaction IDs and two value
    /// dates, so each statement must be able to read the terms of its own cash line.
    /// </summary>
    public static string AccountTag(Guid financialAccountId, string name) => $"bankMovement.account.{financialAccountId:D}.{name}";

    /// <summary>
    /// Another journal in the same ledger book that already records this bank transaction and can still
    /// post, or has posted. A renewed comparison opens a new case for the same movement, so the case
    /// identity alone cannot stop a second entry.
    /// </summary>
    public ManualJournalEntryDraftDto? FindDuplicate(IEnumerable<ManualJournalEntryDraftDto> bookDrafts, Guid journalEntryId)
    {
        ArgumentNullException.ThrowIfNull(bookDrafts);
        return bookDrafts.FirstOrDefault(other => other.JournalEntryId != journalEntryId &&
            other.BankMovement is { } recorded && recorded.Sides.Any(theirs => Sides.Any(mine =>
                theirs.FinancialAccountId == mine.FinancialAccountId &&
                string.Equals(theirs.ExternalTransactionId, mine.ExternalTransactionId, StringComparison.OrdinalIgnoreCase))) &&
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

        if (Counterpart is { } other)
            // Nothing else belongs in a transfer: a fee or a difference is its own bank movement.
            return draft.Lines.Count == 2 && IsCashLine(draft, this, signed) && IsCashLine(draft, other, -signed)
                ? null
                : "A transfer must keep one cash line for each bank account, with the direction and exact amount the banks reported.";

        // One cash leg on the bank's side for the full amount; everything else offsets it.
        var side = signed > 0m ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit;
        var amount = Math.Abs(signed);
        if (!IsCashLine(draft, this, signed))
            return "The cash line must keep the bank account, direction and exact amount of the movement.";
        var offsets = draft.Lines.Where(line => line.Side != side).ToArray();
        if (offsets.Any(line => line.Amount <= 0m || line.Amount > amount || line.AccountPath == CashAccountPath && LoanCash is null) ||
            offsets.Sum(line => line.Amount) != amount)
            return "The offset lines must equal the bank movement and use another account.";
        if (Payable is { } payable && !(signed < 0m && offsets is [var offset] && offset.AccountPath == payable.AccountPath &&
                string.IsNullOrWhiteSpace(offset.LedgerAccountSymbol) && offset.LedgerAccountSecurityId is null &&
                string.Equals(NullIfBlank(offset.LedgerAccountFinancialAccountId), payable.FinancialAccountId, StringComparison.Ordinal)))
            return "The payment must debit the payable account of the accrual it settles.";
        // Both accounts are cash and may share one chart account, so the loan is what tells them apart.
        if (LoanCash is { } loan && !(draft.Lines.Count == 2 && offsets is [var loanLine] && loanLine.AccountPath == loan.AccountPath &&
                string.IsNullOrWhiteSpace(loanLine.LedgerAccountSymbol) && loanLine.LedgerAccountSecurityId is null &&
                string.Equals(NullIfBlank(loanLine.LedgerAccountFinancialAccountId), loan.FinancialAccountId, StringComparison.Ordinal)))
            return "The other line must be the cash of the loan activity this bank movement belongs to.";
        return null;

        static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool IsCashLine(ManualJournalEntryDraftDto draft, BankMovementJournalSource movement, decimal signed)
    {
        var side = signed > 0m ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit;
        return draft.Lines.Where(line => line.Side == side).ToArray() is [var cash] && cash.Amount == Math.Abs(signed) &&
            cash.AccountPath == movement.CashAccountPath && string.IsNullOrWhiteSpace(cash.LedgerAccountSymbol) &&
            Guid.TryParse(cash.LedgerAccountFinancialAccountId, out var account) && account == movement.FinancialAccountId;
    }
}

/// <summary>The payable account of one posted accrual journal.</summary>
public sealed record BankPayableSource(Guid AccrualJournalEntryId, string AccountPath, string? FinancialAccountId);

/// <summary>The loan's own cash account in one posted loan journal.</summary>
public sealed record BankLoanCashSource(Guid LoanJournalEntryId, string AccountPath, string FinancialAccountId);
