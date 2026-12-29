# Meridian Design Charter — Version History and Retired Snapshots

**Status:** history
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-28

This file holds the version-by-version narrative, rewrite discipline notes, and dated measurement
snapshots moved out of the [canonical design charter](../meridian-design-document.md) in Version 1.8
so the charter carries current guidance only. Nothing here is current status; the
[roadmap registry](../../roadmap/data/roadmap-items.yml) owns status.

## Charter Header Through Version 1.8

**Supersedes:** Version 1.7 (value-proposition restatement; full text at
[`cd586881`](https://github.com/rodoHasArrived/Meridian-main/blob/cd5868812585bd99d1b107c9515f921771b9202a/docs/product/meridian-design-document.md)), Version 1.6 (strategy and order-management objectives), Version 1.5 (fund operations and incremental delivery), Version 1.4 (financial authority and complementary design 2026-10-19), Version 1.3 (structure and registered W11 direction), Version 1.2 (status refresh in the same review cycle), Version 1.1 (registry snapshot 2026-09-28), Version 1.0 (registry snapshot
2026-08-03), and Version 0.25 (full text preserved at
[`archive/docs/design/meridian-design-document-v0.25.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/design/meridian-design-document-v0.25.md))
**Source:** Ground-up rewrite of the 0.15–0.25 charter lineage. Grounded in the roadmap registry
(`docs/roadmap/data/*.yml`, reviewed 2026-10-19; program snapshot 2026-10-14), the program state and P0 readiness tracker
(reviewed 2026-10-14), the source-module registry, repository measurements taken 2026-10-16, the 2026-07 adversarial program
review (`docs/product/reviews/adversarial-program-review-2026-07.md`), the accepted W9 priority slate
(`docs/product/plans/product-roadmap-priorities-2026-07.md`, decision `DEC-PRIORITY-SLATE-001`), the
W9 acceptance decisions (`DEC-W9-ACCEPTANCE-001` through `-005`, `DEC-W9-DONE-001`), and the W10
depth slate (`docs/product/plans/w10-depth-slate-2026-07.md`, decision `DEC-DEPTH-SLATE-001`). The
version-by-version history is summarized in Section 25. Version 1.4 clarifies financial authority,
proof semantics, and acceptance requirements, and adds user-requested complementary design
candidates; it does not adopt those candidates into the delivery roadmap or certify new capability.
Version 1.5 adds user-directed fund-operations functionality under
`DEC-FUND-OPERATIONS-DIRECTION-001` and defines incremental delivery, opening-state controls,
acceptance evidence, and rollout in Sections 22.5–22.6. This registers planning scope only.
Version 1.6 records the user's expanded objectives under `DEC-TRADING-STRATEGY-DIRECTION-001`:
financial operations, strategy formulation and validation, order management, and governed
strategy execution are peer product outcomes. Section 22.7 defines the additional direction and
acceptance boundaries; it does not change existing delivery ranks or certify implementation.
Version 1.7 restates the value proposition under `DEC-VALUE-PROPOSITION-001`, following the
[2026-11-01 value-proposition review](../reviews/value-proposition-review-2026-11-01.md): one promise across
decisions, execution, and proof (Sections 1.2–1.5), a first-buyer discovery hypothesis (Section
3.1), and five design candidates (Sections 25.3.8–25.3.12). It registers no row and changes no
rank, status, acceptance, deployment envelope, or release authority.
Version 1.8 adds Section 0 — mission, strategic thesis, identity tiers, users, jobs to be done, an
integrated lifecycle diagram, a capability and maturity map, strategic alternatives, adversarial
findings, development decision principles, platform-wide financial invariants, and five new design
candidates — and generates the Section 5.3 open-row table from the registry. It registers no row and changes no rank,
status, acceptance, deployment envelope, or release authority.

## Version 1.9 (2026-12-28)

Version 1.9 reframes the charter around a principal-run investment office under
`DEC-PRINCIPAL-OFFICE-001`. Versions 1.0–1.8 described a product sold to fund administrators, fund
managers, advisers and family offices. Version 1.9 makes the principal the first user, ranks four
outcomes (holdings, books, decisions, live trading), adds event-based growth stages, replaces the
packaging and customer sections, and adds the `paused` status for work that serves later stages.
`DEC-UI-LANE-004` pauses the WPF desktop. Financial invariants, authority rules and release gates
did not change. The Version 1.8 text is at
[`5d124f17`](https://github.com/rodoHasArrived/Meridian-main/blob/5d124f17467208d8eb80fa66d25d55ada0d74adc/docs/product/meridian-design-document.md).

## Retired Snapshot: Scale of the Existing Foundation (charter Section 5.2, 2026-10-16)

Measured from the repository on 2026-10-16 (2026-07-28 figures in parentheses where the same
counting basis was reproduced):

| Dimension | Measure |
| --- | --- |
| Source projects | 42 under `src/` (41); 59 projects in `Meridian.sln` including tests and benchmarks (52) |
| Application code | 3,378 C# files (2,906) totalling ~957,000 physical lines (~806,000)¹; 13,466 lines of F# across four deterministic calculation projects (12,736) |
| Browser workstation | ~343,000 lines of TypeScript/TSX (~296,000) in 951 files (722); 230 screen modules (165); 345 test files (264) |
| Desktop workstation | 538 C# files (497) and 154 XAML views (147) in `src/Meridian.Wpf/` |
| API surface | 912 distinct `/api/...` routes (845); 922 route constants in `UiApiRoutes.cs` (855); 1,251 endpoint mappings (1,164) |
| Provider integrations | 22 provider adapter families under `src/Meridian.Infrastructure/Adapters/` (22) |
| Statement connectors | 6 formats in source: declarative CSV, OFX, IB Flex XML, Alpaca, BAI2, CAMT.053 |
| Ledger library | 154 source files in `src/Meridian.Ledger/` (142): journals, multi-currency, capital accounts, waterfalls, tax lots, valuation freshness, close, pricing, report packs |
| Tests | ~18,200 C# xUnit facts/theories (~12,950) plus ~460 F# tests across 14 .NET test projects (12), and 345 browser test files (264) |
| Durability | Write-ahead log, atomic file writes (142 source files using `AtomicFileWriter`, up from 110), checksum and audit-chain services in `src/Meridian.Storage/`; append-only governance and write-event logs for Security Master and Asset Operations |

¹ The 2026-07-28 edition reported "~242,000 lines of C#"; that basis could not be reproduced.
Both figures here count physical lines in `src/**/*.cs`, including comments and blank lines, and are
comparable with each other only.

The breadth is an asset only insofar as it is activated (Section 2.1): parts of this foundation are
not yet the wired operator path, and the W9 slate exists precisely to close that gap.

## Rewrite Discipline and Version Table (charter Sections 25.1–25.2)

### Rewrite Discipline

Version 1.0 is a consolidation, not an expansion: it adds **no** new product scope. It sharpens the
value proposition (Sections 1–2), incorporates registry facts through snapshot 2026-08-03 (the W9
slate, `W8-UX-CONSOL-001`, `W9-ASSET-010`), and encodes the activation-over-expansion, proven-slice,
and truth-discipline doctrines motivated by the 2026-07 adversarial program review. Scope changes
enter through the roadmap registry, never through this document alone. Detailed execution tracking
stays in [`docs/product/implementation-todo-list.md`](../implementation-todo-list.md).

Version 1.1 kept the same discipline: it refreshed registry facts to snapshot 2026-09-28 and added
the W10 depth slate only as already-registered rows mapped to existing invariants.

Version 1.2 is a status and measurement refresh with no new product scope. It moves to the
2026-10-14 program snapshot, re-measures the foundation, and records unregistered Security Master
foundation work as a supported foundation rather than a delivered capability.

Version 1.3 is the first version since 0.25 to add direction. It does so only through rows
registered in the same change (`DEC-CHARTER-DIRECTION-001`), so the charter still never adds scope
on its own. It also restructures the charter so status lives in one table (Section 5.3), metrics
have exact definitions (Section 1.5), and the shared state vocabulary (Section 11.8) and
operational requirements (Section 12.3) are written down.

Version 1.4 preserves Version 1.3's registered W11 direction, metric definitions, state vocabulary,
and operational targets while clarifying financial authority, measurement safeguards, domain
ownership, and operator acceptance. Six complementary design candidates extend exploration without
changing adopted scope, ranking, or acceptance. Synchronize the
[adaptation map](../../architecture/design-document-adaptation.yml) when versions or referenced
sections change, and validate versions, anchors, and local links alongside the design validators.

Version 1.5 registers fund-operations direction and defines incremental delivery and acceptance contracts. A
basic monthly-close proof precedes additional financial combinations; opening economic history,
fee-state ownership and event order, annual closing representations, report-mapping completeness,
concurrent/retry behavior, and operator rehearsal evidence become explicit. The five W12 rows retain their identifiers, ownership, planning scope, and planned posture. No runtime implementation, operator acceptance,
or release certification is asserted by these documentation revisions.

Version 1.6 records the user's expanded strategy and OMS objectives through
`DEC-TRADING-STRATEGY-DIRECTION-001` and the two W13 rows. It makes financial operations, strategy
formulation and validation, order management, and governed strategy execution peer outcomes;
retains the bounded financial close package; and specifies authority, recovery, and acceptance
requirements for the additional workflows. Existing metric formulas, delivery ranks, historical
acceptance, runtime restrictions, financial controls, and release gates remain unchanged.

Version 1.7 restates the value proposition under `DEC-VALUE-PROPOSITION-001` after an adversarial
review of a proposed expansion ([2026-11-01 review](../reviews/value-proposition-review-2026-11-01.md)). It
keeps proof as the product's noun and widens it to decisions; organizes the promise around three
buyer questions, each with a proof object and a checkable test; records a first-buyer discovery
hypothesis without changing the customer table; adds Preview Fidelity as an unregistered candidate
metric; syncs the missing `W10-BOND-001` status row; and adds five design candidates (25.3.8–25.3.12).
The review's declined elements — a configurable workflow builder, a third-party strategy
marketplace, forecasting and enterprise-risk expansion, a retail segment, an insurance segment, and
new root workspaces — stay out. The restatement itself registers no row; the same-day
`DEC-SINGLE-PRINCIPAL-001` then registers 25.3.12 as `W14-ATTEST-001`. No rank, status, acceptance,
metric formula, deployment envelope, or release gate changes.

Version 1.8 is a modernization pass, not a scope change. It adds Section 0 as the short read
(mission, thesis, identity tiers, users, jobs to be done, lifecycle, capability and maturity map,
strategic alternatives with external reference points, adversarial findings, development decision
principles, platform-wide financial invariants, and five unregistered candidates), and replaces
the hand-maintained Section 5.3 open-row table with one generated from the registry: seventeen
registry rows had been missing and eight statuses were stale. It records
emerging foundations that merged without registry rows (asset-liability views, cash-flow
scenarios, contract economics) as foundations only and flags their proximity to deferred lanes.
The Version 1.7 text remains readable at commit `cd586881`.

The superseded Version 0.25 text — including the Executive Marketecture Deck and the v0.15–v0.20
addenda in their original form — is preserved at
[`archive/docs/design/meridian-design-document-v0.25.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/design/meridian-design-document-v0.25.md).

### Version History

| Version | Change |
| --- | --- |
| Draft v1.0 (imported) | Original design draft imported from an external attachment |
| 0.15 | Accounting records and operational evidence release package; W1-W5 anchored as the operational record baseline |
| 0.16 | Private-capital operations and treasury-ledger research addendum |
| 0.17 | Shared Financial Record Explorer productization target |
| 0.18 | Operational proof layer market-gap update; Operational Evidence Graph surface |
| 0.19 | No-code provider integration manifest design |
| 0.20 | Customer-neutral operational-finance architecture clarification |
| 0.21 | LedgerGraph OS / Close, Data and Evidence Control Tower positioning; Number Passports; Verified Coverage |
| 0.22 | Reconciled with roadmap and tracker evidence (W1-W5, FREX, FINOPS complete; W6/W7 gated) |
| 0.23 | Bounded `W7-LIVE-001` governance gate promoted to complete |
| 0.24 | WPF product/UI work marked deferred |
| 0.25 | WPF desktop workstation reactivated as a co-equal lane focused on web-UI parity (`W8-WPF-PARITY-001`), superseding all earlier WPF-deferral statements |
| 1.0 | Ground-up rewrite: proven-numbers value proposition; activation-over-expansion, proven-slice, and truth-discipline doctrines; W9 slate and current registry posture incorporated; structure consolidated from 27 sections to 25 with all normative invariants preserved |
| 1.1 | Registry refresh to snapshot 2026-09-28: W9 acceptance decisions (`DEC-W9-ACCEPTANCE-001`–`005`, `DEC-W9-DONE-001`) reflected; W10 depth slate added as Section 2.6 and mapped to charter invariants; reading guide, normative-word convention, and accepted-vs-done vocabulary added. No new product scope |
| 1.2 | Refresh to program snapshot 2026-10-14: `W10-PROV-001` and `W10-JRNL-001` now in progress alongside MARK, SEAM, and LOT; W10 statuses shown in Section 2.6; `W10-CONSOL-001` first slice noted while the row stays planned; production-readiness baseline updated (CI and Production Certification green on `e0ecd952`, release still blocked); scale table re-measured 2026-10-16 with the counting basis stated; registry-driven Security Master asset-class foundation recorded in Sections 2.1, 5.5, 6.6, and 22 as unregistered; Strategy Designer note updated for the `PRD-020` fail-closed live source. No new product scope |
| 1.3 | Structure and direction: registry status consolidated into one table (Section 5.3) and removed from Sections 2.1, 2.6, and 5.5; exact formulas, scope, owners, and implementing rows for all five north-star metrics (1.5); Trading & Execution added as a bounded context, with projects outside the module target named (7.1, 7.3, 8, 9, 12.1); MVP "Later" clarified against shipped evidence, and Home Dashboard marked cross-cutting (9); canonical state vocabulary (11.8); operational and non-functional requirements (12.3); Number Passport minimal contract (22.1), contract-pack path (22.2), and planned Verified Coverage view, shadow-mode onboarding, and stakeholder verification access (22.3), registered as W11 rows under `DEC-CHARTER-DIRECTION-001` (22.4) |
| **1.4** | **Integrated clarification and complementary design: financial authority, measurement safeguards preserving W11 formulas, domain ownership, interaction acceptance, and retained passport proof; six bounded capability candidates with dependencies and acceptance scenarios. Existing W9/W10/W11 direction and acceptance preserved** |
| **1.5** | **Incremental delivery and acceptance: first monthly-close proof, conditional dependency boundaries, approved opening economic state, fee-event sequencing, pre-/post-close and opening representations, complete statement mapping, concurrency/recovery evidence, and measured operator rehearsal (22.6). All functionality is stated as Meridian requirements; the five W12 rows remain planned and unranked** |
| **1.6** | **Expanded strategy and OMS objectives under `DEC-TRADING-STRATEGY-DIRECTION-001`: peer financial-operations, strategy formulation/validation, order-management, and governed-execution outcomes; corresponding operator journeys and domain concepts; explicit manual-order authority, recovery, and acceptance boundaries (22.7). The two W13 rows are planned and unranked; existing metrics, priorities, acceptance, and release authority are preserved** |
| **1.7** | **Value-proposition restatement under `DEC-VALUE-PROPOSITION-001`: one promise across decisions, execution, and proof (1.2); honest unproven states and "every number has a passport; every decision has a trace" (1.4); Preview Fidelity as an unregistered candidate metric (1.5); first-buyer discovery hypothesis (3.1); `W10-BOND-001` status sync (5.3); five candidates — pre-trade impact preview, decision trace, decision-to-proof reference slice, explanation assistant, single-principal attestation (25.3.8–25.3.12); 25.3.12 registered the same day as `W14-ATTEST-001` under `DEC-SINGLE-PRINCIPAL-001`. No rank, status, acceptance, formula, envelope, or release change** |
| **1.8** | **Modernization: Section 0 executive summary and product identity — mission and strategic thesis, identity tiers, user and jobs-to-be-done maps, integrated lifecycle diagram, capability and maturity map, five strategic alternatives with recommended decide–act–prove framing, adversarial findings, twelve development decision principles, platform-wide financial invariants, and five unregistered candidates; Section 5.3 open-row table generated from the registry (17 missing rows and 8 stale statuses corrected). No row, rank, status, acceptance, formula, envelope, or release change** |
