# Security Master Repairs and Evidence

**Status:** active guidance
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-27

## Purpose and Scope

Use the browser Security Master workspace to discover missing scalar rate units, freeze evidence-backed
repair cohorts, review each revision and explicitly publish successful items. The same workspace shows
retained impact evidence for each governed revision. These are source-implemented procedures;
environment rollout, hosted checks and operator acceptance remain separate evidence.

## Prerequisites

- An authenticated workstation session with Security Master view/modify permissions for the intended
  account, book, fund profile and period. The server supplies current enabled actions and refusal reasons.
- Retained supporting evidence in Evidence Vault, such as the vendor field definition or prospectus.
  A value's magnitude cannot establish its unit. No AI unit suggestion is part of this workflow.
- A different authenticated reviewer from both the retained maker and submitter, assigned to each
  revision workflow. Batch membership does not grant approval or extend another item's receipt.
- Updated database participants configured against the same supported PostgreSQL authority, with
  Security Master 069 and 070 and ledger 084 applied through the normal migration runner. Follow the
  [terms-contract rollout](security-master-terms-contract-rollout.md) for compatible node deployment.
  A host without PostgreSQL Security Master and ledger stores reports the repair service unavailable.

## Execution Context

Use desktop Chrome or Edge on Windows against the intended installed host. Open the existing
Accounting Security Master route, `/accounting/security-master?rateRepair=queue`. Confirm the
environment and accounting scope before capturing a proposal. No terminal, provider credentials
or WPF action is required by this browser procedure.

## Procedure

1. In the repair queue, inspect vendor, class and issuer filters and the declared source scope.
   Load further server pages when offered. The scan is live and bounded, not a complete inventory
   snapshot. Keep source issues and missing projections visible; do not treat them as zero records.
2. Anchor a compatible row, then select the intended cohort. Compatibility includes exact source
   field/schema, rate role and evidence applicability. Inspect every original scalar/base version.
   A changed overlapping row blocks that observation and clears selection; refresh discovery before
   capturing it. Bond's fix link opens the existing full coupon-schedule migration instead.
3. Enter the real account/book/fund/period, declared unit and effective date. Attach the retained
   evidence ID and justification, and attest that its field/schema definition applies to this exact
   selected roster. The proposed change preserves each numeric scalar. Freeze the proposal only
   after reviewing the roster and interpretation.
4. Retain the batch ID/link. Stage drafts explicitly, then inspect each item's result and impact
   receipt. Stage or retry only permitted actions; conflicts and failures remain per-item outcomes.
   The impact shows conservative candidate books, known periods and before/after flows where
   calculable. Released-report dependencies are reported as unavailable in this increment.
   Unavailable comparisons and unverified lot coverage are not zero impact.
5. Submit to the intended independent reviewer. That reviewer opens the retained batch, verifies
   the actual matching security/revision/fund/base-version impact receipt and reviews the full previous
   and proposed terms. Approve only the authorized items. A stale dependency requires new review;
   an already approved stale revision needs a fresh draft/workflow.
6. Publish explicitly and inspect each record's Published/Conflicted/Failed outcome. Preserve its
   individual revision, workflow, approval and impact receipt. A batch may finish partially; do
   not describe it as published solely because the command returned successfully.
7. For an individual passport edit outside a batch, enter the intended fund profile before drafting;
   its scope then freezes and server authorization checks ownership. Create and inspect the retained
   impact receipt before approving or publishing.

## Expected Results

The batch retains immutable selected IDs/base versions, scalar strings, unit/evidence scope and
per-item draft/workflow/receipt identity. Server actions reflect current authority, assignment and
version. Recent batches lists at most 200; an older retained ID remains directly readable. A repair
is complete for an item only when its canonical publication result is retained. Impact receipts
supply diagnostic evidence, not journal posting or financial-coverage certification.

## Failure and Recovery

