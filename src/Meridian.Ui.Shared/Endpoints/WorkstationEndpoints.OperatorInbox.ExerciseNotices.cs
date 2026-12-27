using System.Globalization;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>The most exercise notices listed one by one before the rest are counted.</summary>
    internal const int ExerciseNoticeInboxLimit = 5;

    /// <summary>
    /// Exercise notices waiting for a decision. A notice is usable only after an operator other than its
    /// recorder approves it, so callers who may decide one are told it is waiting. The recorder sees the
    /// same notice as information, because the server refuses their own decision.
    /// </summary>
    private static async Task AddExerciseNoticeWorkItemsAsync(HttpContext context, List<OperatorWorkItemDto> workItems, DateTimeOffset asOf)
    {
        if (context.RequestServices.GetService<IBondExerciseNoticeStore>() is not { } store
            || !EndpointAuthorization.TryResolveActor(context, out var actor))
            return;

        PendingExerciseNotices pending;
        try
        {
            pending = await store.ListAwaitingDecisionAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.OperatorInbox")
                .LogWarning(ex, "Unable to read the exercise notices for the operator inbox");
            workItems.Add(ExerciseNoticeItem("unavailable", "Exercise notices could not be read",
                "Notices waiting for a decision are not listed. This is not evidence that none are.", OperatorWorkItemToneDto.Warning, asOf, null, null));
            return;
        }

        // Notices this operator can decide come first, then the ones another operator must decide.
        var ordered = pending.Notices
            .Select(notice => (Notice: notice, Own: string.Equals(notice.RecordedBy, actor.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static item => item.Own).ThenBy(static item => item.Notice.ExerciseDate).ToArray();
        var securities = context.RequestServices.GetService<ISecurityMasterQueryService>();
        foreach (var (notice, own) in ordered.Take(ExerciseNoticeInboxLimit))
        {
            string? name = null;
            try
            {
                if (securities is not null)
                    name = (await securities.GetByIdAsync(notice.SecurityId, context.RequestAborted).ConfigureAwait(false))?.DisplayName;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
            {
                // Only the name is missing: the item falls back to the identity, and the rest of the inbox survives.
                context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.OperatorInbox")
                    .LogWarning(ex, "Unable to read the name of security {SecurityId} for an exercise notice", notice.SecurityId);
            }
            workItems.Add(BuildExerciseNoticeWorkItem(notice, name, own));
        }

        if (ordered.Length > ExerciseNoticeInboxLimit)
        {
            var rest = ordered.Skip(ExerciseNoticeInboxLimit).ToArray();
            workItems.Add(ExerciseNoticeItem("more", $"{rest.Length} more exercise notice{(rest.Length == 1 ? "" : "s")} waiting for a decision",
                $"{ordered.Length} notices are undecided; the {ExerciseNoticeInboxLimit} with the earliest exercise dates that you can decide are listed first. Decide those to see the rest.",
                rest.Any(static item => !item.Own) ? OperatorWorkItemToneDto.Warning : OperatorWorkItemToneDto.Info,
                rest.Min(static item => item.Notice.RecordedAtUtc), null, null));
        }

        if (pending.Unreadable > 0)
            workItems.Add(ExerciseNoticeItem("unreadable", "Some exercise notices could not be read",
                $"{pending.Unreadable} retained notice record{(pending.Unreadable == 1 ? "" : "s")} could not be read and may be waiting for a decision. Repair or restore the exercise-notices folder under the data root.",
                OperatorWorkItemToneDto.Warning, asOf, null, null));
    }

    internal static OperatorWorkItemDto BuildExerciseNoticeWorkItem(BondExerciseNoticeDto notice, string? securityName, bool recordedByCaller)
    {
        var name = string.IsNullOrWhiteSpace(securityName) ? $"security {notice.SecurityId:D}" : securityName;
        var side = notice.Side == CashFlowExerciseSide.Call ? "Call" : "Put";
        var price = notice.Price.ToString("0.############################", CultureInfo.InvariantCulture);
        return ExerciseNoticeItem(notice.NoticeId.ToString("N"),
            recordedByCaller ? $"{side} notice waiting for another operator: {name}" : $"{side} notice needs a decision: {name}",
            $"Exercise on {notice.ExerciseDate:yyyy-MM-dd} at {price}, noticed {notice.NoticeDate:yyyy-MM-dd}, source {notice.SourceReference}. Recorded by {notice.RecordedBy}. "
                + (recordedByCaller ? "You recorded it, so another operator must decide it. " : "Check it against the source document, then approve or reject it. ")
                + "A decision posts nothing and redeems nothing.",
            recordedByCaller ? OperatorWorkItemToneDto.Info : OperatorWorkItemToneDto.Warning,
            notice.RecordedAtUtc, notice.SecurityId, notice.NoticeId.ToString("D"));
    }

    private static OperatorWorkItemDto ExerciseNoticeItem(string id, string label, string detail, OperatorWorkItemToneDto tone,
        DateTimeOffset createdAt, Guid? securityId, string? noticeId) => new(
        WorkItemId: BuildOperatorInboxScopedId("exercise-notice", id),
        Kind: OperatorWorkItemKindDto.SecurityMasterCoverage,
        Label: label,
        Detail: detail,
        Tone: tone,
        CreatedAt: createdAt,
        AuditReference: noticeId,
        Workspace: "Accounting",
        // A workstation page, not an API route: the notice is decided on its security's cash-flow scenarios.
        TargetRoute: securityId is { } security
            ? $"/portfolio/asset-detail?securityId={security:D}&tab=cash-flow-scenarios"
            : "/accounting/security-master",
        TargetPageTag: "SecurityMaster");
}
