using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Queue = Meridian.Contracts.Workstation.StrategyRunReviewQueueTokens;
using Tokens = Meridian.Contracts.Workstation.StrategyRunReviewTokens;

namespace Meridian.Strategies.Services;

/// <summary>
/// Reads every paper and live run the caller can see and lists the ones that need a reviewer:
/// a review that concludes against the run, a review whose figures have since changed, an ended
/// run nobody reviewed, and a review older than the caller's limit.
/// </summary>
/// <remarks>
/// The queue is derived on each read from the retained runs and the retained reviews. It keeps no
/// state of its own, so nothing can be dismissed from it: an item leaves when a review is recorded
/// or the run changes. It records no review, lifts no hold, and starts, stops and promotes nothing.
/// </remarks>
public sealed class StrategyRunReviewQueueService(
    IStrategyRepository repository,
    IStrategyRunReviewStore store,
    StrategyRunReviewService reviews,
    TimeProvider? timeProvider = null)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public const string Method =
        "run-review-queue/1. Every paper and live run visible to the caller is read once. A run with a retained " +
        "review is read beside its research again, so a review whose figures changed is found. An ended run with " +
        "no review is listed when it is the latest ended run of its strategy, mode and account, or when a live run " +
        "descends from it; earlier unreviewed runs are counted on that item and not listed. An unreviewed run with no " +
        "recorded end is counted and not listed. Order: a review against the run with nothing started since, a superseded " +
        "review, an unreviewed run with a live descendant, an unreviewed run, a stale review, a review against the " +
        "run with something started since, a request for more observation; then the most recently ended first.";

    public const string AuthorityStatement =
        "The queue is a reading of retained runs and retained reviews. It records no review, lifts no hold, and " +
        "starts, stops, pauses and promotes nothing. Urgency orders a reviewer's attention; it is not a measure of " +
        "risk or of loss, and a run that is not listed has not been found sound.";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The runs that need a reviewer, most pressing first.</summary>
    /// <param name="scope">The caller's tenant and company; null reads only runs every tenant can read.</param>
    /// <param name="maxAgeDays">When given, a latest review older than this is listed as stale.</param>
    /// <param name="limit">The most items to return. The counts and the total are not cut.</param>
    public async Task<StrategyRunReviewQueueDto> GetAsync(
        StrategyRunReadScope? scope,
        int? maxAgeDays = null,
        int limit = DefaultLimit,
        CancellationToken ct = default)
    {
        if (maxAgeDays is < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAgeDays), "maxAgeDays must be at least 1.");
        if (limit is < 1 or > MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(limit), $"limit must be between 1 and {MaxLimit}.");

        var runs = new List<StrategyRunEntry>();
        await foreach (var run in repository.GetAllRunsAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (IsVisible(run, scope))
                runs.Add(run);
        }

        return await BuildAsync(runs, scope, maxAgeDays, limit, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The queue item for one run, or null when the run is not visible, is a backtest, or needs no
    /// reviewer. Only the runs of the run's own strategy are read.
    /// </summary>
    public async Task<StrategyRunReviewQueueItemDto?> GetItemForRunAsync(
        string runId,
        StrategyRunReadScope? scope,
        int? maxAgeDays = null,
        CancellationToken ct = default) =>
        (await ReadRunAsync(runId, scope, maxAgeDays, ct).ConfigureAwait(false)).Item;

    /// <summary>
    /// The queue item for one run together with why the review store cannot be relied on, when it
    /// cannot. A caller that shows one run must show the second: with an unreliable store a run
    /// with no item is still held from live promotion. Both are null for a backtest or a run the
    /// caller cannot see.
    /// </summary>
    public async Task<(StrategyRunReviewQueueItemDto? Item, string? StoreUnreadableReason)> ReadRunAsync(
        string runId,
        StrategyRunReadScope? scope,
        int? maxAgeDays = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var run = await repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        if (run is null || run.RunType == RunType.Backtest || !IsVisible(run, scope))
            return (null, null);

        var runs = new List<StrategyRunEntry>();
        await foreach (var candidate in repository.GetRunsAsync(run.StrategyId, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (IsVisible(candidate, scope))
                runs.Add(candidate);
        }

        var queue = await BuildAsync(runs, scope, maxAgeDays, int.MaxValue, ct).ConfigureAwait(false);
        return (queue.Items.FirstOrDefault(item => string.Equals(item.RunId, run.RunId, StringComparison.Ordinal)),
            queue.StoreUnreadableReason);
    }

    private async Task<StrategyRunReviewQueueDto> BuildAsync(
        IReadOnlyList<StrategyRunEntry> runs,
        StrategyRunReadScope? scope,
        int? maxAgeDays,
        int limit,
        CancellationToken ct)
    {
        var load = await store.LoadAsync(ct).ConfigureAwait(false);
        var intact = load.Reviews.Where(StrategyRunReviewService.IsIntact).ToArray();
        var reviewedRunIds = intact
            .Where(stored => scope is null || StrategyRunReviewService.InScope(stored, scope))
            .Select(static stored => stored.Review.RunId)
            .ToHashSet(StringComparer.Ordinal);

        var deployed = runs.Where(static run => run.RunType != RunType.Backtest).ToArray();
        var liveChildren = deployed
            .Where(static run => run.RunType == RunType.Live && !string.IsNullOrWhiteSpace(run.ParentRunId))
            .GroupBy(static run => run.ParentRunId!, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => (IReadOnlyList<string>)[.. group.Select(static run => run.RunId).Order(StringComparer.Ordinal)],
                StringComparer.Ordinal);

        // The promotion gate holds every paper run while the store cannot be relied on.
        var storeUnreadable = load.Reviews.Count != intact.Length || load.UnreadableLines > 0;
        var ranked = new List<(int Rank, StrategyRunReviewQueueItemDto Item)>();
        var unreviewedEnded = new List<StrategyRunEntry>();
        int notEnded = 0, adverse = 0, superseded = 0, stale = 0, observing = 0, reviewedCurrent = 0;

        foreach (var run in deployed)
        {
            ct.ThrowIfCancellationRequested();
            var descendants = liveChildren.GetValueOrDefault(run.RunId) ?? [];
            if (!reviewedRunIds.Contains(run.RunId))
            {
                if (run.EndedAt is null)
                    notEnded++;
                else
                    unreviewedEnded.Add(run);
                continue;
            }

            var history = await reviews.ReadHistoryAsync(run, load, scope, maxAgeDays, ct).ConfigureAwait(false);
            // Newest first. The deciding review is the latest that did more than ask to keep observing.
            var latest = history.Reviews[0];
            var deciding = history.Reviews.FirstOrDefault(static review => review.Conclusion != Tokens.ConclusionContinueObserving);
            if (deciding is not null && Tokens.IsAdverse(deciding.Conclusion))
            {
                adverse++;
                var followUp = ReadFollowUp(run, deciding, runs);
                // A live run that descends from a run reviewed against is never only information.
                var pressing = followUp.Status == Queue.FollowUpNone || descendants.Count > 0;
                ranked.Add((pressing ? 0 : 5, AdverseItem(run, history, latest, deciding, followUp, descendants, pressing)));
            }
            else if (history.Standing == Tokens.StandingSuperseded)
            {
                superseded++;
                ranked.Add((1, SupersededItem(run, history, latest, descendants)));
            }
            else if (history.Standing == Tokens.StandingStale)
            {
                stale++;
                ranked.Add((4, Item(run, Queue.StateReviewStale, Queue.UrgencyReview,
                    history.StandingDetail,
                    "Read the run beside its research again and record a new review if the earlier reading should still stand.",
                    latest, history.ChangedSinceReview, history.HoldsLivePromotion, descendants, 0, null)));
            }
            else if (latest.Conclusion == Tokens.ConclusionContinueObserving)
            {
                observing++;
                ranked.Add((6, Item(run, Queue.StateObserving, Queue.UrgencyInformation,
                    string.Create(CultureInfo.InvariantCulture,
                        $"The latest review ({latest.ReviewedAt:yyyy-MM-dd}, by {latest.ReviewedBy}) asked for more observation."),
                    run.EndedAt is null
                        ? "Review the run again when it has ended and retained its result."
                        : "The run has ended and will retain nothing further. Conclude on it, or observe a later run of the strategy.",
                    latest, [], history.HoldsLivePromotion, descendants, 0, null)));
            }
            else
            {
                reviewedCurrent++;
            }
        }

        // The latest ended run of a strategy, mode and account stands for the earlier unreviewed
        // ones, so a library of old sessions is one item per deployment and not one per session.
        var latestEndedByGroup = deployed
            .Where(static run => run.EndedAt is not null)
            .GroupBy(GroupKey)
            .ToDictionary(static group => group.Key, static group => group
                .OrderByDescending(static run => run.EndedAt)
                .ThenByDescending(static run => run.StartedAt)
                .ThenByDescending(static run => run.RunId, StringComparer.Ordinal)
                .First().RunId);
        var listed = unreviewedEnded
            .Where(run => liveChildren.ContainsKey(run.RunId) ||
                string.Equals(latestEndedByGroup[GroupKey(run)], run.RunId, StringComparison.Ordinal))
            .ToArray();
        var folded = unreviewedEnded.Except(listed).ToArray();
        foreach (var run in listed)
        {
            var descendants = liveChildren.GetValueOrDefault(run.RunId) ?? [];
            var isLatest = string.Equals(latestEndedByGroup[GroupKey(run)], run.RunId, StringComparison.Ordinal);
            var earlier = isLatest ? folded.Count(other => GroupKey(other) == GroupKey(run)) : 0;
            ranked.Add((descendants.Count > 0 ? 2 : 3,
                AwaitingItem(run, descendants, earlier, holdsLivePromotion: storeUnreadable && run.RunType == RunType.Paper)));
        }

        var ordered = ranked
            .OrderBy(static entry => entry.Rank)
            .ThenByDescending(static entry => entry.Item.EndedAt ?? entry.Item.StartedAt)
            .ThenBy(static entry => entry.Item.RunId, StringComparer.Ordinal)
            .Select(static entry => entry.Item)
            .ToArray();

        return new StrategyRunReviewQueueDto(
            _time.GetUtcNow(),
            maxAgeDays,
            [.. ordered.Take(limit)],
            ordered.Length,
            new StrategyRunReviewQueueCountsDto(
                deployed.Length, notEnded, adverse, superseded, listed.Length, stale, observing, reviewedCurrent, folded.Length),
            StoreUnreadableReason(load.Reviews.Count - intact.Length, load.UnreadableLines),
            Method,
            AuthorityStatement);
    }

    private static StrategyRunReviewQueueItemDto AdverseItem(
        StrategyRunEntry run,
        StrategyRunReviewHistoryDto history,
        StrategyRunReviewDto latest,
        StrategyRunReviewDto deciding,
        StrategyRunReviewFollowUpDto followUp,
        IReadOnlyList<string> descendants,
        bool pressing)
    {
        var isPaper = run.RunType == RunType.Paper;
        var consequence = isPaper
            ? "A live promotion of this run is held until a later review supports it."
            : "A review stops nothing: the live run, its authorization and its orders are as they were.";
        var reason = string.Create(CultureInfo.InvariantCulture,
            $"Review {deciding.ReviewId} ({deciding.ReviewedAt:yyyy-MM-dd}, by {deciding.ReviewedBy}) concludes {deciding.Conclusion}. {consequence}");
        if (descendants.Count > 0)
            reason += $" Live run(s) descend from it: {string.Join(", ", descendants)}.";
        var nextStep = followUp.Status switch
        {
            _ when descendants.Count > 0 =>
                $"{followUp.Detail} A live run descends from a run that was reviewed against. Decide whether it should keep running; read the pause or stop preview before either command.",
            Queue.FollowUpDeployedSince =>
                $"{followUp.Detail} This run stays as reviewed; review the later run on its own figures.",
            Queue.FollowUpResearchSince =>
                $"{followUp.Detail} Read the revision assessment before the strategy is put forward again.",
            _ when !isPaper =>
                $"{followUp.Detail} Decide whether the strategy should keep running; read the pause or stop preview before either command.",
            _ when deciding.Conclusion == Tokens.ConclusionReassessResearch =>
                $"{followUp.Detail} Research the strategy again, or record a later review if the conclusion no longer holds.",
            _ => $"{followUp.Detail} Record a later review only if the conclusion no longer holds."
        };

        // The latest review may be a later request to keep observing; the reason names the deciding one.
        return Item(run, Queue.StateAdverseReview,
            pressing ? Queue.UrgencyAct : Queue.UrgencyInformation,
            reason, nextStep, latest, history.ChangedSinceReview, isPaper, descendants, 0, followUp);
    }

    private static StrategyRunReviewQueueItemDto SupersededItem(
        StrategyRunEntry run,
        StrategyRunReviewHistoryDto history,
        StrategyRunReviewDto latest,
        IReadOnlyList<string> descendants)
    {
        var changes = history.ChangedSinceReview;
        var more = changes.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $" {changes.Count - 1} more difference(s) are listed with the run.")
            : string.Empty;
        var reason = $"The latest review ({latest.ReviewId}) read figures that have since changed. {changes[0]}{more}";
        var nextStep = run.RunType == RunType.Paper && latest.Conclusion == Tokens.ConclusionSupportsNextStage
            ? "Read the run beside its research again and record a new review. The earlier review can no longer be cited in a live promotion."
            : "Read the run beside its research again and record a new review.";
        return Item(run, Queue.StateReviewSuperseded, Queue.UrgencyReview, reason, nextStep,
            latest, changes, history.HoldsLivePromotion, descendants, 0, null);
    }

    private static StrategyRunReviewQueueItemDto AwaitingItem(
        StrategyRunEntry run, IReadOnlyList<string> descendants, int earlierUnreviewed, bool holdsLivePromotion)
    {
        var reason = string.Create(CultureInfo.InvariantCulture,
            $"The run ended on {run.EndedAt:yyyy-MM-dd} and no review of it is retained.");
        if (descendants.Count > 0)
        {
            reason += descendants.Count == 1
                ? $" Live run {descendants[0]} descends from it."
                : string.Create(CultureInfo.InvariantCulture, $" {descendants.Count} live runs descend from it: {string.Join(", ", descendants)}.");
        }

        if (run.Metrics is null)
            reason += " It retained no result, so it cannot be compared with its research.";
        if (earlierUnreviewed > 0)
        {
            reason += string.Create(CultureInfo.InvariantCulture,
                $" {earlierUnreviewed} earlier run(s) of this strategy in the same mode and account are also unreviewed.");
        }

        var nextStep = run.Metrics is null
            ? "Record what is known about the run. Without a retained result a review cannot conclude that it is consistent with research."
            : "Read the run beside its research and record a review.";
        return Item(run, Queue.StateAwaitingReview, Queue.UrgencyReview, reason, nextStep,
            null, [], holdsLivePromotion, descendants, earlierUnreviewed, null);
    }

    /// <summary>
    /// What was started for the strategy after <paramref name="deciding"/>. Starting a run does
    /// not answer a review, so this reports the runs and leaves the judgement to the reviewer.
    /// </summary>
    private static StrategyRunReviewFollowUpDto ReadFollowUp(
        StrategyRunEntry run, StrategyRunReviewDto deciding, IReadOnlyList<StrategyRunEntry> runs)
    {
        var later = runs
            .Where(candidate =>
                string.Equals(candidate.StrategyId, run.StrategyId, StringComparison.Ordinal) &&
                !string.Equals(candidate.RunId, run.RunId, StringComparison.Ordinal) &&
                candidate.StartedAt > deciding.ReviewedAt)
            .OrderByDescending(static candidate => candidate.StartedAt)
            .ThenByDescending(static candidate => candidate.RunId, StringComparer.Ordinal)
            .ToArray();
        var research = later.FirstOrDefault(static candidate => candidate.RunType == RunType.Backtest);
        var redeployed = later.FirstOrDefault(static candidate => candidate.RunType != RunType.Backtest);
        bool? differentVersion = research is null || string.IsNullOrWhiteSpace(research.StrategyArtifactId) ||
            string.IsNullOrWhiteSpace(deciding.StrategyArtifactId)
            ? null
            : !string.Equals(research.StrategyArtifactId, deciding.StrategyArtifactId, StringComparison.Ordinal);

        var researchText = research is null
            ? null
            : $"Backtest {research.RunId} was started after the review, " + differentVersion switch
            {
                true => "on a different strategy version.",
                false => "on the strategy version that was reviewed.",
                null => "and whether it uses a different strategy version is not retained."
            };

        if (redeployed is not null)
        {
            var mode = redeployed.RunType == RunType.Live ? "Live" : "Paper";
            var detail = $"{mode} run {redeployed.RunId} was started after the review.";
            return new StrategyRunReviewFollowUpDto(
                Queue.FollowUpDeployedSince,
                researchText is null ? detail : $"{researchText} {detail}",
                research?.RunId, research?.StrategyArtifactId, differentVersion, redeployed.RunId);
        }

        return research is null
            ? new StrategyRunReviewFollowUpDto(Queue.FollowUpNone,
                "No run of this strategy has been started since the review.", null, null, null, null)
            : new StrategyRunReviewFollowUpDto(Queue.FollowUpResearchSince, researchText!,
                research.RunId, research.StrategyArtifactId, differentVersion, null);
    }

    private static StrategyRunReviewQueueItemDto Item(
        StrategyRunEntry run,
        string state,
        string urgency,
        string reason,
        string nextStep,
        StrategyRunReviewDto? review,
        IReadOnlyList<string> changes,
        bool holdsLivePromotion,
        IReadOnlyList<string> descendants,
        int earlierUnreviewed,
        StrategyRunReviewFollowUpDto? followUp) =>
        new(
            $"run-review/{state}/{run.RunId}/{review?.ReviewId ?? "none"}",
            run.RunId,
            run.RunType.ToString(),
            run.StrategyId,
            run.StrategyName,
            run.StrategyArtifactId,
            run.FundAccountId,
            run.StartedAt,
            run.EndedAt,
            run.Metrics is not null,
            state,
            urgency,
            reason,
            nextStep,
            review?.ReviewId,
            review?.Conclusion,
            review?.ReviewedBy,
            review?.ReviewedAt,
            changes,
            holdsLivePromotion,
            descendants,
            earlierUnreviewed,
            followUp);

    private static (string StrategyId, RunType Mode, Guid? Account) GroupKey(StrategyRunEntry run) =>
        (run.StrategyId, run.RunType, run.FundAccountId);

    private static bool IsVisible(StrategyRunEntry run, StrategyRunReadScope? scope) =>
        StrategyRunRepositoryVisibility.IsVisible(
            run, scope is null ? null : new StrategyRunRepositoryScope(scope.TenantId, scope.CompanyId));

    private static string? StoreUnreadableReason(int damaged, int unreadableLines)
    {
        if (damaged == 0 && unreadableLines == 0)
            return null;

        var parts = new List<string>();
        if (damaged > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{damaged} retained review record(s) no longer match their identifier"));
        if (unreadableLines > 0)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{unreadableLines} record(s) cannot be read"));
        return $"The review store cannot be relied on: {string.Join(" and ", parts)}. Any of them might be a review of a run " +
            "listed here or of a run that is not listed, so every live promotion is held. Restore the review store; " +
            "the queue below shows only what the readable records say.";
    }
}