| Symptom | Diagnostic | Safe next action |
| --- | --- | --- |
| Capture acknowledgement lost | Retained batch ID/request ID and visible recovery state | Read that ID or retry the exact frozen request; do not create a new proposal for the same uncertain result. |
| Command acknowledgement lost | Refresh required and per-item retained outcome | Reload the retained batch before another command. |
| Missing evidence, wrong scope or permission | Server refusal/action reason | Correct the authorized source/scope or evidence; do not substitute display names or another item's receipt. |
| Source scan incomplete or projection missing | Scope, page continuation and typed source issue | Continue pages where offered; repair/rebuild the source through its existing procedure before claiming completeness. |
| Record or impact dependency changed | Conflict/stale reason and current versions | Re-read and prepare a fresh proposal; preserve prior review evidence. |
| An item failed while others published | Per-item outcomes and retained receipt links | Retry only explicitly permitted unresolved actions; leave successful publications intact. |
| Repair service unavailable | 501 "service unavailable" problem from the rate-repair endpoints | Confirm the host uses PostgreSQL Security Master, revision and ledger stores on the migrated database; no file-store fallback exists. |

Published terms are corrected through a new governed revision. This workflow does not delete repair
manifests, rewrite immutable evidence, reopen periods or reverse posted journals.

## Evidence and Handoff

Retain the batch link, source/evidence applicability, frozen roster/base versions and each item's
draft, workflow, impact and approval receipt. Record the actual partial/published outcomes and source
gaps for Accounting and Ledger. Store sanitized acceptance evidence through the normal deployment
process; a local mocked browser test or source documentation is not production acceptance.

## Review a listing file

1. Open Accounting → Security Master at `/workstation/accounting/security-master`. Expand
   **Import securities from CSV or JSON**. Preview the file and inspect **Needs review**.
   Source numbers refer to physical CSV lines or one-based JSON items. A malformed document
   or failed exchange-package control total stops the file. A malformed item in a readable
   bare JSON array leaves its valid neighbors available.
2. Select **Review new securities as a batch** for up to 500 eligible rows. Select a close
   workflow whose account, book, period and already-owned fund are correct. The service
   reads this scope without modifying the close. **Stage batch** revalidates the exact preview text.
   Keep the batch ID and compare the displayed SHA-256 of the UTF-8 text with the file
   you reviewed. A change, ambiguous claim, duplicate or blocking
   issue cannot enter the batch. Two creation advisories may remain visible for missing
   pricing source or accounting classification. Supply those before relying on the fund
   for valuation or posting. Other warnings require individual review.
3. Check the retained identifiers and expand a row to see its exact proposed terms. Enter
   the independent reviewer and a reason. Submit the drafts. Provide the review link to
   the assigned operator through the usual internal channel. The recipient must sign in
   separately and verify the account, book, period, file fingerprint and row details.
4. The reviewer records a reason and approves the submitted rows. Publication remains an
   explicit separate action. Actions apply across all rows in the indicated state. Show
   errors to identify changes and individual refusals. Reload if the review changed.
   A changed owner detected after approval still prevents creation at publication.
5. On an interruption, keep the original preview open. Reload the batch by ID. **Retry
   remaining rows** uses the same file, scope, maker and selected rows. An existing
   revision is reused. After a browser restart open the retained link to inspect completed
   work before preparing a new file containing any unstaged rows. Never use a second
   batch to resubmit the same pending revisions.

For a file with several new rows, **Stage drafts for individual review** opens the separate
staging action. Check the count before proceeding. This option rechecks all rows, including
those hidden by filters. Each staged creation needs a separate submission and approval.
No action on this page approves an amendment.

Both staging actions check pending creations across the full queue. A secondary identifier
can block a row even if its primary is new. A refusal can omit the conflicting draft ID when
the other proposal belongs to a fund or a batch. Ask a steward to check the pending claim
before retrying. Closing a draft releases its claim. A published listing still owns its
identifiers, so use the passport for any further edits.

## Duplicate identifiers, retirement and existing lots

Open **Review duplicate**. Verify both IDs, versions and the exact overlapping assignment.
For a shared secondary identifier, end the assignment on the incorrect record. A primary
identifier requires a replacement. Select **Replace** or open **Change identifier** on
the security. Supply the new value, Evidence Vault reference, reason and UTC change time.
A blank time selects the current time when the proposal is staged. The old assignment ends
when its replacement begins. For two records of the same instrument, select
the survivor only after checking asset class, currency, contract and holdings. A match on
class and currency alone does not establish that two instruments are identical.

