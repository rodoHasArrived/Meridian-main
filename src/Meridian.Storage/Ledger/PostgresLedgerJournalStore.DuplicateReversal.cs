using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    /// <summary>
    /// Refuses to reverse or rebook a journal that an earlier reversal or rebook, still in effect, has already
    /// taken back: a second inverse would leave the opposite balance in the book. The later correction belongs
    /// on that earlier one. Once the earlier one is itself reversed, the original can be corrected again.
    /// </summary>
    /// <remarks>
    /// Runs while the append holds the ledger audit head, which every append takes, so two concurrent
    /// reversals cannot both pass. An idempotent replay returns before reaching this check.
    /// </remarks>
    private async Task ValidateNotAlreadyReversedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerJournalEntryWrite write, LedgerAccountingPeriod period, CancellationToken ct)
    {
        var candidate = new LedgerJournalEntryRecord(write.Entry, write.AggregateId, write.PeriodId, write.CommandId,
            write.CorrelationId, 0, write.Entry.Timestamp, write.AccountingBasis, SourceEventId: write.SourceEventId,
            SourceJournalEntryId: write.SourceJournalEntryId, PostingKind: write.PostingKind);
        if (period.LedgerBookId is not { } bookId || LedgerCorrectionLineage.CorrectionTarget(candidate) is not { } originalId)
            return;

        var original = (await QueryAsync(connection, transaction,
            new LedgerJournalEntryQuery(LedgerBookId: bookId, JournalEntryId: originalId), null, ct).ConfigureAwait(false)).SingleOrDefault();
        if (original is null || !LedgerCorrectionLineage.TakesBack(candidate, original))
            return;
        // A rebook command that posts only a replacement, with the sides of a wrong-way journal swapped, has the
        // same lines as a reversal. It follows a reversal by design, so it is not a second one.
        if (write.PostingCommand?.Intent == Meridian.Contracts.Ledger.AccountingPostingIntentDto.Rebook
            && LedgerCorrectionLineage.Reverses(candidate, original))
            return;

        // The original's corrections, and theirs: a reversal that was itself reversed no longer counts.
        var family = new Dictionary<Guid, LedgerJournalEntryRecord> { [originalId] = original };
        var pending = new Queue<Guid>([originalId]);
        while (pending.TryDequeue(out var predecessorId))
        {
            var corrections = await QueryAsync(connection, transaction,
                new LedgerJournalEntryQuery(LedgerBookId: bookId, SourceJournalEntryId: predecessorId), null, ct).ConfigureAwait(false);
            foreach (var correction in corrections)
            {
                if (family.TryAdd(correction.Entry.JournalEntryId, correction))
                    pending.Enqueue(correction.Entry.JournalEntryId);
            }
        }

        var lineage = LedgerCorrectionLineage.Build(bookId, family);
        var earlier = family.Values
            .Where(record => LedgerCorrectionLineage.TakesBack(record, original) && lineage.ReversedBy(record.Entry.JournalEntryId) is null)
            .Select(static record => (Guid?)record.Entry.JournalEntryId).Order().FirstOrDefault();
        if (earlier is not null)
        {
            throw new LedgerValidationException(
                $"{LedgerCorrectionLineage.AlreadyReversedCode}: journal '{originalId:D}' was already reversed or rebooked by '{earlier:D}'. Correct '{earlier:D}' instead; taking the original back twice would leave the opposite balance.");
        }
    }
}
