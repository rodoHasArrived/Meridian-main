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
    /// their own. Only a payment recorded for another legal entity is known to be a different one.
    /// </summary>
    public static LedgerJournalEntryRecord? FindPossiblePayment(IEnumerable<LedgerJournalEntryRecord> posted, decimal amount,
        DateOnly bookedOn, string? entityId)
    {
        ArgumentNullException.ThrowIfNull(posted);
        return FindFamilies(posted).Where(family => family.Owed < 0m && Net(family.Root, family.Account) < 0m &&
                (family.Owed == -amount || family.Members.Sum(CashPaid) == amount) && SameEntity(family.Entity, entityId))
            .Select(family => family.Root).FirstOrDefault(root => CashPaid(root) > 0m &&
                Math.Abs(EffectiveDate(root).DayNumber - bookedOn.DayNumber) <= PossiblePaymentDays);
    }

    // The bank line includes a bank fee or a second payable that the same entry records.
    private static decimal CashPaid(LedgerJournalEntryRecord record) => record.Entry.Lines
        .Where(line => line.Account.AccountType == LedgerAccountType.Asset).Sum(line => line.Credit - line.Debit);

    // An entry that names no entity may belong to any of them.
    private static bool SameEntity(string? first, string? second) => string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second) ||
        string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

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
                return onAccount.Values.GroupBy(record => FindRoot(record, onAccount).Entry.JournalEntryId).Select(family => new Family(
                    account, onAccount[family.Key], family.OrderBy(record => record.GlobalSequence).ToArray(), family.Sum(record => Net(record, account)),
                    onAccount[family.Key].Entry.Lines.Where(line => line.Account == account).Select(line => line.Dimensions?.EntityId)
                        .FirstOrDefault(entity => !string.IsNullOrWhiteSpace(entity))?.Trim()));
            }).ToArray();
    }

    // A payment posted without a link cannot say which accrual it paid. It reduces the oldest first, so the
    // total offered never exceeds the balance. Automated accruals name the fund on the account and entries
    // made by hand often do not, so an account without an ID also settles, and is settled by, any other.
    // Entries that both name a legal entity settle each other first, and never when the entities differ.
    private static IEnumerable<OpenPayable> FindOpen(IEnumerable<Family> sameName)
    {
        var families = sameName.ToArray();
        var owed = families.Where(family => family.Owed > 0m)
            .OrderBy(family => EffectiveDate(family.Root)).ThenBy(family => family.Root.GlobalSequence)
            .ThenBy(family => family.Root.Entry.JournalEntryId).ToArray();
        var open = owed.Select(family => family.Owed).ToArray();
        var unlinked = families.Where(family => family.Owed < 0m).GroupBy(family => (family.Account, Entity: family.Entity?.ToUpperInvariant()))
            .Select(group => (group.Key.Account, group.Key.Entity, Left: -group.Sum(family => family.Owed))).ToArray();
        foreach (var (entity, own) in new[] { (true, true), (true, false), (false, true), (false, false) })
            for (var from = 0; from < unlinked.Length; from++)
                for (var to = 0; to < owed.Length; to++)
                {
                    var (payer, payee) = (unlinked[from].Account, owed[to].Account);
                    if ((own ? payer != payee : !IsShared(payer) && !IsShared(payee)) || !SameEntity(unlinked[from].Entity, owed[to].Entity) ||
                        entity && (unlinked[from].Entity is null || owed[to].Entity is null))
                        continue;
                    var applied = Math.Min(unlinked[from].Left, open[to]);
                    unlinked[from].Left -= applied;
                    open[to] -= applied;
                }
        for (var index = 0; index < owed.Length; index++)
        {
            var (account, root, members, _, _) = owed[index];
            if (open[index] <= 0m || Net(root, account) <= 0m)
                continue;
            // A corrected accrual keeps its identity and date, and is described as it was last posted.
            var current = FindCurrent(root, members, account);
            yield return new(root.Entry.JournalEntryId, account, EffectiveDate(root), current.Entry.Description, open[index],
                current.Entry.Lines.First(line => line.Account == account && line.Credit > 0m).Dimensions);
        }
    }

    private static bool IsShared(LedgerAccount account) => string.IsNullOrWhiteSpace(account.FinancialAccountId) &&
        string.IsNullOrWhiteSpace(account.Symbol) && account.SecurityId is null;

    private static LedgerJournalEntryRecord FindCurrent(LedgerJournalEntryRecord root, LedgerJournalEntryRecord[] members, LedgerAccount account)
    {
        var visited = new HashSet<Guid>();
        while (visited.Add(root.Entry.JournalEntryId))
        {
            var corrections = members.Where(record => record.SourceJournalEntryId == root.Entry.JournalEntryId).ToArray();
            if (!corrections.Any(record => Net(record, account) == -Net(root, account)) ||
                corrections.LastOrDefault(record => Net(record, account) > 0m) is not { } rebooked)
                break;
            root = rebooked;
        }
        return root;
    }

    private sealed record Family(LedgerAccount Account, LedgerJournalEntryRecord Root, LedgerJournalEntryRecord[] Members, decimal Owed,
        string? Entity);

    private static LedgerJournalEntryRecord FindRoot(LedgerJournalEntryRecord record, Dictionary<Guid, LedgerJournalEntryRecord> onAccount)
    {
        var visited = new HashSet<Guid>();
        while (visited.Add(record.Entry.JournalEntryId) && (FindAccrualId(record.Entry) ?? record.SourceJournalEntryId) is { } parent &&
               onAccount.TryGetValue(parent, out var next))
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
