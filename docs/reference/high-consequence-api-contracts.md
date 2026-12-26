# High-Consequence API Contracts

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-16

This page covers the routes operators and scripts use to reconcile statements, post and close
the books, and acquire provider data. For each route it lists the permission the handler actually
enforces, the request and response types, and what a refusal looks like. The
[API Reference](api-reference.md) lists every route. This page covers fewer routes in more depth.

Every row was checked against source on 2026-12-13 (`src/Meridian.Ui.Shared/Endpoints/`), and the
posting, close and provider rows again on 2026-12-14; permissions and refusal lists were rechecked on
2026-12-16. A route listed here exists with this method;
`check-doc-route-citations.py` keeps that true. For most routes in these three families the
declared permission, built-in roles, scope filter and rate limit are also generated from source, and
`render-route-authorization-reference.py --check` fails when they drift:

| Family | Generated route table |
| --- | --- |
| Reconciliation | [Reconciliation API Authorization and Refusals](reconciliation-api-authorization.md) |
| Posting and close | [Ledger Posting and Period Close API Authorization](ledger-posting-close-api-authorization.md) |
| Provider acquisition | [Provider Acquisition API Authorization](provider-acquisition-api-authorization.md) |

The generated tables do not cover every route on this page. The statement-import preview and
commit routes, the statement reconciliation report routes, the tolerance-profile routes and the
workstation ingestion action route are not in any generated table. The provider acquisition table
also omits the backfill pricing and budget routes.

Handler-level rules (stricter permissions, roles, `200` refusals), request and response types and
refusal bodies on this page are not checked by automation. Recheck them against the handler before
you rely on one in a script.

## Read these first

Four behaviors catch out scripts that look only at HTTP status codes.

1. **Some refusals return `200`.** Reconciliation casework actions, the daily mark-to-market batch
   lifecycle and a blocked period lock report the refusal in the response body. A `200` means the request was
   processed, not that the action succeeded. Read `transitionStatus` and `errorCode` on casework
   results, and `isComplete` and `blockers` on batch results. The batch result carries no schedule
   state.
2. **The handler can be stricter than the route declaration.** OpenAPI metadata and
   `RequireAnyPermission` show the broadest permission that reaches the handler. The handler may then
   require more. For example, manual journal approve and post need `AdminMaintenance` even though
   the route admits three ledger permissions. The tables below give the permission the handler
   enforces.
3. **Refusal bodies are not uniform.** Most use the RFC 7807 shape from `ApiProblemDetails`, with
   `type`, `title`, `detail`, `traceId` and `timestamp`. Many ledger and casework refusals instead
   return `{ "error": "..." }`, and tolerance-profile refusals return `{ "code": "...", "error": "..." }`.
   Handle all three.
4. **Fund-scoped tenant enforcement can be off.** `RequireFundScopedWriteTenant` refuses a tenantless
   session only when `FundScopedWriteTenantOptions.Enforce` is on. Otherwise it logs a warning and
   lets the write through. `RequireWorkstationTenantCompanyScope` always enforces.

## Global outcomes

| Status | When | Body |
| --- | --- | --- |
| `401` | No authenticated permission snapshot. | ProblemDetails: "Authentication is required to access this resource." |
| `403` | A declared permission is missing. The mutation guard refuses `POST`, `PUT`, `PATCH` and `DELETE` before the body is read. It also refuses any mutating route that declares no authorization. | ProblemDetails: "You do not have permission to access this resource." |
| `403` | A tenant scope filter fails. | ProblemDetails naming the missing tenant or company scope. |
| `429` | The `mutation` rate-limit policy is exceeded (10 requests a minute per client, queue of 2). | `Retry-After` header. |
| `501` / `503` | The service behind the route is not registered on this host, or its store is unavailable. | ProblemDetails or `{error}`, depending on the route. |

Sources: `EndpointAuthorization.cs`, `MutationAuthorizationGuardMiddleware.cs`,
`WorkstationTenantContext.cs`, `UiEndpoints.cs` and `ProblemDetails/ApiProblemDetails.cs`.

## Reconciliation

**Reconciliation write** below means any of `AdminMaintenance`, `ManageDirectLending` or
`ModifySecurityMaster`. Statement routes also check that the caller owns the fund account. The
account must be active and bound to the stated institution and external account, and the caller
needs `AdminMaintenance` or `ManageDirectLending` scoped to that account. Any failure returns `403`.

