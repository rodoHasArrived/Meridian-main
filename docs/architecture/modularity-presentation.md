# Scoped conflict review and chart account setup

**Status** Active
**Owner** Workstation Shell and UX
**Reviewed** 2026-12-26

W3 uses the [scoped reads](modularity-workspace.md) and existing workstation APIs.
Both clients stay inside the existing Accounting destination. No new navigation root
or shortcut is required.

## Reviewing one security

Select the fund and security. In the browser, open **Needs attention** under Security
Master. A scoped link carries `fundProfileId` and `securityId`. On the desktop, choose
an active fund and use the conflict filters. Check the eligible count and the reason
for any exclusion before submitting. The desktop applies only visible eligible rows.
The browser reviews all eligible rows for the selected security in the existing
keyboard-accessible decision dialog. A read of the global identifier queue alone
cannot authorize a bulk action.

The server owns eligibility and checks again on submission. The
[shared example](../../tests/fixtures/workstation/security-conflict-review.json) has
three conflicts. Two qualify. The server resolves one and skips the other because
the winning value changed. The receipt shows one of two resolved and keeps the
reason for the skip. Refresh to see what remains. If access is denied, the client
keeps the review and does not claim a resolution.

The browser delegates reads to `useSecurityReviewEvidence`, queue operations to
`useSecurityConflictQueue` and confirmation to `SecurityMasterBulkReview`. The
desktop delegates assessments, filters, previews and submission to
`SecurityMasterConflictSectionViewModel`. The parent keeps the existing command
and binding names. A selection change cancels pending work and invalidates old
results. Both clients check the security, downstream fund, embedded or separately
loaded passport, operating model and entitlement bindings. An invalid embedded
passport invalidates the snapshot. An invalid separate passport leaves independently
verified trust evidence visible.

## Setting up an account

Open the chart editor under Accounting configuration. A retained account code is
read-only. Supply the account path, type, name, node and evidence. Confirm the
selected fund and book before saving. A denied save preserves the current draft.
A denied workspace refresh withdraws the previous workspace. After an uncertain
outcome, reload the book before deciding whether to retry.

`AccountingChartAccountViewModel` owns the desktop draft and save command.
`AccountingChartEditor` and `useAccountingChartEditor` own the browser form and
request. The browser prevents edits while saving. The desktop can keep a later
edit while applying the confirmed workspace. Neither client may apply a previous
book's response or change a retained account code. Server authorization and
accounting checks remain mandatory.

## Verification and rollback

Run the browser tests for `security-master-bulk-review`, `accounting-chart-editor`,
`accounting-screen` and `workspace-nav`. On Windows run the full WPF build and
`SecurityMasterViewModelTests` and `AccountingChartAccountViewModelTests`. The
shared JSON file is test input only. A successful cross-build cannot establish
desktop runtime behavior.

The change has no storage migration. A client rollback can retain the scoped
readers and API. If a submission is in flight, check the server's recorded conflicts
or account before retrying. Cancelling a client request cannot undo a completed
server write.
