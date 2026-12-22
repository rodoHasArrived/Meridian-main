# Feature completeness review — 2026-12-21

**Reviewed baseline:** `origin/main` at `7c90d53f624c00023857db9645b233c74bbe3861`.
**Method:** the route wiring report (`build/scripts/docs/generate-ui-route-wiring-report.py`), then
source tracing of each candidate across the dashboard, WPF, shared UI services, CLI and MCP. The
scanner reports false positives where a client builds a path from a template, so a row below is
listed as having no client only after a path, route-constant and feature-name search. Unless stated,
findings are source verification, not runtime tests. No WPF screen was run.

Of 1,889 mapped routes, the browser calls 965, declares 104 without calling them, and does not
reference 820. Many of those are correct: they serve automation, administration, MCP or the desktop.

## Findings

| # | Capability | State at baseline | Completion | Effort |
| --- | --- | --- | --- | --- |
| 1 | Loan servicing: set-up, activation, drawdown, payment, journals, reconciliation | API-only. The browser named it desktop-owned; the desktop has only daily accrual and unapplied cash | **Implemented in this batch** | — |
| 2 | WPF Data Export page | **Misleading.** `DataExportViewModel` waited one second, added an invented file and size to history and reported success; database and webhook tests always succeeded; history started with two invented exports | **Implemented in the follow-up below** | — |
| 3 | OTC contracts, netting sets, margin calls (`/api/security-master/otc/*`) | API-only over real stores and exposure calculation; no list-all route for contracts or netting sets | List routes, then a collateral view | L |
| 4 | Fixed-asset register (`/api/ledger/fixed-assets`) | API-only. The browser shows the recurring journals it feeds but cannot register an asset | Register and list beside the recurring-journal queue | M |
| 5 | Statement transaction history (`.../statement-imports/transaction-history`) | API-only; JSON and CSV | Panel in statement import | S |
| 6 | Exercise notices (`/api/security-master/{id}/exercise-notices`) | API-only, while the cash-flow workbench asks for an approved notice id that no client can create or find | Notice list and decision on the asset page | M |
| 7 | Loan fees, collateral, PIK, write-offs, restructures, status transitions | API-only | **Implemented in the follow-up below** | — |
| 8 | Economic event coverage and source-event duplicates | API-only; real reads of posted journals | Accounting audit-integrity panel | S–M |
| 9 | Service-level status and violations (`/api/sla/*`) | API-only; the data-quality screen shows a freshness score instead | Data-quality panel | S |
| 10 | Fund account readiness and custodian positions | API-only | Brokerage review panel | S |
| 11 | Data entitlements list and expiry | API-only; the browser reads only derived applicability | Settings list | S–M |
| 12 | Trading `VaR`, drawdown and buying power | Hardcoded dashes from `WorkstationEndpoints.PositionValuation.cs`, shown on Trading | Compute buying power; remove or explain the others | S–M; VaR L |
| 13 | WPF archive verification schedule | UI-only: controls are not bound and cannot be saved | Bind to the maintenance schedule or remove | M |
| 14 | WPF notification preferences and sound | UI-only: shown but never saved or applied | Point to the working settings page | S |
| 15 | Alert dispatch and service-level evaluation | Test-only: not registered in the host | Register with a hosted evaluation loop | M |
| 16 | Compliance access reviews | API-only by design for now. Reviews are held in memory and a run can remove roles on a caller-supplied last-used date | Make durable and server-derived before any screen | M |
| 17 | Underlyings and preferred/convertible terms | API-only for edits; partial read-only display | Asset page editors | M |
| 18 | Money market fund liquidity | API-only; a simple classification | Asset page figure | S |
| 19 | Portfolio account activity exchange | API-only on `main`; open work covers it | None here | — |

Checked and already complete: operator triage actions, approval comments and reviewers, brokerage
performance, run trial balance as of a date, and paper-session cost analysis.

## Ranking and selection

Ranked by value unlocked, completeness of the existing service, trust risk and effort: 1, 2, 7, 4, 5, 6.

Item 1 was selected as one end-to-end workflow. The aggregate, persistence, retry identity, tenancy
checks, outbox and reconciliation existed and were tested, yet a new host had no way to create the
first loan without an API call, so the loan book, obligations and agenda screens stayed empty. Item 2
is the more serious trust problem and followed on the owner's instruction.

## What this batch changed

- The loan book sets up, activates, draws, accrues, pays, journals and reconciles a facility.
  [Operator steps](../../operators/reconciliation-operations.md#loan-servicing-from-the-loan-book).
- A payment is reviewed before it is recorded, through the payment command's own decision.
- Exposing the commands made three missing server rules matter, so they were added in both the
  database and in-memory services: a loan is activated once, a posted servicing journal keeps its
  first posting time, and an exception resolution needs a reason, names the signed-in operator and
  cannot be overwritten.

- Independent AI review found that servicing journals were requested under one key per loan, so the
  `loan.created` request suppressed every later one and no drawdown, accrual or payment was drafted.
  The journal request is now keyed by event.

## Follow-up

- **Data Export** now calls the shared export service and shows only what the host returned, including
  refusals. Database sync, webhooks and scheduled exports have no service behind them, so the page says
  so and offers no control. The local batch scheduler was not used for schedules: it copies files
  without applying data usage rights. Lean export opens its own page.
- **Loan actions**: fees, unapplied cash, collateral, PIK, status, restructures and write-offs. Status
  changes had no server rules, so a draft could become Active without an activation date and a loan
  could close while money was owed. Both services now refuse these, and blank or negative collateral.
- **Journal worker**: each outbox message retains the tenant that committed it, and the worker acts for
  that tenant only, so it now runs on strict hosts. Messages without a tenant are held, not guessed.

## Limits

- The Data Export page was not opened on Windows.
- The daily accrual worker is still withheld on strict hosts, because loans retain no tenant.
- Loan reads are not filtered by tenant; that predates this work.
- Journals suppressed before this fix are not created retrospectively.
- Projections are still not refreshed after each event, because a projection starts at its as-of date
  and would drop amounts already due. The screen reports an out-of-date projection instead.
- Desktop parity is not included; the
  [alignment plan](../../engineering/plans/wpf-web-ui-alignment-plan.md) lists the seams.
- The allocation is checked again just before recording, but the payment command does not itself
  refuse a changed servicing revision. A change in that interval is applied by the loan's rules.
- Retry identity lives in the open form. After leaving it, the bank reference is the safeguard.
- Loan reconciliation exceptions store one operator name and no separate resolver history.