| Method | Route | Permission and scope | Request → response | Refusals |
| --- | --- | --- | --- | --- |
| `POST` | `/api/workstation/reconciliation/statement-imports/preview` | Reconciliation write, tenant and company scope, `mutation` rate limit | multipart form → `StatementImportPreviewDto` | `400` validation problem: not multipart, missing institution, fund account or external account, bad period dates, incomplete accounting scope, unreadable statement. `403`: permission, scope or account ownership. `409` `{error}`: intake authority refused. `501`: statement connectors not registered. |
| `POST` | `/api/workstation/reconciliation/statement-imports/commit` | Reconciliation write, actor required, `mutation` | form with `reviewId` and row dispositions → `StatementImportCommitResultDto` | `400` validation problem: bad scope fields, unreadable statement, or quarantine or repair without a `reviewId`. `403`: permission, no actor, scope, ownership. `409` `{error}`: invalid operation. `409` ProblemDetails titled "Statement accounting authority is unavailable": the intake authority refused. `503` ProblemDetails: the same title when the intake authority is unavailable (code `STATEMENT_INTAKE_AUTHORITY_UNAVAILABLE`); "Statement reconciliation authority is unavailable" when the import could not be confirmed through accounting scope, Operations Continuity and casework; or the report workflow is not registered. `501`: statement connectors not registered (retained-review path). `500` ProblemDetails: the workflow failed. |
| `POST` | `/api/workstation/reconciliation/statement-reconciliation-report` | Reconciliation write, `mutation` | form → `StatementReconciliationReportWorkflowDto` | **Success status follows workflow state:** `201` completed, `202` still running, `500` failed. `403`, `400` and `503` as for commit. `409` ProblemDetails when the intake authority refuses, as for commit. Procedure: [Statement Reconciliation Report Operations](../operators/statement-reconciliation-report-operations.md). |
| `GET` | `/api/workstation/reconciliation/statement-reconciliation-report/{workflowId}` | Declared readable by view permissions, **but the handler requires reconciliation write** | → `StatementReconciliationReportWorkflowDto` | `403` for read-only roles. `404` unknown workflow. `503` workflow not registered. |
| `POST` | `/api/workstation/reconciliation/break-queue/{breakId}/resolve` | Reconciliation write. No rate limit. | `ResolveReconciliationBreakRequest` → `ReconciliationCaseworkOperationResult` | `400` `{error}`: body `breakId` differs from the route, status other than `Resolved` or `Dismissed`, or no operator rationale. `409` ProblemDetails: resolving while the adjusting journal is unposted. `503`: casework handoff failed. |
| `POST` | `/api/workstation/reconciliation/break-queue/{breakId}/assign` (also `transition`, `waive`, `supersede`, `sign-off`, `reopen`, `root-cause`, `resolution`, `comments`) | Reconciliation write. No rate limit. The server sets actor, source and origin. | `ReconciliationCaseworkCommand` → `ReconciliationCaseworkOperationResult` | `400` `{error}` on a `breakId` mismatch, or "Select an active operator in this company or route to a team." for an assign with a hand-off to someone outside the company's active operators. `401` with no actor. `409` adjusting-journal blocker. `501`: casework hand-off not registered. `503`: casework hand-off failed. **Domain refusals return `200`** with `transitionStatus` (for example `InvalidTransition`, `ValidationFailed`, `Conflict`) and an `errorCode` such as `SelfApprovalNotAllowed`, `DualReviewRequired`, `ResolverSignerConflict`, `MaterialActionRequiresHumanOperator`, `ConcurrencyConflict`, `IdempotencyConflict` or `AccountingPeriodHardClosed`. |
| `POST` | `/api/workstation/reconciliation/break-queue/bulk/dry-run` then `/api/workstation/reconciliation/break-queue/bulk/execute` | Reconciliation write | `ReconciliationBulkCaseworkRequest` → `ReconciliationBulkCaseworkResult` | `400` `{error}`: no idempotency key, or too many cases. **Execute requires a fresh matching preview.** Without one it returns `200` with a rejected result: "Run a fresh bulk preview for this exact action and execute its eligible cases together." Reusing a key for a different request is rejected. |
| `POST` / `PUT` | `/api/reconciliation/tolerance-profiles` and `/api/reconciliation/tolerance-profiles/{profileId}` | `ModifyConfig`, actor required | create → `StatementToleranceProfileDto` `201`; revise → `200` | `{code, error}` bodies. `404` `unknown_profile`. `409` `stale_version`, `duplicate_profile`, `unsupported_schema`, `store_unreadable`. `400` for other codes, including `loosening_not_acknowledged`: a revision that widens what counts as a match must acknowledge it. |

