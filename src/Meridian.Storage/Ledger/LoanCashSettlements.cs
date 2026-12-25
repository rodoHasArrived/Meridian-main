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

    /// <summary>
    /// How far a journal entered by hand may be dated from the bank's booking date and still be the same cash.
    /// </summary>
    public const int PossibleMoveDays = PayableSettlements.PossiblePaymentDays;

    /// <summary>Posting tag of the statement line a journal was prepared from. Another line is other cash.</summary>
    public const string StatementLineTag = "bankMovement.statementLineId";

    /// <summary>The loan events that move cash. The posted journal keeps the event type as its rule ID.</summary>
    public static IReadOnlyList<string> CashEvents { get; } =
        ["loan.drawdown-booked", "loan.principal-payment-applied", "loan.mixed-payment-applied", "loan.unapplied-cash-refunded"];

    /// <summary>The loan's cash account in a journal the loan book posted, or null for any other journal.</summary>
    public static LedgerAccount? FindLoanAccount(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata.ActivityType is { } activity && CashEvents.Contains(activity) &&
            entry.Metadata.Tags?.TryGetValue("loanId", out var loanId) == true
            ? entry.Lines.Select(line => line.Account).FirstOrDefault(account => IsCash(account) && account.FinancialAccountId == loanId)
            : null;
    }

    /// <summary>The loan journal a cash move names, or null for any other journal.</summary>
    public static Guid? FindLoanJournalId(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Metadata.Tags?.TryGetValue(LoanJournalTag, out var value) == true && Guid.TryParse(value, out var id) ? id : null;
    }

    /// <summary>
    /// Reads what a bank line on this date can be compared with: every journal on the cash of each loan with
    /// recent activity, and later entries on the same accounts that may leave the loan off.
    /// </summary>
    public static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadAsync(
        Func<LedgerJournalEntryQuery, Task<IReadOnlyList<LedgerJournalEntryRecord>>> query, Guid bookId, DateOnly bookedOn)
    {
        ArgumentNullException.ThrowIfNull(query);
        var from = bookedOn.AddDays(-OfferDays);
        var recent = (await query(new(LedgerBookId: bookId, EffectiveFrom: from, EffectiveTo: bookedOn) { RuleIds = CashEvents }).ConfigureAwait(false))
            .Where(record => FindLoanAccount(record.Entry) is not null).ToArray();
        var posted = new List<LedgerJournalEntryRecord>();
        foreach (var named in recent.Select(record => FindLoanAccount(record.Entry)!).Distinct().GroupBy(account => account.Name))
            posted.AddRange(await query(new(LedgerBookId: bookId, AccountName: named.Key)
            { FinancialAccountIds = named.Select(account => account.FinancialAccountId!).ToArray() }).ConfigureAwait(false));
        foreach (var name in recent.SelectMany(record => record.Entry.Lines.Select(line => line.Account.Name)).Distinct())
            posted.AddRange(await query(new(LedgerBookId: bookId, AccountName: name, EffectiveFrom: from)).ConfigureAwait(false));
        var journals = posted.DistinctBy(record => record.Entry.JournalEntryId).ToDictionary(record => record.Entry.JournalEntryId);
        // The journal a correction replaced can be older, or on accounts that no recent loan activity uses.
        var missing = new Queue<Guid>(journals.Values.Select(record => record.SourceJournalEntryId).OfType<Guid>());
        var asked = new HashSet<Guid>();
        while (missing.TryDequeue(out var id))
            if (!journals.ContainsKey(id) && asked.Add(id) &&
                (await query(new(LedgerBookId: bookId, JournalEntryId: id)).ConfigureAwait(false)).SingleOrDefault(record => record.Entry.JournalEntryId == id) is { } original)
            {
                journals.Add(id, original);
                if (original.SourceJournalEntryId is { } earlier)
                    missing.Enqueue(earlier);
            }
        return journals.Values.ToArray();
    }

    /// <summary>
    /// A posted entry for a loan that names no activity and may be this bank movement: the same cash amount,
    /// the same way, near the booking date. It may move the loan's cash or repeat the activity itself. A
    /// correction may be dated when it was made or when the cash moved, so either date counts.
    /// </summary>
    /// <param name="signed">Positive for a deposit, negative for a payment.</param>
    public static LedgerJournalEntryRecord? FindPossibleMove(IEnumerable<LedgerJournalEntryRecord> posted, decimal signed, DateOnly bookedOn)
    {
        ArgumentNullException.ThrowIfNull(posted);
        var journals = posted.ToArray();
        var loanJournals = journals.Where(record => FindLoanAccount(record.Entry) is not null).ToArray();
        var names = loanJournals.SelectMany(record => record.Entry.Lines.Select(line => line.Account.Name)).ToHashSet();
        var loans = loanJournals.Select(record => FindLoanAccount(record.Entry)!.FinancialAccountId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool IsLoan(LedgerAccount account) => string.IsNullOrWhiteSpace(account.FinancialAccountId)
            ? names.Contains(account.Name) : loans.Contains(account.FinancialAccountId);

        return FindHandEntries(journals).Where(entry => FindLoanJournalId(entry.Root.Entry) is null &&
                entry.Dates.Any(date => Math.Abs(date.DayNumber - bookedOn.DayNumber) <= PossibleMoveDays) &&
                entry.Net.Any(bank => IsCash(bank.Key) && !loans.Contains(bank.Key.FinancialAccountId) && bank.Value == signed &&
                    entry.Net.Any(loan => loan.Key != bank.Key && IsLoan(loan.Key) && Math.Sign(loan.Value) == -Math.Sign(signed))))
            .Select(entry => entry.Root).FirstOrDefault();
    }

    /// <summary>
    /// A posted entry that moved cash from or to the activity's cash account without saying for which loan.
    /// It may have used this activity's cash, in full or in part, so what is left cannot be known. That holds
    /// however much later it was entered, and for a named move that was rebooked without its loan.
    /// </summary>
    public static LedgerJournalEntryRecord? FindUnnamedMove(IEnumerable<LedgerJournalEntryRecord> posted, OpenLoanCash cash)
    {
        ArgumentNullException.ThrowIfNull(posted);
        ArgumentNullException.ThrowIfNull(cash);
        return FindHandEntries(posted).Where(entry => entry.Dates.Any(date => date >= cash.RecordedOn) &&
                entry.Net.Any(loan => loan.Key.Name == cash.Account.Name && IsCash(loan.Key) && string.IsNullOrWhiteSpace(loan.Key.FinancialAccountId) &&
                    Math.Sign(loan.Value) == -Math.Sign(cash.OpenAmount) &&
                    entry.Net.Any(bank => bank.Key != loan.Key && IsCash(bank.Key) && Math.Sign(bank.Value) == Math.Sign(cash.OpenAmount))))
            .Select(entry => entry.Root).FirstOrDefault();
    }

    // Journals that neither the loan book nor another kind of bank case posted, with every correction of each.
    // A correction whose original is not here is not a movement of its own.
    private static IEnumerable<(LedgerJournalEntryRecord Root, DateOnly[] Dates, Dictionary<LedgerAccount, decimal> Net)> FindHandEntries(
        IEnumerable<LedgerJournalEntryRecord> posted)
    {
        var journals = posted.DistinctBy(record => record.Entry.JournalEntryId).ToDictionary(record => record.Entry.JournalEntryId);
        return journals.Values.GroupBy(record => FindRoot(record, journals, linked: false).Entry.JournalEntryId)
            .Select(family => (Root: journals[family.Key], Members: family))
            .Where(family => family.Root.SourceJournalEntryId is null && FindLoanAccount(family.Root.Entry) is null &&
                (FindLoanJournalId(family.Root.Entry) is not null || family.Root.Entry.Metadata.Tags?.ContainsKey(StatementLineTag) != true))
            .Select(family => (family.Root, family.Members.Select(EffectiveDate).ToArray(), family.Members.SelectMany(record => record.Entry.Lines).GroupBy(line => line.Account)
                .ToDictionary(lines => lines.Key, lines => lines.Sum(line => line.Debit - line.Credit))));
    }

    /// <summary>Whether this is a cash account, as the ledger names them.</summary>
    public static bool IsCash(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.AccountType == LedgerAccountType.Asset && account.Name.StartsWith("Cash", StringComparison.OrdinalIgnoreCase);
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

    // Follows corrections back to the first journal and, unless told otherwise, a move to its loan activity.
    private static LedgerJournalEntryRecord FindRoot(LedgerJournalEntryRecord record, Dictionary<Guid, LedgerJournalEntryRecord> onAccount, bool linked = true)
    {
        var visited = new HashSet<Guid>();
        while (visited.Add(record.Entry.JournalEntryId) && ((linked ? FindLoanJournalId(record.Entry) : null) ?? record.SourceJournalEntryId) is { } parent &&
               onAccount.TryGetValue(parent, out var next))
            record = next;
        return record;
    }

    private static decimal Net(LedgerJournalEntryRecord record, LedgerAccount account) =>
        record.Entry.Lines.Where(line => line.Account == account).Sum(line => line.Debit - line.Credit);

    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record) =>
        record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);
}
