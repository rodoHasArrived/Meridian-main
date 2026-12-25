# Reconciliation API Authorization and Refusals

**Status:** active
**Owner:** financial-operations
**Reviewed:** 2026-12-14

This page answers three questions for anyone scripting or reviewing the reconciliation API:
who may call each route, which scope the request needs, and how a refusal looks. The route
table is generated from source. The text around it explains how to read the table and covers
the outcomes the table cannot show.

Use [Reconciliation Operations](../operators/reconciliation-operations.md) for the operator
procedure, the [Reconciliation Break Taxonomy](reconciliation-break-taxonomy.md) for break
classes, and [Verified Operation Outcomes](verified-operation-outcomes.md) for the receipt
contract that casework routes return.

## How a request is checked

The first failing check decides the response. Mutations meet a host-level guard before any
endpoint filter runs, so the order differs from reads.

```mermaid
flowchart TD
    A[Request to /api/workstation/reconciliation/...] --> M{POST, PUT, PATCH or DELETE?}
    M -- yes --> G{Host mutation guard: session or permission snapshot?}
    G -- no --> R0[401 problem]
    G -- yes, but no declared permission --> R00[403 problem]
    G -- yes, permitted --> B
    M -- no --> B{Tenant scope resolved?}
    B -- no --> R1[403 problem: tenant-scoped context required]
    B -- yes --> D{Route permission filter}
    D -- no permission snapshot --> R3[401 problem]
    D -- no declared permission held --> R4[403]
    D -- permitted --> C{Route requires tenant + company scope?}
    C -- yes, company missing --> R2[403 problem: tenant- and company-scoped context required]
    C -- no, or company present --> F[Handler: scope, body and service checks]
    F --> H[400 / 404 / 409 / 501 / 503, or 200 with a receipt]
```

