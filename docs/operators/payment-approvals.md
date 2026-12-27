# Bank Payment Approvals

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-25

A payment waits for approval by an operator other than the one who started it. Approving records the
decision. It does not send money. Bank confirmation is recorded separately, and a
[Plaid transfer](plaid-provider-operations.md#transfer-guardrails) is a separate request.

## On Today

Pending payments of your company appear under **Waiting for approval** when you hold both
`ViewDirectLending` and `ManageDirectLending`. The row opens **Accounting › Approvals** with the
payment's entity selected. Nothing is decided from the row.

| Row | Meaning |
| --- | --- |
| Payment waiting for approval | You can approve it. It counts as needing attention. |
| Your payment is waiting for another approver | You started it, so you cannot approve it. You can still reject it. It is not counted. |
| *N* more payments waiting for approval | Ten payments are listed, those you can approve first. The row gives the full total and says when you started the rest. |
| Some payments are not listed here | At least one pending payment records no company. Meridian cannot tell whose it is, so it shows no count, amount or ID. It may belong to another company on the same host. |
| Pending payments could not be read | The read failed. This is not evidence that none are waiting. |

A payment without a recorded currency says so and shows no amount. It cannot be approved until its
currency is recorded.

## Who can see and act on a payment

A payment records the tenant and company of the session that started it. Values in the request body are
ignored. Only that tenant and company can list, approve, reject, repair the currency of, or record bank
evidence for it. Everyone else gets HTTP 404, the same answer as for a payment that does not exist.

Bank transactions, including evidence recorded for a payment, are not yet separated by company. Anyone
with `ViewDirectLending` can read them, with the payment ID, entity ID, amount and who recorded them.

Older payments, and payments started by a session without a tenant and company, record neither. Anyone
with the permission can still open them by entity ID, as before. Meridian does not guess their owner. To
place such a payment under your company, reject it and start a new one.

## Upgrade

Banking migration `010_payment_company_scope.sql` must be applied with this version. Without it,
PostgreSQL refuses a new payment that names no ledger book. The host applies it at startup.

If a session's tenant or company ID is later changed, payments started under the old ID are no longer
reachable. Decide pending payments before changing it.

Without a banking database, payments are kept in memory and are lost when the host restarts. Today then
shows none.
