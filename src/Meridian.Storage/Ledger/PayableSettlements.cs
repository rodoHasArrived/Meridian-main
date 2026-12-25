using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>A posted accrual that still has something to pay on one payable account.</summary>
public sealed record OpenPayable(Guid JournalEntryId, LedgerAccount Account, DateOnly AccruedOn, string Description,
    decimal OpenAmount, LedgerLineDimensionSet? Dimensions);

/// <summary>
/// What is still owed on each posted accrual, worked out only from posted journals. There is no separate
/// payable record: a payment names the accrual it settles, and a correction names the journal it corrects.
/// </summary>
public static class PayableSettlements
{
    /// <summary>Posting tag on a payment that names the accrual journal it settles.</summary>
    public const string AccrualTag = "payable.accrualJournalEntryId";

    /// <summary>
    /// Accrued fees and expenses. Distributions, redemptions, taxes, trading commissions and loans have
    /// their own settlement controls, so a bank line cannot pay them here.
    /// </summary>
    public static IReadOnlyList<string> AccountNames { get; } =
        ["Accrued Expenses Payable", "Management Fee Payable", "Performance Fee Payable"];

    /// <summary>
    /// How far a payment entered by hand may be dated from the bank's booking date and still be the same cash.
    /// It covers a check that clears late, but not last month's payment of an equal monthly fee.
    /// </summary>
    public const int PossiblePaymentDays = 25;

    /// <summary>Open accruals in one ledger book, oldest first.</summary>
    /// <param name="posted">Every posted journal in the book that touches the payable accounts.</param>
    public static IReadOnlyList<OpenPayable> FindOpen(IEnumerable<LedgerJournalEntryRecord> posted)
    {
        ArgumentNullException.ThrowIfNull(posted);
        return FindFamilies(posted).GroupBy(family => family.Account.Name).SelectMany(FindOpen)
            .OrderBy(payable => payable.AccruedOn).ThenBy(payable => payable.JournalEntryId).ToArray();
    }

    /// <summary>
    /// A posted cash payment that names no accrual and may be this bank movement: it moved the same cash or
    /// cleared the same amount. Its reference proves nothing, because Meridian fills one in and people type
    /// their own. Only a payment recorded under another legal entity's ID is known to be a different one.
    /// A correction may be dated when it was made or when the cash moved, so either date counts.
    /// </summary>
    public static LedgerJournalEntryRecord? FindPossiblePayment(IEnumerable<LedgerJournalEntryRecord> posted, decimal amount,
        DateOnly bookedOn, string? entityId)
    {
        ArgumentNullException.ThrowIfNull(posted);
        var journals = posted.DistinctBy(record => record.Entry.JournalEntryId).ToDictionary(record => record.Entry.JournalEntryId);
        // Rebooking a payment onto another payable moves no cash of its own, so its cash is read with the original's.
        var entries = journals.Values.ToLookup(record => FindRoot(record, journals, linked: false).Entry.JournalEntryId);
        return FindFamilies(journals.Values).Where(family => family.Owed < 0m && Net(family.Root, family.Account) < 0m &&
                MayShareEntity(family.Entity, entityId))
            .Select(family => (family.Owed, Original: FindRoot(family.Root, journals, linked: false)))
            .Where(payment => FindAccrualId(payment.Original.Entry) is null)
            .Select(payment => (payment.Owed, payment.Original, Entries: entries[payment.Original.Entry.JournalEntryId].ToArray()))
            .Where(payment => payment.Entries.Sum(CashPaid) is > 0m and var cash && (cash == amount || payment.Owed == -amount) &&
                payment.Entries.Any(record => Math.Abs(EffectiveDate(record).DayNumber - bookedOn.DayNumber) <= PossiblePaymentDays))
            .Select(payment => payment.Original).FirstOrDefault();
    }

