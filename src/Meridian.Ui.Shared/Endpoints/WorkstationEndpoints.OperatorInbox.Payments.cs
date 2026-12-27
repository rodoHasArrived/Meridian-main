using System.Globalization;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Banking;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>The most pending payments listed one by one before the rest are counted.</summary>
    internal const int PaymentApprovalInboxLimit = 10;

    private const int PaymentReferenceDisplayLength = 80;

    /// <summary>
    /// Bank payments of the caller's tenant and company that wait for approval. The caller already
    /// holds the permissions to open and decide them. The operator who started a payment sees it as
    /// information, because the server refuses their approval. An item only links to the approvals
    /// page: it approves, rejects and sends nothing. Payments with no recorded company are announced
    /// without a count, amount or id, because they may belong to someone else.
    /// </summary>
    private static async Task AddPaymentApprovalWorkItemsAsync(HttpContext context, List<OperatorWorkItemDto> workItems, DateTimeOffset asOf)
    {
        var caller = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (context.RequestServices.GetService<IBankingService>() is not { } banking
            || !EndpointAuthorization.TryResolveActor(context, out var actor)
            || !PaymentCompanyScope.IsResolved(caller.TenantId, caller.CompanyId))
        {
            return;
        }

        CompanyPendingPayments pending;
        try
        {
            pending = await banking.GetPendingPaymentsForCompanyAsync(caller.TenantId!, caller.CompanyId!, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.OperatorInbox")
                .LogWarning(ex, "Unable to read the pending payments for the operator inbox");
            workItems.Add(PaymentApprovalItem("unavailable", "Pending payments could not be read",
                "This is not evidence that none are waiting.", OperatorWorkItemToneDto.Warning, asOf, null));
            return;
        }

        // Payments this operator can approve come first; the read is already oldest first.
        var ordered = pending.Payments
            .Select(payment => (Payment: payment, Own: !PaymentApproverSeparation.For(payment, actor).CanApprove))
            .OrderBy(static item => item.Own)
            .ToArray();
        workItems.AddRange(ordered.Take(PaymentApprovalInboxLimit)
            .Select(static item => BuildPaymentApprovalWorkItem(item.Payment, item.Own)));

        var rest = ordered.Skip(PaymentApprovalInboxLimit).ToArray();
        if (rest.Length > 0)
        {
            // Own payments sort last, so one listed own payment means every unlisted one is the caller's too.
            var advice = !ordered[PaymentApprovalInboxLimit - 1].Own
                ? ", those you can approve first. Decide those to see the rest."
                : ordered[0].Own
                    ? ". You started all of them, so another operator must approve them."
                    : ", those you can approve first. You started the ones not listed, so another operator must approve them.";
            workItems.Add(PaymentApprovalItem("more", $"{rest.Length} more payment{(rest.Length == 1 ? "" : "s")} waiting for approval",
                $"{ordered.Length} payments are waiting; {PaymentApprovalInboxLimit} are listed{advice}",
                rest.Any(static item => !item.Own) ? OperatorWorkItemToneDto.Warning : OperatorWorkItemToneDto.Info,
                rest.Min(static item => item.Payment.InitiatedAt), null));
        }

        if (pending.HasUnattributed)
        {
            workItems.Add(PaymentApprovalItem("unattributed", "Some payments are not listed here",
                "They record no company, so Meridian cannot tell whose they are. Open them by entity ID in Accounting approvals.",
                OperatorWorkItemToneDto.Info, asOf, null));
        }
    }

    internal static OperatorWorkItemDto BuildPaymentApprovalWorkItem(PendingPaymentDto payment, bool startedByCaller)
    {
        var amount = payment.Amount.ToString("#,##0.00##########################", CultureInfo.InvariantCulture);
        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? null : payment.Currency.Trim();
        var money = currency is null ? $"{amount}, currency not recorded" : $"{amount} {currency}";
        var reference = string.Join(' ', (payment.ExternalRef ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (reference.Length > PaymentReferenceDisplayLength)
        {
            reference = $"{reference[..PaymentReferenceDisplayLength].TrimEnd()}…";
        }

        var facts = $"Effective {payment.EffectiveDate.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}, "
            + (reference.Length == 0 ? "no reference. " : $"reference {reference}. ");
        var started = string.IsNullOrWhiteSpace(payment.InitiatedBy) ? "Who started it is not recorded." : $"Started by {payment.InitiatedBy.Trim()}.";
        return PaymentApprovalItem(payment.PendingPaymentId.ToString("N"),
            startedByCaller ? $"Your payment is waiting for another approver: {money}" : $"Payment waiting for approval: {money}",
            facts + (startedByCaller ? "You started it, so another operator must approve it. You can still reject it." : started)
                + (currency is null ? " It cannot be approved until its currency is recorded." : string.Empty),
            startedByCaller ? OperatorWorkItemToneDto.Info : OperatorWorkItemToneDto.Warning,
            payment.InitiatedAt, payment) with
        {
            // Dividing by one drops the zeros PostgreSQL pads the amount with; its value is unchanged.
            Amount = currency is null ? null : new OperatorWorkItemAmountDto(payment.Amount / 1.0000000000000000000000000000m, currency)
        };
    }

    // The entity id is opaque (a loan, an account or a counterparty), so no fund account is claimed.
    private static OperatorWorkItemDto PaymentApprovalItem(string id, string label, string detail, OperatorWorkItemToneDto tone,
        DateTimeOffset createdAt, PendingPaymentDto? payment) => new(
        WorkItemId: BuildOperatorInboxScopedId("payment-approval", id),
        Kind: OperatorWorkItemKindDto.PaymentApproval,
        Label: label,
        Detail: detail,
        Tone: tone,
        CreatedAt: createdAt,
        AuditReference: payment?.PendingPaymentId.ToString("D"),
        Workspace: "Accounting",
        // A workstation page, not an API route: the decision is made in the payment approvals panel.
        TargetRoute: payment is null ? "/accounting/approvals" : $"/accounting/approvals?entityId={payment.EntityId:D}",
        TargetPageTag: "AccountingShell");
}
