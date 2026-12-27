# Capital posting workpaper

**Owner:** Accounting and Ledger

Use the capital posting workpaper to trace an investor subscription or redemption from its submitted manual journal to the equity movement recorded in one authorized ledger book. Read the fund, book and currency before interpreting any amount.

## Trace a contribution

1. Open **Accounting → Capital Accounts → Review posting workpaper** and select the applicable entity-owned ledger book. If you arrived through an investor or account filter, use **Open book-wide capital accounts** first.
2. Find the submitted contribution. Inspect the draft identity, fund event, investor, capital account and denomination. An approved journal can still be pending posting.
3. After the authorized accounting workflow posts the entry, refresh the workpaper. Follow the same activity to the posted journal. Inspect the signed movement on the investor equity side of the entry. Counting both the cash debit and equity credit would double the amount of the contribution.
4. Compare posted activity with the scoped ledger amount. Review the individual rows and exceptions even when a currency subtotal has a zero difference. If an identity or currency cannot be established, investigate the retained journal and draft evidence before relying on the subtotal.

For example, a synthetic subscription of 12,500 in a USD book should appear once as USD 12,500 pending after submission. After posting, the same draft should contribute zero pending and USD 12,500 posted. The corresponding equity credit less debit should be USD 12,500. Refreshing the report should reproduce those values. The transition changes the accounting status of the contribution. It generates no investment return.

## Interpretation

The workpaper is a current read of retained drafts and posted entries. Pending capital is an accounting workflow amount. Confirm available cash separately through treasury and settlement evidence. A successful ledger tie verifies the supported capital movement inside the selected scope. It supplies neither an investor closing balance nor a fund valuation.

Both journal legs must evidence the same original denomination. For a foreign-currency redemption, a retained EUR 10,000 on each leg at USD 1.25 per EUR explains USD 12,500 of functional movement. The workpaper shows the signed EUR 10,000 redemption separately from USD subscriptions. The calculation accepts exact conversions; rounding, inconsistent rates and asymmetric entries require review.

The difference is observed posted equity less posted draft activity. An unmatched journal with independently evidenced investor equity can contribute to the ledger column and leave an exception. Refreshing reads the selected book again across its retained history. This procedure covers simple two-leg manual subscriptions and redemptions. Review capital calls, fees, distributions and correction chains in their owning workflows. Verify exceptions through the existing accounting workflow. The workpaper itself has no posting, adjustment or payment action.
