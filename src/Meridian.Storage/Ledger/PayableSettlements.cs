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

    /// <summary>Open accruals in one ledger book, oldest first.</summary>
    /// <param name="posted">Every posted journal in the book that touches the payable accounts.</param>
    public static IReadOnlyList<OpenPayable> FindOpen(IEnumerable<LedgerJournalEntryRecord> posted)
    {
        ArgumentNullException.ThrowIfNull(posted);
        var journals = posted.DistinctBy(record => record.Entry.JournalEntryId).ToArray();
        return journals.SelectMany(record => record.Entry.Lines.Select(line => line.Account))
            .Where(account => account.AccountType == LedgerAccountType.Liability && AccountNames.Contains(account.Name))
            .Distinct().SelectMany(account => FindOpen(account, journals))
            .OrderBy(payable => payable.AccruedOn).ThenBy(payable => payable.JournalEntryId).ToArray();
    }

    private static IEnumerable<OpenPayable> FindOpen(LedgerAccount account, LedgerJournalEntryRecord[] journals)
    {
        var onAccount = journals.Where(record => record.Entry.Lines.Any(line => line.Account == account))
            .ToDictionary(record => record.Entry.JournalEntryId);
        // An accrual, its payments and every correction of either are one family. Their net is what is owed.
        var families = onAccount.Values.GroupBy(record => FindRoot(record, onAccount).Entry.JournalEntryId)
            .Select(family => (Root: onAccount[family.Key], Owed: family.Sum(record => Net(record, account)))).ToArray();
        // A payment posted without a link cannot say which accrual it paid. It reduces the oldest first,
        // so the total offered never exceeds the balance of the account.
        var unlinked = -families.Where(family => family.Owed < 0m).Sum(family => family.Owed);
        foreach (var (root, owed) in families.Where(family => family.Owed > 0m)
                     .OrderBy(family => EffectiveDate(family.Root)).ThenBy(family => family.Root.GlobalSequence)
                     .ThenBy(family => family.Root.Entry.JournalEntryId))
        {
            var applied = Math.Min(unlinked, owed);
            unlinked -= applied;
            if (owed > applied && Net(root, account) > 0m)
                yield return new(root.Entry.JournalEntryId, account, EffectiveDate(root), root.Entry.Description, owed - applied,
                    root.Entry.Lines.First(line => line.Account == account && line.Credit > 0m).Dimensions);
        }
    }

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
