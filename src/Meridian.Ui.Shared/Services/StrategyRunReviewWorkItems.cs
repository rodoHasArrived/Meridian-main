using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Queue = Meridian.Contracts.Workstation.StrategyRunReviewQueueTokens;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Turns review-queue items into operator work items, so the operator inbox and a run's review
/// packet say the same thing about the same run. A work item points at the run's reviews; opening
/// it records nothing.
/// </summary>
public static class StrategyRunReviewWorkItems
{
    /// <summary>The most run-review items the operator inbox lists before summarising the rest.</summary>
    public const int InboxLimit = 5;

    public const string StoreUnreadableWorkItemId = "run-review-store-unreadable";
    public const string QueueUnavailableWorkItemId = "run-review-queue-unavailable";
    public const string OverflowWorkItemId = "run-review-queue-more";

    /// <summary>
    /// The work item for a queue item. An item that only informs (more observation was asked for,
    /// or something was already started after a review against the run) is a work item only when
    /// <paramref name="includeInformation"/> is set, and then with an informational tone.
    /// </summary>
    public static OperatorWorkItemDto? Build(StrategyRunReviewQueueItemDto item, bool includeInformation = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        var informs = item.Urgency == Queue.UrgencyInformation;
        if (informs && !includeInformation)
            return null;

        var label = item.State switch
        {
            Queue.StateAdverseReview => $"Review concludes against run: {item.StrategyName}",
            Queue.StateReviewSuperseded => $"Run changed since its review: {item.StrategyName}",
            Queue.StateAwaitingReview => $"Run ended without a review: {item.StrategyName}",
            Queue.StateReviewStale => $"Run review is old: {item.StrategyName}",
            Queue.StateRunningAttention => $"Running strategy needs attention: {item.StrategyName}",
            Queue.StateRunningReviewDue => $"Running strategy has no review: {item.StrategyName}",
            _ => $"Run under observation: {item.StrategyName}"
        };

        return new OperatorWorkItemDto(
            WorkItemId: item.ItemId.Replace('/', '-'),
            Kind: OperatorWorkItemKindDto.StrategyRunReview,
            Label: label,
            Detail: $"{item.RunMode} run {item.RunId}. {item.Reason} {item.NextStep} Recording a review promotes, starts and stops nothing.",
            Tone: informs ? OperatorWorkItemToneDto.Info : OperatorWorkItemToneDto.Warning,
            // The moment the condition arose, so the item ages from then and not from each read.
            CreatedAt: item.ConditionSince ?? item.LatestReviewedAt ?? item.EndedAt ?? item.StartedAt,
            RunId: item.RunId,
            FundAccountId: item.FundAccountId,
            AuditReference: item.LatestReviewId,
            Workspace: "Strategy",
            TargetRoute: UiApiRoutes.WithParam(UiApiRoutes.RunsReviews, "runId", item.RunId),
            TargetPageTag: "StrategyShell");
    }

    /// <summary>
    /// The inbox's share of a queue: the store warning when there is one, then the first
    /// <see cref="InboxLimit"/> items that ask for action, then one item counting the rest.
    /// </summary>
    public static IReadOnlyList<OperatorWorkItemDto> BuildForInbox(StrategyRunReviewQueueDto queue, Guid? fundAccountId = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        var items = new List<OperatorWorkItemDto>();
        if (queue.StoreUnreadableReason is { } unreadable)
            items.Add(BuildStoreUnreadable(unreadable, queue.AsOf));

        var actionable = queue.Items
            .Where(item => !fundAccountId.HasValue || !item.FundAccountId.HasValue || item.FundAccountId == fundAccountId)
            .Select(static item => Build(item))
            .OfType<OperatorWorkItemDto>()
            .ToArray();
        items.AddRange(actionable.Take(InboxLimit));
        if (actionable.Length > InboxLimit)
        {
            var rest = actionable.Length - InboxLimit;
            items.Add(new OperatorWorkItemDto(
                OverflowWorkItemId,
                OperatorWorkItemKindDto.StrategyRunReview,
                $"{rest} more run{(rest == 1 ? "" : "s")} need a reviewer",
                $"The run review queue lists {actionable.Length} runs that ask for a review; the {InboxLimit} most pressing are shown here. Open the queue in the Strategy workspace for the rest.",
                OperatorWorkItemToneDto.Warning,
                actionable.Skip(InboxLimit).Min(static item => item.CreatedAt),
                Workspace: "Strategy",
                TargetRoute: UiApiRoutes.RunReviewQueue,
                TargetPageTag: "StrategyShell"));
        }

        return items;
    }

    /// <summary>Shown while the review store cannot be relied on; every live promotion is held then.</summary>
    public static OperatorWorkItemDto BuildStoreUnreadable(string reason, DateTimeOffset asOf) =>
        new(
            StoreUnreadableWorkItemId,
            OperatorWorkItemKindDto.StrategyRunReview,
            "Run review store cannot be relied on",
            reason,
            OperatorWorkItemToneDto.Critical,
            asOf,
            Workspace: "Strategy",
            TargetRoute: UiApiRoutes.RunReviewQueue,
            TargetPageTag: "StrategyShell");

    /// <summary>Shown when the queue could not be read. An unread queue is not an empty one.</summary>
    public static OperatorWorkItemDto BuildUnavailable(DateTimeOffset asOf) =>
        new(
            QueueUnavailableWorkItemId,
            OperatorWorkItemKindDto.StrategyRunReview,
            "Run review queue unavailable",
            "The retained run reviews could not be read, so runs that need a reviewer are not listed. This is not evidence that none do. Check the review store under the data root.",
            OperatorWorkItemToneDto.Warning,
            asOf,
            Workspace: "Strategy",
            TargetRoute: UiApiRoutes.RunReviewQueue,
            TargetPageTag: "StrategyShell");
}
