# Feature completeness review — 2026-12-22

**Status:** dated review
**Owner:** core-team
**Reviewed:** 2026-12-22

**Reviewed baseline:** `origin/main` at `d762cf7e969cba628bbc57b4d12ae2ede56e20ee`.
**Method:** the retained route wiring report, then a search for each path, route constant and feature
name across the dashboard, WPF, shared UI services and MCP. Unless stated, a row is source
verification, not a runtime test. No WPF screen was run. Draft PR #4573 is separate open work on
direct lending and desktop Data Export; its findings are not repeated here.

## Findings

| # | Capability | State at baseline | Completion | Effort |
| --- | --- | --- | --- | --- |
| 1 | Trial-balance file exchange (`/api/accounting-system/trial-balance-files/*`) | API-only. Preview, token-bound acceptance, receipts and export were complete and tested; nothing called them | **Implemented here** | — |
| 2 | Account pairings for that file | **Partially implemented.** Certified pairings were ignored for period-activity files, so every account with its own code was a break | **Implemented here** | — |
| 3 | Comparison when a paired account is absent from a file | **Broken.** The read failed with an unhandled error, for example in the first month an account had no balance | **Implemented here** | — |
| 4 | External GL page without a QuickBooks connection | **Misleading.** Built-in sample balances were titled "Imported QuickBooks evidence" and "Read-only import ready", under a "broker statement" heading | **Implemented here** | — |
| 5 | How an accepted file was read | Receipts kept only a hash of the column map and fiscal-year choices, so a reviewer could not see them | **Implemented here** | — |
| 6 | Refresh on the External GL page | Retains the sample ledger as the latest import when QuickBooks is not connected | Do not persist sample imports | S |
| 7 | External GL page scope | Always compares the default fund with QuickBooks or the sample. Connected Xero and NetSuite cannot be selected | Provider, fund and book pickers | M |
| 8 | Fixed-asset register (`/api/ledger/fixed-assets`) | Was API-only, and the depreciation schedule that reads it was also API-only | **Implemented after this review** with its depreciation schedule: [Fixed assets](../../operators/fixed-assets.md) | — |
| 9 | Recurring journal schedules and restore (`.../recurring/schedules`) | Depreciation and fixed accruals have pages. Other calculated kinds (fees, FX revaluation, bond accrual) and restore are API-only | Schedule form for the remaining kinds | M |
| 10 | Economic event coverage and duplicate source events | API-only reads of posted journals | Accounting audit panel | S–M |
| 11 | Statement transaction history | API-only; JSON and CSV | Panel in statement import | S |
| 12 | Exercise notices | API-only; no client can create or decide one | Asset page list and decision | M |
| 13 | OTC contracts, netting sets and margin calls | API-only over real stores; no list-all route | List routes, then a collateral view | L |
| 14 | Execution manual overrides | Browser functions exist with no caller; Trading lists active overrides only | Create and clear actions with confirmation | S–M |
| 15 | Trading `VaR`, drawdown and buying power used | Fixed dashes from `WorkstationEndpoints.PositionValuation.cs` | Compute buying power; explain or remove the others | S–M |
| 16 | Servicer statement import | WPF points users to the endpoints | Desktop or browser import | M |
| 17 | Service-level violations and per-symbol status (`/api/sla/*`) | No client; the desktop reads only the overall status | Data-quality panel | S |
| 18 | Vendor data entitlements, including expiry | API-only | Settings list | S–M |
| 19 | Fund capital allocation, dealing and restatement previews | API-only previews | Capital accounts actions, on top of the unit register merged in #4570 | M |
| 20 | Ownership links between fund-structure nodes | API-only for create, expire and replace | Entity setup actions | M |
| 21 | `IWalkForwardService` in WPF | Registered, never resolved | Use it in run detail or remove it | S |
| 22 | Access reviews | API-only, and intentionally left so: reviews are held in memory | Make durable before any screen | M |

## Ranking and selection

Ranked by value unlocked, completeness of the existing service, trust risk and effort:
1–5, then 8–9, 7, 10, 14, 12.

Rows 1–5 were selected as one workflow. Adding a screen alone would not have delivered it: a real
general ledger has its own account codes, so without rows 2 and 3 the first comparison would list
every account as a break and a later month could fail outright. Row 4 is on the page that leads there.

## What changed

- **Accounting → Trial balance file** takes a CSV from any general ledger through preview, acceptance,
  comparison, account pairing and retained receipts, and exports Meridian's own trial balance.
  [Operator steps](../../operators/external-gl-providers.md#in-the-workstation).
- Certified pairings apply to both balance scopes, and an absent paired account is a reported difference.
- The comparison names the mapping it used, and an unusable mapping returns `409` with the reason.
- Receipts keep the column map, fiscal-year start and retained-earnings account.
- The External GL page labels sample figures as sample figures and links to the file workflow.

## Limits

- Pairings are one to one. Several Meridian accounts cannot be combined against one external account.
- The file must state account types and an ISO as-of date. Many vendor exports need a column added.
- The comparison is recomputed on each read and is not itself retained; the file and pairings are.
- The desktop application has no equivalent page. See the
  [alignment plan](../../engineering/plans/wpf-web-ui-alignment-plan.md).

## Next recommended batch

Rows 8 and 9 were recommended together. Row 8 and depreciation schedules are now implemented. The
remaining kinds in row 9 come next, then row 7.