## Posting and close

**Ledger write** means any of `AdminMaintenance`, `ManageDirectLending` or `ManageLedgerReports`.

| Method | Route | Permission and scope | Request → response | Refusals |
| --- | --- | --- | --- | --- |
| `POST` | `/api/ledger/journal-entry-workbench/drafts` | Ledger write, fund-scoped write tenant, `mutation` | `SaveManualJournalEntryDraftRequest` → `ManualJournalEntryDraftDto` | `400` `{error}`: closing-entry drafts ("Closing entries are produced by the governed period-close workflow…") or invalid arguments. `409` `{error}`: stale draft version, or the period is locked after close. Tenant and company come from the session, not the body. |
| `POST` | `/api/ledger/journal-entry-workbench/submit-approval` | Ledger write, fund-scoped write tenant, `mutation` | `SubmitManualJournalEntryApprovalRequest` → `ManualJournalEntryDraftDto` | `400` `{error}`: invalid arguments. `409` `{error}`: locked period, not found, stale version, or critical validation issues remain. |
| `POST` | `/api/ledger/journal-entry-workbench/lifecycle-action` | Declared ledger write. **The handler requires `AdminMaintenance` for `Submit`, `Approve`, `Reject`, `Post`, `Reverse`, `Rebook` and `LockAfterClose`;** `Validate` passes the handler with ledger read, but the route still requires ledger write, so a read-only caller gets `403`. | `JournalEntryLifecycleActionRequestDto` → `JournalEntryLifecycleActionResultDto` | `403`: the action is not permitted, or there is no actor. `400` `{error}`: invalid arguments. `409` `{error}`: **maker-checker**, where the preparer cannot approve, reject, post, close-lock, reverse or rebook their own entry; a non-human origin; stale version; the period is locked after close; critical validation; book or period mismatch; missing reversal or rebook evidence. Database serialization or uniqueness conflicts return `409` "Posting authority changed or a retained financial identity is already in use…". Replaying the same actor and correlation ID returns the earlier result, not an error. |
| `POST` | `/api/ledger/periods/{periodId}/close` | Ledger write, a session user name, fund-scoped write tenant, `mutation` | `CloseLedgerPeriodRequest` → `LedgerPeriodCloseResultDto` | Soft close only. `400` `{error}` for anything else: "Use the governed close-management period-lock workflow for hard close." |
| `POST` | `/api/ledger/close-management/period-lock` | Ledger write, fund-scoped write tenant, `mutation`. **Hard close also requires the Controller role** unless `PrepareClosingEntriesOnly` is set. | `LockClosePeriodRequestDto` → `ClosePeriodLockResultDto` | **A blocked close returns `200`** with `IsLocked` false and the blockers in `Issues`; check `IsLocked` and `Issues` before advancing the close. `400` validation problem: invalid request arguments. `403`: permission, role, or a close workflow outside the caller's tenant and company. `404` unknown workflow. `409` `{error}` invalid transition. `409` `ACCOUNTING_CLOSE_REQUIRED` is returned only on the operations-envelope route, not this one. |
| `POST` | `/api/ledger/close-management/period-reopen` | Ledger write and the Controller role, fund-scoped write tenant, `mutation` | `ReopenClosePeriodRequestDto` → `ClosePeriodReopenResultDto` | `403`, `404`, `400` validation problem, `409` `{error}`. |
| `POST` | `/api/ledger/journal-automation/daily-mark-to-market-batch-lifecycle` | `AdminMaintenance`, tenant and company scope, fund-scoped write tenant, `mutation` | `DailyValuationBatchLifecycleRequestDto` → `DailyValuationBatchLifecycleResultDto` | `400` `{error}`: missing actor, notes or fund profile, or a `holdingConfirmations` entry that names no excluded holding of the latest run, another valuation date, an unknown currency or no evidence. `409` ProblemDetails: schedule not found, wrong fund, no retained draft batch, or a value confirmed by a non-human origin or by the person who excluded the holding. **Per-draft blockers return `200`** with `isComplete` false and a `blockers` list. The response has no schedule state field; the schedule is stored as `Blocked`. This covers an approver who is also the preparer, drafts that need fixes or were rejected, critical validation and posting failure. |
| `POST` | `/api/ledger/journal-file-import/preview` then `/api/ledger/journal-file-import/accept` | Both need ledger write. Preview's handler checks only ledger read, but the route declares ledger write, so a read-only caller gets `403`. Fund-scoped write tenant, `mutation`. | `PreviewJournalFileImportRequestDto` → `JournalFileImportPreviewDto`; `AcceptJournalFileImportRequestDto` → `JournalFileImportReceiptDto` | `403`: a fund scope owned by another tenant. `400` `{error}`: no previewed request, or no fund profile. `409` `{error}`: invalid operation. `501`: import service not registered. Accept creates drafts only; it never posts. Procedure: [Journal File Import](../operators/journal-file-import.md). |

