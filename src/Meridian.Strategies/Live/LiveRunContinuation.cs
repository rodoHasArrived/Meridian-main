using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Tokens = Meridian.Contracts.Workstation.StrategyRunMonitoringTokens;

namespace Meridian.Strategies.Live;

/// <summary>One fill of the run as its journal retains it, with the money per unit of quantity and price.</summary>
internal sealed record LiveRunRetainedFill(FillEvent Fill, decimal ValueFactor);

/// <summary>The capital a run began with and every fill its journal retains, in posting order.</summary>
internal sealed record LiveRunHistory(decimal InitialCapital, DateTimeOffset OpenedAt, IReadOnlyList<LiveRunRetainedFill> Fills);

/// <summary>
/// What a restarted run is valued from: its own book as its previous activation left it, and the
/// day closes measured before the restart.
/// </summary>
/// <remarks>
/// <para>The journal retains the fills the run was told about. A fill made while the host was down is
/// one it was not told about, so the book is continued only when nothing the run saw leaves room for
/// one: every earlier activation ended in order, left no order working or awaiting approval, and
/// had no order it stopped tracking without knowing what filled. The rebuilt book must
/// also have the cash, the number of fills and the equity that the last observation retained.</para>
/// <para>When any of that does not hold the book is not continued, and the reason is retained with the
/// run's observations. Nothing is estimated.</para>
/// </remarks>
internal sealed record LiveRunContinuation(
    LiveRunHistory History,
    LiveRunBook Book,
    IReadOnlyList<(DateOnly Date, decimal Equity)> DayCloses,
    decimal LastEquity,
    long EventsProcessed)
{
    /// <summary>Two sums of the same fills may round differently in the last digits, never by more than this.</summary>
    private const decimal RoundingAllowance = 0.000001m;

    /// <param name="lastActivationId">The activation the run record names as the latest one.</param>
    /// <param name="stoppedInOrder">False when the run record still shows the run executing.</param>
    /// <returns>The continuation, or null and the reason there is none.</returns>
    public static (LiveRunContinuation? Continuation, string? Gap) Read(
        LiveRunJournal journal,
        StrategyRunObservationLoad retained,
        string? lastActivationId,
        bool stoppedInOrder,
        string accountId,
        string? institution)
    {
        var (history, journalGap) = journal.ReadHistory();
        if (history is null)
            return (null, journalGap);
        if (retained.UnreadableLines > 0)
            return (null, "some of its retained observations cannot be read.");

        if (!stoppedInOrder)
            return (null, "its host stopped without recording that the run stopped.");

        var activations = retained.Observations
            .GroupBy(static observation => observation.ActivationId, StringComparer.Ordinal)
            .Select(static group => group.OrderBy(static observation => observation.Sequence).ToArray())
            .OrderBy(static activation => activation[0].ActivationStartedAt)
            .ToArray();
        if (FindActivationGap(activations, lastActivationId) is { } activationGap)
            return (null, activationGap);

        var last = activations[^1][^1];
        var book = new LiveRunBook(history.InitialCapital, accountId, institution);
        foreach (var (fill, valueFactor) in history.Fills)
            book.ApplyFill(fill, valueFactor);
        book.RestoreMarks(last.HoldingMarks);

        if (history.InitialCapital != activations[0][0].StartingCapital ||
            history.Fills.Count != activations.Sum(static activation => activation[^1].FillCount) ||
            Math.Abs(book.Cash - last.Cash) > RoundingAllowance)
        {
            return (null, string.Create(CultureInfo.InvariantCulture,
                $"its journal gives cash of {book.Cash:0.00} after {history.Fills.Count} fill(s) and its last observation retained {last.Cash:0.00}, or its capital or number of fills differ."));
        }

        var valuation = book.Value(static _ => null);
        if (valuation.Positions.Keys.FirstOrDefault(symbol => last.HoldingMarks?.ContainsKey(symbol) != true) is { } unpriced)
            return (null, $"its last observation retained no price for {unpriced}, which it still held.");
        if (Math.Abs(valuation.Equity - last.Equity) > RoundingAllowance)
        {
            return (null, string.Create(CultureInfo.InvariantCulture,
                $"its journal gives an equity of {valuation.Equity:0.00} and its last observation retained {last.Equity:0.00}."));
        }

        // An activation can end and the next begin within one day. The later figure closes that day.
        var closes = activations
            .SelectMany(static activation => activation)
            .Where(static observation => observation.Kind == Tokens.ObservationDayClose ||
                observation is { Kind: Tokens.ObservationEnded, EventsProcessed: > 0 })
            .GroupBy(static observation => observation.SessionDate)
            .OrderBy(static day => day.Key)
            .Select(static day => (day.Key, day.Last().Equity))
            .ToArray();
        return (new LiveRunContinuation(
            history, book, closes, last.Equity, activations.Sum(static activation => activation[^1].EventsProcessed)), null);
    }

    private static string? FindActivationGap(StrategyRunObservationDto[][] activations, string? lastActivationId)
    {
        if (activations.Length == 0)
            return "no observation of its earlier activations is retained.";
        if (activations[0][0] is { ResumesRun: true } or { PreviousActivationId: not null })
            return "its observations begin after it had already been active.";

        for (var index = 0; index < activations.Length; index++)
        {
            var last = activations[index][^1];
            var began = last.ActivationStartedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (last.DescribesWholeAccount)
                return $"the activation of {began} was measured from the whole financial account.";
            if (last.Kind != Tokens.ObservationEnded)
                return $"the activation of {began} did not end in order.";
            if (last.OrdersWorking > 0 || last.OrdersAwaitingApproval > 0)
                return $"the activation of {began} ended with an order still open, which could have filled unseen.";
            if (last.OrdersNotAccounted > 0)
                return $"the activation of {began} had an order whose fills are not all known.";
            if (index > 0 && !Names(activations.Take(index), last.PreviousActivationId))
                return $"an activation before that of {began} has no observation.";
        }

        return Names(activations, lastActivationId) ? null : "its latest activation has no observation.";

        static bool Names(IEnumerable<StrategyRunObservationDto[]> known, string? activationId) =>
            known.Any(activation => string.Equals(activation[0].ActivationId, activationId, StringComparison.Ordinal));
    }
}
