# Investigate fund cash and pending settlement

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-14

## Operator workflow

1. In **Reporting → Report builder → Portfolio cuts**, search by name, kind or ID, or page through the returned cuts. The browser previously stopped at the first six. A retained report shows its reporting currency label and distinguishes a missing cash or settlement line from a line worth zero. The report builder currently assigns USD to retained cuts. That label alone cannot establish the currency of each source line.
2. On a retained fund cut, choose **Inspect current accounts**. Check the exact profile ID in the heading. The report can group profiles differing only by case. The account lookup uses the displayed spelling and the existing fund operations ID translation. A missing or inconsistent fund tag prevents the shortcut. A strategy run's cash cannot establish account settlement.
3. Read each currency separately. For example, USD cash of 120,450.25 from two of three accounts and pending settlement of 0.00 from one of three leave two settlement amounts unknown. A negative EUR amount remains in EUR. Do not add settlement to cash or infer a payable, spendable balance, borrowing capacity, FX value or ledger reconciliation.
4. **Inspect accounts** moves keyboard focus to the currency detail. Filter by account code, structure or source. **Missing cash or settlement** includes accounts without a snapshot. Filters never change totals. Check each snapshot ID, source, as-of date and UTC recording time. Follow up in the source system if coverage or timing is unsuitable.
5. **Back to currencies** restores focus to the selected currency. Escape closes the dialog and returns to the cut. **Refresh balances** discards the last result and reads again. A failed read hides balances. Retry after checking access or service availability. Closing or replacing the cut cancels an unfinished read. No filters or financial data are saved by this interaction.

## Scope and calculation

`GET /api/fund-accounts/treasury-evidence?fundProfileId=…` is a read-only, no-store projection. It requires workstation tenant and company scope, matching profile ownership and existing fund-account read permissions. A conflicting ownership binding on the translated account fund blocks the read. Existing policy overrides and inherited grants still apply. Reporting access alone is insufficient. An incomplete grant set cannot produce partial totals. Funds over 500 active accounts are rejected, never sampled. No live refresh, transfer or accounting operation occurs.

The account service supplies the latest snapshot per active account. PostgreSQL orders by as-of date then recording time descending, returning at most one row per account. Equal values of both keys have no guaranteed winner. Reads across accounts are sequential and can span updates. This is a current investigation independent of the retained report period. It cannot reconstruct the historical population or explain a historical variance by itself.

- Group balances by trimmed, upper-case observed currency. Use account base currency only to place an account with no observation. Withhold both totals for unspecified currency. Individual observations remain inspectable.
- Sum signed decimal amounts within currency and serialize them as invariant strings. Count each field separately against **all** accounts in the group. Each date range covers just the observations contributing that field. No age policy is applied.
- A genuine recorded zero counts. The brokerage sync projection currently writes a zero placeholder for settlement and dates its snapshot from the sync attempt. The treasury read excludes that placeholder from detail amounts, coverage, date range and totals. Revisit the source rule when the sync contract supports observed settlement. Stored snapshots remain unchanged.
- No schema or retained artifact migration is required. Older account summaries lacking a balance currency retain their legacy fallback. Current workspace projections identify missing observed currency explicitly.

## Synthetic review evidence

[Before](before.png) · [After](after.png) · [Currency investigation](treasury1366.png) · [Account detail](accounts.png)

Chromium mounted the reporting screen at the report builder route with synthetic data and intercepted HTTP responses. A second run forwarded the treasury GET to the ASP.NET handler on loopback using a synthetic administrator, file tenancy registry and in-memory account service. The browser exercise covered pagination, keyboard activation, missing observations, focus return, Escape and narrow layouts. A simulated 403 during refresh removed prior balances and retained keyboard focus through retry. PostgreSQL tests exercise storage separately. These checks do not establish Windows assistive technology behavior, WCAG conformance or a live institution's balance semantics.

Regression entry points are `reporting-cut-cash-basis.test.tsx`, `FundAccountEndpointAuthorizationTests`, `TreasuryCashBasisTests` and `PostgresFundAccountStoreTests`. Level 2 independent financial, access control and interaction review is required before merging.
