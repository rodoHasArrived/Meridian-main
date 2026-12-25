using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// Decides from posted lines whether a settlement is in effect in one book (ADR-039). A draft's status cannot decide it:
/// a reversal can itself be reversed or rebooked, which puts the settlement back while its draft still reads Reversed.
/// </summary>
internal static class IntercompanySettlementLedgerEffect
{
    /// <summary>
    /// True unless every posted journal of the settlement, with every correction that followed it, nets to zero on each
    /// account. Journals are found by the settlement's transaction identity, whoever prepared them, and by its draft.
    /// </summary>
    public static async Task<bool> IsInEffectAsync(ILedgerJournalStore journals, Guid bookId, Guid instructionId, Guid draftId, CancellationToken ct)
    {
        var attributed = await AttributedAsync(journals, bookId, instructionId, ct).ConfigureAwait(false);
        if (Net(attributed.SelectMany(record => SettlementLines(record.Entry, instructionId))).Count > 0)
            return true;

        // A rebook may give its replacement lines another identity, so the correction chain is followed as well.
        var family = new Dictionary<Guid, LedgerJournalEntryRecord>();
        var pending = new Queue<LedgerJournalEntryRecord>(attributed
            .Concat(await journals.QueryAsync(new(LedgerBookId: bookId, JournalEntryId: draftId), ct).ConfigureAwait(false)));
        while (pending.TryDequeue(out var record))
            if (family.TryAdd(record.Entry.JournalEntryId, record))
                foreach (var correction in await journals.QueryAsync(new(LedgerBookId: bookId, SourceJournalEntryId: record.Entry.JournalEntryId), ct)
                    .ConfigureAwait(false))
                    pending.Enqueue(correction);
        return Net(family.Values.SelectMany(record => record.Entry.Lines)).Count > 0;
    }

    /// <summary>
    /// True when the entry only takes back what the settlement still has posted in the book. Reversing a reversal would
    /// put the settlement into effect again, so it is false for that.
    /// </summary>
    public static async Task<bool> TakesBackAsync(ILedgerJournalStore journals, Guid bookId, Guid instructionId, JournalEntry entry, CancellationToken ct)
    {
        var posted = Net((await AttributedAsync(journals, bookId, instructionId, ct).ConfigureAwait(false))
            .SelectMany(record => SettlementLines(record.Entry, instructionId)));
        return Net(SettlementLines(entry, instructionId)).All(change => posted.TryGetValue(change.Key, out var standing)
            && Math.Abs(standing + change.Value) < Math.Abs(standing));
    }

    private static async Task<IReadOnlyList<LedgerJournalEntryRecord>> AttributedAsync(ILedgerJournalStore journals, Guid bookId, Guid instructionId, CancellationToken ct)
    {
        var records = new List<LedgerJournalEntryRecord>();
        foreach (var party in new[] { IntercompanyBalanceConfirmationPartyDto.PartyOne, IntercompanyBalanceConfirmationPartyDto.PartyTwo })
            records.AddRange(await journals.QueryAsync(new(LedgerBookId: bookId, LineDimensions: new()
            {
                IntercompanyTransactionId = IntercompanySettlementDraftService.TransactionId(instructionId, party)
            }), ct).ConfigureAwait(false));
        return records.DistinctBy(record => record.Entry.JournalEntryId).ToArray();
    }

    private static IEnumerable<LedgerEntry> SettlementLines(JournalEntry entry, Guid instructionId)
        => entry.Lines.Where(line => IntercompanySettlementDraftService.InstructionIdOf(line.Dimensions?.IntercompanyTransactionId) == instructionId);

    private static Dictionary<LedgerAccount, decimal> Net(IEnumerable<LedgerEntry> lines)
        => lines.GroupBy(line => line.Account).Select(group => (group.Key, Amount: group.Sum(line => line.Debit - line.Credit)))
            .Where(item => item.Amount != 0m).ToDictionary(item => item.Key, item => item.Amount);
}
