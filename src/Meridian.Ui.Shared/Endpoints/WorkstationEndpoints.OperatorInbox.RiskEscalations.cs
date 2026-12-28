using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>The most parked orders listed one by one before the rest are counted.</summary>
    internal const int RiskEscalationInboxLimit = 10;

    /// <summary>
    /// Orders the risk checks parked for approval. The caller already holds the order-management
    /// permission the approvals list requires; an order for a fund account is added only when that
    /// permission covers the account and the account is visible to the caller's tenant. The submitter
    /// sees their own order as information, because the server refuses their approval. An item only
    /// links to the approvals panel: it approves, denies and releases nothing.
    /// </summary>
    private static async Task AddRiskEscalationWorkItemsAsync(HttpContext context, List<OperatorWorkItemDto> workItems)
    {
        if (context.RequestServices.GetService<RiskEscalationQueueService>() is not { } queue
            || !EndpointAuthorization.TryResolveActor(context, out var actor))
        {
            return;
        }

        var accountAccess = new Dictionary<Guid, bool>();
        var visible = new List<(RiskEscalationEntry Entry, bool Own)>();
        foreach (var entry in queue.GetPending())
        {
            if (entry.Request.FundAccountId is { } accountId)
            {
                if (!accountAccess.TryGetValue(accountId, out var allowed))
                {
                    allowed = await CanDecideRiskEscalationForAccountAsync(accountId, context).ConfigureAwait(false);
                    accountAccess[accountId] = allowed;
                }

                if (!allowed)
                {
                    continue;
                }
            }

            visible.Add((entry, !RiskEndpoints.ApproverSeparationFor(entry, actor.Trim()).CanApprove));
        }

        // Orders this operator can decide come first; the queue is already oldest first.
        var ordered = visible.OrderBy(static item => item.Own).ToArray();
        workItems.AddRange(ordered.Take(RiskEscalationInboxLimit).Select(static item => BuildRiskEscalationWorkItem(item.Entry, item.Own)));

        var rest = ordered.Skip(RiskEscalationInboxLimit).ToArray();
        if (rest.Length > 0)
        {
            workItems.Add(RiskEscalationItem("more", $"{rest.Length} more order{(rest.Length == 1 ? "" : "s")} waiting for approval",
                $"{ordered.Length} parked orders are waiting. Open Trading approvals to see all of them.",
                rest.Any(static item => !item.Own) ? OperatorWorkItemToneDto.Warning : OperatorWorkItemToneDto.Info,
                rest.Min(static item => item.Entry.ParkedAt), null, null));
        }
    }

    private static async Task<bool> CanDecideRiskEscalationForAccountAsync(Guid accountId, HttpContext context) =>
        (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)
            || await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageOrders,
                AccessScopeKindDto.Account, accountId, context.RequestAborted).ConfigureAwait(false))
        && await CanReadTriageAccountAsync(accountId, context).ConfigureAwait(false);

    internal static OperatorWorkItemDto BuildRiskEscalationWorkItem(RiskEscalationEntry entry, bool submittedByCaller)
    {
        var request = entry.Request;
        var quantity = request.Quantity.ToString("0.############################", CultureInfo.InvariantCulture);
        var order = $"{request.Side} {quantity} {request.Symbol}";
        var submitter = string.IsNullOrWhiteSpace(entry.Actor) ? "Submitter not recorded." : $"Submitted by {entry.Actor.Trim()}.";
        return RiskEscalationItem(entry.EscalationId,
            submittedByCaller ? $"Your order is waiting for another approver: {order}" : $"Order waiting for approval: {order}",
            $"{entry.Reason.Trim().TrimEnd('.')}. {submitter} "
                + (submittedByCaller
                    ? "You submitted it, so another operator must decide it."
                    : "It will not be sent until someone other than the submitter approves it in Trading approvals."),
            submittedByCaller ? OperatorWorkItemToneDto.Info : OperatorWorkItemToneDto.Warning,
            entry.ParkedAt, request.FundAccountId, entry);
    }

    private static OperatorWorkItemDto RiskEscalationItem(string id, string label, string detail, OperatorWorkItemToneDto tone,
        DateTimeOffset createdAt, Guid? fundAccountId, RiskEscalationEntry? entry) => new(
        WorkItemId: BuildOperatorInboxScopedId("risk-escalation", id),
        Kind: OperatorWorkItemKindDto.RiskEscalationApproval,
        Label: label,
        Detail: detail,
        Tone: tone,
        CreatedAt: createdAt,
        RunId: entry?.RunId,
        FundAccountId: fundAccountId,
        AuditReference: entry?.EscalationId,
        Workspace: "Trading",
        // A workstation page, not an API route: the decision is made in the approvals panel.
        TargetRoute: "/trading/risk",
        TargetPageTag: "TradingShell");
}
