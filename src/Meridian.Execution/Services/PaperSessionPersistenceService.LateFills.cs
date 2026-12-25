using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

public sealed partial class PaperSessionPersistenceService
{
    /// <summary>
    /// Refuses a late fill that replay cannot put where it belongs. Fills replay in recorded order and an
    /// effect applies before the first fill stamped after it, so once a later fill has set a split off, an
    /// older fill of that symbol would keep its pre-split quantity. A durable session also cannot take a
    /// fill that changes a settlement it has already posted. Call this before the fill is stored: a stored
    /// fill that cannot be applied blocks the session.
    /// </summary>
    private static void EnsureLateFillCanBeApplied(PaperSession session, PaperSessionFillRecord record)
    {
        if (session.AppliedFillHashes.ContainsKey(record.FillId))
            return;

        var fill = record.Fill;
        if (session.SplitHistory.Find(split => PrecedesSplit(fill, split)
                && session.FillHistory.Exists(earlier => earlier.Timestamp > split.EffectiveAt)) is { } passed)
        {
            throw new NotSupportedException(
                $"Fill '{record.FillId:D}' of {fill.Symbol} predates split '{passed.Key}', which later fills have already passed; "
                + "it was not recorded. Adjust this session manually.");
        }

        // Only a settlement that no recorded fill has passed would be replayed after this one.
        if (session.JournalCurrency is null
            || !session.SettlementHistory.Exists(settlement => settlement.SettledAt >= fill.Timestamp
                && string.Equals(settlement.Symbol, fill.Symbol, StringComparison.OrdinalIgnoreCase)
                && !session.FillHistory.Exists(earlier => earlier.Timestamp > settlement.SettledAt)))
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
    /// Refuses a split when an older fill of its symbol was recorded behind a fill the split comes before.
    /// Replay would apply the split first and leave that older fill at its pre-split quantity.
    /// </summary>
    private static void EnsureSplitReachesEveryEarlierFill(PaperSession session, PaperSessionSplitRecord split)
    {
        var firstAfter = session.FillHistory.FindIndex(fill => fill.Timestamp > split.EffectiveAt);
        if (firstAfter >= 0 && session.FillHistory.FindIndex(firstAfter, fill => PrecedesSplit(fill, split)) >= 0)
        {
            throw new NotSupportedException(
                $"Split '{split.Key}' would miss a late {split.Symbol} fill recorded behind newer fills; adjust this session manually.");
        }
    }

    // A fill stamped exactly at the split goes before it, as in ReplayInto.
    private static bool PrecedesSplit(ExecutionReport fill, PaperSessionSplitRecord split) =>
        fill.Timestamp <= split.EffectiveAt && string.Equals(fill.Symbol, split.Symbol, StringComparison.OrdinalIgnoreCase);
}