An enabled alias can keep a ticker ambiguous even after an identifier ends. Use the alias ID
shown in the queue to correct its validity window with `POST /api/security-master/aliases/upsert`.
Retain the original security, alias kind, value, scope, provider and start date. Supply the
verified end date and correction reason. A new alias ID adds another assignment.

Stage the proposal with a reason and obtain independent approval. The conflict stays open
while both records still claim the identifier. Verify resolution after publication. An
ambiguous lookup remains unsafe to trade. For a provider field disagreement, choosing a
different value stages a draft. The case remains open through review. A disagreement
cannot be dismissed as a win for either provider. Detector-created duplicate and governed
field cases require individual review. Bulk resolution appears only for eligible legacy
cases. Refresh the queue after repairing several claims to reconcile them together.

If a new owner claims the replacement before approval, review the submitted proposal again.
If a collision or retirement prevents publication after approval, the approving reviewer can
select **Withdraw blocked change** in the review inbox. If the decision was recorded but the
revision still shows **Submitted**, the same reviewer can use **Withdraw change**. Record
the reason and confirm withdrawal. An unblocked approval can be retried. A change already
recorded on the canonical security must finish publication. Verify the other claim separately.

Retirements take effect when recorded or on the reviewed historical effective date. A
future date is refused. A governed restore adds a new assertion for a mistaken ordinary
retirement. It cannot undo a merge. Check the identifiers and enabled aliases before
restoring. A current or scheduled overlap with another active security blocks the restore.
Meridian checks ownership again at publication. If a new claim blocks an approved restore,
the approving reviewer can withdraw the unapplied proposal using the same inbox controls.
Correct the assignment and stage a new restore only after checking the ownership dates.

Keep existing lots under the original security and book. Use those keys for a sale,
factor paydown, capital return or predecessor relief. Rebuild a stale draft against the
current version. New acquisitions and newly issued successor lots require active
securities. A compatible survivor can provide valuation evidence without moving basis.

### Manual journal lines

Open the journal workbench at `/workstation/accounting/journal-entries`. Choose the line
before selecting a Security Master result.
Attach source evidence and run **Validate**. Both actions wait for the line edits to save.
If the save fails, check the retained draft before retrying the attachment. Submission requires
validation of the saved version. A security selection that differs from the line's instrument
dimension blocks approval and posting. Check the original evidence and reselect the correct
security on that line. Keep the ledger account key on a correction.

## Identity and dated cash flows

Run the EDGAR dry run before importing. Resolve contradictory ticker, CIK or class and series
claims with the issuer data steward. Check the existing issuer link before retrying. When a
ticker is reused, compare each dated window separately. The close of a current assignment must
leave earlier uses unchanged. No historical ownership is rewritten by the rollout.

Under **Full instrument terms**, expand **Terms provenance & schema**. Check the
security, version, currency and effective dates. A structured-credit pool may have
the economic class FixedIncome. Its instrument type and family still have to agree.
If the source remains withheld after a refresh, confirm the retained definition
before attributing the terms to a provider.

A valid-time structured projection can report `TermsCoverage`. A positive
`RowsBeforeFirstValidFrom` counts rows whose selection date predates the earliest retained
period. The calculation used the earliest available terms for those rows. Obtain prior evidence
before treating those projections as historical facts. A missing field on an older result means
coverage was unreported. Investigate blocked accrual gaps or overlaps, incompatible currency or
principal history and changes to maturity before re-running. Never add amounts across currencies
without an explicit conversion. For dated principal relief, check the factor effective on the
event date. A newer reported factor cannot establish earlier outstanding principal.

For a pool, open the security reference tab and select **Review or record factors**.
Confirm the effective date, source, evidence and factor. If the observation succeeded
and case creation failed, use **Recover review case**. Reposting the observation could
duplicate evidence. A quoted pool value needs a usable face and maturity. Forecasts
with declared conventions that would skip factor changes stop for review.

Daily discounted cash flow v3 uses closing values. Inspect `CashDueToday` separately
when matching a payment. The value excludes cash due on that date. Quoted price v4
uses dated pool factors and validates quote currency and contract units.

