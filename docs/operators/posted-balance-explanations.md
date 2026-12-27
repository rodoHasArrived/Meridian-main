# Explain a Posted Balance Change

**Status:** draft operator procedure; independent human acceptance pending
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-09

## User objective and prerequisites

Determine which posted entries account for a change in an account's closing balance or
period activity, inspect their support, and retain what remains unresolved.

Use an authenticated operator with access to the exact ledger book and ledger reports.
The host must provide retained book ownership, accounting periods and immutable journals.
Choose one supported book, basis, functional currency and dimension scope, with a completed
prior period available. Live broker connections are not required for this workflow.

## Workflow

1. Open **Accounting → Trial balance** and choose the book and current period.
2. Open **Closing balances vs prior close**. Review the current/prior dates, basis, currency
   and active scope. For activity comparisons, use the existing **Vs prior period** panel
   in Ledger Explorer; activity and closing balances answer different questions.
3. Select **Explain change** on the account of interest. The explanation remains bound to
   the exact comparison population you selected.
4. Read the prior amount, recorded activity drivers, unclassified change, arithmetic
   residual and current amount. A net-zero unclassified amount still requires attention
   when the unclassified entry count is nonzero.
5. Inspect contributing entries and retained source identifiers. Open a journal to use its
   existing amount-proof workflow. A journal link opens the journal and its lines; the
   explanation also displays the precise entry identity to inspect. Amount proof evaluates current
   evidence; its evaluation time is separate from the comparison's retained knowledge cutoff.
   Use the return-to-comparison action to resume the same account, periods and cutoff. If the
   retained population changed, explicitly refresh before investigating the replacement result.
6. Resolve the stated investigation through the owning accounting/evidence workflow.
   This read-only view does not approve, post, alter or reclassify records.
7. Export the scoped JSON result when another reviewer needs the same arithmetic and source
   references. Keep its population hash and calculation version with the investigation.

Changing book, period, baseline, basis, cutoff or dimension scope withdraws the old selected
explanation. A response for a previous scope cannot replace the current selection.

Table CSV exports follow their labeled scope, including a selected driver. **Export analysis JSON**
always retains the complete admitted explanation, even while a driver filter is active.

The adjacent trial-balance detail labels its amount **Selected-period movement**. It excludes
opening balances and can differ from the cumulative closing balance in the comparison. A net
credit movement in an asset cash account describes a decrease; it does not mean the closing
cash balance is a payable. The direction follows the account's existing normal balance side.

## Interpretation

| What the view says | What it establishes |
| --- | --- |
| Arithmetic reconciled | The displayed components reconcile exactly to the compared amounts |
| Recorded activity classification | The journal retained that activity label; the view did not infer it |
| Unclassified entry | A contributing posting lacks an activity classification |
| Missing evidence reference | A contributing posting has no applicable retained source-reference pointer; a sibling amount's proof does not count |
| Independent verification not performed | This calculation has not independently verified the economics or its source artifacts |

A zero arithmetic residual does not show that an imported opening balance, economic event,
valuation, source statement or policy was correct. Inspect journal proof and unresolved
evidence before relying on that conclusion. The view describes booked amounts; it does not
relabel them as market values, available cash, projected obligations or investment advice.

## Synthetic worked investigation

All accounts, instruments and transactions below are synthetic. The book's functional currency
is USD, the account is debit-normal cash, and the selected prior closing balance is $100,000.
All entries belong to the same authorized book/account and supported comparison cutoff.

| Recorded movement | Cash effect | Retained classification |
| --- | ---: | --- |
| Coupon receipt | 2,500.00 | CouponReceived |
| Security sale settlement | 40,000.00 | SecuritySold |
| Security purchase settlement | (70,000.00) | SecurityPurchased |
| Custody fee | (150.00) | CustodyFee |
| Receipt pending investigation | 350.00 | Missing |

Independently calculated expectations:

- Classified change: `2,500 + 40,000 − 70,000 − 150 = −27,650`.
- Unclassified change: `350`.
- Total change: `−27,650 + 350 = −27,300`.
- Current closing cash: `100,000 − 27,300 = 72,700`.
- Arithmetic residual: `0`; unclassified entry count: `1`.

The result is arithmetically reconciled and remains incomplete because the $350 entry lacks
classification. Its absent source reference is a separate evidence gap. The useful conclusion
is that identified receipts, settlements and fees explain a $27,650 reduction, while $350
requires investigation. It is not a claim that all available cash, transactions outside the
book, or external bank statements have been verified.

The conventional workflow requires exporting the two populations, preserving account and
period scope, calculating normal-side contributions, matching source records and tracking
unresolved items. The integrated workflow performs these supported joins and calculations
and makes the precise inputs inspectable. No customer time saving or monetary benefit has
been measured; user comparison sessions remain an acceptance task.

## Recovery and unavailable states

| Condition | Response |
| --- | --- |
| Source population changed after comparison | Refresh the comparison and reselect the account; do not apply new evidence to old totals |
| Applicable support was retained or reviewed after the cutoff | Choose a supported later cutoff or investigate the dated evidence; the earlier explanation is unavailable |
| No compatible prior period | Choose a completed prior fiscal period in the same book |
| Unsupported dimension, basis, policy or currency | Resolve the incompatibility through the existing owning workflow |
| Source service unavailable | Retry after restoring retained-ledger access; an empty result is not a substitute |
| Unclassified or offsetting unresolved entries | Inspect every unresolved entry even if their net is zero |
| Evidence reference absent or unreviewed | Use journal proof/evidence review; a reference or recorded review label does not verify an artifact here |
| Access denied | Use the normal operator/account authorization process |

## Acceptance boundary

The first release slice supports the browser comparison and shared host response. It does
not add a WPF explanation panel, cross-book FX attribution, market-performance attribution,
natural-language financial advice or an external-source verification engine. Existing
accounting and execution controls remain the only action authority.

See the [domain contract](../domain/posted-balance-explanation.md) for formulas and status
semantics and the [dated product assessment](../product/reviews/financial-intelligence-opportunities-2026-12-09.md)
for validation evidence, hypotheses and proposed subsequent batches.
