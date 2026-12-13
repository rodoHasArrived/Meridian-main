# Engineering Plans

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-10-28

Home for engineering working plans: burn-downs, parity plans, tooling backlogs, and phased
implementation plans. Code-ready feature designs live in [`../blueprints/`](../blueprints/README.md)
instead. Every plan here is also listed in the single
[Plans and Blueprints Register](../blueprints/README.md#working-plans), which records its lane and
state. Plans are working inputs, not status sources; live roadmap status stays in the
[roadmap registry](../../roadmap/README.md).

| Plan | Purpose |
|---|---|
| [Financial Technology Reuse](financial-technology-reuse.md) | Ranked feasibility and acceptance tests for nine financial technology opportunities |
| [Financial Scenario Resilience](financial-scenario-resilience.md) | Evidence-based capability assessment, joint fixed-income stress delivery, validation and remaining decisions |
| [Financial Scenario Opportunities](financial-scenario-opportunities.md) | Cross-domain opportunity portfolio, independent discovery passes and ranked implementation economics |
| [Intercompany Contracts and Entity Controls](intercompany-entity-controls.md) | Adopted P1–P5 stages, evidence-preserving migration, authority and verification boundaries |
| [Carta-Inspired Commitment-to-Cash](carta-inspired-capital-lifecycle.md) | Bounded W12-CAPITAL-001 delivery contract, operator sequence and later capability candidates |
| [Intercompany Gaps and Proposals (2026-11)](intercompany-gaps-and-proposals-2026-11.md) | Read-only gap review with P1–P5 proposals: acceptance backlog, Agreement 360, entity master, settlement and netting, consolidation depth |

| [Browser Workstation UX Implementation (2026-11)](browser-workstation-ux-roadmap-2026-11.md) | Casework, financial-value provenance, Close/Today, dossiers, report review and import dispositions with scoped verification |
| [Security Master Review Remediation](security-master-review-remediation-plan.md) | Draft slices consuming the consolidated October review; policy, unit and migration decisions remain explicit |
| [Entity Master Adoption](entity-master-adoption-plan.md) | Counterparty and fund-structure adoption of ADR-033, including how the entity master reconciles with fund-structure entity lifecycles |
| [Security Master Class-Plumbing Codegen](security-master-class-plumbing-codegen.md) | `W11-PACK-002`: per-class plumbing generated from one declaration, with a drift test |
| [Security Master Integrity and Traceability](security-master-integrity-implementation-plan.md) | Draft phases from the 2026-11-18 review: leg economics guards, identifier integrity, revision outbox and lineage, workbench parity, index fixings, valid-time terms |
| [WPF / Web-UI Alignment Plan](wpf-web-ui-alignment-plan.md) | Closes WPF parity gaps with the browser workstation (`W8-WPF-PARITY-001`) |
| [Desktop Workstation Screen Checklist Reference](desktop-workstation-screen-blueprint.md) | Preserves the twenty screen scopes and heading contract used by desktop checklist/workflow validation |
| [God-File Burn-Down Plan](god-file-burn-down-plan.md) | Burn-down targets for oversized source files |
| [Governed Strategy, OMS, and Execution](governed-strategy-oms-execution-plan.md) | Phased slices for strategy-artifact identity, live authorization, OMS lifecycle hardening, and governed execution (`W13-STRAT-001`, `W13-OMS-001`) |
| [Robinhood Fill Detection Scope](robinhood-fill-detection-scope.md) | Working-order polling, fail-closed health, and restart recovery on the Robinhood gateway (slices 1-3 delivered in #3896); hosted-routing prerequisites (slice 4) remain open |
| [Ui.Shared Decomposition Plan](ui-shared-decomposition-plan.md) | Phased split of domain services out of `Meridian.Ui.Shared` into ASP.NET-free projects |
| [Ui.Shared Decomposition Inventory](ui-shared-decomposition-inventory.md) | Phase 0 dependency snapshot backing the decomposition plan |
| [Bond Capability Expansion](bond-capability-expansion.md) | Shared bond economics, analytics, retained input replay, browser integration and reviewed full cutover |
| [Web-UI Improvements Implementation Plan (2026-07)](web-ui-improvements-implementation-plan-2026-07.md) | Phased plan for the nine browser-workstation brainstorm ideas |
| [Browser Workstation UX Review and Improvement Plan (2026-11)](web-workstation-ux-review-plan-2026-11.md) | UX review findings (P1–P10), the 2026-11-10 extended review (C1–C6, V1–V7, F1–F8) and the Phase 3–7 roadmap building on UI Phase 0–2; Phase 3 in progress |
| [Browser Workstation UX Consolidation Plan (2026-11-13)](workstation-ux-consolidation-plan-2026-11.md) | Consolidation review P1–P10 (attention, status, figures, scope, navigation, tabs, tables, states, polish, workflows) with Phase 0–4; Phase 0 and first Phase 1 slice landed |
| [Workstation Review Step and Consolidation Plan (2026-11-30)](workstation-review-step-plan-2026-11.md) | One review step for consequential actions, one case inspector, instrument hub, one amount display, durable investigations, actionable bulk results, overlay base and Windows checks; Phase 0 (approvals, quick trade) in progress |
| [Platform Review Follow-ups (2026-12)](platform-review-follow-ups-2026-12.md) | Shared decision/approval record, reporting status contracts for WPF parity, and archive de-duplication (`W1-DATA-DEDUP-001`) |
| [Browser Workstation UX Program](browser-workstation-ux-program.md) | Delivery contract for the shared browser shell, authorized triage, browsing, investigation and source-backed charts; integrated with Design System 4.3 |

When a plan is finished or superseded, either delete it (with the owner's approval) and link its
last copy by commit SHA, or keep it in place with a status note and a replacement link, as
[documentation ownership](../../documentation-ownership.md) describes. The repository no longer
keeps an `archive/` folder. Update the register either way.

## Plan sets

Several plans above cover one subject and were written as successive layers. Start from the
canonical plan; the others are supporting records. These are not duplicates to merge: each one
holds proposals, phase evidence or delivered-scope boundaries the others do not repeat.

| Subject | Canonical plan | Supporting plans and how they relate |
| --- | --- | --- |
| Browser workstation UX | [UX Review and Improvement Plan (2026-11)](web-workstation-ux-review-plan-2026-11.md), the plan the roadmap registry indexes | [Consolidation Plan (2026-11-13)](workstation-ux-consolidation-plan-2026-11.md) is a newer review that builds on it. [UX Implementation (2026-11)](browser-workstation-ux-roadmap-2026-11.md) records one delivered program and its evidence. [Review Step Plan (2026-11-30)](workstation-review-step-plan-2026-11.md) builds on both. [Browser Workstation UX Program](browser-workstation-ux-program.md) is implemented. The [2026-07 improvements plan](web-ui-improvements-implementation-plan-2026-07.md) is superseded. |
| Security Master integrity | [Security Master Review Remediation](security-master-review-remediation-plan.md); its slices and owner decisions stay authoritative | [Integrity and Traceability](security-master-integrity-implementation-plan.md) turns the 2026-11-18 review into further slices and defers to the remediation plan. The 2026-12-06 [historical valuation review](../../status/evidence/security-master-historical-valuation-review.md) awaits independent review. |
| Intercompany | [Intercompany Contracts and Entity Controls](intercompany-entity-controls.md) records the delivered P1–P5 stages | [Gaps and Proposals (2026-11)](intercompany-gaps-and-proposals-2026-11.md) is the follow-up gap review of what remains. |