Retained receipts keep their captured versions. The revised schedule uses cash-flow
context v8 and new floating scenarios use v9. The reviewed accrual profile keeps v6.
Retained v7 floating scenarios replay under their original rules. Use a compatible
host to replay a version this host refuses. Convertibles and fixed-to-reset structures
without sufficient terms need separate analysis.

## Paper trading and broker checks

Check new paper orders against the master before changing a limit. Face quantities use
a percentage-of-par quote. Contracts use their recorded size. A USD 5,000 future with a
multiplier of 50 consumes USD 250,000 of order capacity. A limit of USD 100,000 refuses it.
Missing sizes, ambiguous claims, lookups that fail and non-USD settlements require review.
The simulator first checks a valid OCC symbol as a listed contract. An inactive or disputed
contract blocks the order. Only a missing OCC claim permits a ticker lookup. An unknown
symbol without a security ID retains the existing fallback where the identity gate allows
it. When the master is connected, an expired symbol cannot carry a supplied security ID
into the book. Confirm the current listing and submit a newly sized order.
If a resting order is rejected, review the report and current terms before resubmitting.

In the brokerage position review select **Check contract multipliers**. Compare any
differences to the broker's actual contract and market-value convention. The comparison
uses uniquely identified options and futures with usable quantity, mark and valuation
currency evidence. It uses the retained snapshot time. An excluded position has no
comparison result. Findings never amend the master or change an order limit.

## Treasury money market funds

A host using Security Master reads current fund terms from the master. A scheduled launch
or change enters Treasury on its effective date. Inactive funds remain available for review
and cannot be swept. Check the Treasury liquidity override separately from the sweep flag.
After a rebuild, verify the version in the rebuild checkpoint and review the fund again.
A host without a Treasury database keeps these checkpoints only until restart.

## Review one security change

1. Before staging an identity or provider change, confirm the affected fund. Under
   Institutional controls, keep that same fund on the proposal for impact review.
   Choosing another provider retains the source ranking, winning value and reason
   with the proposed change. Confirm the security IDs and stream versions in the inbox.
2. The original maker selects **Accounting workflow**, confirms the period and book for
   that fund, names an independent reviewer and selects **Submit for approval**. The
   selected close supplies accounting scope only. The security change receives its own
   review workflow under the revision ID. Keep both IDs in the handoff. Check that
   the close status and accounting approvals are unchanged.
3. The assigned reviewer opens the item, confirms the proposed action and effective
   window, inspects the retained impact evidence and records a rationale. After
   approval, check the approved evidence again and publish. Verify the resulting
   security version and resolution of any duplicate in the original provider scope.

Refreshing an impact preview clears the prior inspection. In the browser passport,
changing the economic date also clears it. Wait for the replacement receipt and
check its fund, security, date and revision before approving. If the refresh fails,
load the evidence again before continuing.

An older receipt may omit the fund field. The inbox can still show it. To complete
a recorded decision, the receipt must match the one retained with that revision or
repair batch. The server checks the fund on the linked revision. An unlinked older
receipt is read-only. If the revision itself has no named fund, refer it to the
accounting and reference-data owners.

Use the browser inbox to review and approve these changes. The existing Windows
passport editor keeps the accounting workflow ID after submission. An approval
sent with that ID will be refused. If the maker submitted from the Windows client,
open the same revision in the browser, verify the security and review workflow
IDs, and continue with the assigned reviewer. Leave the close unchanged.

If submission is interrupted, reopen the draft and retry with the same close, maker
and reviewer. A saved submission prevents discarding the draft. If the review shows
an approval while the revision still shows **Submitted**, reopen it in the inbox.
Inspect the original evidence and use **Complete recorded approval**. The original
reviewer remains on the decision. A missing receipt, changed owner, stale impact or
different workflow requires investigation. Do not create replacement evidence for an
already recorded decision.

Before upgrading a host, identify any legacy submitted revisions bound directly to
a close. Finish their review under the existing controls or escalate to the accounting
and reference-data owners. The new submission path cannot reuse a close as an approval
for a security change. Keep the original approval history intact.

## Governed publication and recovery