    // The bank line includes a bank fee or a second payable that the same entry records.
    private static decimal CashPaid(LedgerJournalEntryRecord record) => record.Entry.Lines
        .Where(line => line.Account.AccountType == LedgerAccountType.Asset).Sum(line => line.Credit - line.Debit);

    // An entry that names no entity may belong to any of them. So may one that names it in words: bank accounts
    // hold the entity's ID, but people and imported files can type its name. Only two IDs can prove a difference.
    private static bool MayShareEntity(string? first, string? second) =>
        !Guid.TryParse(first, out var one) || !Guid.TryParse(second, out var other) || one == other;

    private static string? EntityKey(string? entity) => string.IsNullOrWhiteSpace(entity) ? null
        : Guid.TryParse(entity, out var id) ? id.ToString("D") : entity.Trim().ToUpperInvariant();

    // An accrual, its payments and every correction of either are one family. Their net is what is owed.
    private static Family[] FindFamilies(IEnumerable<LedgerJournalEntryRecord> posted)
    {
        var journals = posted.DistinctBy(record => record.Entry.JournalEntryId).ToArray();
        return journals.SelectMany(record => record.Entry.Lines.Select(line => line.Account))
            .Where(account => account.AccountType == LedgerAccountType.Liability && AccountNames.Contains(account.Name))
            .Distinct().SelectMany(account =>
            {
                var onAccount = journals.Where(record => record.Entry.Lines.Any(line => line.Account == account))
                    .ToDictionary(record => record.Entry.JournalEntryId);
                return onAccount.Values.GroupBy(record => FindRoot(record, onAccount).Entry.JournalEntryId).Select(family =>
                    new Family(account, onAccount[family.Key], FindCurrent(onAccount[family.Key], family.OrderBy(record => record.GlobalSequence).ToArray(), account),
                        family.Sum(record => Net(record, account))));
            }).ToArray();
    }

    // A payment posted without a link cannot say which accrual it paid. It reduces the oldest first, so the
    // total offered never exceeds the balance. Automated accruals name the fund on the account and entries
    // made by hand often do not, so an account without an ID also settles, and is settled by, any other.
    // Entries that name the same legal entity settle each other first, and never when their IDs differ.
    private static IEnumerable<OpenPayable> FindOpen(IEnumerable<Family> sameName)
    {
        var families = sameName.ToArray();
        var owed = families.Where(family => family.Owed > 0m)
            .OrderBy(family => EffectiveDate(family.Root)).ThenBy(family => family.Root.GlobalSequence)
            .ThenBy(family => family.Root.Entry.JournalEntryId).ToArray();
        var open = owed.Select(family => family.Owed).ToArray();
        var unlinked = families.Where(family => family.Owed < 0m).GroupBy(family => (family.Account, Entity: EntityKey(family.Entity)))
            .Select(group => (group.Key.Account, group.Key.Entity, Left: -group.Sum(family => family.Owed))).ToArray();
        foreach (var (entity, own) in new[] { (true, true), (true, false), (false, true), (false, false) })
            for (var from = 0; from < unlinked.Length; from++)
                for (var to = 0; to < owed.Length; to++)
                {
                    var (payer, payee) = (unlinked[from].Account, owed[to].Account);
                    if ((own ? payer != payee : !IsShared(payer) && !IsShared(payee)) || !MayShareEntity(unlinked[from].Entity, owed[to].Entity) ||
                        entity && (unlinked[from].Entity is null || unlinked[from].Entity != EntityKey(owed[to].Entity)))
                        continue;
                    var applied = Math.Min(unlinked[from].Left, open[to]);
                    unlinked[from].Left -= applied;
                    open[to] -= applied;
                }
        for (var index = 0; index < owed.Length; index++)
        {
            var (account, root, current, _) = owed[index];
            if (open[index] <= 0m || Net(root, account) <= 0m)
                continue;
            // A corrected accrual keeps its identity and date, and is described as it was last posted.
            yield return new(root.Entry.JournalEntryId, account, EffectiveDate(root), current.Record.Entry.Description, open[index],
                current.Line?.Dimensions);
        }
    }

