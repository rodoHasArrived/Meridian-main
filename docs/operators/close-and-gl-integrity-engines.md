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

See the individual sections for workstation availability. The
[statement accounting workflow](statement-accounting.md) connects classification rules to
retained activity, journal review and the period close check.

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
3. For cutoff only: the same net amount on opposite sides of a period boundary, no more than the
   cutoff window apart (5 days by default). Equal amounts on different dates inside one period are
   never paired, so a missing journal cannot hide behind an unrelated one.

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

- names both the current and the prior snapshot ids. An explanation written for a different pair
  is `ExplanationStale`. A later explanation for other snapshots never hides a valid one for this
  pair,
- names its author,
- has at least 15 characters.

`CloseBlockers` lists every movement still waiting for an explanation. If either snapshot is
simulated or a fixture, the result can never clear close.

**Remaining wiring:** persist explanations, feed `CloseBlockers` into the shared close-readiness
projection (W10-SEAM-001), and add the review surface.

## Incremental external GL sync

`ExternalGlChangeDetector.Detect` compares a provider batch with the fingerprints of journals
Meridian already knows. A fingerprint is a SHA-256 hash of the date, currency, description and
lines, with lines sorted so their order does not matter and amounts written without trailing zeros, so `100` and
`100.00` hash the same. The detector reports `Added`, `Revised`, `Deleted` and `MissingFromRescan`
journals. A change is flagged `AffectsClosedPeriod` when its old or new accounting
date is on or before the closed-through date. This catches backdated entries and edits made after
close.

A journal counts as `Deleted` only when the provider reports the deletion. When a complete,
declared rescan of an accounting-date window no longer contains a known journal, it is reported as
`MissingFromRescan`, because it may have been re-dated outside the window. It stays known until a
later read finds it or the provider reports the deletion.

The first read of a scope must be marked `IsBaseline`. It records existing history as known and
reports none of it as late entries into closed periods. A baseline is refused for a scope that
already has known journals.

An incomplete batch reports what it found but cannot advance the watermark.
`FileExternalGlSyncStateStore` keeps one JSON file per provider and scope, written atomically. A
commit must name the sequence it read, so a stale commit is refused. All store instances in one
process share a gate per directory. After the first commit an establishment marker sits beside the
state, so a state file that later goes missing fails loudly instead of loading as empty. Like the
other external-GL stores, it is single-host storage.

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

`StatementClassificationRuleBook` only lets `Promoted` rules act, and refuses a promoted rule
without the promotion record the gate produced for that rule id and version. `Candidate` rules are
reported as suggestions. If several promoted rules point to different targets or carry different
dimensions, the result is a conflict and nothing is proposed. If they agree, the strictest approval
limit governs: a rule with no threshold first, then the lowest threshold. The kill switch
(`enabled: false`) stops every rule.

A proposal is a balanced draft journal. It carries the rule id, the rule version, the person who
promoted the rule, and a stable idempotency key. It requires approval when the amount is above the
rule's threshold, or when the rule declares no threshold.

`StatementRulePromotionGate.Evaluate` replays a candidate over adjudicated history. Promotion
requires at least 20 matches and a 95% Wilson lower bound on precision of at least 0.95. These are
floors: a stricter limit can be set, a looser one is refused. A raw hit count is never enough on
its own. `StatementRulePromotionGate.Promote` returns the promoted rule with its evidence attached.

In the browser, [statement accounting](statement-accounting.md) retains scoped rule revisions,
replays explicit reviews and sends balanced proposals to the journal workbench. All proposals
in this workflow require independent approval. The period check verifies the posted journal
or an independently approved exclusion for each covered event.

## Accrual reversal and true-up

`AccrualReversalPlanner.Plan` handles expense accruals marked `ReverseOnNextPeriodOpen`. It
reverses each one on the first day of the first unlocked period after the accrual's period, and
says so when it skips a locked period. It never reverses an accrual twice, because the key
`accrual-reversal:{journalId}` is checked first. Accruals that do not balance are blocked.

`AccrualTrueUpPlanner.Propose` matches posted payments to open accruals and never books cash. The
payment journal itself comes from the bank payment workflow, which drafts a payment against a
posted accrual. A payment matches by obligation key or by counterparty. It must be in the
accrual's currency, dated on or after the accrual, outside any locked period, and the only match
both ways.

- **Settling accruals:** the open balance is the accrued amount less posted payments. A payment
  within tolerance (10% of the accrual by default) of the open balance is final. Any difference
  left on the liability moves to expense in a two-line draft. An exact payment is `Settled` with
  no draft. A smaller payment is `PartiallySettled` and the rest stays open, even when it matched
  by obligation key. A larger payment is refused, and so is an accrual that posted payments have
  already settled.
- **Reversing accruals:** the reversal must already be posted and the payment dated on or after
  it. Otherwise the estimate and the actual would both sit in expense, so the planner refuses. The
  payment books the actual, so nothing is drafted and the variance is reported.

A variance larger than 5% of the accrual (by default) requires review.

The existing intercompany and fixed accrual schedules create accruals. This planner handles what
happens to them afterwards.

**Remaining wiring:** a reversal flag on recurring-journal definitions, a period-open runner, and
feeding posted reversal dates and settled amounts from the ledger.