Coordinate deployment of all reviewed-write producers and Security Master change outbox claimants
using the same PostgreSQL authority. Drain old claimants before enabling new writers. Old claimants
can route a pending row prematurely. Do not roll a claimant back while pending decisions remain.
Apply Security Master migrations in ordinal order through 088. After the cash-flow
history and quote currency migrations (083 and 084), migrations 085 through 088 add
indexed claim lookups, retained provider decisions, file review evidence and withdrawal
reasons. Check the migration history before rollout. Leave applied scripts and checksums
unchanged.
Stop older writers before activating restores or governed imports. All readers must
understand the `SecurityRestored` event before the first restore. Pause import decisions
and publication if rollback to an older host is needed. Preserve the evidence tables.

The exception queue shows unprocessed changes, pending publication, undecided changes
and the age of the oldest undecided change. In the PostgreSQL workstation host the worker
claims up to 50 changes every 30 seconds. A failed claim can be retried after its five-minute
lease expires. Investigate stalled changes promptly, especially if any are older than a day.
Review a direct correction against affected closed periods. **Record review and close**
retains the decision. A review case never changes a closed journal by itself.

A governed canonical event can carry an approved revision ID. Its outbox row waits with
`pendingRevisionId` until publication records the reviewed decision on that exact security and
stream version. An overlay or a genuine no-op has no new canonical change to route. The recorded
decision conveys the review outcome. Accounting still controls the close and any restatement.

For a stuck publication, compare the approved revision, event metadata and change row. Re-enter
the existing publication workflow for the same revision after resolving the cause. If there is no
unique matching event, the row is already claimed without a decision, or the decisions disagree,
escalate to the publication and accounting owners with the retained evidence. Keep newer revisions
separate. A retry cannot reapply an approved edit after another writer restored its original value. Never clear the pending marker by hand or attach the decision to today's stream head.

## Coupon cash reconciliation

The shared workstation reconciliation preview can establish interest for a long fixed-rate bullet
bond with continuous economics from accrual start through payment, an unchanged face, an accepted
account holding on the calendar day before payment and a matching bond workflow schedule. An
identifier-only change can leave the economics unchanged. Retain each contributing version. The account, security, denomination, direction, dates and face must agree.
Multiple holdings lines must sum to the expected face. Separate positions cannot share a claim.

| Review signal | What to check |
| --- | --- |
| `SM_COUPON_SCHEDULE_UNAVAILABLE` | Confirm terms version, schedule model, cutoff, date range, unadjusted face and absence of forecasts or detached coupons. |
| `SM_COUPON_ENTITLEMENT_UNVERIFIED` | Inspect the dated custodian batch, face and exact security ID. A closing position alone cannot prove ownership on the payment date. |
| `SM_ACTUAL_CASH_UNAVAILABLE` | Check the covered account interval, synchronization evidence and classification. A raw code such as INT cannot override a conflicting typed activity. |
| `SM_ACTUAL_CASH_CURRENCY_MISMATCH` | Verify the reported denomination. The preview does not convert currencies. |
| `SM_PRINCIPAL_CASH_UNVERIFIED` | Inspect the separate redemption or paydown. Matching coupon income does not validate principal. |

Retain the security version, dated schedule, custody batch and cash coverage with the reconciliation.
Version 2 accrual input snapshots identify the position and calculation inputs. Compare like versions
and investigate differences before relying on prior results. The preview does not post a journal,
reopen a period, forecast a floating-rate reset or prove a detached entitlement.

## Related References

- [Security domain and evidence boundaries](../domain/security.md)
- [Governed reporting operations](governed-reporting-operations.md)
- [Terms-contract rollout](security-master-terms-contract-rollout.md)

### Inspect the identity behind a fund-scoped open lot

In the Security Master open-lot detail, inspect **Source reason**. A retained
security ID follows the lot across symbol changes. A lot carrying another ID is
excluded even if its symbol matches. For older lots without an ID, the
workbench compares the symbol with the selected security's identifiers, enabled aliases and display name.
That result is provisional when a ticker has been reused. The inspection reads
the retained run snapshot and does not assign an ID to the original lot.

A scoped lot can retain its recorded basis while unrealized P&L is unavailable.
Check whether the run retained a position for that account and whether its
symbol-level position includes a lot identified as another instrument.
If the snapshot also lacks an explicit short flag and a usable signed position,
the open-lot detail shows the direction as **Unknown**.
