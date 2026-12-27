# Feature completeness review — 2026-12-24

**Status:** dated review
**Owner:** core-team
**Reviewed:** 2026-12-24

**Reviewed baseline:** `origin/main` at `1e3aca0561be78b21a8f50933e593fd3fb36e3ca`.
**Method:** the retained route wiring report and the open rows of the
[previous review](feature-completeness-2026-12-22.md), checked again by searching for each path, route
constant and feature name in the dashboard, WPF, shared UI services and MCP. Rows 1–5 were traced through
the services, stores and runner and then run on a real host. Other rows are source verification only. No
WPF screen was run.

## Findings

| # | Capability | State at baseline | Completion | Effort |
| --- | --- | --- | --- | --- |
| 1 | Management fee, performance fee and expense schedules | **API-only.** The calculations, runner, approval and close checks were complete and tested, but a schedule needed a hand-written API request | **Implemented here** | — |
| 2 | Preview of a calculated fee | **Missing.** The first figure appeared only after a schedule was retained and run | **Implemented here** | — |
| 3 | Ending a schedule or changing its terms | **Broken ending.** The documented way, a new version, marked every earlier run `DefinitionChanged`. That blocks the close check for its period and stops posted journals from being reversed | **Implemented here** | — |
| 4 | First accrual day | **Partial.** The first run always accrued from the period start, so a mid-period start or a continuation could charge days twice | **Implemented here** | — |
| 5 | Two schedules of one fee | **Unguarded.** Nothing refused schedules that charge the same days, or waited for the earlier one's last journal | **Implemented here** | — |
| 6 | Bond accrual and bond coupon schedules | API-only. Each needs a security, position and tax lot | Start from the holding, not a blank form | M |
| 7 | FX revaluation schedule | API-only, and it has nothing to revalue: no production path posts a foreign-currency leg | Wait for `W12-BOOK-001`; do not add a page | — |
| 8 | Restore of retained recurring definitions | API-only, while the queue tells the user to restore them | Action on the recurring queue | S |
| 9 | Monthly fee schedules (`.../monthly-schedules`) | API-only, with typed-in net asset values. Overlaps row 1 | Retire once no host uses it | S–M |
| 10 | Ending an accrual or depreciation schedule | Not possible after it is retained | Offer the end action added here | S |
| 11 | External GL page scope | Compares the default fund with QuickBooks or the sample only | Provider, fund and book pickers | M |
| 12 | Exercise notices | API-only; no client can create or decide one | Asset page list and decision | M |
| 13 | OTC contracts, netting sets and margin calls | API-only over real stores; no list-all route | List routes, then a collateral view | L |
| 14 | Execution manual overrides | Browser functions exist with no caller | Create and clear actions with confirmation | S–M |
| 15 | Trading `VaR`, drawdown and buying power used | Fixed dashes from `WorkstationEndpoints.PositionValuation.cs` | Compute buying power; explain or remove the others | S–M |
| 16 | Servicer statement import | API-only | Browser import beside the loan book | M |
| 17 | Service-level violations and per-symbol status | API-only | Data-quality panel | S |
| 18 | Capital allocation, dealing and restatement previews | API-only previews | Capital accounts actions | M |
| 19 | Ownership links between fund-structure nodes | API-only | Entity setup actions | M |
| 20 | `IWalkForwardService` in WPF | Registered, never resolved | Use it in run detail or remove it | S |

## Ranking and selection

Ranked by value unlocked, completeness of the existing service, trust risk and effort: 1–5, then 10 with 8,
11, 14, 12, 6.

Rows 1–5 were selected as one workflow. A form alone would not have been safe. Fees change, and without rows
3–5 the first change of terms would have blocked a close or charged days twice.

## What changed

- **Accounting → Fund fees** schedules a charge, previews it with the runner's own calculation, retains
  exactly what was reviewed, drafts due runs and links each to its journal.
  [Operator steps](../../operators/fund-fees.md).
- A schedule can be ended with a reason. Its definition does not change, so posted runs stay valid and
  reversible. New terms continue from the next day.
- Schedules of the same fee cannot overlap, and uncharged days between them are named.
- A preview shows no figure for a run it cannot calculate, and marks one that can still change as an estimate.

## Evidence

A synthetic fund was run on the real host with strict tenant enforcement and a local PostgreSQL ledger,
driven in Chromium. A 2% fee on 10,000,000 drafted 16,438.36 for November (30/365). It was approved and posted
by two users. The host was restarted, the schedule ended, and a 1% schedule continued from 1 December,
measured on 9,983,561.64 after the posted fee: 8,479.19 (31/365). The November journal could still be
reversed after its schedule had ended.

## Limits

- Runs are monthly or less often. High-water marks are for the whole fund and advance by themselves only on a schedule set to crystallize.
- Once any schedule is ended, a build without this change cannot read the recurring journal store.
- The monthly fee schedules in row 9 can still be created later through the API, without an overlap check.
- There is no desktop page. See the
  [alignment plan](../../engineering/plans/wpf-web-ui-alignment-plan.md).

## Next recommended batch

Rows 10 and 8 together: end and restore actions for every recurring schedule, using what was added here. Then
row 11.
