# Feature completeness review: exercise notices — 2026-12-24

**Status:** dated review
**Owner:** core-team
**Reviewed:** 2026-12-24

**Reviewed baseline:** `origin/main` at `ba8e244aa3ee2b969318a77e806ec8cd06fe0303`.
**Method:** a comparison of mapped routes with browser, desktop, MCP and CLI callers, then source
tracing. Rows open in the [2026-12-22 review](feature-completeness-2026-12-22.md) were searched again.
Rows 1–6 were also run on a real host. The other rows are source verification only. No WPF screen was run.
Draft PR #4717, open the same day, covers recurring fee schedules. Its findings are not repeated here.

## Findings

| # | Capability | State at baseline | Completion | Effort |
| --- | --- | --- | --- | --- |
| 1 | Exercise notices (`/api/security-master/{id}/exercise-notices`) | **API-only, with a dead end.** The cash-flow workbench asked for an approved notice id that no client could create, approve or find | **Implemented here** | — |
| 2 | Finding a notice that needs a decision | **Missing.** Approval needs a second operator, and nothing told them | **Implemented here** | — |
| 3 | Notice windows (`/api/reference-data/bonds/{id}/exercise-notices`) | API-only | **Implemented here** | — |
| 4 | Refused cash-flow scenario | **Misleading.** A refusal removed the exercise selection, so the next preview silently left the exercise out | **Implemented here** | — |
| 5 | Knowledge cutoff default | **Wrong.** Local clock time was sent as UTC. West of UTC this hid records from the last few hours | **Implemented here** | — |
| 6 | Cash-flow direction column | **Misleading.** Showed `0` or `1` instead of Receive or Pay | **Implemented here** | — |
| 7 | Execution manual overrides | Browser functions exist with no caller | Create and clear actions with confirmation | S–M |
| 8 | Economic event coverage and duplicate source events | API-only reads of posted journals | Accounting audit panel | S–M |
| 9 | Vendor data entitlements, including expiry | API-only | Settings list with expiring entries first | S–M |
| 10 | Cash-flow source assignment (`.../cashflow-source`) | API-only, while an assigned source blocks the calculated preview | Show and change it beside the scenarios, after #4733 | M |
| 11 | OTC contracts, netting sets and margin calls | API-only; no list-all route | List routes, then a collateral view | L |
| 12 | Trading VaR, drawdown and buying power used | Fixed dashes from `WorkstationEndpoints.PositionValuation.cs` | Compute buying power; explain or remove the others | S–M |
| 13 | Service-level violations (`/api/sla/violations`) | No client | Data-quality panel | S |
| 14 | Resumable ingestion jobs (`/api/ingestion/jobs/resumable`) | API-only | List with resume in Data | M |
| 15 | Report-run restatement requests | API-only | Request and review from run detail | M |
| 16 | Preferred and convertible equity terms | API-only edits | Asset page editors | M |
| 17 | Research package export | API-only | Action in the export screen | S–M |
| 18 | External GL page scope | Provider, fund and book still cannot be chosen | Pickers | M |
| 19 | `IWalkForwardService` in WPF | Registered, never resolved | Use it in run detail or remove it | S |
| 20 | Access reviews | API-only, and intentionally left so: reviews are held in memory | Make durable before any screen | M |

## Ranking and selection

Ranked by value unlocked, completeness of the existing service, trust risk and effort:
1–6, then 8, 7, 9, 10, 12.

Rows 1–6 are one workflow. The store, the two-person rule and the verifier existed and were tested.
A record form alone would not have delivered it: the reviewer had no way to learn a notice was
waiting (row 2), and rows 4 and 5 would have dropped or refused an approved notice without a clear cause.

## What changed

- **Asset detail → Cash-flow scenarios → Exercise notices** lists the notice windows and retained
  notices, records a notice from its source document, and lets another operator approve or reject it.
  [Operator steps](../../operators/bond-workflows.md#record-and-use-an-exercise-notice).
- **Use in scenario** fills the exercise from the approved notice. The result names that notice, or says
  the notice is hypothetical.
- The operator inbox shows an undecided notice to operators who can decide it, and tells the recorder
  that another operator must act.
- **Retained terms** compares the price, date and notice period with the contract before anyone approves.
- A notice cannot be recorded before the date it was received.
- A damaged notice record is reported. It is never shown as an empty list.
- Deciding an unknown notice is refused at once. For a security with no notices it previously waited
  about five seconds and failed as a server error.

## Evidence

Synthetic data only. On the workstation host with PostgreSQL and two signed-in operators in Chromium:
one recorded a notice and was refused their own approval; after a host restart the other opened it from
the notification centre, approved it, and previewed 1,000 redeemed at 101 for 1,010; the run was retained.

## Limits

- The source document is not stored. Only its SHA-256 and reference are kept.
- An installation with one operator can record a notice but not approve it. This review did not relax that rule.
- Approval changes scenarios only. It does not change terms, forecasts, obligations or journals.
- Make-whole calls cannot use a retained notice; the verifier refuses them. By-lot redemptions cannot be
  previewed from this page.
- A notice can be recorded only for a call or put date that a preview returned.
- The desktop application has no equivalent page. Its inbox opens Security Master for these items.

## Next recommended batch

Rows 8 and 9: both are complete reads with no client. Row 7 follows as its own change, because it
affects order controls.
