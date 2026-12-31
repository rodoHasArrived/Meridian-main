# Plans and Blueprints Register

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28

This README is the **single register for every planning document in the repository**: code-ready
blueprints, working delivery plans, prioritization inputs, and domain-owned backlogs. Each plan has
one home folder, listed below; this register routes to each plan or its owning collection. Live roadmap
status is never recorded here. It stays in the roadmap registry (`docs/roadmap/README.md`,
`docs/roadmap/data/*.yml`), and every row below is a documentation-coherence marker only.

## Where plans live

| Kind | Home | Examples |
|---|---|---|
| Code-ready technical designs (Blueprint Mode) | `docs/engineering/blueprints/` (fund-accounting designs in `accounting/`) | Feature blueprints with interfaces, data flows, test plans |
| Engineering working plans | [`docs/engineering/plans/`](../plans/README.md) | Burn-downs, parity plans, tooling backlogs, phased implementation plans |
| Product delivery plans and prioritization inputs | [`docs/product/plans/`](../../product/plans/README.md) | Wave close-out plans, priority slates, remediation plans, next-work determinations |
| Domain-owned backlogs | The owning domain folder, e.g. `docs/security/` | Security remediation backlog, SOC 2 roadmap |
| Finished or superseded plans | [Archived plans](#archived-plans) | Retained evidence and commit-pinned copies |

Find brainstorms and adversarial reviews in [Product Review History](../../product/review-history.md).

## Blueprints

Code-ready technical design documents produced by Blueprint Mode. Each translates a prioritized idea
into named interfaces, component designs, data flows, a test plan, and an implementation checklist
grounded in Meridian's actual stack. Each blueprint owns its dated delivery evidence, divergences,
and remaining design work. Read that document and current source before implementation; this register
lists scope without duplicating those changing implementation claims. Current delivery/readiness
remains in the [roadmap registry](../../roadmap/README.md) and
[readiness tracker](../../product/implementation-todo-list.md).

| Blueprint | Home | Lane | Design scope |
|---|---|---|---|
| [P1: Intercompany Agreement Registry](intercompany-agreement-registry.md) | `docs/engineering/blueprints/` | Entity management / Accounting and Ledger | Implemented source slice: approved revisions, effective-dated authority, evidence, guarded journal provenance and shared operator workflows; focused validation tracked in the blueprint |
| [P2: Intercompany Agreement Overview (Agreement 360)](intercompany-agreement-overview.md) | `docs/engineering/blueprints/` | Accounting and Ledger / shared workstation | Draft: read-only per-agreement overview endpoint, shared section gates with authorization parity tests, browser and WPF surfaces |
| [P3: Entity Overview and Entity Readiness Checklist](entity-overview-and-onboarding-readiness.md) | `docs/engineering/blueprints/` | Accounting and Ledger / shared workstation | Draft: read-only entity-master overview and name search under Accounting (entity-master stage 3) and a per-entity setup readiness checklist in Accounting, with shared gates and browser and WPF surfaces |
| [Repo Engine, Depreciation Schedule, and Borrower-Side Debt](financing-liabilities-depreciation-blueprint.md) | `docs/engineering/blueprints/` | Ledger / financing | Repo agreements, fixed-asset depreciation, and borrower-side debt workflows |
| [Direct Lending: Term-Driven Excess Payment Application](direct-lending-excess-payment-application.md) | `docs/engineering/blueprints/` | Direct lending / ledger | Excess-payment rule on loan terms, prepaid-interest and unapplied-cash balances, split payment journals (`PRD-115`) |
| [Direct Lending: PIK Capitalization Policy and Floating-Rate Reset Scheduling](direct-lending-pik-capitalization-and-rate-resets.md) | `docs/engineering/blueprints/` | Direct lending / ledger | Declared-unit PIK capitalization policy and reset schedule on loan terms, index-fixing store, worker ordering, PIK receivable journals (direct-lending migration 011) |
| [Direct Lending: Loan Discount and Premium Accounting](direct-lending-discount-premium-accounting.md) | `docs/engineering/blueprints/` | Direct lending / ledger | Draft: lender-side discount and premium from drawdown funding price, daily amortization, release on prepayment and write-off, replay and tie-out |
| [Fail-Closed Mark Freshness and Mark-Age Surfacing](w10-mark-001-fail-closed-marks.md) | `docs/engineering/blueprints/` | Ledger / valuation | Mark freshness policies, override evidence, and mark-age surfacing (`W10-MARK-001`) |
| [Versioned Strategy-Artifact Identity](strategy-artifact-identity-blueprint.md) | `docs/engineering/blueprints/` | Strategy and research | Draft: content-hashed `StrategyArtifactId` across Designer, QuantScript, and built-in routes; content-addressed registry; run and promotion binding (`W13-STRAT-001`) |
| [Governed Order Command Boundary](governed-order-command-boundary-blueprint.md) | `docs/engineering/blueprints/` | Execution / order management | Implemented on source branch (Phases 0–5): typed order-submission authority resolved at preflight and dispatch; closes client-supplied `runId` authority. Owner decisions remain open (`W13-OMS-001`) |
| [Acceptance Rehearsal Runner](acceptance-rehearsal-runner-blueprint.md) | `docs/engineering/blueprints/` | Platform governance / test evidence | Phase 1 implemented on source branch: runner, PostgreSQL host, hash-bound evidence bundles and one intercompany scenario; phases 2 and 3 are design only (`W9-REHEARSAL-012`) |
| [Risk Engine: Severity-Aware Evaluation and Pre-Trade Decision Journal](risk-engine-severity-and-decision-journal-blueprint.md) | `docs/engineering/blueprints/` | Execution / pre-trade risk | Severity-aware pre-trade decisions and durable decision evidence |
| [Investor performance and capital-statement pack](investor-performance-pack-blueprint.md) | `docs/engineering/blueprints/` | Accounting and Ledger | Investor returns, fees, capital movements and NAV evidence for `W10-PERF-001` |
| [Full Incentive-Fee Mechanics](accounting/incentive-fee-mechanics.md) | `docs/engineering/blueprints/accounting/` | Ledger / fund accounting | Hurdles, crystallization, high-water marks, and loss carryforward |
| [Commitment & Capital-Call Engine](accounting/commitment-and-capital-call-engine.md) | `docs/engineering/blueprints/accounting/` | Ledger / private capital | Commitments, capital-call drafts, funding, and governed posting |
| [Equalization / Series Accounting](accounting/equalization-and-series-accounting.md) | `docs/engineering/blueprints/accounting/` | Ledger / fund accounting | Lot-level equalization and series-accounting design |
| [Portfolio Cash Ladder](portfolio-cash-ladder-blueprint-2026-07.md) | `docs/engineering/blueprints/` | Portfolio forecasting | Projected cash ladders, scenarios, sourcing, and persistence |
| [Report-run status stream](web-ui-report-run-stream-blueprint-2026-07.md) | `docs/engineering/blueprints/` | Workstation shell / reporting | Report-run status streams and shared SSE behavior |
| [Report Writer Debounced Live Auto-Preview](report-writer-auto-preview-blueprint.md) | `docs/engineering/blueprints/` | Browser workstation | Debounced browser report-preview requests |
| [Security-Lot Convergence](security-lot-convergence-blueprint.md) | `docs/engineering/blueprints/` | Ledger / security master | Security-lot convergence (`W10-LOT-002`) |
| [Security Master Passport Workbench](security-master-passport-workbench.md) | `docs/engineering/blueprints/` | Data confidence / accounting | Governed passport edits, source conflicts, restatement, and workstation views |

## Working plans

See [plan sets](../plans/README.md#plan-sets) for the relationship between overlapping reviews,
proposals and delivery plans. Product plans are indexed by collection so their owners maintain
the dated decisions in one place.

| Plan | Home | Lane | State |
|---|---|---|---|
| [Research and execution modernization](../plans/research-execution-modernization.md) | `docs/engineering/plans/` | Strategy Analytics | Ten-phase working plan |
| [Research and execution progress](../plans/research-execution-progress.md) | `docs/engineering/plans/` | Strategy Analytics | Phase handoff and dependencies |
| [Research and execution validation](../plans/research-execution-validation.md) | `docs/engineering/plans/` | Strategy Analytics | Phase evidence and limitations |
| [Financial Technology Reuse](../plans/financial-technology-reuse.md) | `docs/engineering/plans/` | Financial engineering | Proposed sequence with initial bond date tests |
| [Intercompany Contracts and Entity Controls](../plans/intercompany-entity-controls.md) | `docs/engineering/plans/` | Accounting and Ledger | Adopted staged implementation; financial, browser and Windows evidence remains explicit |
| [Carta-Inspired Commitment-to-Cash](../plans/carta-inspired-capital-lifecycle.md) | `docs/engineering/plans/` | Accounting and Ledger | Active first-slice delivery plan; later capabilities remain candidates; roadmap registry owns delivery status |
| [Intercompany Gaps and Proposals (2026-11)](../plans/intercompany-gaps-and-proposals-2026-11.md) | `docs/engineering/plans/` | Accounting and Ledger | Draft; read-only gap review and ranked proposals; roadmap registry owns status |
| [Browser Workstation UX Implementation (2026-11)](../plans/browser-workstation-ux-roadmap-2026-11.md) | `docs/engineering/plans/` | Browser / shared financial controls | Active implementation evidence; source limitations remain explicit |
| [Design-System Adoption Wave 2](../plans/design-system-adoption-wave-2.md) | `docs/engineering/plans/` | Browser workstation | Partial control inventory and prioritized follow-up |
| [Security Master Review Remediation](../plans/security-master-review-remediation-plan.md) | `docs/engineering/plans/` | Security Master / audit | Draft; consolidates dated review evidence; domain-policy and migration approvals remain open |
| [Security Master institutional review (2026-12-13)](../plans/security-master-review-2026-12-13.md) | `docs/engineering/plans/` | Security Master / audit | Draft for Level 2 human review; dated evidence for the remediation plan |
| [Security Master correction evidence review (2026-12-14)](../plans/security-master-review-2026-12-14.md) | `docs/engineering/plans/` | Security Master / audit | Level 2 draft for independent review; read with the 13 December review |
| [Entity Master Adoption](../plans/entity-master-adoption-plan.md) | `docs/engineering/plans/` | Security Master / fund structure | Draft; counterparty and fund-structure adoption of ADR-033, gated on ADR acceptance |
| [Security Master Class-Plumbing Codegen](../plans/security-master-class-plumbing-codegen.md) | `docs/engineering/plans/` | Security Master | Active; generated code (`W11-PACK-002`, `DEC-PACK-CODEGEN-001`); the declaration is authoritative |
| [Security Master Integrity and Traceability](../plans/security-master-integrity-implementation-plan.md) | `docs/engineering/plans/` | Security Master / audit | Draft; phased slices from the 2026-11-18 review; six owner decisions (D-XCCY, D-DUP, D-LIN, D-PERM, D-FIX, D-VT) gate later phases |
| [Delivery plans and slates](../../product/plans/README.md#delivery-plans-and-slates) | `docs/product/plans/` | Program and readiness | W9 close-out, July priorities, W10 depth, adversarial review and production readiness |
| [Next-Work Determinations](../../product/plans/README.md#next-work-determinations) | `docs/product/plans/` | Program | The owning index identifies the latest prioritization input and retained superseded determinations; no duplicate latest-date pointer is maintained here |
| [Entity Books and Tax Records](../plans/entity-books-plan.md) | `docs/engineering/plans/` | Accounting and Ledger | Active; slice 1 of 8 is implemented for `W15-BOOKS-001`; three owner decisions are open |
| [Reconciled Holdings](../plans/reconciled-holdings-plan.md) | `docs/engineering/plans/` | Accounting and Ledger / Portfolio | Active; all eight slices are implemented for `W15-HOLDINGS-001`; acceptance against real statements is open |
| [WPF / Web-UI Alignment Plan](../plans/wpf-web-ui-alignment-plan.md) | `docs/engineering/plans/` | Desktop workstation | Paused with `W8-WPF-PARITY-001` (`DEC-UI-LANE-004`) |
| [Desktop Workstation Screen Checklist Reference](../plans/desktop-workstation-screen-blueprint.md) | `docs/engineering/plans/` | Desktop validation | Active compatibility reference; preserves twenty tracked screen scopes without re-certifying readiness |
| [Ui.Shared Decomposition Plan](../plans/ui-shared-decomposition-plan.md) | `docs/engineering/plans/` | Shared services | Extract domain services into projects without ASP.NET dependencies |
| [Ui.Shared Decomposition Inventory](../plans/ui-shared-decomposition-inventory.md) | `docs/engineering/plans/` | Shared services | Dependency snapshot supporting the decomposition plan |
| [Robinhood Fill Detection Scope](../plans/robinhood-fill-detection-scope.md) | `docs/engineering/plans/` | Execution | Working-order polling, fail-closed health and restart recovery. Hosted routing has separate prerequisites |
| [God-File Burn-Down Plan](../plans/god-file-burn-down-plan.md) | `docs/engineering/plans/` | Engineering hygiene | Active; the size ceilings it burns down are checked by `build/scripts/ci/check-file-size.py` |
| [Governed Strategy, OMS, and Execution](../plans/governed-strategy-oms-execution-plan.md) | `docs/engineering/plans/` | Strategy Analytics / Execution and Fund Accounts | Draft; phased slices for `W13-STRAT-001` and `W13-OMS-001`, grants no live authority |
| [Bond Capability Expansion](../plans/bond-capability-expansion.md) | `docs/engineering/plans/` | Fixed income | User-approved implementation and reviewed-cutover acceptance criteria |
| [Financial Scenario Resilience](../plans/financial-scenario-resilience.md) | `docs/engineering/plans/` | Risk / fixed income | Joint rate/spread stress, retained comparison and validation |
| [Margin Stress Cures and Proposals](../plans/margin-stress-cure-and-proposals.md) | `docs/engineering/plans/` | Risk / margin | Minimum deposit and de-leveraging cures, hypothetical proposal previews |
| [Financial Scenario Opportunities](../plans/financial-scenario-opportunities.md) | `docs/engineering/plans/` | Risk / treasury / instruments | Ranked cross-domain opportunities and discovery evidence |
| [Retained Margin Scenario Exploration](../plans/retained-margin-scenario-exploration.md) | `docs/engineering/plans/` | Risk / shared workstation | Implemented on task branch; frozen-baseline revisions, compatible comparisons and immutable retention; Level 2 review required |
| [Financial Scenario Assessment (2026-12-20)](../plans/financial-scenario-opportunities-20261220.md) | `docs/engineering/plans/` | Risk / treasury / instruments | Dated architecture, scenario challenges and 24 opportunity dispositions; roadmap remains authoritative |
| [Browser Workstation UX Review and Improvement Plan (2026-11)](../plans/web-workstation-ux-review-plan-2026-11.md) | `docs/engineering/plans/` | Browser workstation | In progress (Phase 3) |
| [Browser Workstation UX Consolidation Plan (2026-11-13)](../plans/workstation-ux-consolidation-plan-2026-11.md) | `docs/engineering/plans/` | Browser workstation | In progress (Phase 1) |
| [Workstation Review Step and Consolidation Plan (2026-11-30)](../plans/workstation-review-step-plan-2026-11.md) | `docs/engineering/plans/` | Browser workstation / shared approval contracts | In progress (Phase 0) |
| [Platform Review Follow-ups (2026-12)](../plans/platform-review-follow-ups-2026-12.md) | `docs/engineering/plans/` | Cross-cutting (approvals, reporting contracts, storage) | Draft; three findings planned, gap-repair fix landed |
| [Browser Workstation UX Program](../plans/browser-workstation-ux-program.md) | `docs/engineering/plans/` | Browser workstation | Implemented on source branch; integration verification recorded in the plan |
| [Security Remediation Backlog](../../security/security-remediation-backlog.md) | `docs/security/` | Security | Domain-owned backlog; cited from source |
| [SOC 2 Roadmap](../../security/compliance/soc2-roadmap.md) | `docs/security/compliance/` | Compliance | Domain-owned roadmap |

## Archived plans

The [former plans index](https://github.com/rodoHasArrived/Meridian-main/blob/23a5c7cde3b3d4f1c4a7e3b79fd70e0a5e04f6c0/docs/plans/README.md)
records the retirement of the old redirect paths.

| Plan | Reason |
|---|---|
| [Browser Workstation UI Improvements (2026-07)](https://github.com/rodoHasArrived/Meridian-main/blob/4760503791611d0ee72ec71fc3de55b73f2fa4eb/docs/engineering/plans/web-ui-improvements-implementation-plan-2026-07.md) | Superseded on 2026-12-08 by the [November UX review](../plans/web-workstation-ux-review-plan-2026-11.md). Removed from the tree on 2026-12-14; the link is pinned to the last commit that has it, which preserves the original brainstorm-to-phase mapping. |
| [Code review remediation (2026-11-12)](../plans/review-remediation-2026-11-12.md) | Branch-specific remediation and validation record. See the [December quality review](../repository-quality-review-2026-12-05.md) for the follow-up assessment. |
| [Paper Trading Cockpit Reliability Sprint](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/paper-trading-cockpit-reliability-sprint.md) | Original Wave 2 sprint scope. Follow the [Wave 2 evidence runbook](../../testing/wave2-cockpit-reliability-evidence-runbook.md) for current replay checks. |
| [Quote-stream fan-out](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/web-ui-stream-fan-out-blueprint-2026-07.md) | Implemented — PRs A–C shipped; PR D was rescoped into the report-run stream blueprint |
| [Tooling Workflow Backlog](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/tooling-workflow-backlog.md) | Completed — all nine items (MW-001–MW-009) verified delivered in source on 2026-09-28; see its closure record |
| [What To Work On Next (2026-09-20)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-09-20.md) | Superseded by the 2026-09-23 determination |
| [What To Work On Next (2026-09-23)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/plans/next-work-determination-2026-09-23.md) | Superseded by the 2026-09-27 determination |

The design-system Workstation Template Blueprint
(`Meridian Design System/guidelines/WORKSTATION_BLUEPRINT.md`) is deliberately **not** in this
register: it is a scaffolding guide for design-system prototype templates under
`Meridian Design System/templates/`, not a Blueprint Mode feature design, and it does not govern the
production browser workstation in `src/Meridian.Ui/dashboard/`.

## Shared conventions

Blueprints are written independently but land in one repository. These conventions exist so two
blueprints cannot both be "correct" and still collide at implementation time. A blueprint that
needs to deviate must say so explicitly and name the blueprint it is deviating from.

### Ledger migration ordinals

`src/Meridian.Storage/Ledger/Migrations/` uses ordered `V_ledger_###__snake_name.sql` scripts
auto-discovered by `LedgerMigrationRunner`. Ordinals are a **global, shared resource** — a blueprint
that hard-codes one without reserving it will collide with both its siblings and with whatever has
shipped since it was written.

The machine-readable [migration reservation register](../../../database/migration-reservations.json)
owns pending ordinal claims. The block below is generated from that register and the actual SQL
filenames by `python build/scripts/schema-control.py generate-migration-docs`.

<!-- migration-reservations:start -->
<!-- Generated by schema-control generate-migration-docs; do not edit this block. -->

**Highest Ledger ordinal on disk: `V_ledger_109__ledger_book_operation_declarations.sql`.**

Historical Ledger ordinal `008` is shared by `V_ledger_008__closing_entry_posting_kind.sql` and `V_ledger_008__operations_continuity.sql`. Preserve these applied filenames and ordinals.

| Migration set | Reserved ordinal | Proposed filename | Blueprint / purpose |
|---|---:|---|---|
| `ledger` | `044` | `V_ledger_044__equalization_policy.sql` | [Equalization policy](accounting/equalization-and-series-accounting.md) |
| `ledger` | `045` | `V_ledger_045__equalization_subscription_lots.sql` | [Equalization subscription lots](accounting/equalization-and-series-accounting.md) |
| `ledger` | `046` | `V_ledger_046__fund_series.sql` | [Fund series](accounting/equalization-and-series-accounting.md) |
| `ledger` | `047` | `V_ledger_047__mark_freshness_assessment.sql` | [Per-position mark freshness assessment (Phase 2)](w10-mark-001-fail-closed-marks.md) |
| `ledger` | `048` | `V_ledger_048__valuation_attempt.sql` | [Valuation attempt and retained-draft association (Phase 2)](w10-mark-001-fail-closed-marks.md) |
| `ledger` | `049` | `V_ledger_049__mark_override.sql` | [Mark override and audit (Phase 3)](w10-mark-001-fail-closed-marks.md) |

Retired ordinals are never reused; scaffolding and validation refuse them.

| Migration set | Retired ordinal | Reason |
|---|---:|---|
| `ledger` | `096` | No 096 script ever shipped; 097 followed 095 directly. Never reuse: the migration runner refuses an unapplied ordinal below the highest applied one. |
| `security-master` | `061` | No 061 script ever shipped; 062 followed 060 directly. Never reuse: the migration runner refuses an unapplied ordinal below the highest applied one. |
| `security-master` | `063` | No 063 script ever shipped; 064 followed 062 directly. Never reuse: the migration runner refuses an unapplied ordinal below the highest applied one. |

<!-- migration-reservations:end -->

Scaffold new work with
`python build/scripts/schema-control.py new-migration --migration-set ledger --name example`.
The command selects the next ordinal after the highest on disk, skips pending reservations and
retired ordinals, and refreshes this generated block. An explicit `--ordinal N` must also be free: occupied, reserved, and
retired numbers are refused.

Reservations describe planning work only. When implementing a reserved migration, release that
pending claim in the register before scaffolding it, and regenerate this block. Move pending
reservations when sequencing changes; preserve every applied SQL migration's filename and ordinal.

### DDL precision

Ledger migrations use exactly two numeric precisions. New subsidiary-ledger tables must use them:

- `numeric(38, 12)` — money, rates, per-share values, quantities, and unit costs in new blueprint
  tables (precedent: `V_ledger_009__tax_lot_persistence.sql`).
- `numeric(38, 10)` — reserved for journal-leg columns (`debit`, `credit`,
  `fx_rate_to_functional`) that must match the shape of `ledger_entries`.

Do not introduce a third precision. The C# layer keeps `decimal` and rounds for presentation and
posting; storage precision is not the rounding policy.

### API route prefixes

`UiApiRoutes` has no `/api/accounting/` or `/api/financing/` prefix. Ledger, fund-accounting, and
financing surfaces belong under the existing **`/api/ledger/...`** prefix (62 routes today; e.g.
`/api/ledger/private-capital/...`, `/api/ledger/close-management`). Workstation read models belong
under `/api/workstation/...`; reporting and fund-structure surfaces under `/api/fund-structure/...`;
instrument reference-data surfaces under `/api/security-master/...`.
Introducing a new top-level prefix is a decision to make once, in this register, not per blueprint.

### Enum extension

`AutomatedJournalEventKind` and `ManualJournalEntryTypeDto` are append-only shared enums. Check the
live enum before claiming a member is new, and check sibling blueprints before claiming an explicit
ordinal. Current tail of `ManualJournalEntryTypeDto` is `ClosingEntry = 15`; the equalization
blueprint reserves `16–18`.

The same applies to enums a blueprint might mistake for its own. `Meridian.Ledger.EqualizationMethod`
already ships in `ShareClass.cs` (`None = 0`, `Equalisation = 1`) and gates the Method A path in
`ShareClassUnitRegisterProjector`; the equalization blueprint appends `SeriesOfShares = 2` rather
than redeclaring it. **Before writing `public enum X` in a blueprint, grep `src/` for `enum X`.**

### DTO layering

`Meridian.Contracts` has **no `ProjectReference` at all** — it is a leaf, and the graph runs
`Meridian.Ledger` → `Meridian.Core` → `Meridian.Contracts`. A DTO placed in
`Meridian.Contracts.*` therefore cannot be typed with a domain enum or record from
`Meridian.Ledger`; doing so needs a Contracts→Ledger reference and inverts the graph.

Contracts owns its own wire types and the application service maps at the boundary. This is also
what keeps a grandfathered domain spelling (below) off the public contract. Before writing a DTO
signature in a blueprint, check which project each named type actually lives in.

### Terminology

Use **US spelling in code identifiers, routes, and wire contracts** (`Crystallize`,
`Equalization`). UK spelling in narrative prose is tolerated, but a blueprint must not let the two
spellings reach an interface, a route segment, or a column name, because the incentive-fee and
equalization engines share one crystallization boundary.

**Check for a collision before normalising a name to US spelling.** A UK-spelled proposed identifier
can become a duplicate of a *shipped* US-spelled type in the same namespace. This already bit the
equalization blueprint once: its proposed lot-level `EqualisationAdjustment` normalised to
`EqualizationAdjustment`, which `Meridian.Ledger` already defines in `EqualizationCalculator.cs`
with an incompatible shape. It is now `EqualizationLotAdjustment`.

This convention is **not yet uniformly true of source**, and a blueprint must not claim otherwise.
The shipped type is `EqualizationCalculator` / `EqualizationAdjustment` (US), but its members are
`EqualisationCredit` and `HasEqualisationCredit` (UK), as is the `EqualisationCredit` field on
`ShareClassUnitRegisterProjector`. Those three are **grandfathered** — they keep UK spelling until a
deliberate rename lands with its own migration and PR. New identifiers use US spelling and must not
copy them; the equalization blueprint carries the exception table.

### Cross-blueprint contracts

Where two blueprints touch the same state, the contract is recorded in **both** documents, not
inferred. Current recorded contract:

- **High-water-mark ownership** — incentive-fee `Fork G` and equalization `§9`.
  **`incentive_fee_state` is the single durable owner of the HWM under both equalization methods**
  (incentive-fee §7.2). Fork G selects the *scope* of a row, not a different store:
  `FundLevel` + Method A ⇒ one row per book, `series_id is null`; `InvestorSeries` + Method B ⇒ one
  row per series, `series_id` set. The scope is a **series, never an investor**; per-investor HWM
  rows are not permitted under either method.

  **The HWM is stored per share in both methods** (`high_water_mark_per_share`). A total-NAV HWM is
  not invariant to capital flows — a subscription raises ending NAV without being gain, so the
  projector would charge fee on contributed capital, and Method A's equalisation step cannot correct
  it because that step preserves the projector's total and only redistributes it.
  `PartnershipInvestorAccountingProjector` works in total-NAV terms only, so **every** call scales in
  (`× unitsOutstanding`) and scales the candidate back out (`÷ unitsOutstanding`) before persisting
  (equalization §6.1, incentive-fee §5.4). At zero units — a scope fully redeemed on a
  crystallization date — do not divide: price on pre-redemption units and close the scope.

  **Scope lifecycle.** `incentive_fee_state` carries a `status` (`Live` / `Closed` /
  `Consolidated`); only `Live` scopes are hydrated, and the unique key is partial on it. Opening,
  consolidating, and closing a scope are **single transactional adapter operations**
  (`CreateSeriesWithStateAsync`, `ConsolidateSeriesAsync`, `CloseScopeAsync`), not
  sequences a caller composes — two store calls cannot give all-or-nothing, and a crash between them
  leaves a series with no protected level.

  Two things are explicitly *not* HWM owners, both of which an earlier draft of this contract got
  wrong. `PartnershipInvestorAllocationInput.HighWaterMark` is a `sealed record` constructor
  parameter — a transient per-period projector input hydrated from `incentive_fee_state`, not a
  store. And equalization's `fund_series` table carries **no** HWM column: the previously proposed
  `fund_series.high_water_mark_per_share` is removed, because two stores let crystallization advance
  one HWM while the next fee calculation reads the other.

## Adding a blueprint or plan

1. File it in `docs/engineering/blueprints/` (fund-accounting designs in `accounting/`). Working
   plans go in `docs/engineering/plans/` or `docs/product/plans/` instead; see
   [Where plans live](#where-plans-live).
2. Add a lifecycle header (`Status`, `Owner`, `Reviewed`) — `validate-docs-structure.py` warns
   without one.
3. Register each engineering plan or blueprint once in the matching table above. Update
   [plan sets](../plans/README.md#plan-sets) when the relationship between plans changes.
   Add product plans directly to [Product Plans](../../product/plans/README.md).
   Run `make ai-plan-checklists-check` for an advisory on blueprint checklists.
4. Check the shared conventions before claiming a migration ordinal, route prefix, or enum ordinal.
5. Re-check delivery state when the lane ships; a blueprint that still says "design-only" after its
   code has landed is a defect in this register.
6. Follow [documentation ownership](../../documentation-ownership.md) on retirement. Retain the
   status, date and replacement link in the file and move its register row to
   [Archived plans](#archived-plans). Deletion requires explicit approval and a commit-pinned
   link to the last version. Product Plans maintains its own historical pointers.
