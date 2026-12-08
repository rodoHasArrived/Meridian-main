# Product Plans

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-11-01

Home for product delivery plans and prioritization inputs: wave close-out plans, priority slates,
remediation plans, and next-work determinations. This collection is registered in the single
[Plans and Blueprints Register](../../engineering/blueprints/README.md#working-plans). These are
planning inputs, not status sources: live roadmap status stays in the
[roadmap registry](../../roadmap/README.md), and the
[Implementation and Readiness Tracker](../implementation-todo-list.md) remains the P0 release gate.

## Next-Work Determinations

**These are dated snapshots, not live status.** The roadmap registry
([`docs/roadmap/README.md`](../../roadmap/README.md) plus `docs/roadmap/data/*.yml`) and CI are the
live truth. Do not create a new determination report for a small change; write one only when a
release or planning decision needs a dated snapshot. Each report's body is preserved unchanged for
the historical record.

This section owns the latest prioritization pointer. Other indexes link here instead of repeating
which dated determination is latest. A determination ranks work; it does not change roadmap status
or certify a release. A verification record is not a determination: it closes a single open question
with retained evidence and carries no ranking.

| Plan | Purpose | Status |
|---|---|---|
| [What To Work On Next (2026-11-01)](next-work-determination-2026-11-01.md) | Prioritization input: `rc.2` bar still not met; `Production Certification` no longer runs on `main` pushes, so the precondition must be dispatched; delivery-system backlog largely closed and the product lane is next. Opens on a `main` head red from generated-doc drift that #3354 repaired the same day. | Latest dated snapshot |
| [What To Work On Next (2026-10-25)](https://github.com/rodoHasArrived/Meridian-main/blob/f988a9cd/docs/product/plans/next-work-determination-2026-10-25.md) | Prioritization input: `rc.2` bar not met; pins `zod` to clear the dashboard advisory. Superseded by 2026-11-01; removed from the tree 2026-12-08. | Historical snapshot |
| [What To Work On Next (2026-10-27)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-27.md) | Prioritization input: the `rc.2` bar is not met (untagged, signing secrets unrefused) although its engineering half is green on `main`. | Historical snapshot |
| [What To Work On Next (2026-10-24)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-24.md) | Prioritization input: `rc.1` exists; finds it uncertifiable and names the `rc.2` blockers. | Historical snapshot |
| [What To Work On Next (2026-10-20)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-20.md) | Prioritization input: CI-green bar met, so the RC tag has a target; records W9 close-out drift. | Historical snapshot |
| [What To Work On Next (2026-10-16)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-16.md) | Carries the unmerged 2026-10-15 ranking forward and adds delivery-system findings. | Historical snapshot |
| [Certification Unblock Verification (2026-10-12)](certification-unblock-verification-2026-10-12.md) | Verification record: #3133 clears the `GHSA-vfj7-8cjw-p6xm` blocker; no ranking. | Historical snapshot |
| [What To Work On Next (2026-10-05)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-05.md) | Prioritization input carried forward by later determinations; the 2026-10-10 draft (#3132) was closed unmerged. | Historical snapshot |
| [What To Work On Next (2026-10-04)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-04.md) | Prioritization input, superseded by 2026-10-05. | Historical snapshot |
| [What To Work On Next (2026-10-02)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-10-02.md) | Prioritization input, superseded by 2026-10-05. | Historical snapshot |
| [What To Work On Next (2026-09-27)](next-work-determination-2026-09-27.md) | Prioritization input, superseded by 2026-10-05; kept in place because `program-state.yml` and the readiness tracker cite it. | Historical snapshot |

## Delivery Plans and Slates

The external financial connectivity reviews that used to live here moved to [`../reviews/financial-connectivity/`](../reviews/financial-connectivity/); the links below point there.

| Plan | Purpose |
|---|---|
| [External financial connectivity review: the order terms a broker connection accepts](../reviews/financial-connectivity/financial-connectivity-review-2026-12-07-broker-order-terms.md) | Orders outside a brokerage gateway's declared order types, time in force, session, fractional or short-sale terms refused before dispatch; declared terms in preview and on the order ticket; ranked follow-ups |
| [External financial connectivity review: public reference-rate publishers](../reviews/financial-connectivity/financial-connectivity-review-2026-12-07-reference-rates.md) | New York Fed rate fixings and ECB exchange fixings as credential-free sources, loan index fixings compared with and recorded from the publisher, FX rate-set quotes filled from a dated reference fixing; ranked follow-ups |
| [External financial connectivity review: what a connection can do](../reviews/financial-connectivity/financial-connectivity-review-2026-12-07.md) | One capability rule for router and operator report, order execution refused on read-only connections, unsupported REST paging refused; ranked follow-ups |
| [External financial connectivity review: transfers between accounts](../reviews/financial-connectivity/financial-connectivity-review-2026-12-06-cash-in-transit.md) | Cash in transit between a fund's own accounts, loan identification on servicer statements, and the opportunities ranked behind them |
| [External financial connectivity review: treasury cash basis](../reviews/financial-connectivity/financial-connectivity-review-2026-12-06.md) | Per-currency external cash, unobserved accounts and reported pending settlement; ranked follow-ups |
| [External financial connectivity review](../reviews/financial-connectivity/financial-connectivity-review-2026-12-05.md) | Account-scoped statement intake, ranked integration opportunities and financial review questions |
| [2026-08 W9 Close-Out Delivery Plan](w9-close-out-delivery-plan-2026-08.md) | Sequence for the W9 close-out rows (`DEC-W9-CLOSEOUT-001`) |
| [2026-07 First-Order Improvement Slate](product-roadmap-priorities-2026-07.md) | Ranked W9 priority rationale (`DEC-PRIORITY-SLATE-001`) |
| [2026-07 Depth Slate](w10-depth-slate-2026-07.md) | W10 rationale for deepening existing functionality (`DEC-DEPTH-SLATE-001`) |
| [Adversarial Review 2026-08 Remediation Plan](adversarial-review-2026-08-remediation-plan.md) | Every 2026-08 review finding as a tracked, code-ready todo |
| [Production-Readiness Backlog (2026-08)](production-readiness-backlog-2026-08.md) | Ten-item production-readiness ordering |

When a newer determination or slate supersedes one of these, update this index. Archive the old
file under [`archive/docs/plans/`](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/README.md) once active evidence
references no longer require its path; otherwise label it superseded and explain why it remains.
Update the register when a document is added, moved, or retired.
