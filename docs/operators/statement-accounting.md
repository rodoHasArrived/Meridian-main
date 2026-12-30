---
title: Statement activity through journal approval
status: active
owner: core-team
reviewed: 2026-12-30
---

# Statement activity through journal approval

Use **Accounting → Journal entries → Review statement activity** or **Review classifications**
from period close. Select the fund profile, ledger book, fund account, entity and accounting
period. Verify the account and period above the activity before recording a decision.

For journal preparation, the ledger book must resolve to a single active organization in the
fund structure at the end of the period. Its base currency must match the book. Every proposed
line carries the verified fund, book and organization into the workbench and certified reports.
A change in ownership after preparation blocks posting or close. Review the effective dates in
the fund structure and the original reservation before continuing.

Ledger viewers can inspect and simulate. Ledger managers can review transactions, save rules
and prepare drafts. Rule approval, retirement and exclusion approval also require controller
or certification authority. The signed-in user supplies the actor. Rule authors cannot approve
their own revisions and exclusion requests require a different approver. Each change requires
a reason and supporting evidence ID.

## Check source coverage

The queue includes accepted batch activity and completed single-file statement imports using
`activity-classification-csv-v1`. Positions and cash balances support reconciliation separately.
Other single-file imports are counted outside classification. **Permanently include legacy
files for this period** adds all eligible retained files for this account and period, including
later arrivals. Retiring a rule leaves these obligations in place.

The accounting CSV uses the canonical statement columns plus a description. For example,

```csv
account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency,externalTransactionId,description
ACCT-42,,0,0,15.20,interest,2026-01-15,USD,TX-42,Credit interest January
ACCT-42,,0,0,-4.75,commission,2026-01-15,USD,TX-43,Broker cash commission
```

Keep provider transaction IDs stable, use signed amounts in the book currency and add
`securityId` for instrument activity. Use one provider event per row. A repeated provider ID
with agreeing evidence across single files contributes once. Conflicting revisions or repeats
within one file require source resolution. Accepted batch corrections take precedence over
the corresponding earlier files. A single-file row without a reliable identity stays in review.
A successful parse alone gives no authority to prepare a journal.

## Resolve possible duplicates

One transaction can arrive in an accepted batch and in a separate file, or in two files, under
different transaction IDs. Activity from different imports is marked **PossibleDuplicate** when
the signed amount, currency and date agree. A trade date also matches the other row's settlement
date. Rows with different instruments, and a dividend declaration and its receipt, never match.
Rows within one import are left to the import workflow's own review.

Neither row can be prepared, submitted or posted until every match is resolved. An existing
draft is held too if a matching file arrives later. Select the activity, enter a rationale and
evidence, then choose one:

- **Exclude as a copy** on the row to drop. It names the activity to keep, and a second reviewer
  must approve it. If the kept activity later changes or disappears, the copy needs a new review.
- **Both occurred** when the transactions are separate, such as two equal fees on one day. It
  covers only the matches shown. A later import or a corrected revision asks again.

The ordinary **Request exclusion** does not release a match, because the excluded row may have
been booked by another workflow. Activity that is already posted keeps its status, but its
matches stay listed. If both copies were posted, reverse one in the workbench first. The check
covers one account and accounting period. It does not see copies dated in different periods or
imports that are outside classification.

## Review activity

Select an activity to see the source, revision and decision. Use **Record treatment** for
an explicit classification. A rejection keeps the item open. Use **Request exclusion** with
evidence of the other accounting workflow or why the row has no posting effect. A controller
must verify that exact revision. Changed source economics invalidate earlier decisions.

| Treatment | Evidence and accounting effect |
| --- | --- |
| Interest credited | A positive cash interest item debits cash and credits interest income. |
| Commission or withholding tax paid | A negative cash item credits cash. Identify an outstanding matching accrual to debit the payable. With no earlier charge or outstanding payable, the debit is an expense. |
| Dividend declaration | Supply the symbol, security ID and a position run with a verified snapshot from before the ex-date begins to trade. The corporate-action calculation must agree with the declaration. The journal recognizes a receivable and income. |
| Dividend receipt | Require the posted declaration and an exact settlement. Cash and any related withholding clear the receivable together. |
| Internal transfer | Review both sides in the same book, entity and period. Pair opposite signed amounts on the same date and currency using the other account and event IDs. Prepare from the outflow. One journal moves cash and reserves both legs atomically. |
| Stock borrow fee or payment in lieu | Specify the open short lot, quantity, dates and lender evidence. Fees use the reference price, annual rate and 360 or 365 day basis over the interval excluding the end date. A payment in lieu uses the dividend per unit on the end date. Both debit expense and credit cash. |

