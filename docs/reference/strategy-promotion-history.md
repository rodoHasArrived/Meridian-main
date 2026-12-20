# Strategy Promotion History Persistence

`PromotionService` now records promotion decisions through an injected persistence seam (`IPromotionRecordStore`) instead of relying on process-memory history.

## Durable Record Store

- Default implementation: `JsonlPromotionRecordStore` in `src/Meridian.Strategies/Storage/`.
- File format: append-only JSONL (`promotion-history.jsonl`).
- Startup behavior: historical records are loaded when `PromotionService` is constructed.
- Write behavior: approvals and rejections both append atomically.
- Read behavior: history is read from durable storage, so records survive process restarts.

## Promotion Record Fields

`StrategyPromotionRecord` now includes explicit promotion-chain fields:

- `SourceRunId`
- `TargetRunId`
- `Decision` (`Approved` or `Rejected`)
- `ApprovalReason`
- `ReviewNotes`
- `ApprovalChecklist`
- `EvidenceReferences`
- `ApprovedBy`
- `ManualOverrideId`
- `AuditReference`

Approvals require the canonical checklist for the target mode before a target run is created.
`Backtest -> Paper` approvals must include DK1 trust packet, run lineage, portfolio/ledger
continuity, and risk-control review. `Paper -> Live` approvals must also include live-override
review plus explicit evidence references for each live checklist item. Live evidence references
use the checklist item as a stable prefix, for example
`LIVE_OVERRIDE_REVIEWED:manual-override/{overrideId}`, so a restarted service can validate the
durable history before exposing it.

The `/api/promotion/history` endpoint returns this model directly, so these fields are exposed in endpoint payloads.

## Checking an approval before making it

`POST /api/promotion/readiness` takes the same body as `/api/promotion/approve` and reports what
an approval of that draft would be refused for. It is a read: it reserves no decision, writes no
audit entry, creates no target run and grants no authority. For a Backtest -> Paper draft it needs
`ViewStrategies` or `ManageStrategies` and the workstation tenant and company scope. For a
Paper -> Live draft the checks disclose facts about the run's fund account (its broker connection,
its overrides, its paper review), so the route answers only a caller who could make that approval:
`ManageStrategies`, a human reviewer, and trade authority over the run's account. Anyone else gets
`403`. A run outside the caller's scope is reported as not found, the same as a run that does not
exist. The route is rate limited like the approval.

The answer (`PromotionApprovalReadiness`) carries:

- `gates`, in the order the approval checks them: `REVIEWER_AND_REASON`, `SOURCE_RUN`, `PRIOR_DECISION`,
  `LIVE_AUTHORIZATION` (live targets, when a live authorization service is registered),
  `PROMOTION_POLICY`, `DATA_PROVENANCE` and `EXECUTION_CONTROLS` (live targets). Each is `Passed`
  or `Blocked` with every reason it gave.
- `items`, one per checklist item the target mode requires, in the server's order: whether the
  draft acknowledges it, whether the evidence reference filed under it is `Missing`, `Invalid` or
  `Accepted`, the reference that was checked, and what is wrong with it.
- `unusedEvidenceReferences`: references not filed under a required item, which count for nothing.
- `canApprove` and `firstBlocker`, the refusal an approval made at that moment would return, and
  `checkedAt`, when the checks ran. A run that already has an approved decision is reported as
  blocked: no new decision can be made, although approving again returns the retained one.

The approval stops at its first refusal, and a refused live approval is itself retained in the
audit trail. This read lets a reviewer see all fifteen live items at once without leaving refused
attempts behind. It uses the validators the approval uses. A ready answer is not an approval and
is not retained: `/api/promotion/approve` runs every check again when the decision is made, and an
override can expire or a circuit breaker can open between the two calls.

The Trading promotion gate shows this as **Approval readiness**. The browser no longer needs its
own copy of the required list to know what is outstanding; its copy had fallen behind the server
(`PAPER_EXECUTION_MODEL_REVIEWED` was missing), so every Paper -> Live approval sent from the
browser was refused as an incomplete checklist. The copy is corrected and
`PromotionChecklistBrowserParityTests` fails when the two lists differ again.