## Provider acquisition

There is no backfill cancel route. To cancel, pause, resume or retry an ingestion job, use the
workstation ingestion action route in the last row.

| Method | Route | Permission and scope | Request → response | Refusals |
| --- | --- | --- | --- | --- |
| `POST` | `/api/backfill/run/preview` | `TriggerBackfill` or `ManageProviders`, tenant scope, `mutation` | `BackfillRequestDto` → `BackfillPreviewResult` | `400` validation problem, `500` preview failed, `503`, `504`. |
| `POST` | `/api/backfill/run` | `TriggerBackfill`, tenant scope, `mutation` | `BackfillRequestDto` → `BackfillResult` `200`, or `BackfillSubmissionReceipt` `202` when queued or scheduled | `400` validation problem: no symbols, more than 100 symbols, bad symbol format, `from` after `to`, before 1970, `to` in the future, intraday limits of 10 symbols and 31 days, invalid provider. `409`: a submission conflict, or "Another backfill operation is already active." `503`, `504`, `500`. |
| `POST` | `/api/backfill/receipts/{receiptId}/clone` | `TriggerBackfill`, tenant scope, `mutation` | `BackfillCloneConfirmation` → `BackfillResult` | `400`: the clone was not reviewed and confirmed. `409` with the `BackfillClonePlan` body when the plan changed. `404` unknown receipt. |
| `PUT` | `/api/backfill/providers/{id}` | **Both** `ManageProviders` and `ModifyConfig`, tenant scope, `mutation` | `BackfillProviderEdit` → `{providerId, options, changeImpact}` | `404` unknown or non-editable provider. `400` validation problem. |
| `PUT` / `DELETE` | `/api/providers/{providerId}/credentials` | `ManageCredentials`, actor required, tenant scope, `mutation` | `ProviderCredentialUpsertRequestDto` → `ProviderCredentialMutationResultDto` | `403`: no actor, or a connection owned by someone else. `400` `{error, unknownFields}`. `400` ownership mismatch. `409` `{code: "ProviderCredentialMaintenanceRequired", error}`. `404` unknown provider. Procedure: [Provider Credential Operations](../operators/provider-credentials.md). |
| `POST` | `/api/providers/{providerId}/verify` | `ManageCredentials`, tenant scope, `mutation` | → `ProviderCredentialVerificationResultDto` | **A failed verification is data in a `200` response.** `409` maintenance required, `404` unknown provider. |
| `POST` | `/api/workstation/data/ingestion-operations/{jobId}/actions/{action}` | `TriggerBackfill`, tenant and company scope, `mutation` | `IngestionOperationActionRequestDto` → `IngestionOperationActionResultDto` | `400` `{error}`: "Idempotency key and rationale are required." `404` unknown job. `409` `{error}` invalid transition. `503` service unavailable. |

`POST /api/providers/{provider}/test-connection` **saves** any credentials in the request before it
verifies them. Use `/api/providers/{providerId}/verify-draft` to test credentials without saving.

## Inconsistencies found during this review

Recorded for owners to decide on. This page describes current behavior and does not change it.

- Casework and mark-to-market batch refusals return `200`, but some of those routes declare
  `400`, `404` or `409` in their OpenAPI metadata.
- The statement reconciliation report `GET` declares view permissions, but its handler requires
  reconciliation write.
- The journal-file-import preview handler and the lifecycle `Validate` action check only ledger
  read, but their routes declare ledger write, so the route declaration decides.
- Single-case and bulk casework, tolerance-profile writes and statement-run reconciliation have no
  rate-limit policy. The other mutations on this page use `mutation`.
