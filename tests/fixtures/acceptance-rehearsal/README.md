# Acceptance rehearsal scenarios

Scenarios in `scenarios/` are run by `tests/Meridian.Rehearsal.Tests` against a PostgreSQL-backed
in-process host (`W9-REHEARSAL-012`; design in
`docs/engineering/blueprints/acceptance-rehearsal-runner-blueprint.md`). Each run writes an evidence
bundle. All data is synthetic, and a passing run is evidence for an owner's acceptance decision, not
acceptance itself.

A checkpoint's `covers` entry means the checkpoint supports part or all of that exit criterion. It
does not mean the criterion is fully shown; the limits are listed per scenario below.

## `ic-two-entity-month`

A management company lends to an operating vehicle under two loans and charges it a management fee.
Agreements take effect on 2026-01-01 on a monthly schedule with the `WEEKENDS` calendar, in USD.

### Expected amounts, checked by hand

Amounts are rounded once, half away from zero, to two decimal places.

| Figure | Calculation | Expected |
|---|---|---|
| Floating loan, January interest | 500,000 × (0.0425 + 125 bps) × 31/360 = 2,368.0555… | `2368.06` |
| Compounding loan, January interest | 1,000,000 × 0.05 × 31/360 = 4,305.5555… | `4305.56` |
| Compounding loan, February interest | (1,000,000 + 4,305.56) × 0.05 × 28/360 = 3,905.6327… | `3905.63` |
| Management fee, January | 120,000 × 31/365 = 10,191.7808… | `10191.78` |

The floating loan declares a two-business-day fixing lag, so the January period uses the fixing of
2025-12-30 (1 January 2026 is a Thursday). The floating rate asserted on the slice is `0.0550`.

### Who does what

Two actors, `preparer` and `reviewer`, hold the same permissions. Maker-checker is enforced by the
product on the actor's name. The scenario shows that by having `preparer` try to approve their own
agreement, rate fixing, schedule and journal, and expecting each refusal.

### Steps that do not use a route

Seven of the 149 steps are service steps, because the product has no route for the work:

- `tenancy.bindFundProfile` (2 steps) binds a fund profile to the tenant and company. The product
  does this inside onboarding routes that are outside this flow.
- `intercompany.deliverProposals` (5 steps) runs one delivery pass. The product runs it from a
  background worker on a 20-second timer; the rehearsal host runs no background workers.

Every other step, including evidence-vault intake, agreement review, principal drawdowns and all
posting, goes through the shared HTTP routes.

### What the scenario does not show

- No browser or WPF surface is driven, so the UI criteria (`ICACCRUAL` 6, `ICFLOAT` 6, `ICCOMPOUND`
  5, `ICSCHEDULE` 5, `ICFEE` 6) are not covered.
- No mid-period rate reset or amendment, no cross-currency loan, and no fixed-rate simple loan
  (`ICACCRUAL` 2 and 5, `ICFLOAT` 5, `ICCOMPOUND` 4).
- No missing fixing, changed fixing, edited draft lines, retired profile revision, schedule
  rejection or refused schedule period. Criteria that mention those are supported only for the
  path the scenario takes.
- The borrower's counterpart drafts for the two principal drawdowns are delivered and left in
  review.
