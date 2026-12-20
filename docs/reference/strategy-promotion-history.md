# Strategy Promotion History Persistence

`PromotionService` now records promotion decisions through an injected persistence seam (`IPromotionRecordStore`) instead of relying on process-memory history.

## Durable Record Store

- Default implementation: `JsonlPromotionRecordStore` in `src/Meridian.Strategies/Storage/`.
- File format: append-only JSONL (`promotion-history.jsonl`).
- Load behavior: the `PromotionService` constructor does no I/O. Each history read loads the records from the store.
- Write behavior: approvals and rejections both append atomically.
- Read behavior: history is read from durable storage, so records survive process restarts.

## Promotion Record Fields

`StrategyPromotionRecord` (`src/Meridian.Strategies/Promotions/BacktestToLivePromoter.cs`) carries the
promotion identity (`PromotionId`, `StrategyId`, `StrategyName`, `SourceRunType`, `TargetRunType`,
`PromotedAt`), the qualifying metrics (`QualifyingSharpe`, `QualifyingMaxDrawdownPercent`,
`QualifyingTotalReturn`), the provenance hashes `StrategyVersionSha256` and `SourceInputHashSha256`,
and these promotion-chain fields:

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
continuity, and risk-control review (`DK1_TRUST_PACKET_REVIEWED`, `RUN_LINEAGE_REVIEWED`,
`PORTFOLIO_LEDGER_CONTINUITY_REVIEWED`, `RISK_CONTROLS_REVIEWED`). `Paper -> Live` approvals need
15 items: those four plus `PAPER_VALIDATION_REVIEWED`, `RECONCILIATION_EVIDENCE_REVIEWED`,
`BROKER_EXECUTION_RECONCILIATION_REVIEWED`, `ACCOUNTING_RECORDS_REVIEWED`,
`GOVERNED_REPORTING_REVIEWED`, `GOVERNANCE_SIGNOFF_REVIEWED`, `EXCEPTION_HANDLING_REVIEWED`,
`ROLLBACK_KILL_SWITCH_REVIEWED`, `AUDIT_RETENTION_REVIEWED`, `LIVE_OVERRIDE_REVIEWED` and
`PAPER_EXECUTION_MODEL_REVIEWED`. The source of truth is `LiveRequiredItems` in
`src/Meridian.Strategies/Promotions/PromotionApprovalChecklist.cs`. Live approvals also need
explicit evidence references for each live checklist item. Live evidence references
use the checklist item as a stable prefix, for example
`LIVE_OVERRIDE_REVIEWED:manual-override/{overrideId}`, so a restarted service can validate the
durable history before exposing it.

The `/api/promotion/history` endpoint returns a list of this model, so these fields are exposed in endpoint payloads. It returns only records whose source run matches the caller's tenant and company scope, and returns `501` when `PromotionService` is not registered.
