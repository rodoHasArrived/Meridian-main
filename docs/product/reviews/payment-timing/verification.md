# Payment timing · verification record

## Supported task

Open an account's asset-liability analysis in the browser. Set the horizon, enter the liability profile and settled opening liquidity with minimum reserve, and optionally supply funding stresses. Choose **Analyze assets against liabilities** or open an existing compatible run. Under the native funding ladder inspect the run, holdings batch, profile version, account and book. Enter a positive payment in native minor units and a calendar date within the displayed period. Read the maximum, limiting scenario, first date with coverage through horizon and extra retained funding. Compare the dated retained funding and stress movements below. Investigate the first breach and verify bank cutoff, unrestricted ownership and actual settlement before considering any separate authorized action.

The new calculation uses the returned run only. Existing analysis creation retains its own run. Changing a payment does not rerun analysis, save proposals, alter holdings or book entries, approve trades, call a funding endpoint or move money. Reopen a run and reenter the same inputs for replay. This is a browser extension to an existing read model. No new endpoint, schema, migration, data feed, desktop parity, licensing change or alternative accounting policy.

## Contract and checks

The parent account-asset-liability-panel.tsx binds the payment view to account, book, currency and returned run. The browser's lib/alm-payment.ts consumes the exact decimal strings from the bond workflow and shared currencyMinorUnits, parseExactDecimal and exactDecimalText. AssetLiabilityEngine.Ladder provides end-of-day slack before funding and RetainedFunding provides cumulative injections. Opening minus reserve plus principal and interest less liabilities must match every base observation. Asset receipts on the analysis start are excluded by the engine. Overdue liabilities count at the start. Each stress uses its own signed effective movements, excluding documented removals and flows beyond the horizon. Calendar days with no movement carry the last balance. The method verifies each scenario separately and never adds their results.

For each path and proposed day d, let m be the minimum margin from d through the horizon. A payment P reduces every such close by P. Round the positive deficit max(0, P − m) upward to currency precision. The full-period requirement is the larger of that value and the original peak. Report their increase over the original peak. Existing deficits before d remain in the original peak. Without a negative minimum, round the smallest m across paths down to a whole minor unit for immediate capacity. The earliest feasible date is the latest across paths of the first close following the last failure, bounded below by d. A failing final close rules out full settlement. If a positive partial amount fits now, the deferred remainder fits on that common date because cumulative outflow then equals P. No probabilistic or causal claim follows.

The computation uses integer arithmetic at 28 decimal places. It checks ordered dates, running increments, required totals, movement reconciliation, scenario names, shared reserves and available identities. Missing retained evidence, unknown required amounts, unsupported older paths or a missing currency in any stress suppress the combined result. The parent run may lack valuation coverage while the contractual funding ladder is complete. The test uses only the latter. A declared opening is an assumption. Hashes are displayed identifiers, not cryptographic verification. Internally consistent stale snapshots, missing upstream obligations and omitted entire stresses cannot be detected from a response alone. No inference of credit, legal fungibility, consideration received, intraday execution, business-day availability, reinvestment, interest or payment feasibility after the horizon.

## Synthetic demonstration

Run the dashboard's Vitest filter alm-payment. The account panel test injects a synthetic analysis response, independent of any broker or live service. Account a, book b, January 1–7 2027, USD 100,000 opening, USD 10,000 reserve. A note returns 50,000 on day 2 and 30,000 on day 4. Payments of 70,000 and 20,000 fall on days 3 and 5. Delay both receipts two calendar days. The following independent hand calculation is in USD thousands, before external funding.

| Close | 1 | 2 | 3 | 4 | 5 | 6 | 7 |
|---|---|---|---|---|---|---|---|
| Base cash | 100 | 150 | 80 | 110 | 90 | 90 | 90 |
| Delayed cash | 100 | 100 | 30 | 80 | 60 | 90 | 90 |
| Base margin after paying 60 on day 1 | 30 | 80 | 10 | 40 | 20 | 20 | 20 |
| Delayed margin after paying 60 on day 1 | 30 | 30 | −40 | 10 | −10 | 20 | 20 |

Day 4 is a false recovery. Both paths end with 90 before the extra payment. The delayed path first requires 40 on day 3 if paid immediately. Alternatively 20 on day 1 leaves exactly 10 cash on day 3. The remaining 40 can leave on day 6, when total cash after both instalments is 30. A spreadsheet based only on ending balances misses both failed dates. This avoids copying ten retained observations, assuming the operator would otherwise transcribe both schedules. There is no measured time or financial saving.

## Validation and acceptance

The focused Vitest run passed 95 checks in eight files including the account panel, funding, alternatives and exact arithmetic. The new tests cover scope, movement omissions, fractional rounding, large amounts, invalid input, prior deficits, input changes and isolation. For seven proposed days and 101 payment sizes, an independent daily enumeration checks all 707 earliest-date outcomes and the applicable split boundaries. Workstation governance passed 13 tests, targeted ESLint passed, and a Chrome workstation smoke run passed with a separately started local Vite server after the Windows launcher failed. An additional Chrome check mounted the actual payment component with the synthetic fixture, entered 60000, verified the split and moved settlement to day 6 to verify 80000 capacity. These are synthetic checks. See the draft PR for the final build, generation and broader validation record.

A separate automated reviewer identified a lost positive trough that could leave peak funding unchanged. The final implementation checks all dated closes against signed movements and tests a dropped observation. The earlier unscoped portfolio prototype was discarded because the default holdings adapter requires account scope. No server edits from it remain.

Independent human review must confirm the end-of-day convention, effective dates, upward funding and downward capacity rounding, historical response compatibility, source coverage and whether a principal correctly distinguishes a prior breach from a new one. Require a reviewer to reproduce the hand table, reject the missing-observation fixture, inspect a retained run after switching accounts and verify no proposal writes. Hosted checks and separate authorization remain necessary before merge. No live operation, deployment or production acceptance is claimed.
