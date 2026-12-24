# Architectural Decision Records (ADRs)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-13

Active architectural decisions are routed through:

- [engineering docs](../engineering/README.md)
- [architecture references](../architecture/README.md)
- [documentation ownership contract](../documentation-ownership.md)

Historical ADRs 001–016 were migrated to the archive during the documentation rebuild. The
eleven historical records still referenced by source attributes are available in the
[local ADR archive](historical/README.md), with their original decision status,
date, and pinned provenance. Other historical records remain available in the complete snapshot:

- [ADR archive index](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr/README.md)

This folder keeps current decisions and proposals. An ADR's status records decision approval,
not implementation completeness or production certification. Proposed records can have implemented
slices; consult their source references and the [readiness tracker](../product/implementation-todo-list.md)
for implementation and release evidence. Context sections preserve the problem that motivated each
record at its stated date.

| Record | Decision status |
| --- | --- |
| [017: Modular Operational Monolith](017-modular-operational-monolith.md) | Accepted |
| [018: Declarative Statement Mapping Profiles](018-declarative-statement-mapping-profiles.md) | Accepted |
| [019: Production Support Matrix and Typed Deployment Posture](019-production-support-matrix-and-deployment-posture.md) | Accepted (core-team sign-off 2026-10-20) |
| [020: Local Lifecycle Control Plane](020-lifecycle-control-plane.md) | Accepted (core-team sign-off 2026-10-20) |
| [021: Verified Operation Outcomes and Operational Case History](021-verified-operation-outcomes-and-case-history.md) | Proposed |
| [022: Canonical Asset-Class Homes](022-canonical-asset-class-homes.md) | Accepted |
| [023: Host-Wide Provider Credential Ownership](023-host-wide-provider-credential-ownership.md) | Proposed; implementation plan |
| [024: Terms Payload Format and Version Policy](024-terms-payload-format-and-version-policy.md) | Accepted; amendment 2026-11-13 proposed, pending human review (its steps 5 and 6 are already in code); per-class terms upgrade hook implemented 2026-10-23; readable-before-writable expand step implemented 2026-10-25 for `scheduleConventions` (increment 4a) and `callSchedule` and `putSchedule` (increment 4b); shape-rule retirement pending backfill evidence |
| [025: Contractual Schedule Kernel and Business-Day Calendar Seam](025-contractual-schedule-kernel.md) | Proposed; kernel and calendar seam implemented; Security Master, asset-operations, obligation-timeline and fund-structure generators moved onto it (increments 1 and 3); direct-lending and `FaceValueLot` moves planned; `scheduleConventions` (increment 4a) and `callSchedule` and `putSchedule` (increment 4b) readable ahead of write |
| [026: Stored Curves and the Valuation Seam](026-stored-curves-and-valuation-seam.md) | Proposed; first increment implemented (stored curves, the `Curves` governance stream, the store-backed forward provider, the valuation interface with the quoted-price and discounted-cash-flow models); mark-lane wiring and a persisted valuation receipt planned |
| [027: Single Economic Model Consolidation](027-single-economic-model-consolidation.md) | Accepted 2026-11-09 — three gated stages (lossless flat codec ending `retainedEconomicTerms` for new writes; commands onto the economic definition; schema-generated codec); stage 1 in progress as remediation slice 10 (increment 1: the Call module's schedule lists recover into the flat arrays); stages 2–3 not started |
| [028: Governed Intercompany Loan-Interest Accrual from Structured Terms](028-governed-intercompany-interest-accrual.md) | Proposed; first increment implemented (pure fixed-rate calculator under rule `intercompany-accrual-v1`, the `LoanInterest` profile template, the evidence-pinned source draft and its API); operator screens, service-backed evidence, fixed fees (ADR-029), floating rates and compounding (ADR-030) since implemented |
| [029: Governed Intercompany Fixed Management Fees from Structured Terms](029-governed-intercompany-fixed-management-fees.md) | Proposed; first increment implemented (declared fixed-fee basis, pure calculator under rule `intercompany-fee-v1`, the evidence-pinned source draft, its API and both workstations); percentage fees and loan fees planned |
| [030: Periodic Compounding of Governed Intercompany Interest](030-intercompany-interest-compounding.md) | Proposed; first increment implemented (rule `intercompany-accrual-v3` compounding on posted accrued interest at each schedule period start, with coverage and staleness controls) |
| [031: Opt-in, Reviewed Intercompany Accrual Schedules](031-intercompany-accrual-schedules.md) | Proposed; first increment implemented (maker-checker schedules per book and loan-interest profile, a background runner that drafts completed periods only, due-period preview and run-now) |
| [032: Opt-in, Policy-Governed Close Blocking from Intercompany Balance Confirmation](032-intercompany-confirmation-close-policy.md) | Accepted 2026-11-25 (`DEC-IC-CONFIRM-002`); first increment implemented (maker-checker close policy per book naming which confirmation findings block close, the `intercompany-confirmation` close-readiness contributor that fails closed, and both workstations) |
| [033: Entity Master as a Separate Bounded Context](033-entity-master-bounded-context.md) | Proposed; first increment implemented (entity_master schema and migration set, legal entities with unique LEI/CIK, valid-dated parent hierarchy and security issuer links, routes); ingest linking and consumer adoption remain |
| [034: Bitemporal Security Master Terms](034-bitemporal-security-master-terms.md) | Proposed; valid-from stamped on every economic event and the `terms-as-of` bitemporal read implemented; consumer migration to period-correct reads remains |
| [035: Cross-Company Reciprocal Balance Confirmation and Adjustment Drafts from Resolved Disputes](035-intercompany-confirmation-cross-company-and-adjustments.md) | Accepted 2026-11-25 (`DEC-IC-CONFIRM-003`); first increment implemented (pairs spanning two companies of one tenant with per-side action and per-side dispute resolution, and a pre-filled ordinary journal draft from a resolved dispute in both workstations) |
| [036: Intercompany Amendment and Renewal Workflow from Obligation Findings](036-intercompany-amendment-and-renewal-workflow.md) | Accepted (`DEC-IC-AMEND-001`); first increment implemented (findings lead to a pre-filled amendment, field-level proposal changes, accounting profile coverage gaps, re-pinned profile drafts and a reviewed per-tenant expiry horizon in both workstations) |
| [037: Local-First Personal Workspace and Installation Identity](037-local-first-personal-workspace-authority.md) | Proposed; first increment implemented (data-root-bound installation identity with declared environment classification, revisioned and idempotent personal workspace exchange, browser saved-layout sync with conflict copies and host binding); second increment implemented (Strategy Builder drafts kept on the browser, editable during a host outage and exchanged between devices) |
| [038: Composable Panel Workspaces and Typed Context Linking](038-composable-panel-workspaces.md) | Proposed; first increment implemented (shared panel registry, versioned workspace document, linked and independent panel groups, five templates, browser and desktop workstations) |
| [039: Intercompany Settlement and Netting of Confirmed Balances](039-intercompany-settlement-and-netting.md) | Accepted (2026-12-24, `W12-ICSETTLE-001`); first increment implemented (maker-checker settlement instructions pinned to confirmed balances, per-side journal drafts, reviewed netting permissions, all-or-nothing netting runs with zero-sum positions, and a settled-awaiting-confirmation close finding) |

`python3 build/scripts/docs/check-adr-index-status.py` fails when a row above disagrees with its
record's `**Status:**` line: a missing or duplicated row, a different decision word, or a dropped
"pending ..." qualifier. Update the record first, then this table.

Use the [ADR template](_template.md) to author a new decision, retain its approval status, and
separate existing implementation evidence from planned work.
