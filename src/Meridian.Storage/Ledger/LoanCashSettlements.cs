using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>Cash of one recorded loan activity that no bank account has taken yet.</summary>
/// <param name="Account">The loan's own cash account, where the loan book posts it.</param>
/// <param name="OpenAmount">Positive for cash received from the borrower, negative for cash paid out.</param>
public sealed record OpenLoanCash(Guid JournalEntryId, LedgerAccount Account, DateOnly RecordedOn, string Description,
    string Loan, string? Currency, decimal OpenAmount, string? CounterpartyId);

/// <summary>
/// The loan book posts every drawdown and receipt in full, with its cash held under the loan instead of a
/// bank account. This works out, from posted journals only, how much of that cash is still to be moved to
/// the bank account that paid or received it. It never reads or changes a loan balance.
/// </summary>
public static class LoanCashSettlements
{
    /// <summary>Posting tag on a cash move that names the loan journal it belongs to.</summary>
    public const string LoanJournalTag = "loanCash.loanJournalEntryId";

    /// <summary>How long before the bank's booking date an activity may be dated and still be offered.</summary>
    public const int OfferDays = 90;

    /// <summary>The loan events that move cash. The posted journal keeps the event type as its rule ID.</summary>
    public static IReadOnlyList<string> CashEvents { get; } =
        ["loan.drawdown-booked", "loan.principal-payment-applied", "loan.mixed-payment-applied", "loan.unapplied-cash-refunded"];

    /// <summary>The loan's cash account in a journal the loan book posted, or null for any other journal.</summary>
    public static LedgerAccount? FindLoanAccount(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata.ActivityType is { } activity && CashEvents.Contains(activity) &&
            entry.Metadata.Tags?.TryGetValue("loanId", out var loanId) == true
            ? entry.Lines.Select(line => line.Account).FirstOrDefault(account => account.AccountType == LedgerAccountType.Asset &&
                account.Name.StartsWith("Cash", StringComparison.OrdinalIgnoreCase) && account.FinancialAccountId == loanId)
            : null;
    }

    /// <summary>The loan journal a cash move names, or null for any other journal.</summary>
    public static Guid? FindLoanJournalId(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata.Tags?.TryGetValue(LoanJournalTag, out var value) == true && Guid.TryParse(value, out var id) ? id : null;
    }

    /// <summary>Loan cash still to be moved, oldest first.</summary>
    /// <param name="posted">Every posted journal in the ledger book that touches the loans' cash accounts.</param>
    public static IReadOnlyList<OpenLoanCash> FindOpen(IEnumerable<LedgerJournalEntryRecord> posted)
    {
        ArgumentNullException.ThrowIfNull(posted);
        var journals = posted.DistinctBy(record => record.Entry.JournalEntryId).ToArray();
        return journals.Select(record => FindLoanAccount(record.Entry)).OfType<LedgerAccount>().Distinct()
            .SelectMany(account => FindOpen(account, journals))
            .OrderBy(cash => cash.RecordedOn).ThenBy(cash => cash.JournalEntryId).ToArray();
    }

    private static IEnumerable<OpenLoanCash> FindOpen(LedgerAccount account, LedgerJournalEntryRecord[] journals)
    {
        var onAccount = journals.Where(record => record.Entry.Lines.Any(line => line.Account == account))
            .ToDictionary(record => record.Entry.JournalEntryId);
        // An activity, the moves that name it and every correction of either are one family.
        var families = onAccount.Values.GroupBy(record => FindRoot(record, onAccount).Entry.JournalEntryId)
            .Select(family => (Root: onAccount[family.Key], Left: family.Sum(record => Net(record, account))))
            .OrderBy(family => EffectiveDate(family.Root)).ThenBy(family => family.Root.GlobalSequence)
            .ThenBy(family => family.Root.Entry.JournalEntryId).ToArray();
        bool IsOpen(int index) => FindLoanAccount(families[index].Root.Entry) == account &&
            Math.Sign(families[index].Left) == Math.Sign(Net(families[index].Root, account));

        // A move that names no activity, or more than its activity held, takes the oldest cash of the other
        // sign. A repayment never offsets a drawdown: each is its own bank movement.
        for (var from = 0; from < families.Length; from++)
            for (var to = 0; to < families.Length && !IsOpen(from) && families[from].Left != 0m; to++)
            {
                if (to == from || !IsOpen(to) || Math.Sign(families[to].Left) == Math.Sign(families[from].Left))
                    continue;
                var applied = Math.Min(Math.Abs(families[from].Left), Math.Abs(families[to].Left)) * Math.Sign(families[to].Left);
                families[to].Left -= applied;
                families[from].Left += applied;
            }

        for (var index = 0; index < families.Length; index++)
        {
            var (root, left) = families[index];
            if (left == 0m || !IsOpen(index))
                continue;
            var line = root.Entry.Lines.First(line => line.Account == account);
            yield return new(root.Entry.JournalEntryId, account, EffectiveDate(root), root.Entry.Description,
                string.IsNullOrWhiteSpace(root.Entry.Metadata.Symbol) ? account.FinancialAccountId! : root.Entry.Metadata.Symbol,
                line.Currency?.FunctionalCurrency, left, line.Dimensions?.CounterpartyId);
        }
    }

    private static LedgerJournalEntryRecord FindRoot(LedgerJournalEntryRecord record, Dictionary<Guid, LedgerJournalEntryRecord> onAccount)
    {
        var visited = new HashSet<Guid>();
        while (visited.Add(record.Entry.JournalEntryId) && (FindLoanJournalId(record.Entry) ?? record.SourceJournalEntryId) is { } parent &&
               onAccount.TryGetValue(parent, out var next))
            record = next;
        return record;
    }

    private static decimal Net(LedgerJournalEntryRecord record, LedgerAccount account) =>
        record.Entry.Lines.Where(line => line.Account == account).Sum(line => line.Debit - line.Credit);

    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record) =>
        record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);
}
