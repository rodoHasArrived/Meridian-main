# Workstation Review Step and Consolidation Plan (2026-11-30)

> **Status:** In progress (Phase 0 slices landed 2026-11-30 and 2026-12-01) · **Created:** 2026-11-30 ·
> **Owner lane:** Workstation Shell and UX
> **Builds on:** [Browser Workstation UX Implementation (2026-11)](browser-workstation-ux-roadmap-2026-11.md)
> and [Browser Workstation UX Consolidation Plan](workstation-ux-consolidation-plan-2026-11.md).
> **WPF:** the review step consumes shared server contracts (`RiskEscalationDto`, the execution
> order preview), so the desktop lane can adopt it without a forked state (`W8-WPF-PARITY-001`).

## Proposals

| # | Proposal | Core change |
|---|---|---|
| 1 | One review step for every consequential action | Subject and scope, server-computed consequence, required rationale, the real actor and the approver-separation result, then a receipt |
| 2 | One case inspector that explains the difference | Merge the two inspectors; the basis reads from the evidence view instead of "Basis: Not recorded"; the side-by-side comparison moves inside the case |
| 3 | The instrument as a hub | Palette symbol hits open the instrument dossier (not only Live Quotes); the dossier gains orders, fills, quotes and alerts; dossier page plus a small side panel (recommended of three directions) |
| 4 | One way to display amounts | Retire the second `formatMoney`, the silent USD default, zero shown as "—" and report proof amounts held as plain numbers, using the existing ratchet tests plus a codemod; add "Show rows" on headline figures |
| 5 | Investigations that survive interruption | One URL convention for sub-views (today three), queue selection in the URL, saved layouts synced instead of browser-only, then a small investigations pilot in Reconciliation |
| 6 | Bulk results you can act on | Linked per-record outcomes with "Select failed" and "Retry failed" (always through a fresh dry run); one keyboard model across the four queues |
| 7 | Shared base for overlays and loading states, plus Windows checks | One overlay and loading primitive; evidence at 125%/150% scaling, 200% zoom, NVDA and Narrator, which no evidence has covered yet |

Findings for proposals 2–7 come from the 2026-11-30 review and are not re-verified by the Phase 0
change, except the duplicate money formatter: `formatMoney` exists in both `src/lib/format.ts` and
`src/components/accounting/money.ts`.

## The review step (proposal 1)

Every consequential action presents the same five parts, in this order:

1. **Subject and scope** — what is acted on, under which fund account or scope, who asked.
2. **Consequence** — computed by the server, never inferred by the browser, with an expiry where
   the server gives one. Acknowledgement binds to that specific consequence (its fingerprint).
3. **Rationale** — required where the server records one.
4. **Actor and separation** — the identity the server resolves for this session and the server's
   approver-separation result, shown before the operator writes a rationale.
5. **Receipt** — built from the server's response (decider, time, rationale, outcome, ids), kept on
   screen after the item leaves the queue.

## Phased roadmap

### Phase 0: approvals and quick trade (about 1 week)

**Landed 2026-11-30:**

- **Quick trade (Live Quotes).** The ticket sent no fund account, so `/api/execution/orders/submit`
  refused every real submission, and it skipped the server order preview the Trading ticket uses.
  It now reads the shell's operating fund account (`OperatingFundAccountProvider`), previews through
  `/api/execution/orders/preview` under one client order id, shows the consequence (notional, fees,
  reference price, approval requirement, failed checks, expiry), allows acknowledgement only against
  a current, submittable preview (the acknowledgement records the preview fingerprint), submits
  under the previewed client order id and keeps a receipt (outcome, order and escalation ids, client
  order id, preview fingerprint). The scope bar shows the account picker on `/data/quotes`.
- **Risk approvals.** `RiskEscalationDto` adds `SubmittedBy`, `ReleasedBy`, `ReleasedAt` and, on the
  listing, `ApproverSeparation` (`CanApprove`, `Reason`, `Approver`) computed from the same rule the
  approve endpoint enforces. The panel shows who submitted, when and under which rule, disables
  Approve with the server's reason when separation fails (Deny stays available), and keeps a
  decision receipt from the server's response.

**Landed 2026-12-01 (shared component and three adoptions):**

- **Shared review step.** `DecisionReviewDialog` (`components/meridian/decision-review.tsx`, state
  rules in `decision-review.view-model.ts`) renders subject and scope, consequence, the server's
  approver-separation answer, an operator-typed rationale and a receipt. It never sends a command:
  the host reports back a `pending`, `stale` (HTTP 409), `denied` (HTTP 403, or a route's policy
  refusal), `failed` or `recorded` outcome. A stale review shows the reviewed and current version
  and has to be reopened; nothing is retried.
- **Report run Release.** Release opened no review and completed on one click. It now shows the
  run, version, fund, book and period, the audience, the approver and the material-change count,
  and binds to the reviewed version. The release contract (`ReportingGovernanceVersionRequestDto`)
  carries no rationale and the server writes the audit note, so the review has no rationale field.
  Artifacts and checksums exist only after release, so they appear on the receipt.
- **Report template approve, reject and submit.** Each sent a fixed rationale string
  ("Approved from browser Reporting workspace."). The rationale is now required and is exactly
  what the operator typed. The approval reference stays generated.
- **Security Master identifier conflicts** (Use provider A, Use provider B, Dismiss). Each sent a
  fixed reason. The reason is now required and typed. A conflict carries no version, so a
  concurrent change is reported as a failure that asks for a refreshed queue.
- **Ratchet.** `literalDecisionRationale` in `scripts/design-system-ratchets.mjs` counts a
  `rationale:` set to a non-empty string or template literal in `src/screens`. The baseline holds
  the 15 that remain (Settings and operations continuity) and can only shrink.

**Open in Phase 0:**

- Quick-trade rationale: `OrderRequest` has no operator-rationale field; adding one is a server
  contract change, not a browser change.
- Quick trade and risk approvals still render their own review parts; moving them onto
  `DecisionReviewDialog` is a separate, behavior-preserving change.
- Still to adopt: journal lifecycle (it has its own confirm dialog, without separation or a
  receipt), reconciliation resolution, Accounting approvals (which still builds a fixed rationale
  in a local variable, a form the ratchet does not count), and the 15 baselined literals.
- Need server support first: Lock period (a preview of what the lock freezes), late-adjustment
  decisions (no version token) and statement import commit (no outcome preview).
- **Not a gap:** the Trading promotion gate was reviewed as a one-click action and is not one. It
  requires an Evaluate step, a typed approval reason and keyed evidence, and the server replaces
  the typed approver with the signed-in user.

### Phase 1: one case inspector and one money display (proposals 2 and 4)

### Phase 2: instrument hub and investigations (proposals 3 and 5)

### Phase 3: bulk outcomes, overlays and Windows evidence (proposals 6 and 7)

## Progress

| Date | Change | Validation |
|---|---|---|
| 2026-11-30 | Phase 0: quick trade through server preview with fund-account scope and receipt; approvals show submitter, server separation result and decision receipt | `RiskEndpointsTests` (16 passed); Vitest live-quotes, governed-approvals panel and view model (78 passed) |