The accounting profile recognizes `interest`, `commission`, `withholding-tax`,
`dividend-declaration`, `dividend-receipt`, `transfer`, `borrow-fee` and `payment-in-lieu`.
Post purchases and sales in [Purchases and sales](./statement-trades.md). They stay listed here, and
block the close, until they are posted there, matched to a broker order or excluded. Keep linked
settlement, bank cases, reversals, FX and adjustments in their originating workflows. A rule cannot override missing evidence, unsupported currency precision, a sign
conflict, an ambiguous chart path or a prior posting.

For posted purchases and sales, check **Posted tax lots** or **Broker lot evidence**. Follow **Posted journal**
links to the entries for this scope. Expand the lot record IDs to trace a statement purchase or disposal.
A matching order can have separate journals for the fill and charges. Verify a second commission on the
trade or settlement date before approving it. Resolve a missing receipt or a disputed gain in the source
workflow. This screen cannot post a trade again.

## Reuse reviewed decisions

In **Rules**, choose the institution, provider transaction type, cash direction, currency,
exact description or prefix of at least four characters, accounting treatment, priority and
effective dates. Optional security and policy IDs narrow the match. Simulate before saving.
Simulation compares the current population, including protected decisions, and shows projected
debits and credits, conflicts and blockers. It writes nothing.

Approval replays the latest explicit treatment for each distinct matching economic event in the
account history. At least 20 matches and a 95% Wilson lower confidence bound of 0.95 on precision
are required. For example, 20 correct observations out of 20 fall short. Approve only the latest
saved revision. Higher priority orders agreeing rules. Overlapping rules with contradictory
treatments require resolution. A new approved revision ends the earlier revision's applicability
at its start date. Retirement is effective from the chosen date. **History** retains authors,
reviewers, command references, supporting evidence and journal links.

## Prepare, recover and close

1. Select up to 25 distinct events. Use **Preview selected** to verify signed source amounts,
   accounts, chart paths and balanced totals. Each eligible event must have an active primary
   book, active chart, current policy and complete evidence.
2. Use **Prepare eligible drafts**. Check each outcome. An ineligible event can remain blocked
   while eligible events proceed. **Open workbench** opens the retained draft. Independent
   submission, approval and posting follow the journal workbench's existing controls.
3. After a lost response use **Retry same command**. A reservation can survive a workbench
   interruption. Refresh and prepare the reserved event again to resume under its original
   identity. A changed version or source requires a fresh review. The service verifies the
   reservation, source, policy, chart and lines again at forward workbench transitions.
4. Keep the original evidence intact. Reject an incorrect draft. For a posted error, complete
   the governed reversal or rebook in the workbench before requesting exclusion with the
   correction's evidence. A second journal cannot claim the same event.
5. Return to close and refresh evidence. Every covered event needs a verified posted journal
   or an independently approved exclusion. A pending, rejected or missing draft, source gap
   or changed revision blocks completion. A host must establish that no required population
   exists to omit this check. Unavailable configured stores, invalid ownership and unknown
   coverage prevent readiness.

## Deployment and verification

Apply ledger migration `V_ledger_102__statement_accounting_decisions.sql` through the normal
PostgreSQL migration workflow. The append-only history and unique event claims share the
ledger database. Keep retained statement artifacts, completion checkpoints and manual
workbench evidence available after restart. The API reads `/api/ledger/statement-accounting`,
previews with `POST /api/ledger/statement-accounting/simulate` and accepts versioned changes
at `POST /api/ledger/statement-accounting/commands`. These routes prepare drafts only.

Verify with `StatementAccountingWorkflowTests`, including a disposable PostgreSQL database for
the restart and posting test, and the browser test `statement-accounting-panel.test.tsx`. `ClassificationDuplicateTests` covers possible
duplicates.