1. Session and API-key authentication run first in the host (see the
   [API reference](api-reference.md#authentication)). For a mutating method, the browser host's
   `UseMutationAuthorizationGuard` then enforces the route's declared permission before the body
   is bound: `401` when the caller has no session or permission snapshot, `403` when it holds none
   of the declared permissions. A mutation with neither authentication nor tenant scope therefore
   gets `401`, not the tenant-scope `403`.
2. The `/api/workstation` group requires a tenant scope (`RequireWorkstationTenantScope`) and
   refuses with `403` and a problem body.
3. The route's permission filter runs next and applies the same `401` / `403` rule. For reads this
   is the first permission check.
4. Routes marked **tenant + company** in the table register `RequireWorkstationTenantCompanyScope`
   after the permission declaration, so the company check runs after it and refuses with `403`.
5. Mutating handlers repeat the permission check, resolve the break-queue scope (tenant and
   company from the signed-in session), and resolve the acting user. A missing break-queue scope
   is `403`; a missing actor is `401`.
6. Request validation follows. Every casework route returns `400` when the `breakId` in the body
   differs from the route. The separate `POST .../resolve` handler also returns `400` for a status
   other than `Resolved` or `Dismissed` and for a missing operator rationale. The other casework
   routes, including `waive`, do not: a missing reason comes back as `200` with
   `transitionStatus: ValidationFailed` and `errorCode: MissingReason` (see below).
7. A missing backing service returns `501` with a problem body. This is a host composition gap,
   not a business refusal; do not retry it.

## Permissions and roles

Reconciliation has no permission of its own. Routes reuse three existing permissions:

| Access | Declared permission (any one of) | Built-in roles |
| --- | --- | --- |
| Read statement runs, breaks, cases, queue, taxonomy, audit, comments and bulk results | `ViewDirectLending`, `ViewSecurityMaster`, `ManageDirectLending`, `ModifySecurityMaster`, `AdminMaintenance` | Every built-in role except `ReadOnly` |
| Create or reconcile runs, change casework, prepare adjusting journals, run bulk actions | `AdminMaintenance`, `ManageDirectLending`, `ModifySecurityMaster` | `Admin`, `Developer`, `Accounting`, `FundAccountant`, `Controller` |
| Read a strategy-run reconciliation (`/reconciliation/runs/{id}`, `/runs/{runId}/reconciliation`, its history) | The mutation set above | Same five roles |

Points that are easy to miss:

- The strategy-run reconciliation reads use the **mutation** permission set. `Compliance`,
  `Executive`, `Analysis`, `ReportingAnalyst` and `TradeDesk` can read the statement break queue
  but are refused (`403`) on these three run reads.
- `Developer` passes the mutation check through `AdminMaintenance` and `ModifySecurityMaster`.
  Passing the route check is not business authority: casework still enforces actor separation,
  approval evidence and human-operator rules (see below).
- Custom role profiles can grant any permission. The role column covers built-in roles only and
  is computed from `RolePermissions.cs`.

## Casework outcomes arrive in the body

The single-break casework routes (`assign`, `transition`, `waive`, `supersede`, `comments`,
`root-cause`, `resolution`, `sign-off`, `reopen`) and `review` return **HTTP 200 once the request
reaches the casework service**, even when the transition was refused. Read the
`ReconciliationCaseworkOperationResult` body:

| Field | Meaning |
| --- | --- |
| `transitionStatus` | `Success`, `NotFound`, `InvalidTransition`, `ValidationFailed`, `Unauthorized`, `Conflict` or `Failed`. Only `Success` means the case changed. |
| `outcome` | The `VerifiedOperationOutcome` receipt. Check its terminal state rather than inferring success from the HTTP status. |
| `errorCode` | Why a transition was refused, for example `IllegalTransition`, `DualReviewRequired`, `SelfApprovalNotAllowed`, `ResolverSignerConflict`, `MaterialActionRequiresHumanOperator`, `ConcurrencyConflict`, `IdempotencyConflict` or `AccountingPeriodHardClosed`. `None` on success. |
| `validationIssues` | Missing fields when `transitionStatus` is `ValidationFailed`. |

Consequences for scripts:

- Do not treat `200` as applied. A case not found in your scope comes back as `200` with
  `transitionStatus: NotFound`, although the route metadata also declares `404`.
- Validation failures also arrive in the body. A `waive` or `supersede` request without a reason
  returns `200` with `transitionStatus: ValidationFailed`, `errorCode: MissingReason` and the
  missing fields in `validationIssues`.
- `409` is returned only when a correction (resolve, sign off, waive, including the
  `POST .../resolve` route and bulk actions) is blocked by an adjusting journal that is still
  submitted or approved but not yet posted. Concurrency and idempotency
  conflicts come back as `200` with `transitionStatus: Conflict`.
- `503` means the casework hand-off threw. The problem detail starts with the hand-off error code.
  The transition is not known to have applied; read the break's audit history before retrying.
- The server sets `Actor`, `Source` and the action origin from the authenticated principal. An
  API-key caller is not recorded as a human operator, so the material actions (resolve, sign off,
  reopen) are refused with `MaterialActionRequiresHumanOperator`.

The `POST .../resolve` route is separate. It accepts only `Resolved` or `Dismissed`, needs an
operator rationale, and returns the same result type.

## Bulk actions

`bulk/dry-run` and `bulk/execute` return a `ReconciliationBulkCaseworkResult` with per-break
results. `GET bulk/{bulkActionId}` is a convenience view with no declared response metadata. It
returns `200` with `status: "unknown"` when no result is stored, including when the repository is
not registered, so `unknown` does not mean "still running". Use `GET bulk/{bulkActionId}/result`,
which returns `404` or `501` in those cases.

## Example: a refused and an accepted request

Synthetic values only. Authenticate as described in the
[API reference](api-reference.md#authentication).

```http
POST /api/workstation/reconciliation/break-queue/brk-0001/transition
Content-Type: application/json

{
  "breakId": "brk-0002",
  "commandId": "cmd-0001",
  "correlationId": "corr-0001",
  "expectedVersion": 3,
  "reason": "Cash difference under investigation"
}
```

The body is a `ReconciliationCaseworkCommand`. The route sets `action`, and the server replaces
`actor`, `source` and `actionOrigin`, so values sent for those fields are not trusted.

The body names a different break, so the response is `400` with
`{"error":"BreakId in body must match route parameter."}`. The same request signed in as
`Executive` is refused with `403` before the body is read, because `Executive` holds none of the
three mutation permissions.

With a matching `breakId` and a permitted operator, the response is `200`. Check
`transitionStatus` and `outcome` before treating the case as changed.

## Route table

The table lists every route reachable from the live registration method. "Scope filters" names
the tenant filter every workstation route inherits and any company or fund filter the route adds.
"Rate limit" names the declared rate-limit policy; a dash means none is declared on the route.
"Declared responses" quotes the route's `.Produces*` metadata. "Refusals in source" lists `4xx` and `5xx` codes that
the permission filter, the handler, or a helper the handler calls directly can return. Neither
column is a complete response guarantee: services called by the handler can still fail in other
ways, and the endpoint authorization tests remain the enforcement evidence.

<!-- BEGIN GENERATED ROUTE AUTHORIZATION: reconciliation -->

Generated by `python3 build/scripts/docs/render-route-authorization-reference.py`; verify with `--check`. Do not edit between the markers. Registration starts at `MapReconciliationRecordEndpoints`.

**42 routes** from `WorkstationEndpoints.ReconciliationBreakAdjustment.cs`, `WorkstationEndpoints.ReconciliationMatchCheck.cs`, `WorkstationEndpoints.ReconciliationRegistration.cs`, `WorkstationEndpoints.StatementManualMatch.cs`.

| Method | Route | Endpoint name | Declared permission | Built-in roles that pass | Scope filters | Rate limit | Declared responses | Refusals in source |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| POST | `/api/workstation/reconciliation/runs` | [CreateReconciliationRun](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L54) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | `mutation` | 200 ReconciliationRunDetail, 404, 429 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/runs/{reconciliationRunId}` | [GetReconciliationRun](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L78) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationRunDetail, 404 | 401, 403, 404, 501 |
| GET | `/api/workstation/runs/{runId}/reconciliation` | [GetLatestRunReconciliation](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L100) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationRunDetail, 404 | 401, 403, 404, 501 |
| GET | `/api/workstation/runs/{runId}/reconciliation/history` | [GetRunReconciliationHistory](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L118) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 IReadOnlyList<ReconciliationRunSummary>, 404 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/statement-runs` | [ListStatementRuns](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L136) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 IReadOnlyList<StatementRunSummaryDto>, 403, 501 | 401, 403, 501 |
| POST | `/api/workstation/reconciliation/statement-runs` | [CreateStatementRun](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L160) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant + company | — | 201 StatementRunDto, 401, 403, 404, 501 | 401, 403, 404, 409, 501 (via `CreateStatementRunAsync`) |
| GET | `/api/workstation/reconciliation/statement-runs/{runId}` | [GetStatementRun](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L172) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 StatementRunDto, 403, 404, 501 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/statement-runs/{runId}/validation` | [GetStatementRunValidation](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L199) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 StatementRunValidationDto, 403, 404, 501 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/statement-runs/{runId}/breaks` | [ListStatementRunBreaks](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L226) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 IReadOnlyList<StatementRunBreakDto>, 403, 404, 501 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/statement-runs/{runId}/manual-match` | [GetStatementManualMatch](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.StatementManualMatch.cs#L20) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 StatementManualMatchWorkspaceDto | 401, 403, 404 (via `StatementManualMatchAsync`) |
| POST | `/api/workstation/reconciliation/statement-runs/{runId}/manual-match` | [RecordStatementManualMatch](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.StatementManualMatch.cs#L28) | `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Controller, Developer, FundAccountant | tenant + company | — | 200 StatementManualMatchWorkspaceDto, 400, 403, 404, 409 | 401, 403, 404 (via `StatementManualMatchAsync`) |
| POST | `/api/workstation/reconciliation/statement-runs/{runId}/reconcile` | [ReconcileStatementRun](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L255) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant + company | — | 409, 200 StatementRunDto, 401, 403, 404, 501 | 401, 403, 404, 409, 501 |
| GET | `/api/workstation/reconciliation/statement-exceptions` | [ListStatementExceptions](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L301) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 IReadOnlyList<StatementRunExceptionDto>, 403, 501 | 401, 403, 501 |
| GET | `/api/workstation/reconciliation/statement-breaks` | [ListOpenStatementBreaks](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L324) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 IReadOnlyList<StatementBreakDto>, 403, 501 | 401, 403, 501 |
| GET | `/api/workstation/reconciliation/cases` | [ListOpenReconciliationCases](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L348) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 IReadOnlyList<ReconciliationCaseSummaryDto>, 403, 501 | 401, 403, 501 |
| GET | `/api/workstation/reconciliation/queue-status` | [ListReconciliationQueueStatus](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L372) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant + company | — | 200 IReadOnlyList<ReconciliationQueueAccountStatusDto>, 403, 501 | 401, 403, 501 |
| GET | `/api/workstation/reconciliation/break-queue` | [GetReconciliationBreakQueue](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L397) | `ViewDirectLending` or `ManageDirectLending` or `ViewSecurityMaster` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 IReadOnlyList<ReconciliationBreakQueueItem>, 501 | 401, 403, 501 |
| GET | `/api/workstation/reconciliation/break-queue/{breakId}` | [GetReconciliationBreakQueueItem](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L431) | `ViewDirectLending` or `ManageDirectLending` or `ViewSecurityMaster` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 ReconciliationBreakQueueItem, 404 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/calibration-summary` | [GetReconciliationCalibrationSummary](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L457) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 ReconciliationCalibrationSummaryDto, 501 | 401, 403, 501 |
| GET | `/api/workstation/reconciliation/break-queue/{breakId}/audit` | [GetReconciliationBreakAudit](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L481) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 IReadOnlyList<ReconciliationBreakQueueAuditEvent>, 404, 501 | 401, 403, 404, 501 |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/review` | [ReviewReconciliationBreak](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L504) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult, 400, 401, 403, 404 | 400, 401, 403 |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/resolve` | [ResolveReconciliationBreak](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L550) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult, 400, 401, 403, 404, 409, 503 | 400, 401, 403, 409, 503 |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/assign` | [AssignReconciliationBreakCase](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L625) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult, 400, 403, 404, 409 | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/transition` | [TransitionReconciliationBreakCase](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L634) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult, 400, 403, 404, 409 | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/waive` | [WaiveReconciliationBreakCase](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L643) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult, 400, 403, 404, 409 | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/supersede` | [SupersedeReconciliationBreakCase](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L652) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult, 400, 403, 404, 409 | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| GET | `/api/workstation/reconciliation/break-queue/taxonomy` | [GetReconciliationCaseTaxonomy](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L661) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 ReconciliationTaxonomySnapshot | 401, 403 |
| GET | `/api/workstation/reconciliation/break-queue/{breakId}/comments` | [GetReconciliationBreakComments](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L665) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 IReadOnlyList<ReconciliationCaseComment>, 404, 501 | 401, 403, 404, 501 |
| GET | `/api/workstation/reconciliation/break-queue/{breakId}/rebuilt-snapshot` | [RebuildReconciliationBreakSnapshot](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L686) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 ReconciliationBreakQueueItem, 404, 501 | 401, 403, 404, 501 |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/comments` | [AddReconciliationBreakComment](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L707) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/comments/{commentId}` | [EditReconciliationBreakComment](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L712) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| DELETE | `/api/workstation/reconciliation/break-queue/{breakId}/comments/{commentId}` | [DeleteReconciliationBreakComment](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L717) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/root-cause` | [SetReconciliationBreakRootCause](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L743) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/resolution` | [SetReconciliationBreakResolution](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L748) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/sign-off` | [SignOffReconciliationBreakCase](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L753) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/adjusting-journal` | [PrepareReconciliationBreakAdjustingJournal](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationBreakAdjustment.cs#L53) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationBreakAdjustmentResult, 400, 401, 403, 404, 409, 501 | 400, 401, 403, 404, 409, 501 |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/match-check` | [CheckReconciliationBreakMatch](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationMatchCheck.cs#L28) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant + company | `mutation` | 200 ReconciliationMatchCheckResultDto, 401, 403, 404, 409, 501 | 401, 403, 404, 409, 501 (via `CheckReconciliationMatchAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/{breakId}/reopen` | [ReopenReconciliationBreakCase](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L761) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationCaseworkOperationResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationCaseworkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/bulk/dry-run` | [DryRunReconciliationBreakBulkAction](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L766) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationBulkCaseworkResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationBulkEndpointAsync`) |
| POST | `/api/workstation/reconciliation/break-queue/bulk/execute` | [ExecuteReconciliationBreakBulkAction](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L771) | `AdminMaintenance` or `ManageDirectLending` or `ModifySecurityMaster` | Accounting, Admin, Controller, Developer, FundAccountant | tenant | — | 200 ReconciliationBulkCaseworkResult | 400, 401, 403, 409, 501, 503 (via `ApplyReconciliationBulkEndpointAsync`) |
| GET | `/api/workstation/reconciliation/break-queue/bulk/{bulkActionId}` | [GetReconciliationBreakBulkActionStatus](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L776) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | — | 401, 403 |
| GET | `/api/workstation/reconciliation/break-queue/bulk/{bulkActionId}/result` | [GetReconciliationBreakBulkActionResult](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.ReconciliationRegistration.cs#L800) | `ViewDirectLending` or `ViewSecurityMaster` or `ManageDirectLending` or `ModifySecurityMaster` or `AdminMaintenance` | Accounting, Admin, Analysis, Compliance, Controller, Developer, Executive, FundAccountant, ReportingAnalyst, TradeDesk | tenant | — | 200 ReconciliationBulkCaseworkResult, 404, 501 | 401, 403, 404, 501 |

<!-- END GENERATED ROUTE AUTHORIZATION: reconciliation -->

## Maintenance

Run `python3 build/scripts/docs/render-route-authorization-reference.py` after changing
reconciliation route registration, permissions or `RolePermissions.cs`. The docs automation
profile runs it with `--check`. To cover another API family, add a `Surface` entry to the script
with its registration method and output page.
