using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

public sealed partial class PaperSessionPersistenceService
{
    /// <summary>
    /// Refuses a late fill that replay cannot put where it belongs. Fills replay in recorded order and an
    /// effect applies before the first fill stamped after it, so once a later fill has set a split off, an
    /// older fill of that symbol would keep its pre-split quantity. A durable session also cannot take a
    /// fill that changes a settlement it has already posted. Call this before the fill is stored: a stored
    /// fill that cannot be applied blocks the session. <paramref name="recorded"/> is every fill recorded so
    /// far, in order.
    /// </summary>
    private static void EnsureLateFillCanBeApplied(
        PaperSession session, PaperSessionFillRecord record, IReadOnlyList<ExecutionReport> recorded)
    {
        if (session.AppliedFillHashes.ContainsKey(record.FillId))
            return;

        var fill = record.Fill;
        if (session.SplitHistory.Find(split => PrecedesSplit(fill, split)
                && recorded.Any(earlier => earlier.Timestamp > split.EffectiveAt)) is { } passed)
        {
            throw new NotSupportedException(
                $"Fill '{record.FillId:D}' of {fill.Symbol} predates split '{passed.Key}', which later fills have already passed; "
                + "it was not recorded. Adjust this session manually.");
        }

        // Only a settlement that no recorded fill has passed would be replayed after this one.
        if (session.JournalCurrency is null
            || !session.SettlementHistory.Exists(settlement => settlement.SettledAt >= fill.Timestamp
                && string.Equals(settlement.Symbol, fill.Symbol, StringComparison.OrdinalIgnoreCase)
                && !recorded.Any(earlier => earlier.Timestamp > settlement.SettledAt)))
            return;

        var (_, journal) = ProjectDurableSession(session, [.. session.DurableFills, record],
            session.SettlementHistory, session.FinancingHistory, session.SplitHistory);
        try
        {
            ValidateReceipts(journal.Batches, session.DurableReceipts);
        }
        catch (InvalidDataException exception)
        {
            throw new NotSupportedException(
                $"Fill '{record.FillId:D}' of {fill.Symbol} would change a settlement that is already posted; "
                + "it was not recorded. Adjust this session manually.", exception);
        }
    }

    /// <summary>
    /// The late-fill check for a session without a durable journal. There a failed attempt can leave a fill
    /// stored but not in the book while other fills go on, so the store decides what is recorded. A fill it
    /// already holds can no longer be refused; it is applied at its stored place, as a restart would do.
    /// </summary>
    private async Task EnsureLateFillCanBeStoredAsync(PaperSession session, PaperSessionFillRecord record, CancellationToken ct)
    {
        if (!session.SplitHistory.Exists(split => PrecedesSplit(record.Fill, split)))
            return;

        IReadOnlyList<ExecutionReport> recorded = session.FillHistory;
        if (_store is not null)
        {
            var stored = await _store.LoadFillRecordsAsync(session.SessionId, ct).ConfigureAwait(false);
            if (stored.Any(item => item.FillId == record.FillId))
                return;
            recorded = stored.Select(static item => item.Fill).ToArray();
        }

        EnsureLateFillCanBeApplied(session, record, recorded);
    }

    /// <summary>
    /// Refuses a split when an older fill of its symbol was recorded behind a fill the split comes before.
    /// Replay would apply the split first and leave that older fill at its pre-split quantity.
    /// </summary>
    private static void EnsureSplitReachesEveryEarlierFill(IEnumerable<ExecutionReport> recorded, PaperSessionSplitRecord split)
    {
        if (recorded.SkipWhile(fill => fill.Timestamp <= split.EffectiveAt).Any(fill => PrecedesSplit(fill, split)))
        {
            throw new NotSupportedException(
                $"Split '{split.Key}' would miss a late {split.Symbol} fill recorded behind newer fills; adjust this session manually.");
        }
    }

    // A fill stamped exactly at the split goes before it, as in ReplayInto.
    private static bool PrecedesSplit(ExecutionReport fill, PaperSessionSplitRecord split) =>
        fill.Timestamp <= split.EffectiveAt && string.Equals(fill.Symbol, split.Symbol, StringComparison.OrdinalIgnoreCase);
}
