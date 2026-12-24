---
title: Close and GL integrity engines
status: active
owner: core-team
reviewed: 2026-12-24
---

# Close and GL integrity engines

These are five deterministic engines in `src/Meridian.FinancialOperations` that support close
review and external-GL integrity. Each one takes retained inputs and returns findings or draft
journals. None of them posts to a ledger, moves a watermark on its own, or changes a period. Any
draft they produce goes through the manual journal workbench and its approval rules.

**Current boundary.** The engines and their tests are in place. They are not yet connected to
workstation endpoints, the browser or WPF surfaces, the close-readiness projection, or scheduled
runners. Until that wiring lands, use them from services and tests only. Each section below lists
the wiring that remains.

| Engine | Source | Tests |
| --- | --- | --- |
| Journal-level GL variance explainer | `AccountingSystem/GlJournalVarianceExplainer.cs` | `GlJournalVarianceExplainerTests` |
| Flux review | `AccountingClose/FluxReview.cs` | `FluxReviewCalculatorTests` |
| Incremental external GL sync | `AccountingSystem/ExternalGlIncrementalSync.cs` | `ExternalGlIncrementalSyncTests` |
| Statement classification rules | `Reconciliation/StatementClassificationRules.cs` | `StatementClassificationRulesTests` |
| Accrual reversal and true-up | `AccountingClose/AccrualLifecycle.cs` | `AccrualLifecycleTests` |

## Journal-level GL variance explainer

`GlJournalVarianceExplainer.Explain` takes an account-level reconciliation
(`AccountingSystemReconciliationSummaryDto`) and breaks each variance down into journals. Journals
are paired in this order:

1. Retained posting receipts, which link a Meridian journal to the provider's journal id.
2. An exact match on accounting date and net amount for the account.
3. A match on net amount within the cutoff window (5 days by default).

When more than one candidate is equally good, nothing is paired. Every journal-level item has a
cause, and its signed effect uses the same sign as the variance (external minus Meridian):

- `MissingInExternalGl`: a Meridian journal with no counterpart. The posting state from the
  outbox, such as Pending or Rejected, is shown on the item.
- `ExternalOnly`: an entry that exists only in the external GL, such as a manual journal.
- `AmountDifference`: a linked journal with different amounts.
- `AccountMappingDifference`: a linked journal that only one side books to this account.
- `CutoffTiming`: the same journal falls in different periods on each side.

The explained amount is the sum of the items. Whatever is left is reported as a residual and is
never forced to zero. The residual also carries any opening-balance difference from before the
journal window. Accounts whose currencies differ are reported as `NotComparable`.

**Remaining wiring:** load Meridian journals and posting receipts in
`AccountingSystemIntegrationService`, expose a route, and add a drill-down panel to the GL
reconciliation surfaces.

## Flux review

`FluxReviewCalculator.Review` compares two retained snapshots account by account and currency by
currency. Different currencies are never netted, and the prior period is never recalculated from
current data.

A versioned `FluxThresholdPolicy` sets the limits. Rules match by account-code prefix, and the
longest prefix wins. Each rule has an absolute limit and a percentage limit, combined as `Either`
or `Both`. The policy must declare a default rule with an empty prefix.

A movement that passes its limit needs an explanation that:

- is written for the current snapshot id (an explanation written for an earlier snapshot is
  `ExplanationStale`),
- names its author,
- has at least 15 characters.

`CloseBlockers` lists every movement still waiting for an explanation. If either snapshot is
simulated or a fixture, the result can never clear close.

**Remaining wiring:** persist explanations, feed `CloseBlockers` into the shared close-readiness
projection (W10-SEAM-001), and add the review surface.

## Incremental external GL sync

`ExternalGlChangeDetector.Detect` compares a provider batch with the fingerprints of journals
Meridian already knows. A fingerprint is a SHA-256 hash of the date, currency, description and
lines, with lines sorted so their order does not matter. The detector reports `Added`, `Revised`
and `Deleted` journals. A change is flagged `AffectsClosedPeriod` when its old or new accounting
date is on or before the closed-through date. This catches backdated entries and edits made after
close.

A journal counts as deleted only in two cases:

- the provider reports the deletion, or
- the batch is a complete, declared rescan of an accounting-date window and the journal is
  missing from it.

An incomplete batch reports what it found but cannot advance the watermark.
`FileExternalGlSyncStateStore` keeps one JSON file per provider and scope, written atomically. A
commit must name the sequence it read, so a stale commit is refused. Like the other external-GL
stores, it is single-host storage.

**Remaining wiring:** a cursor reader per provider (Xero journal number, NetSuite last-modified
time, QuickBooks Online change data), a scheduled runner, and a governed break for each post-close
change.

## Statement classification rules

`StatementClassificationRule` maps a verified statement movement to a GL account. The rules follow
the same principles as `BankMovementClassifier`:

- A rule must pair a transaction type with a counterparty or a description. One signal alone is
  never enough.
- A rule is bound to one currency and one cash direction.
- A description matches exactly, or by a declared prefix of at least 4 characters. Substring
  matches are never used.

`StatementClassificationRuleBook` only lets `Promoted` rules act. `Candidate` rules are reported
as suggestions. If several promoted rules point to different targets, the result is a conflict and
nothing is proposed. The kill switch (`enabled: false`) stops every rule.

A proposal is a balanced draft journal. It carries the rule id, the rule version, the person who
promoted the rule, and a stable idempotency key. It requires approval when the amount is above the
rule's threshold, or when the rule declares no threshold.

`StatementRulePromotionGate.Evaluate` replays a candidate over adjudicated history. Promotion
requires at least 20 matches (configurable) and a 95% Wilson lower bound on precision of at least
0.95. A raw hit count is never enough on its own.

**Remaining wiring:** a durable rule store, the hand-off from proposals to the journal workbench,
and the promotion surface. That surface is best shared with W10-RECON-004.

## Accrual reversal and true-up

`AccrualReversalPlanner.Plan` handles expense accruals marked `ReverseOnNextPeriodOpen`. It
reverses each one on the first day of the first unlocked period after the accrual's period, and
says so when it skips a locked period. It never reverses an accrual twice, because the key
`accrual-reversal:{journalId}` is checked first. Accruals that do not balance are blocked.

`AccrualTrueUpPlanner.Propose` matches payments to open accruals. A payment matches by obligation
key, or by counterparty with an amount within tolerance (10% by default). It must be in the
accrual's currency and dated on or after the accrual. Only one-to-one matches produce a draft:

- **Settling accruals:** the draft clears the liability and books the difference to expense.
- **Reversing accruals:** the draft books the full actual amount to expense, and the variance is
  reported.

A variance larger than 5% of the accrual (by default) requires review.

The existing intercompany and fixed accrual schedules create accruals. This planner handles what
happens to them afterwards.

**Remaining wiring:** a reversal flag on recurring-journal definitions, a period-open runner, and
the payment feed from statement matching or from statement classification rules.
