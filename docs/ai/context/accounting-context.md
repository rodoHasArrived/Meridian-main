# Accounting Context

**Status:** active AI context pack  
**Owner:** core-team  
**Reviewed:** 2026-11-23

## Meridian Accounting Rules

- For statement coverage, follow the [operator workflow](../../operators/statement-reconciliation-report-operations.md#review-source-coverage-before-period-close).
  Keep accepted exceptions distinct from complete coverage and retain the evaluated snapshot with close evidence.

- Accounting workflows are double-entry only.
- Journal entries are immutable after posting.
- Corrections occur through reversal and rebook, not in-place mutation.
- A workbench rebook replaces the posted journal: its draft carries the original's exact inverse plus the replacement lines, so the original is never counted twice. A rebook with no replacement lines nets to zero.
- Every accounting entry requires source, effective date, posting date, approval status, and retained evidence or explicit operator rationale.
- Every posted entry must balance debits and credits.
- Balances must reconcile to source evidence, external statements, or approved operational explanations.
- Accounting UI must expose validation state, source, approval state, and audit trail before commit.
- Generated code must not silently create accounting records from unverified market data.
- Historical accounting marks require an explicitly raw source. Retain the actual provider, feed,
  symbol, session, price basis and source-record digest through valuation evidence and journal
  fingerprints. A provider's generic or adjusted research bars do not establish that capability.
- Provider agreement establishes backfill completeness only against an independently resolved,
  bounded exchange-session calendar. Common missing sessions block closure; an unknown calendar
  means unknown coverage, while a confirmed holiday-only window can contain no observations.
- Lending recovery consumes retained applied amounts, original event/revision dates and original
  terms evidence. Require contiguous aggregate history, collapse exact duplicate deliveries and
  reject conflicting identities or amounts. Missing historical amortization basis requires explicit
  evidence; do not infer it from current terms or recompute old amounts using today's clock.
- Ledger writes must fail closed when required source evidence, reviewer state, period posture, idempotency key, or version/concurrency guard is missing.
- Governed production stores reject standalone tax-lot saves even with complete acquisition facts. Journal-backed mutations use `IAtomicTaxLotJournalStore`; retained legacy facts use reviewed backfill. Direct saves remain an explicit compatibility-store operation.
- Supported canonical corporate actions bind reviewed predecessor/successor identities and commit lot mutations with the journal in one transaction. Retain original acquisition facts separately from current carrying basis and preserve source-action lineage after disposal; see the [lot convergence blueprint](../../engineering/blueprints/security-lot-convergence-blueprint.md) for treatments and remaining gates.
- New successor postings must certify the full immutable predecessor ancestry, resolving stable source-action identity from retained source evidence even when historical lineage or explicit stable-ID fields are absent. A later action or disposal cannot authorize repeating an earlier action; missing or contradictory receipts block posting.
- Atomic successors require the canonical `AssetAccounting.CorporateAction` source type and complete approved typed context. Corporate-action corrections, reversal/rebook intents, corrected-batch/source-journal metadata and closing-entry posting remain outside this bounded successor path.
- Migration 042 owns successor posting. Forward migration 043 permits an approved amortization reversal to restore the latest original mutation's retained null prior basis in the same scope/date; exact snapshot and inverse-journal validation, new version/batch requirements and ordinary removal refusal remain enforced.
- Payment-related work starts as payment intent, cash expectation, approval evidence, bank confirmation, ledger intent, reconciliation, and report linkage. Full live payment execution remains deferred unless roadmap evidence reopens it.

- [Forecast correction investigations](../../operators/account-oversight.md#investigate-a-correction) are read-only. Trace exact input identities separately from possible same-security consumers. Never treat source review or a proposed replacement as accounting approval.

- [Measured activity](../../reference/account-activity-exchange.md#measured-activity-preview) retains source parts and proposes one journal. Use source cash, preserve missing amounts, and route changed splits through adjustment review.

- [Locked month evidence](../../operators/monthly-close.md#inspect-a-locked-month) uses the exact version of the
  selected hard close. Other periods in the snapshot can overlap the selected month. Current posted evidence
  and retained close evidence have different cutoffs.

- For [opening balances](../../operators/account-opening.md#review-and-post), keep draft subtotals and
  possible attestation separate from the posted receipt. The retained lot file has its own access check.
  The receipt identifies the opening journal. A posted lot can link to its own acquisition in the
  same period. The lot order and the opening journal alone cannot identify every acquisition.

## AI Usage

External GL provider work also follows [External GL Providers](../../operators/external-gl-providers.md).
Xero and NetSuite credentialed imports remain external evidence. Their provider-owned
export checks require current connection/import scope and exact retained human control
references. Use the exact journal export workflow for provider posting. It freezes the certified
mapping, source checkpoint and journal line IDs, then commits approval and the outbox together.
Recover ambiguous submissions by querying the retained provider key. Keep Meridian authoritative
and gate final close and reports only on a book's explicit confirmation policy.

Load this context before generating or reviewing code for ledgers, journal entries, capital accounts, close workflows, reconciliation postings, reports with accounting balances, or audit evidence involving accounting records.

Consolidation work loads [Intercompany Consolidation](../../domain/intercompany-consolidation.md).
The exact book policy retains v1 behavior or selects v2 stable-role/N-entity matching, v3 governed
whole-trial-balance FX translation, or v4 separately enabled income elimination. Only posted reviewed
eliminations enter actual consolidated figures. Legacy summed views remain gross. New book controls
are enforced immediately; existing books warn until audited migration activation. Missing historical
lifecycle, agreement, account or currency evidence is unresolved, never inferred from current state.
Load [Intercompany Agreements and Entity Lifecycle](../../domain/intercompany-agreements-and-entity-lifecycle.md)
and the [implementation sequence](../../engineering/plans/intercompany-entity-controls.md) before
changing these shared seams. Preserve independently reviewed legacy-attribution sidecars, exact
source digests and retained v1 evidence. File-based local/demo state does not establish PostgreSQL
transactional authority or Windows desktop verification.

## Review Checklist

Close-plan preparation captures reusable task configuration and explicit date rules into immutable
template versions. Preview resolves an existing target ledger book and period, exposes owner and
accounting-policy changes, and blocks unresolved mappings. Creation requires a current retained
preview and an idempotency key, creates a fresh workflow and evidence requirements, and retains
template and creation provenance. Completions, approvals, reviewed evidence, journal references,
and period locks remain attached to the source period. Never implement rollover as a serialized
copy of an executed workflow or calculate authoritative due dates in a workstation client.

- Does the change preserve double-entry balance?
- Are posted records immutable?
- Is reversal/rebook supported for corrections?
- Are effective date and posting date both represented where needed?
- Is approval state explicit?
- Is source evidence retained or referenced?
- Are period locks, idempotency, and stale-version/concurrency concerns represented where postings can affect balances?
- Can an auditor explain how the balance was produced?

For [revolving facility previews](../../domain/contractual-cash-flow-projection.md#revolving-facility-preview),
Lending replays servicing facts against versioned loan terms. Keep draft fees and balances out of the ledger.