    private static bool IsShared(LedgerAccount account) => string.IsNullOrWhiteSpace(account.FinancialAccountId) &&
        string.IsNullOrWhiteSpace(account.Symbol) && account.SecurityId is null;

    // The journal and line that state the entry's terms now. A rebook carries the full inverse of what it
    // replaces beside the new lines. Older corrections posted the reversal and the replacement separately.
    private static (LedgerJournalEntryRecord Record, LedgerEntry? Line) FindCurrent(LedgerJournalEntryRecord root, LedgerJournalEntryRecord[] members,
        LedgerAccount account)
    {
        var side = Math.Sign(Net(root, account));
        LedgerEntry? OnSide(IEnumerable<LedgerEntry> lines) => lines
            .Where(line => line.Account == account && Math.Sign(line.Credit - line.Debit) == side)
            .OrderBy(line => string.IsNullOrWhiteSpace(line.Dimensions?.EntityId)).FirstOrDefault();

        var current = (Record: root, Line: OnSide(root.Entry.Lines));
        var visited = new HashSet<Guid>();
        while (visited.Add(current.Record.Entry.JournalEntryId))
        {
            var corrections = members.Where(record => record.SourceJournalEntryId == current.Record.Entry.JournalEntryId)
                .Select(record => (Record: record, Replacement: WithoutInverse(record.Entry, current.Record.Entry))).ToArray();
            var reversed = corrections.Any(correction => correction.Replacement is not null);
            var next = corrections.Select(correction => (correction.Record, Line: OnSide(correction.Replacement ?? (reversed ? correction.Record.Entry.Lines : []))))
                .LastOrDefault(correction => correction.Line is not null);
            if (next.Record is null)
                break;
            current = next;
        }
        return current;
    }

    // The lines a correction adds beyond the exact inverse of the original, or null if it does not hold one.
    private static List<LedgerEntry>? WithoutInverse(JournalEntry correction, JournalEntry original)
    {
        var left = correction.Lines.ToList();
        foreach (var line in original.Lines)
        {
            var inverse = left.Where(other => other.Account == line.Account && other.Debit == line.Credit && other.Credit == line.Debit)
                .OrderBy(other => EntityKey(other.Dimensions?.EntityId) != EntityKey(line.Dimensions?.EntityId)).FirstOrDefault();
            if (inverse is null)
                return null;
            left.Remove(inverse);
        }
        return left;
    }

    private sealed record Family(LedgerAccount Account, LedgerJournalEntryRecord Root, (LedgerJournalEntryRecord Record, LedgerEntry? Line) Current, decimal Owed)
    {
        public string? Entity => Current.Line?.Dimensions?.EntityId;
    }

    // Follows corrections back to the first journal and, unless told otherwise, a payment to its accrual.
    private static LedgerJournalEntryRecord FindRoot(LedgerJournalEntryRecord record, Dictionary<Guid, LedgerJournalEntryRecord> journals, bool linked = true)
    {
        var visited = new HashSet<Guid>();
        while (visited.Add(record.Entry.JournalEntryId) && ((linked ? FindAccrualId(record.Entry) : null) ?? record.SourceJournalEntryId) is { } parent &&
               journals.TryGetValue(parent, out var next))
            record = next;
        return record;
    }

    /// <summary>The accrual a payment names, or null for any other journal.</summary>
    public static Guid? FindAccrualId(JournalEntry entry) =>
        entry.Metadata.Tags?.TryGetValue(AccrualTag, out var value) == true && Guid.TryParse(value, out var id) ? id : null;

    private static decimal Net(LedgerJournalEntryRecord record, LedgerAccount account) =>
        record.Entry.Lines.Where(line => line.Account == account).Sum(line => line.Credit - line.Debit);

    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record) =>
        record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);
}
