# Meridian Design Document — Version 1.8

**Status:** active
**Placement:** canonical
**Owner:** core-team
**Reviewed:** 2026-12-08 (baseline `origin/main` at `cd586881`)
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
[2026-11-01 value-proposition review](reviews/value-proposition-review-2026-11-01.md): one promise across
decisions, execution, and proof (Sections 1.2–1.5), a first-buyer discovery hypothesis (Section
3.1), and five design candidates (Sections 25.3.8–25.3.12). It registers no row and changes no
rank, status, acceptance, deployment envelope, or release authority.
Version 1.8 adds Section 0 — mission, strategic thesis, identity tiers, users, jobs to be done, an
integrated lifecycle diagram, a capability and maturity map, strategic alternatives, adversarial
findings, development decision principles, platform-wide financial invariants, and five new design
candidates — and generates the Section 5.3 open-row table from the registry. It registers no row and changes no rank,
status, acceptance, deployment envelope, or release authority.

> **Status facts in this charter are snapshots.** Where a registry row and this document disagree,
> the registry (`docs/roadmap/data/roadmap-items.yml`) wins; fix this document rather than citing
> it. This charter owns the *why* and the *invariants*; the registry owns *status*; the
> implementation tracker owns *execution*.

### How to Read This Document

| If you need… | Read |
| --- | --- |
| The short read: mission, identity, lifecycle, maturity, and how to decide what to build | [Executive summary and product identity](#0-executive-summary-and-product-identity) |
| What Meridian sells and why it wins | [Value proposition](#1-value-proposition), [delivery strategy](#2-value-delivery-strategy), [customers](#3-market-and-customers) |
| The three questions every surface answers, and how each is proven | [Product promise](#12-the-product-promise) |
| Who uses it and what each decision must retain | [Operating journeys](#4-users-stakeholders-and-operating-journeys) |
| What is built, accepted, and in flight today | [Implementation baseline](#5-current-implementation-baseline) and [current roadmap](../roadmap/generated/ROADMAP_SUMMARY.md) |
| Domain scope, ownership, and initial package boundaries | [Domain catalog](#6-functional-domain-catalog) through [business object model](#10-core-business-object-model) |
| Non-negotiable records, access, and automation rules | [System of record](#11-system-of-record-strategy), [tenancy](#13-tenancy-strategy), [permissions](#14-permission-strategy), [configuration](#20-extensibility-and-configuration-strategy), [AI](#21-governed-autonomy-and-responsible-ai) |
| Integration, reporting, and evidence strategy | [Integrations](#17-integration-strategy), [reporting](#18-reporting-strategy), [evidence](#19-document-and-evidence-strategy) |
| Target architecture, Number Passport, and first package | [Target architecture and wedge](#22-target-architecture-and-product-wedge), [foundational slice](#23-foundational-product-slice) |
| What may be claimed and what is out of scope | [Scope gates and claim rules](#24-roadmap-alignment-scope-gates-and-claim-rules) |
| Shared evidence/accounting states and operational requirements | [State vocabulary](#118-canonical-state-vocabulary), [operational requirements](#123-operational-and-non-functional-requirements) |
| Metric definitions and calculation safeguards | [Metrics](#15-north-star-metrics), [measurement contract](#16-measurement-contract) |
| Complementary capabilities to evaluate next | [Design candidates](#253-complementary-capability-candidates) |
| Pre-trade impact preview, decision trace, and single-principal attestation | [Decision-to-proof candidates](#2538-pre-trade-financial-impact-preview) |
| Fund operations, delivery dependencies, acceptance, and rollout | [Fund operations](#225-fund-operations-depth), [delivery and acceptance](#226-delivery-acceptance-and-rollout) |
| Strategy formulation, order management, and governed execution | [Strategy and order-management direction](#227-strategy-and-order-management-direction) |

Normative words: **must / must never** mark invariants that hold in every profile; **direction**
marks an accepted hardening target tied to a registry row that is not yet complete. **Candidate**
marks a design proposal, not adopted scope, a delivery date, or implementation evidence.
Normative requirements describe the required behavior; their presence does not establish that the
current implementation satisfies them. The owning roadmap and readiness evidence establish that.

**Status lives in one place.** Registry status words (`planned`, `in_progress`,
`ready_for_acceptance`, `accepted`, `done`) and the decisions behind them appear only in
Section 5.3. Other sections describe capability posture and intent and point to Section 5.3, so a
status refresh edits one table.

---

## 0. Executive Summary and Product Identity

*Added in Version 1.8. This part is the short read: what Meridian is, why it exists, who it serves,
how its capabilities fit together, how mature each part is, and how to decide what to build next.
Sections 1–25 hold the detailed promise, invariants, and direction. Section 0 adopts no scope and
changes no registry status; where it summarizes status it points to Section 5.3.*

### 0.1 Mission and Strategic Thesis

**Mission.** Give a small investment and financial-operations team one self-hosted system in which
every decision, order, position, entry, and reported number can be traced to its sources,
reproduced as of any date, and shown honestly when it cannot yet be proven.

**Strategic thesis.** Investment work is fragmented by function: research in notebooks, data in
vendor terminals, orders in broker portals, positions with custodians, terms in documents, books in
a general ledger, and reports in spreadsheets. Each tool can be good on its own. The cost appears
at the joins: re-keying, reconciling after the fact, and reconstructing why a number is what it is.
Meridian's bet is that the joins are where a small team loses the most time and the most trust, and
that one shared model of instruments, events, evidence, and authority makes the joins cheap. The
thesis has three parts:

1. **Shared economic identity.** One Security Master, one economic-event spine, and one ledger mean
   that research, the order ticket, the position, the journal, and the report refer to the same
   thing (Sections 10–11).
2. **Proof as a by-product.** Provenance, reconciliation, approval, and evidence are recorded while
   work happens, so audit-ready support is not a separate project (Sections 1.2, 19, 22.1).
3. **Truthful states.** Missing, stale, simulated, and unsupported data is shown as such. Honesty is
   cheaper to build in than to retrofit, and it is the property buyers can check (Section 2.3).

This is a positioning hypothesis tested through customer discovery and operator acceptance. It is
not evidence of demand, product-market fit, or superiority over any named product.

### 0.2 Product Identity in Tiers

Meridian began as market-data ingestion and backfill. It now spans research, execution, portfolio
records, accounting, reconciliation, and reporting. The tiers below state which parts define the
product and which support it. A tier is not a maturity claim; Section 0.5 and Section 5.3 own
maturity and status.

| Tier | Capabilities | Why it sits here |
| --- | --- | --- |
| **Core identity** | Evidence-backed financial records: provenance, reconciliation, ledger authority, Number Passport, truthful states | This is what makes the other capabilities trustworthy and what differs most from a stack of separate tools |
| **Established peer objectives** (`DEC-TRADING-STRATEGY-DIRECTION-001`) | Financial operations; strategy formulation and validation; order management; governed strategy execution | Registered outcomes with their own acceptance (Section 22.7) |
| **First-class specialization** (`DEC-FUND-OPERATIONS-DIRECTION-001`) | Fund and private-capital operations: NAV, capital activity, fees, waterfalls, investor statements, intercompany | Deepest demonstrated accounting workflows; customer-neutral core stays the root model (Section 1.3) |
| **Demonstrated supporting capabilities** | Market-data ingestion, backfill, cross-provider validation, Security Master, instrument economics, statement connectors, Evidence Vault, governed reporting | Feed the core; valuable alone but not the reason to choose Meridian |
| **Emerging foundations** (source evidence, partial or no registry row) | Asset-liability views and funding ladders, cash-flow scenarios, contract-economics builder, multi-book comparison, external GL posting, setup assistant, sealed research working sets, read-only MCP investigation tools | Built and tested; operator reachability, acceptance, and scope boundaries still to be settled (Section 0.8) |
| **Deferred** | Live payment execution, enterprise risk, forecasting engines, complex capital structure, broad portal, no-code workflow designer, broad collaboration | Reopen only through `docs/product/deferred-expansion-boundaries.md` |
| **Excluded** | Mobile clients, retail investing, investment advice, research-data vending, strategy marketplace, EMS/algorithmic venue, CRM/cap table, outsourced services, autonomous accounting agents | Section 1.3 and Section 24 |

### 0.3 Who Meridian Serves

| User | Adopted or exploratory | Value available from current and intended capability |
| --- | --- | --- |
| Fund CFO / controller / fund accountant | Adopted (Section 3.1) | Close readiness, reconciliation, NAV support, governed reports with line provenance |
| Fund administrator and operations analyst | Adopted | Statement intake, break management, evidence packages |
| Private fund manager, family office, RIA | Adopted customer types | Consolidated records across entities and accounts; single-principal attestation for self-directed operation (`W14-ATTEST-001`) |
| Portfolio manager and trader | Adopted objective users (Section 22.7) | Governed orders, pre-trade controls, broker-confirmed lifecycle, positions that reconcile to the books |
| Quantitative researcher | Adopted objective user | Reproducible backtests over retained data, research-to-paper continuity, provider-sensitivity evidence |
| Treasury and liquidity specialist | Exploratory | Cash and funding views exist as foundations; treasury payment execution is deferred |
| Developer / system administrator | Supporting | Local install, setup assistant, provider SDK, MCP tools, diagnostics |
| Auditor, tax adviser, investor (external reviewer) | Collaborative, bounded | Read-only verification of delivered packages (`W11-STAKE-001`, planned) |

No new customer segment or commercial commitment is introduced by this table.

### 0.4 Jobs to Be Done

Meridian is described below by the work users need done rather than by module. "Today" names the
strongest existing support; "Gap" names what still blocks the full outcome. Status words follow
Section 5.3.

| Job | Today | Gap |
| --- | --- | --- |
| Decide whether a number can be trusted | Provider trust gate, data-confidence checks, proof drawer on posted amounts (`W10-PROV-001`) | Passport across all amount surfaces (`W11-PASSPORT-001`) |
| Understand an instrument's economics | Security Master, bond analytics and contractual cash flows (`W10-BOND-001`), contract-economics builder | Runtime contract packs for profile-backed classes (`W11-PACK-001`) |
| Find and investigate an opportunity | Screening and options-chain exploration over licensed or public data | No research-data vending by design; opportunity discovery is a candidate (0.9) |
| Formulate and validate a strategy | Backtesting, paper sessions, promotion evidence (W2, W3, W6) | Full studio workflow (`W13-STRAT-001`) |
| See what a trade will do before placing it | Pre-trade risk rules, connection-term checks before dispatch | Financial impact preview (candidate 25.3.8) |
| Prepare and supervise authorized orders | Kill switch, fat-finger and notional rules, live-readiness gate | Operator OMS workbench (`W13-OMS-001`) |
| Know the portfolio's position and its financing | Portfolio records, lots, asset-liability foundation | Lot convergence (`W10-LOT-002`), returns (`W10-PERF-001`) |
| Reconcile expected and actual activity | Statement connectors, CAMT.053/BAI2 intake, split matching, tolerance profiles | Break clustering and taught rules (`W10-RECON-002`, `-004`) |
| Account for transactions across books | Event spine, immutable journal, multi-book comparison | Book/basis/FX workbench (`W12-BOOK-001`) |
| Close a period | Close control center, checklists, governed reopen | Unified readiness (`W10-SEAM-001`), year-end (`W12-YEND-001`) |
| Produce a trustworthy report | Governed report packs, line provenance, client-grade exports | Statement control pack (`W12-FINRPT-001`) |
| Reconstruct a past decision or number | Retained runs, audit chain, sealed research working sets | Decision Trace (candidate 25.3.9), as-of reconstruction (candidate 0.9) |
| Diagnose an operational problem | Diagnostics, setup assistant, provider connection evidence | Operator-reachable self-diagnosis across domains |

### 0.5 The Integrated Lifecycle

The investment lifecycle below shows where Meridian provides continuity and where gaps remain.
Completing one stage never establishes authority or acceptance for the next (Section 1.2).

```mermaid
flowchart LR
  subgraph Know["Know"]
    A[Acquire data<br/>providers, statements, imports] --> B[Validate and reconcile sources]
    B --> C[Security Master<br/>instrument economics]
  end
  subgraph Decide["Decide"]
    C --> D[Research and screening]
    D --> E[Strategy and backtest]
    E --> F[Paper validation]
    F --> G[Portfolio construction<br/>and feasibility]
  end
  subgraph Act["Act"]
    G --> H[Pre-trade controls<br/>and authority]
    H --> I[Order management]
    I --> J[Broker execution]
  end
  subgraph Prove["Prove"]
    J --> K[Settlement and cash]
    K --> L[Event spine and ledger]
    L --> M[Reconciliation]
    M --> N[Close]
    N --> O[Reporting and delivery]
  end
  O -. performance, exceptions .-> D
  M -. breaks .-> B
```

| Stage group | Continuity today | Principal gap |
| --- | --- | --- |
| Know | Strong: trust gate, cross-provider validation, statement lineage, Security Master exchange | Point-in-time universes are not yet a declared product object |
| Decide | Bounded: one governed promotion path (W6) and research continuity (W3) | Strategy studio breadth (`W13-STRAT-001`); no consequence preview yet |
| Act | Bounded: safety rules, live gate, Alpaca fill streaming | Operator OMS and recovery (`W13-OMS-001`); one broker family proven |
| Prove | Strongest: event spine, immutable journal, reconciliation, close, report packs | Passport coverage, unified close readiness, year-end |

### 0.6 Capability and Maturity Map

Maturity vocabulary: **Accepted** (operator-accepted registry evidence), **Implemented** (merged
and tested, not accepted), **Foundation** (reusable source, partial operator reach), **Planned**,
**Deferred**. Row status is in Section 5.3; source detail in Section 5.5 and the
[source mesh](../source/README.md).

| Domain | Strategic purpose | Maturity | Authoritative owner | Key boundary |
| --- | --- | --- | --- | --- |
| Market data and providers | Trustworthy inputs | Accepted (W1) | Data & Integration | Provider capability ≠ entitlement ≠ account authority |
| Security Master and instruments | One identity for every instrument | Implemented; class plumbing accepted (`W11-PACK-002`) | Reference Data | Terms are versioned; packs add classes without ledger change |
| Research and backtesting | Reproducible evidence for decisions | Accepted bounded path (W3, W6) | Research & Analytics | No claim of predictive accuracy |
| Strategy lifecycle | Hypothesis to governed promotion | Implemented foundation; `W13-STRAT-001` in progress | Strategy | Promotion needs evidence plus authority |
| Orders and execution | Governed, recoverable order flow | Accepted safety and fill streaming (W9); OMS in progress | Trading & Execution (`W11-EXEC-001`) | No live authority by documentation |
| Portfolio and lots | Positions that reconcile to the books | Accepted spine (`W9-ASSET-010`); lot convergence in progress | Portfolio | Lots and journal share one transaction boundary |
| Financing, liquidity, ALM | See obligations and funding | Foundation | Treasury (provisional) | Forecasting and enterprise risk deferred |
| Accounting and ledger | Single source of posted truth | Accepted; multi-book compare implemented | Accounting & Ledger | Posted entries are immutable; corrections reverse and rebook |
| Intercompany | Governed eliminations and accruals | Several W12-IC rows accepted or ready | Accounting & Ledger | Advisory confirmation unless policy opts in |
| Reconciliation | Expected vs actual, with lineage | Accepted (W4, W5X, W9) | Reconciliation | Tolerances are governed and versioned |
| Close | Controlled period completion | Accepted control center; unification in progress | Financial Operations | Period locks hold |
| Reporting | Releasable, provable deliverables | Accepted (W4, `W9-REPORT-005`) | Reporting | Release requires approval and provenance |
| Evidence and documents | Retained support | Accepted Evidence Vault boundary | Evidence | Portal collaboration deferred |
| Governance and identity | Scoped authority | Accepted (`W9-GOV-008`) | Identity & Access | Single-principal only via labeled attestation |
| AI and automation | Faster preparation, never authority | Read-only MCP tools; draft-only runners | Platform | Deterministic services stay authoritative |
| External GL interoperability | Coexist with incumbent books | In progress (`W12-EXTGL-001`) | Accounting & Ledger | Meridian never overwrites its own posted entries |

### 0.7 Strategic Alternatives Considered

Version 1.8 compared five directions against current source, the registry, and solo-development
economics. The comparison informs prioritization; it adopts nothing.

| Strategy | Thesis | Strengths | Risks | Verdict |
| --- | --- | --- | --- | --- |
| **A. Evidence and reconciliation platform** | Win on provable numbers for operations teams | Deepest current evidence; clear buyer; checkable | Commodity overlap with close tools; ignores built trading capability | Keep as the **core** |
| **B. Research-to-execution workstation** | Win on reproducible research and governed trading | Large existing backtest and execution code; LEAN-style engines show demand | Crowded; broker certification burden; performance claims tempting and unsupportable | Keep as a **peer objective**, bounded by authority |
| **C. Whole-balance-sheet operating system** | Model every asset, liability, and obligation | Distinctive for family offices; ALM foundations exist | Breadth explodes maintenance; drifts into deferred forecasting and risk | **Defer** beyond contract packs |
| **D. Fund-administration specialist** | Win one vertical deeply | Strongest accounting evidence | Narrows identity; vertical competitors are mature | Keep as a **specialization**, not the root |
| **E. Integrated decide–act–prove loop** (recommended framing) | Value comes from A and B sharing one model, so consequences are visible before and provable after | Uses what exists; differentiates at the joins; testable via Preview Fidelity | Requires discipline to finish joins before adding domains | **Recommended direction for evaluation**, consistent with `DEC-VALUE-PROPOSITION-001` |

External reference points (vendor-reported, checked 2026-12-08, used for philosophy rather than
feature counts): [QuantConnect LEAN](https://www.quantconnect.com/docs/v2/lean-engine/getting-started)
shows that an open research-to-live engine with local data and pluggable brokers is established, so
Meridian should not compete on engine breadth; [Arcesium Aquata and UBOR](https://www.arcesium.com/aquata)
separate a governed data platform from the accounting book of record, which supports Meridian's
split between observations and posted truth; [Addepar](https://addepar.com/family-office-software)
centres family-office value on aggregation and ownership modeling across entities, which supports
the entity and consolidation work but at an enterprise service scale Meridian should not copy.

### 0.8 Adversarial Findings (Version 1.8 Review)

1. **The charter's status table had drifted.** Seventeen registry rows were missing from Section 5.3
   and eight statuses were stale (for example, `W13-STRAT-001`, `W13-OMS-001`, and `W14-ATTEST-001`
   are `in_progress`, not `planned`). Version 1.8 replaces the hand-maintained open-row table with
   one generated from the registry, because a manual status table is itself a maintenance cost
   (Principle P10 below).
2. **Foundations are landing outside the registry.** Asset-liability views, cash-flow scenarios,
   and the contract-economics builder merged without registry rows and sit close to the deferred
   forecasting and enterprise-risk lanes. They are recorded here as foundations only. They should
   either receive bounded rows or stay explicitly analytical (`Projected`, never posted, no risk
   cockpit) so they do not reopen deferred lanes by accumulation.
3. **Breadth is outrunning operator reach.** Many capabilities are tested libraries or APIs without
   an accepted operator path. Activation Ratio (Section 1.5) remains unmeasured. Activation should
   precede new domains.
4. **One broker family carries the execution story.** Governed execution claims rest on one accepted
   broker path with recorded caveats (`W9-ALPACA-004`). Broker breadth should follow recovery and
   trace quality, not precede it.
5. **The P0 release gate remains open.** Accepted rows are bounded capability acceptances; no
   deployment profile is certified ([production readiness, 2026-11-14](history/production-readiness-2026-11-14.md)).
6. **Identity risk.** Peer objectives plus a fund specialization plus emerging ALM can read as "does
   everything". Section 0.2's tiers and Strategy E are the answer: one model, several entry points,
   one proof chain.

### 0.9 Development Decision Principles

Use these to evaluate any proposal, including those made by AI coding agents. A proposal that fails
P1–P3 should not proceed without an explicit owner decision.

| # | Principle | Test |
| --- | --- | --- |
| P1 | **Correctness before breadth** | Does it preserve conservation, currency, basis, provenance, idempotency, and posted immutability (Section 0.10)? |
| P2 | **Authority stays deterministic and human-granted** | Does any AI, script, or projection become able to post, release, pay, or trade without approval? If so, stop |
| P3 | **Scope enters through the registry** | Is there a row, or is this a bounded slice of one? Documentation alone adopts nothing |
| P4 | **Activate before expanding** | Is there built capability this could wire instead of new infrastructure? |
| P5 | **Finish a join before adding a domain** | Does it connect two existing stages (Section 0.5) or open a new one? Prefer the join |
| P6 | **Reuse the shared seam** | Do browser and WPF consume the same contract? No client-owned product state |
| P7 | **Configurable within declared invariants** | Is the variability a governed declaration (policy, profile, pack) rather than arbitrary code? |
| P8 | **Local first** | Does it work single-node with local storage, without new required services or data egress? |
| P9 | **Honest by default** | Does every new number have a truthful unproven state? |
| P10 | **Maintenance is a cost** | Will a solo developer keep it correct for a year: tests, methodology, docs, provider churn? |
| P11 | **Depth over surfaces** | Does it fit inside the seven roots without a new root workspace? |
| P12 | **External where mature** | Would integrating an established tool serve users better than rebuilding it? |

### 0.10 Platform-Wide Financial Invariants

These hold in every domain and profile; domain sections add specifics.

* **Conservation:** money and quantity are neither created nor lost across a transformation; every
  difference is an explicit, attributed event.
* **Units and currency:** amounts carry currency and quantities carry units; no implicit FX; cross-
  currency comparison requires a dated, sourced rate or is refused.
* **Precision:** decimal arithmetic with declared minor-unit rounding; no binary floating point for
  money.
* **Missing is not zero:** unknown, unavailable, and zero are distinct states end to end.
* **Time:** effective time and recorded time are separate; any figure is reproducible as of a stated
  snapshot.
* **Basis separation:** each book declares its accounting basis; books are compared, never blended.
* **Provenance:** every derived figure names its sources and method version.
* **Idempotency:** replays and retries produce no duplicate economic effect.
* **Ledger authority:** posted entries are immutable; corrections reverse and rebook.
* **Authorization:** consequential actions (live orders, posting, close, release, payment) require
  scoped human authority recorded with evidence.

Accounting treatments and methodologies remain owned by their domain policies and ADRs; this list
invents none.

### 0.11 Design Candidates Introduced in Version 1.8

Candidates only (Section 24 claim rules). Each would need a registry row before implementation.

| Candidate | Outcome | Builds on | Main risk |
| --- | --- | --- | --- |
| **Conservation monitor** | Continuous check that cash, quantity, and value are conserved across intake → spine → ledger → report, with breaks named | Event spine, reconciliation, proof drawer | Alert noise; must reuse tolerance profiles |
| **As-of reconstruction** | Rebuild any position, balance, or report line as known at a past recorded time, with the evidence then available | Retained snapshots and runs, hash-chained audit, sealed research sets | Storage and replay cost |
| **Decision-stability check** | Show whether a backtest or allocation conclusion survives provider, parameter, and window changes | Provider-sensitive research, source agreement evidence | Must not imply predictive validity |
| **Obligation and liquidity horizon** | Known contractual cash obligations and funding over a declared horizon from posted terms only | Contract economics, ALM foundation, bond schedules | Must stay contractual, not forecasting (deferred lane) |
| **Workflow rehearsal** | Run a close or order workflow against a synthetic world before live use | Synthetic financial worlds, `W9-REHEARSAL-012` | Synthetic results must never count as verified |

---


## 1. Value Proposition

### 1.1 The Problem Meridian Sells Against

Investment organizations run on numbers nobody can cheaply verify. Positions live with custodians,
cash lives with banks, terms live in documents, economics live in spreadsheets, entries live in a
general ledger, and deliverables are re-typed into spreadsheets and PDF at the end of every period. Trust
is assembled by hand: operators reconcile after the fact, controllers sign what they cannot fully
trace, and auditors reconstruct lineage months later at billable rates.

Meridian's positioning hypothesis is that customers still spend too much effort assembling proof
across otherwise capable tools:

* Portfolio systems show holdings and performance; cross-system evidence may require separate work.
* Accounting systems record entries; operational source evidence may live outside the ledger.
* Close-management tools coordinate tasks across data and accounting systems.
* Fund administrators provide certification services with their own review and delivery cycles.
* Trading and portfolio tools show what an order does to a position; its cash, income, and
  accounting consequences often surface only after the trade, in a different system.

The opportunity includes investment decisions whose financial consequences are visible before
commitment, decisions carried through a verifiable strategy and order lifecycle, and financial
numbers delivered with their proof. These are customer-discovery hypotheses, not verified claims
that every competing product lacks a capability.

### 1.2 The Product Promise

> **Meridian shows you what a decision will do before you make it, records what actually
> happened, and proves every number that results — and says plainly which numbers it cannot
> prove yet.**
>
> Ask any question. Verify every answer.

In short: **decide with consequences, execute under control, prove the result.**

Proof is the product's noun. A number is **proven** when its evidence chain is current,
reconciled, approved, and reconstructable on demand. A decision is **traced** when its intent,
the consequences previewed before it, the authority and controls that admitted it, the broker or
simulator observations that followed, and its accounting handoff are retained and linked. These
definitions are the product's unit of value and its quality bar; Verified Coverage (Section 1.5)
remains the primary metric. Meridian is not a dashboard with an audit trail bolted on; it is the
governed system underneath the dashboard. Its honesty is part of the promise: a figure or decision
whose support is incomplete is shown as unproven, never as implicitly complete (Section 2.3).

Every Meridian surface answers one of three questions. Each answer has a proof object and a test
a buyer can run:

| Question | What Meridian does | Proof object | Buyer-checkable test | Workspaces |
| --- | --- | --- | --- | --- |
| **What happens if I do this?** | Previews a proposed trade's cash, accrued income, exposure, limit verdicts, and projected journal lines from the same terms, marks, lot method, and rules that will book it | Retained preview on the order intent, labeled `Projected` and never posted (candidate, Section 25.3.8) | Preview Fidelity (candidate, Section 1.5): the retained preview, re-evaluated at the actual fill terms, reproduces the posted effects or names the divergence | `Strategy`, `Portfolio`, `Trading` |
| **What actually happened?** | One governed OMS for operator-directed and strategy-generated orders, broker-confirmed lifecycle, and recovery without duplicate effects (Section 22.7) | Decision Trace (candidate, Section 25.3.9) | Every executed order resolves a complete trace, or names the missing link | `Trading` |
| **Can I prove it?** | Reconcile, book, close, and report, with every amount opening its proof | Number Passport (Section 22.1) | Verified Coverage (Section 1.5) | `Accounting`, `Reporting`, `Data` |

**Every number has a passport; every decision has a trace.** The integration claim is testable
because the preview, the OMS handoff, and the books use the same engines: the front office and
the books cannot silently disagree about the same trade. Each question delivers a bounded outcome
on its own. Strategy research and order management do not wait on a completed close, and an
executed order does not accept its downstream accounting, close, or reporting workflow.

For financial operations, the third answer compounds:

1. **Audit-ready truth on demand.** The proof chain is produced by the workflow itself, not
   assembled after it. Close binders, NAV support, and statement packages fall out of normal
   operation.
2. **Operating leverage under governance.** Routine ingestion, matching, drafting, and packaging
   are automated inside deterministic controls, so one operator governs more entities, books, and
   accounts without weakening approval, evidence, or period-lock discipline.
3. **A close that compounds.** Every resolved exception, approved mapping, and certified dataset
   makes the next period faster. Proof is an asset that accrues, not a cost that recurs.

**Start anywhere; every record joins the same chain.** Importing a statement yields reconciled
positions; running a strategy yields paper positions that reconcile; placing an order yields a
trace that books. An entry point that cannot yet join the chain says so (Activation Ratio,
Section 1.5). **Controls follow consequence:** research and simulation need no credentials or
approvals because they hold no authority, while execution, posting, close, and release keep their
full controls.

Meridian competes on proof, honest unproven states, consequence preview, integration for teams
that run the front office and the books together, and local data ownership. It does not compete on
asset-class breadth, research-data content, execution algorithms, or enterprise scale. It does not
promise better returns or better decisions; it promises knowable consequences and checkable
records. The Section 25.3 candidates named above are design proposals, not shipped capability.

The financial-operations question remains:

> Can Meridian prove, book, reconcile, approve, and report this number?

Strategy and trading surfaces must also answer: which strategy or operator instruction produced
this order, which scope and controls authorized it, what did the broker confirm, and how are its
portfolio and accounting effects reconciled? The registered outcomes in Section 22.7 require their
own bounded acceptance evidence; the existing financial-proof metrics do not certify execution
quality or strategy performance.

And the design law for every operator action remains:

1. What changed?
2. Who approved it?
3. Why did it remain blocked?

### 1.3 What Meridian Is — and Is Not

Meridian is a modular, configurable, self-hosted platform for financial operations, strategy
formulation and validation, order management, and governed strategy execution. It serves fund
administrators, private fund managers and fund CFOs, registered investment advisors, family
offices, and hybrid institutional teams, including their researchers, portfolio managers, traders,
and financial operators. Fund management is a first-class **specialization**, not
the platform root model: core language, contracts, and new architecture use customer-neutral
concepts — organization, entity, portfolio, account, book, period, transaction, operational event,
obligation, strategy, strategy run, order, execution report, evidence, approval, journal, report,
audit trail — and reserve fund, investor, capital
account, and fund event for workflows that are explicitly fund/private-capital specific.

For Meridian-posted books, **Meridian is the source of all ledger truth**. During shadow adoption,
the customer's external official books retain their authority until a governed cutover; Meridian
owns the parallel records it posts and the evidence it retains. External accounting imports never
overwrite Meridian-posted entries. Section 11.3 defines the authority boundary by adoption phase.

Order management and strategy execution are explicit objectives, including operator-directed
orders and strategy-generated orders. Supported asset classes, order types, brokers, accounts,
execution modes, and deployment profiles must be declared and proven separately. This scope
decision does not enable live trading, grant account authority, or establish OMS/EMS replacement
coverage for any particular customer.

Meridian is **not**:

* a CRM or cap-table platform,
* a payment processor or live bill-pay operation,
* a broad self-service investor portal,
* a mobile-first product (there is no mobile lane; see Section 5.4),
* a generic no-code workflow builder,
* an enterprise risk or forecasting suite detached from operational records,
* an outsourced services operation,
* a research-data vendor or an investment-advice product: research in Meridian is retained
  research records (theses, assumptions, linked evidence, review) over data the customer already
  licenses or public sources such as SEC EDGAR,
* a marketplace that distributes third-party executable strategies,
* an execution-management system or algorithmic execution venue,
* a retail investing application,
* an autonomous accounting agent. AI may extract, match, summarize, detect discrepancies, and
  draft — it must never bypass operator approval, retained evidence, ledger controls, period
  locks, segregation of duties, report release checks, or payment controls (Section 21).

A **self-directed principal** — one person who both prepares and approves, typically inside the
Single Family Office profile — is a supported operating posture only through the explicit,
labeled single-principal attestation registered as `W14-ATTEST-001` under
`DEC-SINGLE-PRINCIPAL-001` (Section 25.3.12; status in Section 5.3). It is not a retail product
segment, and it never presents a self-attested result as independently reviewed.

### 1.4 Differentiation

Meridian's value must be demonstrated through seven product requirements. Each is evaluated through
the complete operator workflow, its retained proof, and the customer's observed operating result:

1. **Verifiable financial data.** Provenance, evidence retention, reconciliation state, approvals,
   and report-line lineage are first-class, user-visible product objects — culminating in the
   Number Passport (Section 22).
2. **Truthful-by-construction operations.** The product never lies about its own state. Simulated,
   sample, or synthetic data is loudly labeled; unsupported persistence fails closed; missing or
   stale evidence renders as `review-required` or `blocked`, never as implicit success; a figure
   Meridian cannot yet prove is shown as unproven, with the missing link named. Honesty is a design
   requirement to validate in every supported workflow (Section 2.3).
3. **Every number has a passport; every decision has a trace.** Strategy formulation,
   backtesting, paper validation, authorized live promotion, order entry and lifecycle management,
   execution, reconciliation, accounting, close, and delivery are direct product outcomes.
   Meridian's codebase carries bounded trading and close capabilities (Section 5); Section 22.7
   defines the additional strategy and OMS direction. The connection is demonstrated, not
   asserted: a pre-trade preview, the order's trace, and the posted result use the same terms,
   marks, and rules, so their agreement is testable (Preview Fidelity, Section 1.5). Customer
   evaluation must establish the value and supported coverage of each workflow and their
   connections.
4. **Whole-balance-sheet modeling.** Assets, liabilities, commitments, guarantees, collateral, tax
   obligations, intercompany balances, and contingent exposures are modeled as equal citizens
   through contract packs (Section 22).
5. **Lower-risk adoption.** Shadow-mode onboarding produces read-only parallel views,
   opening-balance reconciliations, evidence-backed consolidation reports, and close-readiness
   scores before a customer migrates official books.
6. **Contract-driven extensibility.** New asset and liability coverage arrives through governed
   packs — schemas, lifecycle events, valuation methods, accounting rules, validations, reporting
   taxonomy — without redesigning the core ledger (Sections 20, 22).
7. **Collaborative distribution.** Auditor, tax, attorney, investment-manager, valuation, banking,
   investor, family-member, and advisor roles are inexpensive or free to add, so evidence review,
   document requests, approvals, and report delivery expose Meridian to the customer's entire
   professional network (Section 2.4).

### 1.5 North-Star Metrics

Verified Coverage is the primary metric; the others make it actionable. All are product design
targets that must be implemented as honest, evidence-backed telemetry — none are shipped-metric
claims until the roadmap registry accepts them.

| Metric | What it drives |
| --- | --- |
| **Verified Coverage** (primary) | The product promise itself; the sales demo; the renewal story. |
| Time to First Proof | Onboarding quality; the one-command seeded demo on durable storage (`W9-DEMO-002`) is the baseline it is measured from. |
| Proof Latency | Operational speed; close compression. |
| Governed Touchless Rate | Operating leverage without governance erosion. |
| Activation Ratio | The activation-over-expansion strategy (Section 2.1); keeps built-but-unwired capability visible as debt, not as breadth. |

**Definitions.** Each metric is computed for a declared scope (tenant, plus entity, book, and
period where they apply) and must be reproducible: recomputing from the same retained snapshot gives
the same value, and every published value records the snapshot, policy version, and computation
time it came from. None is computed today; the registry row that implements each one is named.

| Metric | Formula | Counted as verified / in scope | Owner lane | Implementing row |
| --- | --- | --- | --- | --- |
| Verified Coverage | **By value** (headline): Σ\|amount\| of verified items ÷ Σ\|amount\| of all reported asset and liability items at period end. **By count**: verified items ÷ all items. Both are shown together, so a few large verified balances cannot hide many small unverified ones. | An item is verified only when all four hold: its Number Passport evidence status is `Ready` (Section 11.8); a completed reconciliation covers it for the period with no open break above tolerance; its approval is recorded; and its supporting evidence is retained. Items derived from simulated, sample, fixture, or demo inputs stay in the denominator and never in the numerator. | Accounting and Ledger | `W11-COVER-001` |
| Time to First Proof | Time from the first successful host start on durable storage to the first item that becomes verified (as above) on non-simulated data. The seeded demo is measured separately and labeled as such. | One measurement per tenant onboarding. | Data Confidence and Validation | Not registered |
| Proof Latency | For each record class, the median and 95th percentile of (verified-at − source-received-at) over items verified in the period. | Only items that became verified in the period; items still unverified are reported as an aging count beside it, not dropped. | Data Confidence and Validation | Not registered |
| Governed Touchless Rate | Items advanced under an active, approved straight-through policy with no per-item human action ÷ all policy-eligible items in the period. | Eligibility follows Section 21: material or high-risk classes are never eligible and are excluded from both terms. A sampled-and-reviewed item still counts as touchless; an item a reviewer changed does not. | Accounting and Ledger | Not registered |
| Activation Ratio | Capabilities reachable from an operator surface in a supported profile ÷ all shipped capabilities. | Shipped means a registry row that is `accepted` or `done`, plus each supported foundation listed in Section 2.1. Reachable means an operator can start it from the browser or WPF workstation without a developer tool. | Core Team | Not registered |

**Candidate companion metric (not one of the five; unregistered).** **Preview Fidelity** tests the
decision-side promise in Section 1.2. For executed orders in a declared scope that carry a retained
pre-trade preview (Section 25.3.8), it is the share whose posted cash and journal effects equal the
retained preview re-evaluated at the actual fill price, quantity, and trade and settlement dates.
Every mismatch is listed by cause: unsupported treatment, changed terms or mark, changed lot
selection, or engine divergence. Orders without a retained preview are reported as an excluded
count, never dropped. It has no owner lane, implementing row, baseline, or target until a registry
decision adopts it, and it does not alter any formula above.

### 1.6 Measurement Contract

Section 1.5 owns the formulas, scope, owners, and implementing rows. These safeguards refine their
calculation without changing the value-weighted Verified Coverage headline, accompanying count,
onboarding clock, sampled-review treatment, or shipped-capability inventory. Every observation
retains its eligible population, exclusions, source events, definition/policy version, and evaluated
snapshot. Baselines and numerical targets remain unmeasured/unset until recorded evidence and a
product decision establish them.

For coverage, identify distinct leaf asset/liability assertions by owner scope, financial object,
book, basis, and as-of date. Repeated display lines and parent totals do not create extra items.
Freeze the inventory before evaluation: missing evidence, unmatched records, and simulated inputs
remain in the denominator, with simulated items never verified. Incomplete inventories or unknown
valuations make the corresponding coverage provisional; do not omit them to manufacture 100%.

Value coverage uses the absolute amounts defined in Section 1.5 in a declared reporting currency
and valuation basis. Do not net liabilities against assets. Show asset and liability breakdowns
alongside the combined value and count figures; unavailable FX limits the value-based result.
A zero denominator is not applicable, never 100%. An item requires the canonical `Ready` evidence
state plus the reconciliation and approval conditions in Section 1.5; unknown requirements and
waived failures cannot silently become verified.

Worked example: 6 of 8 asset items and 3 of 4 liability items are verified: combined count coverage
is 9/12, or 75%. If verified absolute value is 900 of 1,200 in the declared currency, value coverage
is also 75%. A correction invalidating one verified item worth 100 makes current count coverage
8/12 (66.7%) and value coverage 800/1,200 (66.7%). The original released package retains its dated
assessment. An item lacking a required statement remains in the inventory; the statement itself
is supporting evidence, not an extra denominator item.

Keep customer-data onboarding and seeded-demo measurements separate. Proof-latency readouts show
pending-item ages alongside completed-record median and p95. Touchless-rate readouts identify the
terminal step and policy eligibility at intake, count retries once, and retain sampled-review
results; a draft-completion rate never implies posting approval. Activation evidence records the
supported profile and browser/WPF reachability separately, using Section 1.5's shared inventory;
a library test or shared API alone cannot establish operator reachability.

---

## 2. Value Delivery Strategy

This section is the program-level strategy for realizing Section 1's promise. It is deliberately
grounded in two evidence sources: the 2026-07 adversarial program review and the accepted W9
priority slate (`DEC-PRIORITY-SLATE-001`).

### 2.1 Activation Over Expansion

The adversarial review's headline finding: the codebase is dramatically more capable than the
running product. High-value capabilities exist as well-tested libraries that were never wired into
the live path. The highest-return engineering available is therefore **activation** — connecting,
labeling, and proving what is already built — not net-new surface. The prior charter lineage grew
scope across nine versions; Versions 1.0–1.2 grew none, and Version 1.3 adds direction only as
registered `planned` rows (Section 22.4). Version 1.4 adds complementary design candidates
for evaluation (Section 25.3) without changing those adopted rows or their order.
Version 1.5 registers fund-operations direction with proposed delivery slices (Sections 22.5–22.6); W12 has no adopted delivery rank.
Version 1.6 adds the strategy and order-management direction in Section 22.7. Reuse and activation
remain the default implementation approach within those objectives; the earlier close package is
not a prerequisite for all strategy or OMS work. W13 has no adopted delivery rank.

The activation register records capability posture, not registry status ("supported foundation"
means the capability exists in source with tests but is not the wired operator path; the row's
status and decision are in Section 5.3):

| Dormant capability (source evidence) | Posture | Activation lane |
| --- | --- | --- |
| Sided statement-vs-ledger reconciliation matching (`StatementMatchingEngine`, `src/Meridian.FinancialOperations/`) | Activated on the live path: `StatementRunMatcher` routes pair and bounded split stages through `ReconciliationMatchKernel`, against a journal-projected ledger-transaction population (`LedgerJournalInternalTransactionSource`); accepted 2026-10-18 (`DEC-W9-ACCEPTANCE-006`) | `W9-INGEST-009` |
| Institutional bank formats (`Bai2StatementConnector`, `Camt053StatementConnector`, `src/Meridian.FinancialOperations/Reconciliation/Connectors/`) | Activated: both connectors are registered on the statement-import path with bounded streaming parsing and golden-file casework evidence; accepted 2026-10-18 (`DEC-W9-ACCEPTANCE-006`) | `W9-INGEST-009` |
| Client-grade PDF/XLSX rendering (`ClientGradeReportRenderer`, `FinancialReportDocumentRenderer`, `src/Meridian.Documents/`) | Activated; deterministic PDF/XLSX is the certified reporting path, with the bespoke partners-capital layout delivered | `W9-REPORT-005` |
| Unitized NAV, fee accruals with hurdles, European waterfall, preferred return, clawback, equalization (`NavPerUnitCalculator`, `EuropeanDistributionWaterfall`, `PreferredReturnCalculator`, `CarriedInterestClawbackCalculator`, `EqualizationCalculator`, `src/Meridian.Ledger/`) | Activated; ledger-backed economics with golden-file worked examples | `W9-NAV-006` |
| Broker fill streaming into order and ledger state (`AlpacaBrokerageGateway`, `src/Meridian.Execution/`) | Activated; the three held fill-path caveats (idle-account submission, reconnect backfill overlap, restart accounting handoff) are closed in source | `W9-ALPACA-004` |
| Realistic fill and cost models (`MarketImpactFillModel`, `OrderBookFillModel`, commission models, `src/Meridian.Backtesting/`) | Activated; both paper gateways match and cost through the shared documented policy | `W9-PAPER-003` |
| Kill-switch, cancel-all, and pre-trade fat-finger/notional/collar controls | Activated, with an OCO reservation and the risk journal, risk read surface, and their WPF parity deferred | `W9-SAFETY-007` |
| Hash-chained audit for the accounting ledger; route-level authorization; fail-closed tenancy (accounting-action chain on both the file and PostgreSQL stores, PostgreSQL ledger-event chain, read-only verification at `GET /api/ledger/audit-integrity`, zero-entry route authorization ratchets, and fail-closed tenancy as the default posture) | Activated and accepted 2026-10-18 (`DEC-W9-ACCEPTANCE-006`), including the live-installation tenancy cutover on the operator's statement; browser verification panel in Accounting → Configuration | `W9-GOV-008` |
| Asset accounting event spine with atomic lot posting (`AssetAccountingEventSpineService`, `src/Meridian.FinancialOperations/Ledger/`) | Activated | `W9-ASSET-010` |
| Corporate action approval and posting lane (`CorporateActionOperationsService` in `src/Meridian.Application/SecurityMaster/CorporateActions/`, `CorporateActionAccountingProjectionService` in `src/Meridian.Instruments/AssetOperations/`, `PostgresCorporateActionOperationsStore` in `src/Meridian.Storage/SecurityMaster/`) | Activated and accepted 2026-10-19 (`DEC-W9-ACCEPTANCE-007`); proven end to end on PostgreSQL (post and replay included), with unsupported branches deliberately blocked and posting permission assigned only through governed custom roles | `W9-CORPACT-011` |
| Operational Evidence Graph as a shared product surface | Not yet a product surface; explorer, proof-drawer, and manifest primitives exist, and the first shared proof drawer over posted ledger amounts is being built under `W10-PROV-001` | `W5X-OEG-001` |
| Registry-driven Security Master asset classes (`SecurityAssetClassRegistry`, versioned terms and event payloads, typed day-count and settlement conventions, typed corporate-action economics, income and factor-history projections, append-only governance write log) | Supported foundation in source as of 2026-10-16, with no acceptance gate. It is the nearest in-source precursor to contract packs (Section 22.2) | `W11-PACK-002` (generated class plumbing, `DEC-PACK-CODEGEN-001`) and `W11-PACK-001` (runtime pack governance for profile-backed classes), split under `DEC-PACK-SPLIT-001` |

Governance (`W9-GOV-008`) and institutional intake (`W9-INGEST-009`) were accepted on 2026-10-18
under `DEC-W9-ACCEPTANCE-006`, and the corporate-action approval and posting lane (`W9-CORPACT-011`)
on 2026-10-19 under `DEC-W9-ACCEPTANCE-007`. No W9 activation decision remains open. Section 2.6 describes the depth work
that follows activation.

Rules of the doctrine:

* Adopting new implementation scope requires a roadmap registry row; activation of existing scope
  is the default lane. Design candidates may be evaluated before adoption, with no delivery claim.
* An activated capability must replace its weaker predecessor on the live path, not sit beside it.
* Capability that stays dormant must be visibly labeled as unwired in operator-facing coverage
  surfaces — unwired and finished must never look identical.

### 2.2 The Proven Slice Doctrine

The unit of product progress is a **proven slice**: one end-to-end path a real operator can run on
durable storage with truthful states and retained evidence. The foundational slice (Section 23) is
the template: controlled import → validation → reconciliation → review → approval → evidence →
reporting.

A slice is proven only when all of the following hold:

1. It runs end-to-end in the operator product — not only in tests or libraries.
2. It runs on durable storage; in-memory stand-ins fail closed in supported production profiles.
3. Every state it displays is truthful — simulated inputs are labeled, missing evidence blocks.
4. Its evidence is retained and reconstructable (Section 11).
5. Its acceptance is recorded in the roadmap registry with linked evidence.

Widening (new asset classes, new surfaces, new packages) is justified only from a proven slice
outward. The W9 ordering encodes this: truth before demonstration (ranks 1–2), honest gates before
more surface (3–4), the deliverable is the product (5–6), never overpromise safety or governance
(7–8), widen trusted intake last (9).

### 2.3 Truth Discipline

Truthful operation is a product feature with hard rules:

* Every simulated, sample, synthetic, or fixture-derived value visible to an operator carries a
  loud, unambiguous label, at the datum level where feasible — not only at page level.
* Unsupported persistence (in-memory stores, placeholder services) fails closed in supported
  production profiles rather than silently substituting for durable storage (`W9-TRUTH-001`).
* A fresh install reaches a truthful, populated, durable demonstration workspace through one
  documented command (`W9-DEMO-002`); empty screens offer a concrete next action instead of zeros.
* Development seeding surfaces are unreachable in production profiles by construction, not by
  comment.
* Missing, stale, or unsupported source evidence produces `review-required` or `blocked` states,
  never plausible-looking operational data.
* Gates must measure what they claim: paper-trading fills honor limit/stop semantics and trading
  costs before their statistics feed promotion decisions (`W9-PAPER-003`).

The registry's `RISK-SIM-REAL-001` (simulated data presenting as real) is the named existential
risk this discipline retires.

### 2.4 Trust as Distribution

Proof travels with the number. Every governed package Meridian delivers — investor statement, NAV
support, close binder, audit response — is a frozen snapshot whose lines can be traced to evidence
(Section 18). Recipients experience verification directly: an auditor who receives a Meridian
package can drill from any line to its support without emailing the operator.

That makes every delivery a distribution event. The design consequence: stakeholder-facing
verification views are governed, entitlement-scoped, read-only surfaces attached to delivered
packages — inexpensive to grant, cheap to operate. A broad self-service portal remains deferred
(Section 24); governed package delivery with verifiable drill-through is the wedge.

### 2.5 Packaging and Monetization Posture

Design-level posture, not committed pricing:

* **Retain the Close, Data and Evidence Control Tower package** (Section 22): sit above existing
  spreadsheets, GLs, portfolio systems, banks, custodians, and document stores in shadow mode;
  prove value through reconciliations, close readiness, and verified reporting before owning
  official books.
* **Price the governed estate, not the operator seat.** Value scales with entities, books,
  accounts, and certified outputs under governance — the measures Verified Coverage is computed
  over — not with the number of operators. Charging per seat would punish the operating leverage
  the product creates.
* **Make verification cheap to spread.** Stakeholder and reviewer access (auditor, LP, trustee,
  advisor) should be inexpensive or free; each grant extends the proof network and seeds the next
  customer.
* **Stage financial-operations adoption.** Within that package, control tower first; native
  multi-book ledger and private-capital accounting second; ecosystem (connector SDK, certified
  packs, template marketplace) third (Section 22).

Strategy formulation and order management are additional product objectives, with their bounded
delivery direction in Section 22.7. The financial package sequence does not rank or defer those
objectives. This revision establishes no new commercial entry order, pricing, or market claim.

### 2.6 Depth After Activation (W10)

Once a capability is activated and proven, the next-highest return is **depth**: making the same
surfaces more trustworthy and less laborious, not adding new ones. The W10 depth slate
(`DEC-DEPTH-SLATE-001`) encodes this; each row deepens an existing surface and maps to a charter
invariant:

| Theme | Rows | Charter anchor |
| --- | --- | --- |
| Stale inputs fail closed | `W10-MARK-001` (stale-mark policy and mark-age surfacing) | Truth discipline (2.3); per-datum provenance (11.4) |
| Breaks with memory | `W10-RECON-001` (durable break lineage and run-over-run diff), `W10-RECON-002` (clustering and bulk resolution), `W10-RECON-003` (unified tolerances and what-if replay), `W10-RECON-004` (operator-taught match rules behind a promotion gate) | Reconciliation strategy (11.6); a close that compounds (1.2) |
| Proof on every amount | `W10-PROV-001` (ledger-amount evidence subject and shared proof drawer) | Number Passport (22.1) |
| One close-readiness truth | `W10-SEAM-001` (unified close-readiness projection behind one shared contract) | Shared seam (5.4); NAV Readiness Packet (4.4) |
| Governed routine throughput | `W10-JRNL-001` (durable recurring journal schedules and draft runner) | Policy-approved straight-through lanes (21) |
| Accounting depth | `W10-LOT-002` (security-identified open-lot convergence), `W10-TAX-001` (tax character, wash-sale, lot relief), `W10-PERF-001` (portfolio and investor returns), `W10-CONSOL-001` (intercompany elimination) | Treasury ledger principles (11.7); whole-balance-sheet modeling (1.4) |
| Maintainability | `W10-DEBT-001` (god-file burn-down against the file-size ratchet) | Modular monolith boundaries (12) |

Operator-taught rules (`W10-RECON-004`) and recurring journals (`W10-JRNL-001`) are the first
concrete test of Section 21: learned or scheduled behavior produces drafts or candidate rules that
require a promotion gate, never self-approved postings. The recurring-journal runner being built
already honors that boundary: it materializes due occurrences as drafts through the existing
journal-intake path, claims each schedule and effective date once, and never submits, approves, or
posts.

`W10-CONSOL-001` has a first two-entity, single-currency elimination slice in source (reviewed
drafts on the existing approval rail, perimeter and freshness guards, gross versus eliminated
views), but its governed exit criteria are not met and it must not be described as delivered.

---

## 3. Market and Customers

### 3.1 Primary Customer Types and the Outcome Each Buys

| Customer type | Primary needs | Headline outcome purchased |
| --- | --- | --- |
| Fund Administrators | Reconciliation, NAV support, investor reporting, capital activity, audit evidence, workflow management | Administrator-grade control plane whose every deliverable is evidence-backed |
| Private Fund Managers / Fund CFOs | Fund operations, capital accounts, fund events, portfolio valuations, tax/audit support, LP reporting, data exports | Shadow books and close cockpit that prove the administrator's numbers — then become the books |
| Registered Investment Advisors | Portfolio operations, client reporting, data aggregation, performance review, advisor workflows, compliance support | Aggregated, reconciled client records with governed report delivery |
| Single Family Offices | Entity management, trust and beneficiary reporting, alternative assets, treasury, consolidated reporting | Whole-balance-sheet visibility across entities with verifiable consolidation |
| Hybrid / Institutional Users | Configurable workflows across operations, reporting, financing, planning, governance | One governed operational record across desks and functions |

**First-buyer discovery hypothesis (not an adopted segment or ranking).** Section 22 requires
product discovery to select the first buyer with recorded evidence. The current evidence points to
**small investment teams that run the front office and the books themselves** — emerging managers,
single family offices, and independent advisers — where the person who decides a trade and the
person who books it work side by side, separate front- and back-office suites are unaffordable,
and the connected chain in Section 1.2 is the whole value. That shape fits the single-node local
envelope in Section 12.3 better than a multi-client administrator, which needs remote, multi-user
access the v1 envelope excludes. The table order above is unchanged; validating or rejecting this
hypothesis is a product decision with its own evidence.

### 3.2 Product Strategy

One platform with configurable tenant profiles — not separate applications per customer type.
Example profiles: Fund Administrator, RIA, Single Family Office, Private Credit / Alternative
Asset, Hybrid Institutional.

Authority is scoped inside profiles: production authorization must answer whether a user holds a
role or permission **for a specific tenant, organization, fund, portfolio, legal entity, account,
book, period, document, report package, delivery record, or amount limit** — not merely globally
(Section 14).

---

## 4. Users, Stakeholders, and Operating Journeys

### 4.1 Primary Operator

The **Financial Operations Professional**: responsible for ensuring financial data is accurate,
complete, reconciled, auditable, and available to support decisions. The persona includes fund
administrators, investment accountants, operations analysts, portfolio operations specialists,
treasury operations personnel, RIA operations staff, family office operations staff,
reconciliation specialists, and reporting analysts.

**Strategy and Trading Operators** include investment analysts, quantitative researchers,
portfolio managers, and traders who formulate investment logic, evaluate evidence, manage orders,
and supervise execution. Their strategy and order decisions retain the same scoped authority,
version history, truthful state, and audit discipline as financial-operations decisions.

The financial-operations workflow remains:

```text
Import
→ Validate
→ Reconcile
→ Investigate
→ Approve
→ Report
```

The connected strategy and trading workflow is: formulate → validate → backtest or replay → review
and paper validation → authorized promotion → order management and execution → reconciliation.
Operator-directed orders enter through their own governed order-intent path; they must not acquire
authority from a fabricated strategy run. Each workflow can deliver a bounded outcome without
requiring the other to be complete, while shared records preserve downstream continuity.

### 4.2 Persona Matrix (condensed)

| Persona | Category | Core goal | Frequency |
| --- | --- | --- | --- |
| Financial Operations Professional | Primary Operator | Accurate, reconciled, auditable financial data | Daily |
| Investment Accountant | Primary Operator | Accurate accounting and reporting support | Daily |
| Reconciliation Analyst | Primary Operator | Resolve breaks quickly and clearly | Daily |
| Fund Accountant | Primary Operator | NAV support, fund reporting, investor activity | Daily / Monthly |
| Operations Manager | Primary Operator / Manager | Operational health and team workload | Daily |
| Data Operations Analyst | Primary Operator | Healthy pipelines and provider feeds | Daily |
| Treasury Operations Specialist | Primary Operator | Liquidity and cash movement control | Daily |
| Reporting Analyst | Primary Operator | Accurate reports and packages | Daily / Monthly |
| Portfolio Manager | Primary Operator / Investment User | Formulate investment decisions and govern portfolio outcomes | Daily / Weekly |
| Investment Analyst | Primary Operator / Investment User | Research investments and formulate strategies | Daily |
| Quantitative Researcher | Primary Operator / Investment User | Develop, validate, and compare strategies | Daily / Weekly |
| Trader | Primary Operator / Investment User | Manage orders and supervise execution | Daily |
| Risk Manager | Governance / Investment User | Monitor investment and operational risk | Daily / Weekly |
| CFO | Executive | Financial accuracy and liquidity oversight | Weekly / Monthly |
| CIO | Executive | Portfolio strategy and risk oversight | Weekly / Monthly |
| Controller | Governance | Accounting governance and audit readiness | Weekly / Monthly |
| Compliance Officer | Governance | Policies and controls followed | Weekly / Monthly |
| Fund Investor / LP | Stakeholder | Performance and capital activity | Monthly / Quarterly |
| RIA Client | Stakeholder | Personal portfolio and advisor reports | Monthly / Quarterly |
| Family Beneficiary | Stakeholder | Family assets and distributions | Monthly / Quarterly |
| Trustee | Stakeholder | Fiduciary oversight | Monthly / Quarterly |
| Board / Investment Committee Member | Stakeholder | Governance materials and strategic reporting | Quarterly |
| Auditor | External / Governance | Verify accuracy and evidence | Quarterly / Annual |
| System / Security / Integration Administrator | Administration | Platform health, access, and connections | Daily / Weekly |

### 4.3 Operating Journeys

Each journey defines what Meridian must retain for each decision. Full field-level requirements
live with the owning workflows (Sections 6, 11, 18).

| Journey | Trigger | Primary surface | Output | Retained evidence |
| --- | --- | --- | --- | --- |
| Data Operations daily workflow | Provider/file arrival, provider-health or schema-drift alert, downstream blocker | `Data` import-run queue and provider validation packets | Certified import run, rejected run with repair instructions, replay request, or blocked downstream output | Import Run Evidence Contract |
| Strategy formulation and validation | Investment thesis, new strategy version, parameter or data change | `Strategy` design, run review, and promotion surfaces | Retained strategy/run evidence, reviewed paper candidate, or actionable blocked/deferred state | Exact strategy version, inputs, data and cost assumptions, validation findings, run results, and promotion decision |
| Order management and strategy execution | Authorized operator order intent or promoted strategy decision | `Trading` order, execution, and control surfaces | Broker-confirmed lifecycle and fills, retained cancellation/amendment outcome, or explicit uncertainty requiring recovery | Account authority, originating intent, pre-trade checks, command identity, broker reports, recovery history, and accounting handoff |
| Fund Accountant monthly close | Period close opens, NAV support due, administrator package arrives, late activity | `Accounting` close cockpit, ledger explorer, capital account workbench | Closed period, NAV support, investor statements, or blocked-close report | NAV Readiness Packet |
| CFO control review | Weekly control meeting, close checkpoint, material exception, package deadline | Executive control brief across `Accounting`, `Reporting`, `Portfolio` | Approved actions, held packages, escalations, board-ready summary | Executive Financial Control Brief |
| Compliance review | Access certification, audit request, permission change, legal hold | `Settings` access review, audit timeline, evidence vault | Certified/revoked access, audit response, policy exception, legal-hold evidence set | Audit Event Catalog + Scoped Access Review Packet |
| Portfolio Manager daily review | Start of day, material change, breach, stale mark, valuation exception | `Portfolio` daily review with proof drill-down | Acknowledgements, escalations, valuation-review requests, held commentary | Portfolio Daily Review Packet |
| Stakeholder report package | Capital call, distribution, statement, K-1/tax support, amendment, restatement | `Reporting` package builder and delivery evidence | Delivered, held, amended, or restated package; request response | Stakeholder Delivery / Restatement Packet |

There is **no separate root Governance workspace**: compliance work runs through `Settings` access
review, the audit timeline, the evidence vault, and compliance-filtered queues.

### 4.4 Reusable Evidence Packets

Evidence packets are durable, versioned, permission-scoped product objects, reconstructable from
the Operational Evidence Graph — never ad hoc attachments.

| Evidence packet | Proves | Owner → approver | Blocks when absent |
| --- | --- | --- | --- |
| Import Run Evidence Contract | An import is complete, mapped, validated, lineage-safe, replayable | Data Operations → Operations Manager / domain owner | Certified datasets, reconciliation, close, NAV, report packages, delivery |
| NAV Readiness Packet | A fund/book/period can support NAV, statements, administrator tie-out, close sign-off | Fund Accountant → Controller / CFO | Period lock, statements, report packages, tax/K-1, audit, restatement release |
| Executive Financial Control Brief | Decision-grade view of cash, exceptions, close, reports, blocked outputs | CFO (evidence supplied by all operator lanes) | Board/investor packages, sign-offs, payment authorization, restatement decisions |
| Audit Event Catalog | Standardized capture of every auditable action with before/after state and correlation | Compliance (schema) / domain owners (emission) | Access certification, audit responses, legal holds, manifest freezes |
| Scoped Access Review Packet | Permissions are scoped, justified, reviewed, revoked, SoD-aligned | Security Administrator → Compliance + domain owner | Journal approval, report release, delivery, payment approval, admin actions |
| Portfolio Daily Review Packet | Daily PM control review without granting accounting authority | Portfolio Manager (evidence from Risk, Accounting, Data Ops) | Commentary, risk-escalation closure, valuation acceptance, unresolved-position sign-off |
| Stakeholder Delivery / Restatement Packet | Governed delivery, entitlement, contents, amendments, restatements | Reporting Analyst → Controller / CFO; Compliance reviews entitlement | Publication, statement release, amendments, restatements, audit/tax responses |

### 4.5 Operating Ownership (RACI)

| Object or workflow | Responsible | Accountable approver |
| --- | --- | --- |
| Journals and reversals | Fund / Investment Accountant | Controller; CFO for material or late-close items |
| NAV support and period close | Fund Accountant | Controller or CFO |
| Report packages | Reporting Analyst | Controller or CFO |
| Scoped access and entitlement | Security Administrator | Compliance Officer plus domain owner |
| Stakeholder delivery | Reporting Analyst | Controller or CFO |
| Amendments and restatements | Reporting Analyst / Fund Accountant | Controller or CFO |
| Payment request and cash evidence | Treasury Operations Specialist | CFO or configured payment approver |
| Import run certification | Data Operations Analyst | Operations Manager or affected domain owner |

Consulted and informed parties follow the owning workflow's evidence packet; auditors and
stakeholders are informed through governed delivery only.

### 4.6 Interaction and Acceptance Contract

Every governed journey must show the current scope, financial basis, source/freshness, acting
principal, allowed next actions, and the reason an action remains blocked. Preserve filters,
selection, and return context while moving between a queue, record, proof drawer, and evidence.
An acknowledgement, assignment, or handover is not an approval or a transfer of authority.

| Condition | Required operator behavior and acceptance evidence |
| --- | --- |
| Initial, loading, or empty | Distinguish no records from an unfinished or failed load; offer a permitted next action. Never substitute zero balances or fabricated success. |
| Partial, stale, or degraded | Identify unavailable contributors and their last successful observation; explain which outputs/actions are blocked and which retained records remain inspectable. |
| Read-only, locked, or permission-denied | Explain the applicable scope or lock without leaking restricted records; provide the authorized review/reopen route where one exists. |
| Validation error or concurrent change | Keep recoverable user input, identify the failed condition, refresh authoritative versions, and require a new preview when consequences changed. A retry must not duplicate an accepted operation. |
| Bulk action | Show selected scope, per-item eligibility, material consequences, partial failures, and retained results. Recheck permission, version, and approval rules for every item at execution. |
| Success, correction, or reversal | Show durable record identity and audit evidence; offer the supported correction route. Never describe deletion of posted history as undo. |

Use [Programmed Institutionalism][meridian-design-system] and its
[accessibility guidance][meridian-accessibility].
Browser acceptance targets WCAG 2.2 AA: keyboard completion, visible focus, accessible table/form
semantics, non-color-only status, readable zoom/scaling, and reduced motion. Validate Chrome/Edge
on Windows or the closest available Chromium environment at desktop and smaller laptop sizes.
The shared service must own business-state transitions; workstation presentation cannot invent
readiness or approval. Record browser and WPF workflow evidence separately: shared API acceptance
does not establish desktop parity. No mobile development lane is introduced.

A representative acceptance scenario follows one missing statement from its blocked close item
to permitted intake, retained reconciliation evidence, independent review, and report eligibility.
Repeat with a stale version and a principal lacking approval authority; both must preserve the
blocker and the original evidence. This is a required validation scenario, not a current pass claim.

[meridian-design-system]: <../../Meridian Design System/README.md>
[meridian-accessibility]: <../../Meridian Design System/guidelines/accessibility.card.html>

---

## 5. Current Implementation Baseline

This design document is not a greenfield specification. Meridian has a large, tested foundation
that this charter directs toward higher value. Reuse and activation remain the starting point for
the financial-operations, strategy, and order-management objectives; new work closes explicitly
registered workflow gaps rather than creating parallel engines or unverified capability claims.

### 5.1 Evidence Sources

Implementation claims in this section are grounded in:

* `docs/roadmap/data/*.yml` and `docs/roadmap/generated/ROADMAP_SUMMARY.md` (program snapshot 2026-10-14),
* `docs/source/data/source-modules.yml` and registered `src/**/README.md` files,
* `docs/architecture/module-map.md` and `docs/architecture/project-structure.md`,
* repository measurements taken 2026-10-16 (project, route, and test counts below).

Roadmap acceptance is bounded to the named capability. It does not by itself certify any deployment
profile or production release. Production readiness is currently **blocked**; the release gate is
every P0 row in `docs/product/implementation-todo-list.md` complete on the same release commit. As
of the tracker's 2026-10-14 review, Meridian CI and Production Certification passed on reviewed
`main` commit `e0ecd952`, but no P0 row is production-certified: 14 are historically
implementation-complete, 6 are evidence-gated on the frozen-release evidence set, and `PRD-002` is
reopened for implementation. A green run on `main` is a baseline, not a release.

### 5.2 Scale of the Existing Foundation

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

### 5.3 Registry Status

This is the only place in the charter that states registry status. Since Version 1.8 the open-row
table below is **generated** from `docs/roadmap/data/roadmap-items.yml` and
`docs/roadmap/data/decision-log.yml` by `build/scripts/docs/render-roadmap-docs.py` (run by
`buildctl.py regen --fix`), so it cannot drift from the registry: edit the registry, not the table.
Ranks come from the slate decisions (`DEC-PRIORITY-SLATE-001` via the W9 numeric suffix,
`DEC-DEPTH-SLATE-001`, `DEC-CHARTER-DIRECTION-001`); a row outside a slate is unranked. Decisions
combine a row's `decision_ids` with decisions that name it in `related_roadmap_items`. The closed
baselines table and the narrative below remain hand-maintained.

**Closed baselines** (registry status `done`, evidence complete). W1-W5 form the accepted
operational record baseline:

| Wave / ID | Capability baseline |
| --- | --- |
| W1 `W1-DATA-001` | Provider trust gate and data confidence baseline |
| W2 `W2-TRD-001`, `W2-PROMO-001` | Paper trading cockpit reliability; paper promotion evidence and operator acceptance |
| W3 `W3-CONT-001` | Research-to-paper continuity |
| W4 `W4-RECON-001`, `W4-RPT-001` | Portfolio ledger reconciliation readiness; governed report pack readiness |
| W5 `W5-ACCT-001`, `W5-MASSET-001` | Accounting records and operational evidence; multi-asset operational coverage proof lane |
| W5X `W5X-FREX-001` | Shared Financial Record Explorers (Ledger, Portfolio, Security & Instrument, Report-Line Provenance) |
| W5X `W5X-FINOPS-001` | Financial Operations control center (Operations Continuity, close readiness, approval policy, close calendar, breaks, checklists, audit evidence, governed reopen) |
| W5X `W5X-CONNECT-001` | Statement connector library with preview, confidence, drift detection, idempotency, retained source evidence |
| W5X `W5X-EVIDENCE-001`, `W5X-STMT-ONBOARD-001` | Bounded browser-first Evidence Vault productization and statement reconciliation onboarding, including production-authority projection into queryable Statement evidence |
| W6 `W6-BTSTUDIO-001` | Bounded governed evidence loop on the host-composed browser Covered Call path: scoped retained Evidence Vault authority before queueing, exact strategy-run lineage, governed Backtest-to-Paper promotion, and four fail-closed checklist projections backed by durable operator/audit authority and a matching same-scope Paper child; broader Studio workflows remain outside this completion claim and are planned under `W13-STRAT-001` |
| W7 `W7-LIVE-001` | Bounded live-readiness governance gate: paper-to-live promotion requires the full evidence set plus a manual override; broader live execution productization remains outside this completion claim |
| W9 `W9-ASSET-010` | Asset Accounting Event Spine: one governed event spine from acquisition to disposal; Expected/Projected/Drafted/Approved/Posted/Reconciled/Reported as distinct states; lot creation and versioned selected-lot disposal joined to the immutable journal in one idempotent, serializable transaction |
| W9 `W9-DEMO-002` | One-command seeded demo on durable storage (`DEC-W9-DONE-001`) |

Status vocabulary: `accepted` means an operator decision accepted the implementation evidence;
`done` additionally requires the lane-owned release or status documentation. Neither certifies a
production deployment profile (Section 5.1).

**Every open row**, in wave order and adopted rank where one exists. W12 and W13 are unranked;
their display order is a stable inventory order. The delivery direction in Sections 22.6–22.7
does not adopt ranks, accept an entire row, or reprioritize the adopted work:

<!-- BEGIN AUTO-GENERATED: CHARTER-OPEN-ROWS -->
<!-- Rendered by build/scripts/docs/render-roadmap-docs.py from docs/roadmap/data/*.yml; edit the registry, not this table. -->

| Rank | ID | Status | Decision | Capability |
| --- | --- | --- | --- | --- |
| W1 · unranked | `W1-DATA-ALIGN-001` | `in_progress` | — | Time-series alignment execution service |
| W1 · unranked | `W1-DATA-DEDUP-001` | `planned` | — | Archive deduplication maintenance task |
| W1 · unranked | `W1-DATA-PROVCFG-001` | `in_progress` | — | Provider configuration, connection templates and quota-aware backfill |
| W5X · unranked | `W5X-OEG-001` | `planned` | — | Operational evidence graph product surface |
| W8 · unranked | `W8-WPF-PARITY-001` | `in_progress` | `DEC-UI-LANE-003`, `DEC-UI-CONSOLIDATION-001` | WPF desktop workstation reactivation and web-UI parity |
| W8 · unranked | `W8-UX-CONSOL-001` | `in_progress` | `DEC-UI-LANE-003`, `DEC-UI-CONSOLIDATION-001` | Browser workstation screen consolidation |
| W8 · unranked | `W8-UX-TRUST-001` | `in_progress` | `DEC-UI-CONSOLIDATION-001` | Workstation trust-and-figures UX program |
| W9 · 1 | `W9-TRUTH-001` | `accepted` | `DEC-W9-ACCEPTANCE-001`, `DEC-W9-ACCEPTANCE-005`, `DEC-PRIORITY-SLATE-001` | Loud fail-closed handling of simulated data and in-memory persistence |
| W9 · 3 | `W9-PAPER-003` | `accepted` | `DEC-W9-ACCEPTANCE-001`, `DEC-PRIORITY-SLATE-001` | Paper-trading realism with limit/stop matching and costs |
| W9 · 4 | `W9-ALPACA-004` | `accepted` | `DEC-W9-ACCEPTANCE-001`, `DEC-W9-ACCEPTANCE-003`, `DEC-PRIORITY-SLATE-001` | Alpaca fill streaming into order and ledger state |
| W9 · 5 | `W9-REPORT-005` | `accepted` | `DEC-W9-ACCEPTANCE-001`, `DEC-PRIORITY-SLATE-001` | Client-grade PDF/XLSX exports and partners-capital statement |
| W9 · 6 | `W9-NAV-006` | `accepted` | `DEC-W9-ACCEPTANCE-001`, `DEC-PRIORITY-SLATE-001` | Unitized NAV and real fee, waterfall, and capital-call economics |
| W9 · 7 | `W9-SAFETY-007` | `accepted` | `DEC-W9-ACCEPTANCE-004`, `DEC-PRIORITY-SLATE-001`, `DEC-W9-CLOSEOUT-001`, `DEC-W9-ACCEPTANCE-003` | Kill-switch cancel-all and fat-finger, notional, and collar rules |
| W9 · 8 | `W9-GOV-008` | `accepted` | `DEC-W9-ACCEPTANCE-006`, `DEC-PRIORITY-SLATE-001`, `DEC-W9-CLOSEOUT-001` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| W9 · 9 | `W9-INGEST-009` | `accepted` | `DEC-W9-ACCEPTANCE-006`, `DEC-PRIORITY-SLATE-001`, `DEC-W9-CLOSEOUT-001` | Institutional file ingestion (camt.053/BAI2) and sided reconciliation matcher |
| W9 · 11 | `W9-CORPACT-011` | `accepted` | `DEC-W9-ACCEPTANCE-001`, `DEC-W9-ACCEPTANCE-002`, `DEC-W9-ACCEPTANCE-007` | Durable corporate action case processing and accounting projection |
| W9 · unranked | `W9-REHEARSAL-012` | `in_progress` | — | Declarative acceptance rehearsal runner with retained evidence bundles |
| W10 · 1 | `W10-MARK-001` | `in_progress` | `DEC-DEPTH-SLATE-001` | Fail-closed stale-mark policy and mark-age surfacing |
| W10 · 2 | `W10-RECON-001` | `in_progress` | `DEC-DEPTH-SLATE-001` | Durable break lineage identity and run-over-run break diff |
| W10 · 3 | `W10-PROV-001` | `in_progress` | `DEC-DEPTH-SLATE-001` | Ledger-amount evidence subject and shared proof drawer |
| W10 · 4 | `W10-RECON-002` | `planned` | `DEC-DEPTH-SLATE-001` | Break clustering and bulk-resolution activation |
| W10 · 5 | `W10-JRNL-001` | `in_progress` | `DEC-DEPTH-SLATE-001` | Durable recurring journal schedules and draft runner |
| W10 · 6 | `W10-TAX-001` | `planned` | `DEC-DEPTH-SLATE-001` | Tax character, wash-sale, and lot-relief operator surface |
| W10 · 7 | `W10-SEAM-001` | `in_progress` | `DEC-DEPTH-SLATE-001`, `DEC-IC-CONFIRM-001`, `DEC-IC-CONFIRM-002` | Unified close-readiness projection behind one shared contract |
| W10 · 8 | `W10-RECON-003` | `planned` | `DEC-DEPTH-SLATE-001` | Unified tolerance model and what-if replay workbench |
| W10 · 9 | `W10-RECON-004` | `planned` | `DEC-DEPTH-SLATE-001` | Operator-taught match rules with promotion gate |
| W10 · 10 | `W10-PERF-001` | `in_progress` | `DEC-DEPTH-SLATE-001` | Portfolio and investor return measurement |
| W10 · 11 | `W10-CONSOL-001` | `in_progress` | `DEC-DEPTH-SLATE-001`, `DEC-W13-STATUS-001` | Intercompany elimination on consolidated ledger views |
| W10 · unranked | `W10-LOT-002` | `in_progress` | `DEC-W10-BOND-REGISTER-001` | Security-identified open-lot convergence |
| W10 · unranked | `W10-DEBT-001` | `planned` | — | God-file burn-down against the file-size ratchet |
| W10 · unranked | `W10-BOND-001` | `in_progress` | `DEC-W10-BOND-REGISTER-001`, `DEC-VALUE-PROPOSITION-001` | Bond analytics, declared-schedule migration and contractual cash-flow projection |
| W11 · 1 | `W11-PASSPORT-001` | `planned` | `DEC-CHARTER-DIRECTION-001`, `DEC-VALUE-PROPOSITION-001`, `DEC-SINGLE-PRINCIPAL-001` | Number Passport contract across amount surfaces |
| W11 · 2 | `W11-COVER-001` | `planned` | `DEC-CHARTER-DIRECTION-001`, `DEC-VALUE-PROPOSITION-001`, `DEC-SINGLE-PRINCIPAL-001` | Verified Coverage measurement and operator surface |
| W11 · 3 | `W11-STAKE-001` | `planned` | `DEC-CHARTER-DIRECTION-001` | Governed stakeholder verification access on delivered packages |
| W11 · 4 | `W11-SHADOW-001` | `in_progress` | `DEC-CHARTER-DIRECTION-001` | Shadow-mode onboarding with opening-balance reconciliation |
| W11 · 5 | `W11-PACK-001` | `planned` | `DEC-CHARTER-DIRECTION-001`, `DEC-PACK-SPLIT-001` | Runtime contract-pack governance for profile-backed Security Master classes |
| W11 · 6 | `W11-EXEC-001` | `planned` | `DEC-CHARTER-DIRECTION-001`, `DEC-TRADING-STRATEGY-DIRECTION-001` | Trading and Execution bounded-context ownership |
| W11 · unranked | `W11-PACK-002` | `accepted` | `DEC-PACK-SPLIT-001`, `DEC-PACK-CODEGEN-001`, `DEC-PACK-ACCEPT-001` | Generated Security Master class plumbing from one declaration |
| W12 · unranked | `W12-BOOK-001` | `planned` | `DEC-FUND-OPERATIONS-DIRECTION-001` | Accounting book, basis, and FX control workbench |
| W12 · unranked | `W12-CAPITAL-001` | `in_progress` | `DEC-FUND-OPERATIONS-DIRECTION-001` | Governed investor capital and allocation lifecycle |
| W12 · unranked | `W12-YEND-001` | `in_progress` | `DEC-FUND-OPERATIONS-DIRECTION-001` | Fiscal year-end close and opening-balance roll-forward |
| W12 · unranked | `W12-FINRPT-001` | `planned` | `DEC-FUND-OPERATIONS-DIRECTION-001` | Ledger-backed financial statement control pack |
| W12 · unranked | `W12-CREDIT-001` | `planned` | `DEC-FUND-OPERATIONS-DIRECTION-001` | DirectLoan operations and evidence reconciliation |
| W12 · unranked | `W12-ICAGREE-001` | `accepted` | `DEC-IC-ACCRUAL-001`, `DEC-IC-FLOAT-001`, `DEC-IC-FEE-001` | Intercompany accounting profiles and legacy attribution |
| W12 · unranked | `W12-ENTITY-001` | `accepted` | — | Effective entity lifecycle and audited book-control migration |
| W12 · unranked | `W12-ICPAIR-001` | `accepted` | `DEC-IC-ACCRUAL-001`, `DEC-IC-CONFIRM-001` | Durable reviewed counterpart proposals and aged intercompany breaks |
| W12 · unranked | `W12-ICINCOME-001` | `accepted` | — | Policy-governed intercompany revenue and expense elimination |
| W12 · unranked | `W12-ICACCRUAL-001` | `ready_for_acceptance` | `DEC-IC-ACCRUAL-001`, `DEC-IC-FLOAT-001`, `DEC-IC-FEE-001`, `DEC-IC-COMPOUND-001`, `DEC-IC-SCHEDULE-001` | Governed intercompany loan-interest accrual from structured terms |
| W12 · unranked | `W12-ICCONFIRM-001` | `accepted` | `DEC-IC-CONFIRM-001`, `DEC-IC-CONFIRM-002`, `DEC-IC-CONFIRM-003` | Reciprocal intercompany balance confirmation, advisory |
| W12 · unranked | `W12-ICAMEND-001` | `in_progress` | `DEC-IC-AMEND-001` | Intercompany amendment and renewal workflow from obligation findings |
| W12 · unranked | `W12-ICFLOAT-001` | `ready_for_acceptance` | `DEC-IC-FLOAT-001` | Floating-rate intercompany loan interest from reviewed fixings |
| W12 · unranked | `W12-ICFEE-001` | `ready_for_acceptance` | `DEC-IC-FEE-001` | Governed fixed intercompany management fees from declared terms |
| W12 · unranked | `W12-ICCOMPOUND-001` | `ready_for_acceptance` | `DEC-IC-COMPOUND-001` | Periodic compounding of governed intercompany interest on posted accruals |
| W12 · unranked | `W12-ICSCHEDULE-001` | `ready_for_acceptance` | `DEC-IC-SCHEDULE-001` | Opt-in, reviewed intercompany accrual schedules |
| W12 · unranked | `W12-EXTGL-001` | `in_progress` | — | Governed external GL posting (QuickBooks Online) |
| W13 · unranked | `W13-STRAT-001` | `in_progress` | `DEC-TRADING-STRATEGY-DIRECTION-001`, `DEC-VALUE-PROPOSITION-001`, `DEC-W13-STATUS-001` | Governed strategy formulation and execution lifecycle |
| W13 · unranked | `W13-OMS-001` | `in_progress` | `DEC-TRADING-STRATEGY-DIRECTION-001`, `DEC-VALUE-PROPOSITION-001`, `DEC-W13-STATUS-001` | Governed order management and broker execution workbench |
| W14 · unranked | `W14-ATTEST-001` | `in_progress` | `DEC-SINGLE-PRINCIPAL-001` | Single-principal attestation for governed approvals in the single-operator envelope |

<!-- END AUTO-GENERATED: CHARTER-OPEN-ROWS -->

`W9-DEMO-002` (rank 2) and `W9-ASSET-010` are `done` and listed with the closed baselines above.
No roadmap decision was recorded between the 2026-09-28 and 2026-10-14 snapshots; the changes in
that interval are rows moving into implementation, not acceptances. `DEC-CHARTER-DIRECTION-001`
(2026-10-16) registers the W11 rows only. `DEC-FUND-OPERATIONS-DIRECTION-001` (2026-10-17)
registers the five W12 rows. `DEC-TRADING-STRATEGY-DIRECTION-001` (2026-10-30) registers the two
W13 rows for the user's expanded objectives. `DEC-W10-BOND-REGISTER-001` (2026-10-31) registers
`W10-BOND-001` as an unranked in-progress depth row, and `DEC-VALUE-PROPOSITION-001` (2026-11-01)
restates the value proposition without registering a row. `DEC-SINGLE-PRINCIPAL-001` (2026-11-01)
registers `W14-ATTEST-001` as an unranked planned row for the single-principal attestation
direction in Section 25.3.12; W14 has no adopted rank. These decisions accept planning scope, not
implementation or operator acceptance; prior acceptance records and release gates remain unchanged.

The W9 ordering is strategy, not backlog trivia: truth before demonstration, honest gates before
surface, deliverables before breadth, safety and governance never overpromised, trusted intake
widened last. The W10 depth slate (Section 2.6) follows the same logic one level down: deepen what
is already proven before widening. The W11 direction rows build on W10 rather than beside it:
`W11-PASSPORT-001` follows `W10-PROV-001`, and `W11-COVER-001` follows it and `W10-SEAM-001`.

### 5.4 Active Product Surfaces

Two co-equal operator UI lanes run over one shared seam:

* `src/Meridian.Ui/dashboard/` — the browser workstation (built assets served from
  `src/Meridian.Ui/wwwroot/workstation/`).
* `src/Meridian.Wpf/` — the active WPF desktop workstation, projecting the same seven canonical
  workspaces; its current focus is closing web-UI parity gaps (`W8-WPF-PARITY-001`).
* `src/Meridian.Ui.Services/`, `src/Meridian.Ui.Shared/`, and `src/Meridian.Contracts/` provide the
  shared endpoint, read-model, and DTO seam. Both workstations consume the same product state;
  neither forks it. Presentation can differ; business state cannot.
* `src/Meridian.Ledger/` and `src/Meridian.Reporting/` are the accounting and reporting backbone:
  posted fund-event reconstruction, capital-account subledger impact, governed report-pack
  generation and delivery, report-writer grids, saved filters, formulas, and lineage.
* Direct private-capital review routes under `/api/ledger/private-capital/...` are operational
  review surfaces — not a broad LP portal, payment execution, or mobile product lane.

Visible root navigation is exactly:

```text
Trading
Portfolio
Accounting
Reporting
Strategy
Data
Settings
```

`Research`, `Data Operations`, and `Governance` remain compatibility groupings or internal route
concepts, not visible root workspaces. Meridian has **no mobile development lane**: no native
iOS/Android, MAUI, React Native, Flutter, or mobile-first workflows. Responsive browser behavior is
allowed only to keep the browser workstation usable.

### 5.5 Capability Posture by Domain

"Implemented evidence" below means the repository has accepted evidence for a bounded capability
baseline, not the entire domain. Read it together with the named baseline in Section 5.3 and its
roadmap row; it is not an additional lifecycle status.
"Supported foundation" means models, routes, services, or workflow concepts exist but the operator
product is not complete. "Planned productization" must never be presented as shipped.

| Domain | Posture | Foundation |
| --- | --- | --- |
| Data & Integration | Implemented evidence | Provider SDK, 22 adapter families, provider validation, credential/setup flows, data-confidence gates |
| Financial Operations | Implemented evidence | Reconciliation, casework, accounting close, evidence routing, NAV-support posture, fund-event accounting records |
| Treasury & Payments | Supported foundation | Cash-flow views, payment-intent design, account/ledger seams; live payment execution remains later productization |
| Portfolio & Investment Operations | Implemented evidence | Portfolio, fund-structure, brokerage sync, positions, paper sessions, valuation evidence, ledger-backed workflows |
| Reference Data | Implemented evidence | Security Master contracts, provider-to-security mapping, asset profiles, trust/conflict summaries |
| Instrument, Contract & Obligation Management | Implemented evidence | Security Master, direct-lending and F# rule kernels, factor/corporate-action evidence, multi-asset blockers; the registry-driven asset-class model and versioned terms (Section 6.6) are a supported foundation without a roadmap row |
| Entity & Relationship Management | Supported foundation | Fund-structure setup, ownership graph, legal entities, vehicles, assignments |
| Alternative Asset Management | Supported foundation | Private-credit models, governed custom asset profiles, structured/private asset coverage |
| Financing & Capital Structure Analysis | Design-led foundation | Partial support through fund, vehicle, account, and ledger models |
| Planning, Forecasting & Decision Support | Design-led foundation | Strategy, run comparison, and reporting evidence exist; engines remain future work |
| Research & Analytics | Implemented evidence | Strategy lifecycle, QuantScript, realistic backtesting runtime, promotion evidence, and the bounded `W6-BTSTUDIO-001` Covered Call scoped-Vault-to-governed-Paper evidence loop; expanded formulation and Studio workflows are planned under `W13-STRAT-001`, with shared orchestration tracked by `PRD-106` |
| Trading & Execution | Implemented evidence | Existing OMS/gateway lifecycle, risk and readiness controls, broker-fill recovery, and accounting handoff within bounded W2/W7/W9 evidence; expanded manual and strategy-driven OMS workflows are planned under `W13-OMS-001`, while `W11-EXEC-001` retains its separate ownership scope |
| Risk Management | Supported foundation | Pre-trade risk rules, activated kill-switch/cancel-all and fat-finger/notional/collar controls (`W9-SAFETY-007`), live-readiness controls; enterprise risk remains expansion work |
| Client & Stakeholder Reporting | Implemented evidence | Governed report packs, provenance, export evidence, publication/restatement lifecycle |
| Collaboration & Communication | Design-led foundation | Workflow assignment, comments, audit events, queue state |
| Administration & Governance | Implemented evidence | Settings, policy, provider setup, audit trail, approval controls, governed stage gates |
| Audit, Compliance & Regulatory | Implemented evidence | Audit events, evidence manifests, report provenance, approval history, controlled close/report workflows |
| Workflow & Process Automation | Supported foundation | Shared workflow DTOs, operator queues, lifecycle transitions, acceptance gates |
| Document & Knowledge Management | Implemented evidence | Evidence Vault identity/intake/query/review/manifest/audit baseline and browser-first statement onboarding are closed; broader document portal and collaboration remain deferred |
| Reporting & Analytics Platform | Implemented evidence | Report-pack workflow, line provenance, trial-balance reporting, export evidence; client-grade PDF/XLSX rendering activated under `W9-REPORT-005` |

---

## 6. Functional Domain Catalog

Domains describe business capability areas, not services or database schemas. Each domain lists its
purpose, its core capabilities, and the operating requirements that survive any implementation.
Ownership boundaries live in the bounded context map (Section 7).

### 6.1 Data & Integration

Acquire, normalize, validate, and distribute provider, file, and external-system data while
retaining source evidence, confidence posture, and replayable lineage.

Core flow: `Connect Source → Acquire → Validate → Normalize → Store → Publish`.

Capabilities: provider catalog and readiness posture; onboarding and secret-safe credential
validation; API ingestion for market, brokerage, bank, accounting-system, and reference data; batch
and document intake (SFTP, upload, governed email capture); raw source capture with hashes,
duplicate keys, and provenance; mapping into canonical positions, transactions, balances, and
reference records; validation, freshness checks, and confidence scoring; replay-safe import jobs;
lineage from source payload to report line; import replay and backfill with prior-version
preservation; shared publication into storage, accounting, reporting, strategy, and both
workstations.

Operating requirements: UI surfaces consume shared contracts for provider posture rather than
owning provider-trust logic; missing or stale evidence creates `review-required`/`blocked` states;
new provider work starts from ProviderSdk contracts and Infrastructure adapters, publishes through
shared services, then adds browser presentation, then WPF presentation from the same services.

### 6.2 Financial Operations

Reconciliation, exception management, accounting operations, close support, workflow control, and
audit evidence. Core flow: `Receive Activity → Match → Resolve Exceptions → Approve → Produce
Evidence`.

Capabilities: cash, position, trade, income, MBS-factor, bank, and GL reconciliation; exception
management with assignment and escalation; close checklists and calendars; fund-event accounting
support; partner capital account tie-outs; shadow NAV and NAV-support packages; expense, fee, and
allocation review; period close locks and reopen evidence; operational dashboards; evidence
packages; approval history.

Every exception is a governed operating case carrying: owner, queue, SLA due date, severity,
materiality, root cause, source system, affected fund/book/period, blocked outputs, and evidence
status. Queues expose new, assigned, waiting-on-evidence, waiting-on-approval, resolved, reopened,
and waived views. Escalation is automatic and auditable when an exception blocks close, journal
posting, report approval, or package delivery. Waivers require permissioned approval, materiality
rationale, and retained evidence; reopened exceptions preserve prior resolution history.

The completed `W5X-FINOPS-001` control center is the shared Accounting/Reporting command surface:
close and reconciliation state, priority-ranked exception queues, release safety, and mandatory
drill-through to the Ledger Explorer, Evidence Vault, and Report-Line Provenance Explorer. The Fund
Event Command Center (create, review, reconcile, approve, report, and lock fund events end to end)
remains a **planned** roadmap candidate and must not be described as implemented until registry
acceptance exists.

#### 6.2.1 Accounting Books and Fiscal Close

Direction under `W12-BOOK-001`: operators configure and compare books with an explicit owning
entity, accounting basis, functional currency, fiscal calendar, chart-of-accounts mapping, and
effective policy versions. One economic event may produce linked postings in multiple books;
each book retains its own approved treatment, balances, period state, and correction history.
Partial completion across books stays visible and blocks any output requiring the missing postings.
Supported bases and lot methods are declared, with unsupported combinations blocked rather than
inferred from a book label. Book-to-book and trade-date-to-settlement-date bridges explain timing,
valuation, amortization, tax-treatment, and FX differences down to the source event or lot.

Every monetary view distinguishes original transaction currency, functional currency, and any
presentation currency. Translation and revaluation retain rate direction, date, source revision,
method, and rounding policy. Operators can inspect market and currency effects separately and
review proposed adjustments before the authoritative posting control acts. A revised rate or
account mapping cannot silently recalculate posted history. Existing multi-currency ledger and
lot services supply the calculations; `W10-MARK-001`, `W10-LOT-002`, and `W10-TAX-001` retain their
respective pricing, lot, and tax boundaries.

Direction under `W12-YEND-001`: a fiscal close plan identifies the required constituent periods,
retained trial balance, approved closing rules, closing journals, and next-year opening balances.
The existing year-end projector supplies the calculation foundation. Operators review a
dimension-preserving roll-forward of retained earnings or investor capital, open lots, outstanding
accruals, and declared carryforward exceptions. Closing journals require an authorized year-end
posting period or adjustment route; they cannot implicitly reopen a closed constituent period.
Missing period authority blocks the close; retries
recover the same close receipt without duplicating closing or opening entries. A late adjustment
preserves the original close and identifies every affected subsequent balance and issued package.
Close-plan template rollover remains distinct from accounting balance roll-forward.

The close receipt distinguishes the pre-closing trial balance, closing-transfer journals,
post-closing trial balance, and next-year opening representation. Closing transfers remain in
ledger proof but cannot erase or create the period's reported income or performance. Opening
balances represent the prior post-close balances exactly once; an opening representation and its
originating history cannot both enter the same balance calculation. Investor-capital closing rules
must distinguish income already allocated during the year from amounts still awaiting allocation.

#### 6.2.2 Investor Capital and Allocation Operations

Direction under `W12-CAPITAL-001`: the fund specialization connects effective-dated fund, feeder,
SPV, share-class, series, and investor participation to the existing capital-account and unit
registers. Commitment, subscription request, approved dealing, unit issuance, and observed cash
receipt are linked but distinct events. Contribution, distribution, redemption, transfer, and
series-conversion workflows retain their economic dates, source terms, approval, and ancestry.

Allocation runs bind to the participant set, capital movements, source balances, and policy
versions applicable to the calculation period. Income, gains/losses, expenses, and fees allocate
under explicit eligibility and weighting rules. Each run conserves the allocable value, retaining
deterministic rounding residuals. Fee terms declare the selected equalization or series method,
hurdle, high-water-mark basis, crystallization dates, and any approved investor exception. Transfers
and conversions preserve economic value and fee history; resubscription cannot silently reset it.

Each dealing or allocation run retains the policy-defined order of valuation, expense and fee
accrual, crystallization, subscriptions/redemptions, and conversion. Inputs distinguish gross from
net NAV and per-unit from total amounts. One authoritative fee-state record owns the applicable
high-water mark and carryforwards; contributed capital cannot become fee-eligible performance.
The selected method must define full-redemption, zero-unit, and successor-participation behavior
before it can be offered. Missing opening fee history blocks the affected calculation rather than
defaulting to zero; opening-state readiness is defined in Section 22.6.

The NAV, equalization, fee, waterfall, and capital-call kernels under `W9-NAV-006`, and the
partners-capital output under `W9-REPORT-005`, remain the foundations. The additional contract is
the durable lifecycle and reconciliation from fund through class/series and investor to the ledger
and issued statement. The [equalization and series blueprint](../engineering/blueprints/accounting/equalization-and-series-accounting.md)
defines fee-state ownership and unit conventions; a subscription-time exposure helper alone does
not establish crystallization or the complete series lifecycle. Each supported master–feeder/SPV
graph shape and fee convention needs its own worked proof. Side-pocket participation, hedged-class economics, and unrestricted structure
modeling require separate bounded scope before they can be offered.

#### 6.2.3 NAV, Valuation, and Income Review

The NAV review packet assembles existing economics (`W9-NAV-006`), valuation authority
(`W10-MARK-001`), recurring drafts (`W10-JRNL-001`), reconciliation continuity and tolerances
(`W10-RECON-001`, `W10-RECON-003`), and close readiness (`W10-SEAM-001`). Class/series lifecycle
and tied package presentation are supplied by `W12-CAPITAL-001` and `W12-FINRPT-001`; external-book
comparison and promotion remain owned by `W11-SHADOW-001`.

The packet bridges opening NAV to closing NAV through capital activity, income, expenses, fees,
realized/unrealized valuation movement, FX, and declared adjustments, with ending units and NAV
per unit. Valuation and income review binds marks, accruals, amortization, and expected receipts
to approved instrument terms, source dates, calculation methods, and policy versions. Reviewers
see prior-period movement, stale inputs, overrides, receivable roll-forwards, and expected versus
received income. Revised terms, fixings, or principal factors identify affected calculations and
propose linked corrections through the existing approval rail.

An independent shadow-NAV comparison uses separately retained source activity and the
administrator's package at the same scope, basis, currency, and cutoff. It attributes quantity,
price, FX, accrual, fee, capital, and allocation differences individually. Equal totals cannot
hide offsetting component breaks; copied administrator results cannot establish independent
verification. Changed inputs invalidate affected pending review, close, and release decisions.
Agreement is evidence for those decisions, not permission to close or publish.

### 6.3 Treasury & Payments

Record and prove money-movement intent: payment requests, liquidity, expected cash movement, bank
evidence, reconciliation, and capital activity. Capabilities: payment request records with
independent approval separation, expected cash movement projection, bank confirmation capture,
return/reversal evidence, reconciliation handoff, audit linkage. Live payment execution, bank
release automation, and bill pay remain later productization; no workflow copy may imply Meridian
has released money until a roadmap row implements live execution.

### 6.4 Portfolio & Investment Operations

Holdings, positions, transactions, exposures, valuations, and investment activity: brokerage and
custodian sync, fund accounts, position blotters, lot-level cost basis, corporate-action effects,
valuation evidence, paper-session records, and ledger-backed portfolio workflows.

Return calculations remain owned by `W10-PERF-001`; reconciled presentation and contribution
schedules belong to `W12-FINRPT-001`. Outputs declare perimeter, valuation/cash-flow cutoffs,
method, currency, fee treatment, and source completeness. Time-weighted returns and money-weighted
returns/IRR are distinct results. Private-capital views can show IRR and MOIC by the declared
investment vintage, with distributions, contributed capital, and residual valuation visible.
Missing inputs, failed convergence, and ambiguous money-weighted results remain explicit.

P&L schedules separate realized and unrealized movement, income, fees, and currency effects.
Security, strategy, sector, fund, class, and vintage groupings use retained classification versions;
their components and any residual reconcile to the declared total. They drill to the supporting
positions, cash flows, valuations, and journals. Cross-fund or master–feeder views declare the
economic perimeter to prevent double counting. Contribution reporting does not imply causal
attribution, formal performance-standard certification, or acceptance of a separate risk engine.

### 6.5 Reference Data

Authoritative identifiers, classifications, currencies, calendars, ratings, and taxonomies,
including Security Master projections. Reference Data does not own instrument contract terms or
cash-flow logic.

### 6.6 Instrument, Contract & Obligation Management

The financial engine: authoritative source for instruments, contract terms, obligations, rights,
schedules, lifecycle events, and expected cash flows. Core principle:

```text
Instrument = what it is
Contract = the terms
Obligation = what must happen
Expected Cash Flow = what should happen
Transaction = what actually happened
Reconciliation = did they agree
```

Supported financial objects span public securities, fixed income, loans and direct lending, leases,
derivatives, structured products, private fund interests, real assets, deposits, guarantees, and
commitments — recorded widely, automated narrowly, per contract packs (Section 22).

Current source foundation (supported, not accepted): one `SecurityAssetClassRegistry` composes the
asset-class descriptor table with the term schema and is locked by coverage tests to the F#
`SecurityKind` union, the validator registry, and the storage writers. Each descriptor owns lot unit
and multiplier, cash-flow behavior, and projection kind; ten of the eleven projection writers are
declarative (Option remains specialized; Bond moved onto registry satellite tables). Terms and security-event payloads declare their
family and version, and replay checks them before decoding. Day-count and settlement conventions
are typed; corporate-action economics are typed per event family; declared dividend and fund
distribution income and a dated factor history are projected from effective corporate actions.
Governance writes (override decisions, alias revisions, projection rebuilds) append to an
append-only log in the same transaction as the change. Browser and WPF passport editors build
their term forms from the same registry. These are engineering foundations recorded in
[`docs/architecture/security-master-extensibility-review.md`](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md);
no registry row yet accepts them as a product capability.

### 6.7 Entity & Relationship Management

People, organizations, trusts, funds, SPVs, beneficiaries, and their ownership and authority
relationships: relationship graph, ownership percentages, authorized signers, KYC/AML posture
references, and effective-dated assignment history.

Under `W12-CAPITAL-001`, effective-dated economic participation is separate from legal ownership,
signing authority, and the accounting consolidation perimeter. A feeder's interest in a master
retains both entity identities and the allocation path; a look-through view must identify the
level included. Cycles, duplicate inclusion, out-of-scope investors, or an unsupported relationship
shape block the affected allocation. Consolidation and eliminations retain their own controls under
`W10-CONSOL-001`.

### 6.8 Alternative Asset Management

Assets beyond public securities: real estate, private credit, private equity, structured products,
and fund interests, with look-through, capital commitments, and waterfall modeling support. The v1
baseline keeps `StructuredCredit`, `PrivateFundInterest`, `PrivateCompanyEquity`,
`RealEstateHolding`, `CommitmentGuarantee`, and `DirectLoan` classes first-class in the Security
Master; live vertical-system adapters remain deferred.

Direction under `W12-CREDIT-001`: for already-modeled `DirectLoan` records, bring approved
Security Master terms, commitments, drawdown lots, fixed/floating accruals, cash/PIK elections,
fees, amortization, prepayments, and retained borrower/servicer observations into one governed
operator workflow. Existing direct-lending services and projections remain the calculation and
persistence foundation; this adds workflow convergence and evidence required for operator
acceptance, not a second instrument master.

Views distinguish commitment, funded principal, contractual principal outstanding, cash-interest
receivable, PIK, fees, and carrying value. A mixed remittance conserves the received amount across
principal, interest, fees, penalties, and unapplied cash. PIK never appears as cash received;
discount/premium amortization never masquerades as principal repayment. Contractual currency,
effective date, accrual interval, settlement date, and source-observation date remain explicit.
Expected-versus-actual comparisons retain independent borrower or servicer evidence, exact terms
and fixing revisions, mapping versions, and the original reconciliation result on replay.

Covenant observations retain the applicable executed term, test rule, units, threshold, test date,
source evidence, and review disposition. Missing or unsupported terms require review. A breach
observation does not itself authorize default, nonaccrual, restructuring, write-off, or payment.
Ledger-affecting events use the existing atomic loan/journal/audit boundary and approval/period
authority, including any applicable approved policy in Section 21. The initial scope uses one
contractual currency per loan, with translation dependent on `W12-BOOK-001`; it adds no live
servicer/trustee adapter, loan origination, borrower portal, syndication platform, or CLO waterfall.

### 6.9 Financing & Capital Structure Analysis

Evaluation and monitoring of financing, leverage, and capital structures: debt facilities,
subscription and NAV lines, repo and securities lending, covenants, collateral, borrowing base, and
leverage analysis. Design-led; activation requires a roadmap row (Section 24).

### 6.10 Planning, Forecasting & Decision Support

Forward-looking cash, liquidity, revenue, distribution, debt, and expense forecasting with
scenarios, assumption sets, and decision records. Forecast inputs are retained as evidence and
linked to cash, budget, close, and report objects. Engines remain future work.

### 6.11 Research & Analytics

Strategy formulation and validation are direct product objectives: notes, watchlists, screening,
versioned strategy definitions and parameters, QuantScript notebooks,
backtesting with realistic fill and cost models, walk-forward analysis, paper portfolios, strategy
run comparison, and promotion evidence. The expanded end-to-end direction is in Section 22.7;
the current foundation and its limitations remain distinct. The bounded W6 path starts from the browser Covered Call
form, applies count/value/aggregate budgets, resolves a strict canonical retained Evidence Vault
manifest inside the authenticated tenant/company scope, records the pre-execution entry through the
shared strategy-run repository, and preserves exact scope and lineage through replay, review, and
Trading readiness.

Operator acceptance text remains a requirement until the governed Backtest-to-Paper promotion
records a durable approved decision with operator, time, audit authority, every canonical Paper
checklist id, keyed evidence exactly matching the source run, and an exact same-scope Paper child
whose parent and strategy identities match. Missing, rejected, foreign, or mismatched evidence or
lineage remains review-required or rejected; metric eligibility and generic paper-session creation
cannot satisfy the checklist.
`BacktestStudioRunOrchestrator` is not host-composed, so it is not evidence for W6 closure. The
Strategy Designer now has a designer-document live strategy source over a closed expression
grammar in which every unsupported construct fails closed into the operator-visible
`ActivationDeferred` state (the `PRD-020` closure candidate); that is a safety property of
activation, not evidence for W6 closure or broader Studio UX.

### 6.12 Risk Management

Pre-trade order safety (position limits, order-rate throttles, drawdown circuit breakers),
live-readiness controls, exposure and concentration signals, breach states with explicit
acknowledgement, and risk reporting. PM acknowledgements cannot approve accounting records,
override compliance policy, or close reconciliation blockers. The enterprise risk platform remains
expansion work.

### 6.13 Client & Stakeholder Reporting

Deliver information to clients, beneficiaries, LPs, trustees, boards, and committees: governed
packages with explicit states, delivery blockers, amendment and restatement lifecycles that never
overwrite the original, and entitlement-limited stakeholder views (Section 18).

Fund, class/series, and investor packs must reconcile to one approved snapshot, connecting
financial statements, capital movements, fees, NAV, and applicable performance schedules. The
statement definitions and cross-report agreement checks are specified in Section 18.1.

### 6.14 Collaboration & Communication

Coordination between operators, reviewers, managers, and external parties: comments, assignments,
waiting-on states, escalation history, and durable audit retention. Collaboration cannot
substitute for domain approval: journal, report, access, payment, and close decisions use their
owning approval workflow.

### 6.15 Administration & Governance

Platform configuration, security, roles, rules, and governance: organization, entity, portfolio,
account, book, period, report, and delivery admin scopes; journal/report/period-lock/export
permissions; onboarding and cloning templates; immutable admin logs for every posting, lock,
export, and delivery event.

Book and fund setup templates may copy approved configuration into a new draft, with target-scope
mapping and policy checks before activation. They never copy transactions, balances, credentials,
completed tasks, approvals, retained reviewer evidence, or period locks. Opening balances enter
through the governed onboarding/reconciliation workflow, not configuration cloning.

### 6.16 Audit, Compliance & Regulatory

Evidence, controls, retention, and audit support: the Audit Event Catalog schema (actor, action,
object, scope, before/after state, reason, approval reference, retention class, legal-hold state,
correlation ID), access certification states, legal holds that override disposal and remain visible
across packet, package, delivery, and audit workflows, and compliance blockers.

### 6.17 Workflow & Process Automation

Business processes, approvals, task routing, review queues, and recurring workflows. Automation may
draft, classify, match, summarize, or flag — it cannot approve its own work, post material
journals, override period locks, release payments, publish reports, or erase evidence
(Section 21). Workflow templates are domain-aware; generic process configuration cannot own
reconciliation, payment, report, journal, or access-control truth.

### 6.18 Document & Knowledge Management

Documents, attachments, evidence, extracted metadata, and search: versioning, OCR/text extraction,
retention policies, permission-aware access, and evidence links (Section 19).

### 6.19 Reporting & Analytics Platform

Shared analytics and reporting infrastructure: certified operational datasets and data marts with
row-level lineage, refresh cadence metadata, staleness disclosure, drill-through, export approval,
and the rule that nothing is marked certified while upstream import, reconciliation, journal,
access, or package approval states are incomplete.

---

## 7. Bounded Context Map

Functional domains describe capabilities; bounded contexts define ownership of data, rules, and
language.

### 7.1 Core Bounded Contexts

| Bounded context | Owns |
| --- | --- |
| Identity & Access | Users, roles, permissions, tenant access, authentication, authorization |
| Entity & Relationship | Legal entities, people, trusts, funds, SPVs, beneficiaries, ownership relationships |
| Data Provider & Integration | Providers, connections, credential references, import jobs, source metadata, file/API ingestion, provider health |
| Reference Data | Identifiers, classifications, currencies, calendars, ratings, taxonomies |
| Instrument, Contract & Obligation | Financial instruments, contract terms, schedules, obligations, lifecycle events, expected cash flows |
| Portfolio Records | Holdings, positions, transactions, lots, cost basis, income activity, corporate actions |
| Financial Operations | Reconciliations, breaks, exceptions, operational reviews, adjustments, close checklists, evidence packages |
| Treasury & Payments | Bank accounts, cash balances, payment requests, ACH, wires, capital calls, distributions, payment approvals |
| Alternative Assets | Real estate, private credit, private equity, structured assets, valuation inputs, asset-level cash flows |
| Financing & Capital Structure | Debt facilities, synthetic financing, loan agreements, capital stacks, covenants, collateral terms, leverage analysis |
| Planning & Forecasting | Forecast models, scenarios, assumptions, stress tests, planning cases, decision records |
| Research & Analytics | Research notes, watchlists, investment theses, versioned strategy definitions, parameters, backtests, strategy runs, and analytical workspaces |
| Risk Management | Risk rules, metrics, limits, exposure calculations, concentration checks, breaches |
| Trading & Execution | Orders and order lifecycle, fills, broker gateway sessions, paper sessions, kill-switch and cancel-all actions, pre-trade check outcomes, paper-to-live promotion gates. Risk rule definitions stay in Risk Management; fills reach the ledger only through a published posting contract, and the ledger remains the only accounting truth |
| Workflow & Task | Tasks, assignments, statuses, approvals, escalations, SLA tracking |
| Audit & Compliance | Audit events, control evidence, approval history, compliance checks, retention policies |
| Reporting & Client Delivery | Reports, dashboards, statements, client packages, investor packages, delivery history |
| Document & Knowledge | Documents, attachments, versions, metadata, extracted text, evidence links, search index |

### 7.2 Removed Context

AI & Automation was removed as a standalone business domain. AI is a cross-cutting implementation
capability governed by Section 21; it is not part of the formal domain model.

### 7.3 Contexts Owned by Projects Outside the Module Target

Trading & Execution was added in Version 1.3. Orders, fills, broker gateways, paper sessions, and
the kill switch already ship with accepted W2, W7, and W9 evidence, but until then no context
owned them, even though Section 1.4 sells research-to-close continuity. It has no module in the
Section 12.1 target. Today it is owned by `src/Meridian.Execution/`, `src/Meridian.Execution.Sdk/`,
`src/Meridian.Risk/` (pre-trade enforcement), `src/Meridian.Strategies/`, and
`src/Meridian.Backtesting/`. Enforcing that ownership in the architecture maps and in a dependency
test is `W11-EXEC-001`. The accounting ledger is in the same position: it belongs to Financial
Operations and Portfolio Records but lives in `src/Meridian.Ledger/` and its F# kernels.

The expanded `W13-STRAT-001` and `W13-OMS-001` operator outcomes reuse these owners and seams.
`W11-EXEC-001` establishes architectural ownership; it does not accept complete strategy or OMS
workflows. Strategy evaluation, order authority, broker observations, and ledger posting retain
their distinct responsibilities under Section 22.7.

---

## 8. Context Ownership Matrix

| Bounded context | Owns data | Owns rules | Exposes APIs | Has UI | Initial package emphasis |
| --- | --: | --: | --: | --: | --: |
| Identity & Access | Yes | Yes | Yes | Yes | Yes |
| Entity & Relationship | Yes | Yes | Yes | Yes | Yes |
| Data Provider & Integration | Yes | Yes | Yes | Yes | Yes |
| Reference Data | Yes | Yes | Yes | Yes | Yes |
| Instrument, Contract & Obligation | Yes | Yes | Yes | Yes | Yes / Limited |
| Portfolio Records | Yes | Yes | Yes | Yes | Yes |
| Financial Operations | Yes | Yes | Yes | Yes | Yes |
| Treasury & Payments | Yes | Yes | Yes | Yes | Later |
| Alternative Assets | Yes | Yes | Yes | Yes | Later |
| Financing & Capital Structure | Yes | Yes | Yes | Yes | Later |
| Planning & Forecasting | Yes | Yes | Yes | Yes | Later |
| Research & Analytics | Yes | Yes | Yes | Yes | Separate strategy direction (22.7) |
| Risk Management | Yes | Yes | Yes | Yes | Later |
| Trading & Execution | Yes | Yes | Yes | Yes | Separate OMS direction (22.7) |
| Workflow & Task | Yes | Yes | Yes | Yes | Yes |
| Audit & Compliance | Yes | Yes | Yes | Yes | Yes |
| Reporting & Client Delivery | Partial | Yes | Yes | Yes | Yes |
| Document & Knowledge | Yes | Yes | Yes | Yes | Yes |

This is a target ownership/package matrix, not an implementation inventory. "Later" refers to
the broader package described in Section 9.2; it does not undo acceptance of bounded capabilities.
The financial-package column does not rank the strategy or OMS objectives or require a completed
close before their implementation. Their bounded outcomes have their own acceptance contracts.
The conceptual owners below resolve finance-specific boundaries without adding a new context:

| Responsibility | Authoritative owner |
| --- | --- |
| Security identity and identifiers | Reference Data / Security Master |
| Contract terms, obligations, and projected economic state | Instruments / Asset Operations, keyed to canonical security identity |
| Posting candidates, book-context resolution, and approval readiness | Financial Operations |
| Immutable journals, balanced entries, posting guards, and durable append | Ledger and Storage, reached through the governed Financial Operations workflow |
| Tasks and routing | Workflow; domain transitions remain with the owning financial context |
| Report snapshots and delivery | Reporting; source financial records retain their original owner |

The [domain model](../architecture/meridian-domain-model.md#instrument-and-accounting-ownership)
and [module conformance map](../architecture/design-module-conformance.md) own detailed boundaries
and current physical-project mappings.

---

## 9. Recommended MVP Contexts

This section preserves the financial-operations package's operational foundation and its
acceptance dependencies. Research & Analytics and Trading & Execution are peer product objectives
under Section 22.7, not globally deferred contexts. Their bounded existing evidence (W2, W3, W6,
W7, and the W9 paper, fill-streaming, and safety rows) retains its scope. The financial MVP order
governs the foundational slice in Section 23; it does not rank strategy or OMS delivery.

### 9.1 MVP Contexts

```text
1. Identity & Access
2. Entity & Relationship
3. Data Provider & Integration
4. Reference Data
5. Instrument, Contract & Obligation — limited version
6. Portfolio Records
7. Financial Operations
8. Workflow & Task
9. Audit & Compliance
10. Reporting & Client Delivery
11. Document & Knowledge
```

### 9.2 Later Expansion Contexts

These are broader financial-package extensions, not blanket deferrals of every capability in each
domain. Accepted research-to-paper, live-governance, multi-asset, and pre-trade safety slices remain
part of the existing baseline. Strategy formulation and order management have their own direction
in Section 22.7. Broader enterprise risk, forecasting, payment execution, and alternative-asset
automation retain their separate evidence and reopening gates.

```text
1. Treasury & Payments
2. Alternative Assets
3. Financing & Capital Structure
4. Planning & Forecasting
5. Risk Management — enterprise expansion
```

### 9.3 MVP Screen Inventory

The MVP operator surface maps to the seven root workspaces. Screen consolidation
(`W8-UX-CONSOL-001`, decision `DEC-UI-CONSOLIDATION-001`) folds standalone screens into deeper host
screens behind these roots; retired routes remain redirects.

| Screen | Workspace | Bounded context |
| --- | --- | --- |
| Home Dashboard | Trading | Cross-cutting: aggregates runtime and readiness status from other contexts and owns no records |
| Provider Center | Data | Data Provider & Integration |
| Import Runs | Data | Data Provider & Integration |
| Data Quality | Data | Data Provider & Integration |
| Entity Directory | Accounting | Entity & Relationship |
| Account Directory | Portfolio | Portfolio Records |
| Instrument / Contract Registry | Accounting | Instrument, Contract & Obligation |
| Portfolio Records | Portfolio | Portfolio Records |
| Reconciliation Workbench | Accounting | Financial Operations |
| Exception Queue | Accounting | Financial Operations |
| Workflow Tasks | Accounting | Workflow & Task |
| Audit Log | Reporting | Audit & Compliance |
| Document Vault | Reporting | Document & Knowledge |
| Reporting Packages | Reporting | Reporting & Client Delivery |
| Administration Settings | Settings | Identity & Access |

---

## 10. Core Business Object Model

### 10.1 Core Object Hierarchy

Accounting and investment records bind to explicit scopes. A financial account identifies where
activity or assets are held; a book identifies how an entity accounts for that activity. Fund
participation adds economic dimensions where the fund specialization applies.

| Scope | Records and responsibility |
| --- | --- |
| Tenant / Organization → Entity | Isolation boundary and legal/economic party |
| Entity → Financial Account | Bank, custody, investment, and other operational accounts; positions and observed activity |
| Entity → Book → Accounting Period | Accounting basis, currency, policies, ledger accounts, journals, and period authority |
| Instrument / Contract → Obligation | Versioned terms, rights, duties, and expected cash flows |
| Strategy Definition → Strategy Run → Promotion Decision | Exact strategy version, scoped inputs and results, and authority for a supported next mode |
| Authorized Order Intent → Order → Execution Report | Operator or strategy origin, account and risk authority, requested terms, broker-confirmed outcomes, and recovery |
| Operational Event / Transaction → Accounting Impact | Retained evidence links actual activity to any governed journal, reconciliation, report, and audit record |
| Fund → Class / Series → Investor Participation | Optional allocation, unit-register, and capital-account dimensions tied to the accounting records |

This is a scope and lineage guide. An accounting book has an explicit owning entity; portfolio
and account scopes link its activity and reporting without replacing that ownership. Relationships
can cross entities within permitted scope.
An expected cash flow, a business transaction, a posting candidate, and a posted journal remain
different objects. The [domain model](../architecture/meridian-domain-model.md) owns their detailed
relationships; the dictionary owns individual business definitions.

### 10.2 Core Objects

| Object | Purpose | Examples |
| --- | --- | --- |
| Tenant | Customer environment | Fund administrator, RIA, family office |
| Organization | Operating group governed within a tenant | Administrator operating company, advisory organization |
| Entity | Legal or economic party | Fund, trust, LLC, individual, SPV |
| Portfolio | Investment or operating grouping | Strategy sleeve, treasury portfolio |
| Strategy Definition | Versioned investment logic, parameters, universe, dependencies, and supported modes | Reviewed Designer document or supported strategy implementation |
| Strategy Run | Scoped evaluation or execution of exact strategy and input versions | Backtest, replay, paper run, authorized live run |
| Promotion Decision | Retained approval for a supported transition tied to exact run, evidence, and account scope | Backtest-to-Paper or Paper-to-Live decision |
| Order | Durable scoped instruction and observed lifecycle, linked to its operator or strategy origin | Submission, partial fill, amendment, cancellation, uncertain dispatch |
| Execution Report | Broker or supported simulator observation processed through the order lifecycle and accounting handoff | Acknowledgement, fill, rejection, replacement confirmation |
| Relationship | Link between entities | Owner, beneficiary, advisor, custodian, lender, borrower |
| Account | Financial container where assets, cash, or activity live | Bank account, custody account, investment account |
| Book | Entity-scoped accounting record with an explicit basis, functional currency, calendar, and policy versions | Management book, shadow book, separately supported statutory or tax basis |
| Accounting Period (Period) | Book-scoped interval with authoritative review, close, lock, and reopen state | Monthly close period, fiscal year |
| Capital Account | Economic record for investor or owner activity | Commitment, contribution, distribution, allocation, NAV share |
| Ledger Account | Accounting account used for balanced postings | Cash, receivable, payable, income, expense, capital account |
| Instrument | Defines what something is | Bond, stock, loan, lease, swap, real estate asset |
| Contract | Defines rights and obligations | Loan agreement, bond indenture, lease, credit facility |
| Obligation | Future duty or right to pay or receive | Coupon, principal, rent, capital call, distribution |
| Expected Cash Flow | Forecasted cash movement from terms | Scheduled interest, maturity payment, rent payment |
| Operational Event | Customer-neutral event connecting evidence, workflow, and potential accounting impact | Trade, fee, receipt, corporate action, valuation |
| Fund Event | Fund/private-capital specialization of Operational Event | Closing, investment, capital call, distribution, expense |
| Transaction | Actual business activity; not interchangeable with its journal | Trade, wire, coupon receipt |
| Journal Entry | Balanced accounting record owned by Meridian | Accrual, valuation adjustment, cash receipt, capital activity |
| Position | Ownership or exposure at a point in time | Shares, par value, LP interest, loan balance |
| Valuation | Value assigned to an object | Market value, NAV, appraisal, fair value |
| Reconciliation | Comparison between sources | Custodian vs internal, bank vs ledger, expected vs actual |
| Exception | Difference requiring resolution | Missing trade, price break, cash variance |
| Document | Supporting evidence | Statement, invoice, confirmation, agreement |
| Task | Work assigned to a user | Review break, approve payment, validate import |
| Report Package | Final output for review/distribution | Investor report, audit package, board packet |
| Delivery Record | Evidence of stakeholder publication | Recipient list, timestamp, channel, package version |
| Audit Event | Immutable history of meaningful actions | Approved recon, changed terms, imported file |

Fund-specific direction under `W12-CAPITAL-001` adds **Share Class / Series** (a declared group of
economic and fee terms) and **Investor Participation** (effective-dated ownership of units or
economic interests, with source and successor identities). Capital accounts and these participation
records reconcile to the Meridian ledger; they do not establish a competing financial source of
truth. The existing single-NAV equalization method is a foundation, not proof of every series or
master–feeder convention.

Fund events are fund/private-capital specializations of the broader operational-event spine that
connects evidence, workflow, treasury, ledger, capital accounts, reconciliation, reporting,
delivery, tax, and audit impact. New durable business nouns require a `docs/domain/` dictionary
page before broad code generation.

### 10.3 Object Relationship Model

| Relationship | Required meaning |
| --- | --- |
| Tenant → Entity → Account | An account, its transactions, positions, and cash balances retain their entity and isolation scope |
| Entity → Book → Period / Ledger Account | Journals use the book's policies and period authority; ledger-account identity is distinct from financial-account identity |
| Account → Position → Instrument | A holding resolves an authoritative instrument and the terms applicable to the valuation date |
| Strategy Definition → Run → Promotion Decision | A mode transition retains the exact strategy, inputs, results, account, and approval; changed inputs require renewed review |
| Order Intent → Order → Execution Report → Accounting Handoff | Requested actions and broker-confirmed outcomes remain distinct; fills reach the ledger through its governed posting boundary |
| Entity → Contract → Obligation / Expected Cash Flow | Rights, duties, and schedules retain the source contract and effective version |
| Transaction / Operational Event → Journal Entry | A posting links evidence and approvals to balanced accounting lines in the applicable book |
| Fund / Class / Series → Investor Participation → Capital Account | Effective participation determines allocation; balances reconcile to the applicable ledger and issued NAV/statement |
| Entity / Financial Record → Document / Relationship | Evidence and economic or authority relationships remain scoped, versioned, and inspectable |

---

## 11. System of Record Strategy

### 11.1 Core Principle

| Concept | Meaning |
| --- | --- |
| Source of Data | Where information came from |
| Source of Truth | The trusted source for a specific field or purpose |
| System of Record | The approved internal record after validation, override, and approval |

### 11.2 Source Priority Model

Source hierarchy rules are configurable per tenant:

| Data type | Primary source | Secondary source | Override allowed |
| --- | --- | --- | --- |
| Bank Cash | Bank feed | Custodian | Yes |
| Custody Positions | Custodian | Investment accounting system | Yes |
| Security Terms | Approved data vendor | Custodian | Yes |
| Prices | Approved pricing vendor | Broker quote | Yes |
| Transactions | Custodian | Internal import | Yes |
| Accounting Entries | Meridian ledger | GL / accounting-system export | Via approved reversing or adjusting journal |
| Contract Terms | Executed agreement | Data vendor | Yes |
| Entity Ownership | Legal documents | Internal admin | Yes |

### 11.3 Source-of-Record Layers

1. **External raw sources** — capture exactly what was received (custodian files, bank feeds,
   broker records, vendor files, GL exports, PDFs, contracts, statements). Raw source data is
   preserved exactly as received before any transformation.
2. **Normalized operational records** — converted into Meridian's standard model (transactions,
   positions, cash balances, prices, contract terms).
3. **Validated business records** — validation, mapping, exception checks, and business rules
   applied. Invalid mapped records never silently enter the canonical store; they are quarantined.
4. **Approved system of record** — Meridian's official internal record for operations, reporting,
   reconciliation, forecasting, and audit.

"Approved internal record" does not alone designate the customer's official statutory books.
Authority is explicit per organization, book, basis, and effective period:

| Adoption phase or record | Authority and transition rule |
| --- | --- |
| External official books during shadow adoption | The customer-designated external system remains official. Retained exports are immutable comparison evidence; Meridian reports disclose external authority, source version, and reconciliation posture. |
| Meridian shadow book | Meridian owns its approved parallel records and posted journals. Shadow approval verifies the bounded record; it neither silently changes official-book designation nor authorizes external posting. |
| Cutover to a Meridian-native official book | A Controller/CFO or configured accountable book owner approves scope, effective period, reconciled opening balances, unresolved exceptions, retained prior-book references, and operating controls. A failed tie-out or missing authority blocks cutover. |
| Meridian-native official book | Meridian's posted journals are authoritative. Corrections follow reversal/adjustment controls; external GL data remains read-only evidence. |
| Graph, warehouse, search, or UI projection | A rebuildable view of named authoritative versions. It cannot post, approve, overwrite books, or confer official-book authority. |

Retain the original designation, cutover decision, opening-balance proof, and prior-period comparison
basis. Reversing a designation is a new governed decision, not deletion of the original history.
These product requirements refine `W11-SHADOW-001` (Section 22.3); its bounded adoption and
acceptance gates still govern the migration workflow.

### 11.4 Lineage and Provenance

Every system-of-record value carries lineage:

```text
Source system
Source file/API
Import run
Received timestamp
Normalized timestamp
Validation status
Approval status
Approved by
Approved timestamp
Override flag
Override reason
Supporting document
```

Truth discipline (Section 2.3) extends lineage with **per-datum provenance**: a value derived from
synthetic, fixture, backfilled, or estimated inputs carries that marking wherever reconciliation,
NAV, certification, or reporting consumes it — provenance at page level only is insufficient
(`W9-TRUTH-001`).

### 11.5 Override Strategy

| Rule | Requirement |
| --- | --- |
| Preserve original value | Always |
| Require reason | Always |
| Create audit event | Always |
| Require approval | Based on materiality |
| Review or expire override | For prices, ratings, assumptions, temporary corrections |

### 11.6 Reconciliation Strategy

Three reconciliation dimensions:

| Type | Example |
| --- | --- |
| Source-to-Source | Custodian position vs administrator position |
| Expected-to-Actual | Expected coupon vs actual coupon received |
| Internal-to-Official | Meridian record vs general ledger |

Reconciliation is a **sided** comparison of two explicitly identified populations — for example,
statement versus ledger, source versus source, or expected versus actual — never a self-check of
one population against itself. Matching prefers strong identifiers (internal ID, CUSIP, ISIN, SEDOL,
FIGI, provider ID) before ticker+exchange+currency; ticker alone is not sufficient. Cross-currency
reconciliation requires an implemented FX rate source on the live path.

Reconciliation output flows into Financial Operations exception casework whenever an unmatched
item, tolerance breach, stale input, missing document, disputed value, approval gap, or
ledger/report variance can affect close, posting, report approval, delivery, NAV support, capital
accounts, tax support, audit evidence, or certified exports. Every exception carries the case
fields of Section 6.2 and links into the proof surfaces operators use to finish downstream work:
Evidence Vault, Ledger Explorer, Report-Line Provenance Explorer, and the Operational Evidence
Graph.

### 11.7 Treasury Ledger Principles

These invariants apply wherever records affect cash, capital accounts, accounting balances, payment
workflows, or close packages:

| Principle | Meridian requirement |
| --- | --- |
| Double-entry | Every balance-affecting journal transaction has at least one debit and one credit, and debits equal credits per currency. |
| Atomic write | A journal transaction's entries either all persist or all fail; callers cannot create orphan debit or credit rows. |
| Idempotency | Import runs, payment intents, bank confirmations, and journal requests carry stable source keys so retries cannot duplicate money movement or accounting entries. |
| Posted immutability | Posted entries cannot be edited or deleted; corrections use reversing or adjusting journals linked to the original record. |
| Pending lifecycle | Draft or pending journal transactions can be amended before approval, then posted, archived, or superseded with version history. |
| Versioned balances | Ledger accounts, journal transactions, close packages, and settlements expose versions so past states can be reconstructed precisely. |
| Effective dating | Entries keep effective date, posted timestamp, source timestamp, and approval timestamp separately. |
| Concurrency control | Writes that depend on balance, close status, settlement status, or approval state use optimistic version checks and fail closed on stale state. |
| Payment linkage | Payment requests, bank orders, confirmations, returns, and reversals link to ledger transactions, but payment processors do not become the source of ledger truth. |
| Audit reconstruction | Every ledger balance in a report package can drill back to entries, source records, approvals, documents, and any reversal chain. |
| Book isolation | Every posting declares entity, book, basis, and currency; related postings in other books retain their own policy, approval, and period authority. Cross-book differences are explained, never erased by an aggregate view. |
| Exact approval binding | The write boundary rechecks the approved record, scope, terms, source/rate revisions, rule versions, and period authority. Any change to an approval-bound input invalidates the pending approval; nonbinding descriptive metadata is identified separately. |
| Financial measure identity | Contractual principal, carrying value, cash, accrued income, PIK, units, and capital are distinct measures. Translation, allocation, and rounding retain enough evidence to reconcile each measure. |
| Close continuity | Fiscal closing and opening balances retain a reproducible close receipt and all financial dimensions. Retries do not duplicate entries; later corrections preserve the prior close and identify downstream effects. |

Accounting-audit hardening (`W9-GOV-008`) uses hash chains and retained verification receipts
to detect tampering in supported accounting paths, complementing the storage-layer audit chain.
Its bounded acceptance is recorded in Section 5.3; neither chain replaces source evidence.

`W12-BOOK-001` and `W12-YEND-001` apply these controls to book comparison, FX revaluation, and
annual close. Changing a basis, rate source, or closing rule creates a new reviewed version.
Historical reports retain the original version; corrections use the existing reversal/adjustment
and governed reopen paths. Book-level revaluation does not expand the independently bounded
cross-entity consolidation capability under `W10-CONSOL-001`.

### 11.8 Canonical State Vocabulary

Three vocabularies recur across the product. Every surface, contract, and document uses these
names and meanings, and both workstations render them the same way. A new state needs a contract
change and an update here; a surface must not invent a synonym.

**Evidence status** (`EvidenceStatusDto`, `src/Meridian.Contracts/Workstation/EvidenceWorkflowDtos.cs`).
This is the status of support behind any displayed value, proof drawer, Number Passport, or
readiness contribution.

| State | Meaning | What the operator can do |
| --- | --- | --- |
| `Ready` | Support is present, scoped to the subject, current, and verified. | Proceed. The only state that counts toward Verified Coverage. |
| `ReviewRequired` | Support exists but needs a human decision (ambiguous match, unknown observation date, extracted field below confidence). | Review, then accept, correct, or escalate. Downstream approval waits. |
| `Blocked` | A rule forbids proceeding (stale mark outside policy, locked period, scope mismatch, foreign evidence). | Fix the cause; it cannot be waived from the surface that shows it. |
| `Stale` | Support was valid but is older than its freshness policy allows. | Refresh the source or obtain a governed override. |
| `Missing` | Required support is absent. | Supply it; the value must not render as if supported. |
| `Unknown` | Status could not be determined. | Treat as not ready; surfaces fail closed rather than default to `Ready`. |

**Accounting lifecycle stage** (`AssetAccountingLifecycleStageDto`,
`src/Meridian.Contracts/AssetOperations/AssetAccountingEventDtos.cs`): `Expected → Projected →
Drafted → Approved → Posted → Reconciled → Reported`. Each stage is an independent attestation; a
later stage never rewrites an earlier one. Only `Posted`
affects ledger balances; only `Reconciled` and later count as reconciled for Verified Coverage.

**Roadmap status** (`docs/roadmap/status-taxonomy.md`): `planned → in_progress →
ready_for_acceptance → accepted → done`. `accepted` means an operator decision accepted the
evidence. `done` additionally requires the lane's release or status documentation. Neither
certifies a production deployment (Section 5.1). Section 5.3 is the only place this charter states
it.

Prose that says `review-required` or `blocked` (for example Section 2.3) means the evidence states
`ReviewRequired` and `Blocked` above.

---

## 12. Recommended Architecture Style

Meridian is a **modular monolith** with strict bounded-context boundaries — not microservices from
day one. Ledger posting, position changes, allocations, consolidations, official locks, and close
controls require strong transactional consistency. Separate services remain appropriate for
connector execution, document processing, workflow orchestration, search, analytics, notifications,
and AI workloads.

### 12.1 Module Structure

```text
Meridian.Platform
Meridian.Identity
Meridian.Entities
Meridian.DataIntegration
Meridian.ReferenceData
Meridian.Instruments
Meridian.PortfolioRecords
Meridian.FinancialOperations
Meridian.Workflow
Meridian.Audit
Meridian.Reporting
Meridian.Documents
```

These names are the bounded-context module target; every module has a physical project under
`src/`. Physical conformance does not prove that every implementation has moved into its target
owner: existing code remains in mapped layer-oriented projects until behavior-preserving
extraction slices move it. The no-cross-owner-write rule is the normative boundary, not a claim
of completed migration. Project adaptation is tracked through
[`docs/architecture/design-document-adaptation.md`](../architecture/design-document-adaptation.md),
with physical conformance in
[`docs/architecture/design-module-conformance.md`](../architecture/design-module-conformance.md).
New implementation work selects the bounded-context module first, then uses those maps to choose
the physical project, current source owner, contracts, UI surface, and validation lane.

The target covers only part of `src/`. Large capability projects sit outside it and are owned by a
bounded context rather than by a module of the same name: `src/Meridian.Ledger/` and the F#
calculation kernels (Financial Operations and Portfolio Records); `src/Meridian.Execution/`,
`src/Meridian.Execution.Sdk/`, `src/Meridian.Risk/`, `src/Meridian.Strategies/`, and
`src/Meridian.Backtesting/` (Trading & Execution and Research & Analytics, Section 7.3); and the
Security Master under `src/Meridian.Application/SecurityMaster/` and `src/Meridian.Storage/SecurityMaster/`
(Instrument, Contract & Obligation). Adding a module to this list requires a physical project and
descriptor that the design-module validators can check; this charter does not add one by naming it.

Each module carries:

```text
Domain model
Application services
Contracts / APIs
Infrastructure
UI components
Tests
```

### 12.2 Design Rule

Other modules may read through published APIs, views, or events, but they must not directly write
another module's owned records.

### 12.3 Operational and Non-Functional Requirements

These requirements hold for every supported production release. Where a target is not yet set,
the gap is stated rather than filled with a guess; the readiness tracker
([`docs/product/implementation-todo-list.md`](implementation-todo-list.md)) owns closure evidence.

| Area | Requirement | Current state |
| --- | --- | --- |
| Supported deployment | One supported envelope at a time. v1 is a single-operator, single-company, single-node local workstation on Windows 11 x64 and .NET 10, installed through the desktop installer. It runs one Meridian host under an unelevated per-user lifecycle supervisor, with a dedicated local PostgreSQL where a domain requires it. Every other posture (remote `ProductionApi`, containers, systemd, multi-node, shared multi-tenant) must fail closed with a diagnostic naming the prohibited bindings. | Defined in ADR-019 (Proposed); typed posture validation exists in source. Sign-off is `PRD-000`. |
| Recovery | Recovery point objective 3,600 seconds and recovery time objective 7,200 seconds, both proven by an evaluated drill receipt, not by archive durations. Backups are encrypted and authenticated, cover PostgreSQL and the full data root as one unit, and restore fail-closed into a clean target with overwritten data quarantined. | Automation exists; no receipt is yet `proven` on a release commit (`PRD-015`). |
| Durability | Governed writes use the write-ahead log, atomic file writes, or a single database transaction. A canonical write and its audit or attribution record commit together or not at all. Append-only logs reject update, delete, and truncate. | In source across storage, ledger, and Security Master. Cleanups must never bypass these paths. |
| Retention and legal hold | Every document, evidence item, audit event, and manifest carries a retention class (Section 6.16). Disposal honors the class, and a legal hold overrides disposal everywhere the held item appears. | Retention classes exist; **durations per class are not yet set** and must be defined, with owner approval, before a production release. |
| Secrets | Secrets live only in credential references, encrypted at rest, scoped to tenant, connection, account, and environment, and never written to files, logs, manifests, or API responses. Non-Windows key protection uses an OS keyring or KMS. | Reopened for implementation (`PRD-002`). |
| Authentication and tenancy | Authentication is required outside development and test. One company per isolated deployment until tenant partitioning is certified, and a request without resolvable tenant scope receives no data (Section 13). | Packaged builds default to required authentication; route-level coverage is `W9-GOV-008`. |
| Certification | A release is certified only when every P0 row is complete on the same frozen commit, including a green Production Certification run with zero skipped tests and signed release artifacts. | CI and Production Certification green on `main` (Section 5.1); the release itself is blocked. |
| Performance | Ingestion and pipeline throughput are measured against the benchmark budgets in `docs/engineering/pipeline-benchmark.md`. Operator-facing latency targets are **not yet set**. | Benchmark lane exists; interactive latency budgets remain an open gap. |

---

## 13. Tenancy Strategy

Hierarchical multi-tenancy:

```text
Tenant
    ↓
Operating Organization
    ↓
Legal Entity / Client / Fund / Family Group
    ↓
Account / Portfolio / Vehicle
    ↓
Position / Contract / Transaction
```

Worked hierarchies: a fund administrator tenant scopes client fund groups → funds → investors,
vehicles, accounts, and capital accounts; an RIA tenant scopes households → clients → investment
accounts; a family office tenant scopes family branches → trusts, LLCs, and individuals → accounts,
investments, and properties.

Every core record is scoped by `TenantId`, plus `EntityId` and `AccountId` where applicable.
Permissions are filterable by tenant, entity, account, portfolio, fund, household, report package,
and document.

### Authoritative Consistency Model

Authoritative tenancy, scoped access, fund structure, approvals, ledger, reconciliation, and audit
state prefer consistency over write availability when Meridian runs multiple instances against
shared data. During store conflicts, stale assignment versions, unavailable authoritative stores,
or ambiguous scope resolution, Meridian **fails closed** rather than allowing split-brain authority
or conflicting operational state. Tenancy resolution itself fails closed: a caller without a
resolvable tenant scope receives no data, not all data (`W9-GOV-008`).

Read models, search indexes, dashboards, and market-data caches may be eventually consistent where
the workflow remains safe, but authorization decisions and governed write paths must consult the
authoritative scope model or a verified fresh cache.

---

## 14. Permission Strategy

Meridian uses role-based access control (what a user can do) and attribute-based access control
(what data they can access). A permission decision combines:

```text
Role
+ Capability
+ Data Scope
+ Approval Limit
+ Segregation of Duties Rule
```

The authorization question is always: **can principal P perform permission X on scope S at time
T?** Scoped access is recorded as governed `UserAccessAssignment` records binding principal → scope
→ role/permission mask with effective dates, grantor, rationale, correlation ID, version,
revocation evidence, and a linked audit event — maintained with optimistic concurrency and
fail-closed behavior.

Requirement (`W9-GOV-008`): every mapped route declares its authorization requirement or documented
open/permissionless boundary;
segregation-of-duties and dual-approval checks are enforced on money-affecting paths (payment
release, break closure, material journals), not advisory.

Route-declaration ratchets, runtime mutation enforcement, scoped tenancy, and accounting-audit
verification have bounded implementation evidence. Section 5.3 records the current acceptance;
the source and retained verification receipts define the supported scope.

---

## 15. Workflow Strategy

Workflows are configurable but domain-aware; Meridian deliberately avoids a fully generic,
finance-ignorant workflow engine.

```text
Workflow Template
→ Workflow Instance
→ Steps
→ Tasks
→ Assignments
→ Approvals / Rejections / Escalations
```

Ownership rule: Workflow owns tasks, assignments, statuses, approvals, escalations, and SLA
tracking. Workflow does **not** own reconciliations, payments, reports, or transactions — those
belong to their domain contexts, which expose workflow hooks.

---

## 16. Rules Strategy

Rules are versioned, testable, auditable, and effective-dated. Categories: validation, mapping,
matching, source-of-record, approval, materiality, exception, reporting, and entitlement rules.

Lifecycle: `Draft → Tested → Approved → Active → Retired`. Rules require test cases before
activation.

---

## 17. Integration Strategy

### 17.1 Provider Adapter Model

```text
Provider
→ Connection
→ Dataset
→ Import Run
→ Raw Record
→ Mapping Profile
→ Normalized Record
→ Validation Result
→ Published Business Record
```

Supported provider types: market data, brokerage, custodian, bank, accounting system, fund
administrator, pricing, reference data, document, email/SFTP intake, and manual governed input.
The integration rule: preserve raw source exactly as received, then Raw → Normalized → Validated →
Approved → Published. Mapping versions are tied to import runs; import replay preserves lineage and
prior versions.

### 17.2 Provider Integration Manifests (No-Code)

Declarative, versioned manifests separate reusable **provider templates** from tenant **connection
instances**: guided setup, visual mapping with per-field confidence, a safe transform library,
ingestion runtime with quarantine and identity resolution, scheduling, drift detection, and
activation gates. Boundaries:

* The generic no-code connector is **read-only**. Production write capabilities — order preview,
  placement, cancel/replace, cash transfer — require certified provider modules with sandbox
  validation, approvals, entitlements, idempotency, kill switch, audit, and reconciliation
  evidence. FIX and production trade-execution APIs are never activated through generic mapping.
* Arbitrary user-written pipeline code is limited to admin/developer roles.
* Schema drift pauses affected mappings until reviewed and approved.
* Security matching prefers strong identifiers before ticker heuristics (Section 11.6).
* Secrets live in credential references, never in manifest payloads.
* Production activation requires: auth test, endpoint test, sample load, required mappings,
  validation pass, dry-run sync, reconciliation review, and approval.

### 17.3 Ingestion Tiers and Standards

Connectors follow one lifecycle: authenticate, retrieve, retain the original payload, detect
duplicates, normalize, map identities, validate, reconcile, publish business events, monitor
freshness and failures. Ingestion spans direct APIs and webhooks, structured files and financial
messages (including institutional bank formats CAMT.053 and BAI2 — connectors exist in source;
live-path acceptance is `W9-INGEST-009`), documents and email capture, and governed manual input.
External standards serve as interoperability vocabulary, not database shape: FIBO terminology,
FIGI/ISIN/CUSIP identifiers, ISO 20022 cash concepts, ILPA-compatible private-market reporting.

---

## 18. Reporting Strategy

Reporting owns: templates, definitions, packages, schedules, distribution history, recipient lists,
rendered outputs, approval status, certified dataset definitions, and stakeholder delivery records.
Reporting consumes approved records from owning contexts; it does **not** own source financial
data.

Published report rule: published reports are **frozen snapshots**. Each package knows the data it
used, generation time, template version, approver, recipients, amendment status, and its supporting
certified dataset and evidence manifest. Neither amendment nor restatement overwrites the original;
superseded, current, pending-amendment, and restated states are visible side by side.

Client-grade output requirement (`W9-REPORT-005`): governed exports must be client-presentable —
typed spreadsheet cells that calculate, layout-quality PDF, full Unicode entity and investor names,
and a partners-capital statement computed per investor from ledger-backed records rather than
name heuristics. Deliverables must leave Meridian ready to send, not ready to re-type.

Delivery direction (Section 2.4): every delivered package exposes governed, entitlement-scoped
drill-through from report line to evidence for its recipients. The broad self-service portal
remains deferred.

### 18.1 Financial Statement Control Packs

Direction under `W12-FINRPT-001` connects the existing financial-statement calculations and
`W9-REPORT-005` rendering to governed definitions, account mappings, comparative snapshots, and
cross-statement agreement checks. Each output binds the entity or declared perimeter, book,
accounting basis, currency, period, as-of cutoff, source snapshot, and definition/mapping versions.
Draft previews are visibly separate from outputs derived from approved posted records.

| Output | Required reconciliation and explanation |
| --- | --- |
| Trial balance | Opening balance plus posted activity equals closing balance; debit/credit controls retain book and currency scope |
| Balance sheet and income statement | The accounting equation and income-to-capital movement reconcile to the same retained journals and mapping version |
| Cash-flow statement | For a fixed declared cash perimeter, opening cash plus classified cash flows and separately disclosed exchange-rate effects equals closing cash; FX effects retain rate evidence, and noncash legs of compound journals cannot invent a cash-flow counterpart |
| Partners' capital and investor statements | Contributions, distributions, allocated results, fees, and closing capital tie through fund/class/series to the posted ledger; unexplained residuals block release |
| NAV and supporting schedules | Fund/class NAV, units, investor holdings, fee calculations, and the component bridge in Section 6.2.3 agree at the same cutoff |
| P&L, contribution, and return schedules | Components reconcile to the declared total; return methodology and eligible aggregation follow `W10-PERF-001` and Section 6.4 |
| Comparative periods and books | Figures retain their own snapshot, basis, currency, and restatement status; gross and consolidated views identify their different perimeters |

Account-mapping controls reconcile the complete eligible ledger population to each statement's
declared line rules. Every in-scope balance is included once in the applicable accounting total or
has an explicit supported exclusion; missing mappings and overlapping classifications cannot
silently omit or double count balances. Drill-through and repeated disclosure views may reuse a
balance without adding it again to that accounting total. Annual income uses the retained
pre-closing activity and identified adjustment journals; year-end transfer entries cannot zero
reported earnings or manufacture performance. Post-closing and next-year opening comparisons use
the corresponding close receipt from Section 6.2.1.

The initial cash-flow statement permits exchange-rate effects as a separately evidenced non-flow
bridge. Unchanged foreign-currency cash must show the translation effect without inventing a
receipt or payment. Other non-flow categories or changes to the cash perimeter require a separately
supported definition and retained evidence; unexplained residuals block certification and release.

Operators can assemble bounded fund, class, investor, and oversight templates using governed
groupings, formulas, supporting schedules, and branding. Missing account mappings, unsupported
formula inputs, incompatible scopes, incomplete sources, or failed agreement checks prevent
certification. Every amount-bearing line and total drills through the shared proof contract (`W10-PROV-001`, then
`W11-PASSPORT-001`) to retained journals or source calculations; exports include machine-readable
reconciliation totals and the evidence manifest.

Scheduled runs produce reviewable package candidates. Release rechecks the exact approved data
and definition versions, close blockers, recipient entitlements, and delivery authority. A changed
mapping, allocation, valuation, or source snapshot requires renewed review of affected outputs;
previously issued packages remain reproducible. Recipient access follows `W11-STAKE-001`.
Tax or regulatory exports are supporting datasets unless a separate filing workflow is explicitly
scoped and accepted. This direction uses the existing reporting platform and preserves the deferred
boundary on unrestricted self-service reporting and analytics.

---

## 19. Document and Evidence Strategy

The Document & Knowledge context owns document records; documents link across Entity, Account,
Instrument, Contract, Transaction, Position, Reconciliation, Exception, Journal Entry, Capital
Account, Report Package, Delivery Record, and Audit Event. Required metadata includes hash,
retention class, confidentiality class, evidence tag, access policy, and approval status.

The **Evidence Vault** (`W5X-EVIDENCE-001`, completed as a bounded browser-first baseline) productizes retained-document identity, intake,
request lists by event/close/audit/tax/report package, document lists, extracted-field review with
confidence and reviewer state, object links, immutable manifests, and audit state as a reusable
shared evidence layer. Statement onboarding (`W5X-STMT-ONBOARD-001`, completed) connects browser-first
statement import to committed reconciliation with retained vault proof, including an authority-verified
Statement projection in production composition. Document extraction becomes
accounting-grade evidence only after it is validated, linked to events or journals, reviewed, and
frozen into close, tax, audit, or reporting manifests. Legal holds override disposal and remain
visible wherever the held evidence appears.

---

## 20. Extensibility and Configuration Strategy

A stable financial operations core with governed configuration layered around it:

```text
Stable Core
+ Configurable Business Rules
+ Configurable Workflows
+ Pluggable Integrations
+ Extensible Domain Models
+ Tenant-Specific Templates
```

Engineering boundaries live in
[`docs/architecture/core-extensibility-model.md`](../architecture/core-extensibility-model.md); the
shared contract seam is `src/Meridian.Contracts/Extensibility/`.

**Stable extension-contract objects** (consistent across tenants): Tenant, Entity, Relationship, Account,
Instrument, Contract, Obligation, Expected Cash Flow, Transaction, Position, Valuation,
Reconciliation, Exception, Capital Account, Ledger Account, Journal Entry, Fund Event, Document,
Task, Report Package, Audit Event.

This names the existing extension-contract vocabulary, not the entire conceptual domain model.
Organization, Portfolio, Book, Period, Operational Event, and accounting book context remain
first-class concepts in Section 10 and the canonical domain model. Adding a conceptual label
does not silently add a contract enum, schema, or implementation.

**Configurable areas**: workflows, rules, integrations and mapping profiles, report templates and
schedules, permissions and scopes, classifications, custom fields, source priority, ledger controls
(posting rules, idempotency keys, period locks, reversal policy), and notifications.

**Not configurable** (governed and consistent everywhere): audit trail, security model foundation,
core object identity, financial calculation integrity, data lineage model, approval evidence model,
immutable record preservation.

Fund participation, series, fee exceptions, and allocation methods specialize the core through
governed terms and policy versions. Selecting a fund profile cannot weaken value conservation,
book isolation, independent review, or immutable history. New durable contracts require the
domain dictionary and shared-service specification before implementation.

Configuration lifecycle: `Draft → Tested → Reviewed → Approved → Active → Superseded → Retired`.
Every configuration record carries standard metadata (ID, type, owning context, version, effective
dates, approver, linked audit event, rollback version, and scope). Scope levels: Global, Tenant,
Entity Group, Entity, Account, Workflow Instance, User.

Configuration risk controls (the guardrails that keep configurability safe):

| Risk | Control |
| --- | --- |
| Core drift | Core financial objects stay stable; extensions use governed custom fields and packs |
| Unreviewed change | Configuration changes require approval and effective dates |
| Mapping drift | Mapping versions are tied to import runs; drift pauses sync |
| Report mutation | Published packages are frozen; changes create new versions |
| Duplicate money movement | Idempotency keys and source-event uniqueness are mandatory |
| Stale-state writes | Balance-sensitive writes use version checks and fail closed |
| History tampering | Posted history corrects only via reversing/adjusting journals |
| Concentration of authority | Segregation of duties enforced by permissions and workflow |
| Replay corruption | Import replay preserves lineage and prior versions |
| Untested rules | Rules require test cases before activation |
| Secret leakage | Secrets live in credential references, never in payloads or manifests |

---

## 21. Governed Autonomy and Responsible AI

Meridian's operating leverage comes from automation that works **inside** deterministic controls.
AI operates above deterministic financial services and below human authority.

**Automation and AI may:** extract terms, propose entity or ownership relationships, suggest
mappings, match transactions, explain reconciliation differences, draft journals and commentary,
identify missing documents, classify exceptions, summarize evidence, and answer questions with
evidence links.

**Automation and AI must never:** post material journals; approve their own work or any downstream
workflow depending on their suggestion; override period locks; release payments; publish governed
reports; change ownership records; calculate authoritative waterfalls from free-form language;
replace deterministic tax, accounting, or performance calculations; edit posted entries; delete
evidence, manifests, source files, extracted fields, audit events, or lineage records; or answer
without exposing sources and calculation basis.

**Review states.** Every assistant suggestion passes through explicit human-controlled states —
`Suggested → Reviewed → Accepted / Edited / Rejected / Escalated` — and retains model and version,
input context, reviewer, review timestamp, source evidence references, confidence markers, human
edits, and the resulting downstream transition.

**Policy-approved straight-through lanes.** Routine throughput may move from per-item approval to
per-policy approval only under all of these conditions: the executing logic is deterministic rules,
not model output; a human-approved, versioned policy defines the eligible class with materiality
caps; every action retains full evidence and audit events and remains reversible through governed
correction; sampling review and a kill switch exist; and material or high-risk classes stay
per-item. This is how the Governed Touchless Rate (Section 1.5) rises without weakening control.

A future **Policy Compiler** converts plain-language policy into proposed structured rules with
sample calculations, edge cases, historical comparisons, explicit user approval, and versioned
production rules.

AI & Automation is not a business domain (Section 7.2); autonomous-agent workflows that bypass
operator evidence are out of scope absent a roadmap decision.

---

## 22. Target Architecture and Product Wedge

The target architecture is a common operational core spanning financial records and trading:
strategy definitions and runs, order lifecycles, broker observations, multi-book ledger records,
positions, valuations, source vault, documents, workflows, reconciliations, reporting, data
connections, evidence graph, and governed permissions. Financial specializations compose this
core through their existing ownership boundaries:

| Common platform | Fund Administration package | Family Office package |
| --- | --- | --- |
| Ledger, book/basis and FX controls, fiscal close, positions, valuations, vault, documents, workflows, reconciliations, tied financial statements, connectors, evidence graph, permissions | Commitments, closings, effective-dated investor/class/series participation, master–feeder allocations, equalization, waterfalls, carry, fees, partner capital accounts, NAV review, investor onboarding, statements, notices | Entity accounting, consolidations, eliminations, trusts, household views, intercompany activity, liquidity planning, liabilities, guarantees, advisor coordination |

The authoritative ledger remains the financial source of truth within its designated book scope.
Target infrastructure roles are raw-payload retention in object storage, normalized business-event
distribution, columnar analytics, ownership/evidence graph navigation, and search. These are
architectural roles, not assertions that all components are deployed or independently required.
The graph and warehouse are **projections, not competing books of record**; current composition and
migration ownership follow Section 12.

**Financial-operations package.** The **Close, Data and Evidence Control Tower** remains a bounded
package: entity and ownership graphs, asset/liability registry, document and source-data vault,
CSV/spreadsheet/email/SFTP ingestion, priority bank and custodian connectors, opening-balance and
position reconciliations, close checklists, reviewer workflows, exception management, consolidated
reporting, Number Passports, audit-ready close binders, and governed read-only stakeholder views.
Its adoption sequence proceeds to native accounting (multi-book ledger, private-capital
accounting), then the ecosystem: connector SDK, certified asset packs, policy and report template
marketplace, and controlled AI agents. This package sequence does not defer strategy formulation
or OMS development behind a completed financial close.

The financial-package evaluation centers on a financial-operations preparer and a Controller/CFO
reviewing one entity/book/period from customer source intake through a reconciled close-support
package. Inputs are retained source files, account mappings, opening balances, and an explicit
designation of official versus shadow books. The acceptance artifact is a reviewable package with
line-level proof and a truthful list of unresolved blockers; an incomplete package cannot be
advertised as a completed close. This bounded workflow is the first proof of the broader Control
Tower, not a claim that its full inventory ships at once.

Product discovery must still select the first buyer segment from Section 3, validate source access
and customer effort, and establish willingness to pay. Product owns that decision; domain owners
and the operator sponsor own the bounded acceptance. No numerical onboarding target, pricing,
competitive superiority, or segment preference is established without recorded evidence. Strategy
formulation, order management, and governed execution are peer product objectives under Section
22.7. Specific OMS replacement coverage and live use require their own supported workflow,
account/provider envelope, and acceptance evidence; the scope revision creates no such claim.

The north-star metric is **Verified Coverage** (Section 1.5).

### 22.1 Number Passport

The Number Passport is the signature evidence object behind every balance, performance figure,
capital-account value, report total, dashboard metric, close variance, or liquidity forecast. It is
one versioned contract, not a per-screen view. The first slice, for posted ledger amounts, is being
built under `W10-PROV-001`; generalizing it to every amount surface is `W11-PASSPORT-001`.

Minimal contract. Every passport carries:

| Field group | Contents |
| --- | --- |
| Identity | Stable subject identifier and subject kind (ledger amount, report line, capital-account value, position valuation, metric), plus contract version |
| Amount | Amount, currency, basis (book, tax, statutory), as-of date, and effective date |
| Scope | The complete declared scope: tenant, organization, entity, fund, book, and period. A passport never infers scope from labels or names |
| Status | Evidence status from Section 11.8 plus freshness (age against the governing policy) |
| Lineage | Links to journal entries, source records and documents, extracted fields, transformation and allocation rules, and valuation methodology |
| Control | Reconciliation state, accounting lifecycle stage (Section 11.8), and preparer, reviewer, and approval history |
| Change | Period-over-period change computed from retained snapshots, never recomputed from current state |

Invariants:

* A passport is served through the subject-addressed evidence API, not a parallel endpoint family.
  Both workstations open it through one shared component.
* A passport whose subject, scope, or evidence cannot be resolved exactly is `ReviewRequired`,
  `Blocked`, `Stale`, or `Missing` and names the broken link. It is never `Ready` by default.
* A passport is read-only. Correcting the number goes through the owning workflow (a reversing or
  adjusting journal, a governed override), and the passport then shows the correction chain.

A passport identifies a financial subject, not merely a formatted amount. It binds immutable
record/version identifiers to authenticated owner scope, book, basis, currency or unit, effective
date, evaluated-as-of time, and the exact inputs/calculation versions. A ledger amount also binds
journal, entry, and debit/credit side when it represents an individual entry amount, as in the
bounded `W10-PROV-001` contract. Aggregate balances and report totals instead bind the contributing
subject/version identifiers and aggregation/calculation version. Non-currency
figures use an explicit unit and calculation basis. The passport is a composed proof view over
owning records; it cannot become another ledger or approval authority.

The accounting lifecycle and evidence assessment remain separate, using Section 11.8's
canonical states. A posted journal remains `Posted` when changed evidence makes its current
support `ReviewRequired`, `Blocked`, `Stale`, `Missing`, or `Unknown`. Verification for coverage
requires `Ready` plus the other conditions in Section 1.5; it is not a new record lifecycle state.

Each assessment retains policy version, evidence references/digests, evaluated record versions,
reviewer authority, missing requirements, and its own timestamp. Changed inputs, expired evidence,
revoked approval, or incomplete lineage require reassessment; unavailable dependency coverage
cannot produce a clean verification claim. An entitled reader sees only permitted evidence, with
restricted or omitted support identified without disclosing protected content.

Published packages retain their frozen proof assessment and original inputs. Current operational
freshness is shown separately; a later correction does not rewrite the original package or erase
what was approved at release. Example: a corrected custodian statement arrives after publication.
Retain both source versions, identify affected records and report lines, reassess current proof,
and route any accounting correction and amendment/restatement through independent approval.
Preserve original delivery and supersession links. Automated cross-record impact previews are a
candidate in Section 25.3, not implied complete by this contract.

### 22.2 Contract Packs

Assets and liabilities are economic contracts, not hard-coded product categories. The common spine
defines identity, ownership, entity, book, evidence, lifecycle, valuation, accounting,
reconciliation, permission, and reporting hooks. Versioned packs define contract schema, lifecycle
events, valuation methods, accounting rules, validations, and reporting taxonomy. Launch prefers
wide capture and narrow automation.

The path runs from the Security Master asset-class registry (Section 6.6). Under
`DEC-PACK-SPLIT-001` (2026-11-25), runtime pack governance applies to profile-backed
(CustomAsset-style) classes only. Compiled classes change through code review, and `W11-PACK-002`
generates their mechanical plumbing from one declaration (`SecurityAssetClassDeclarations`,
`DEC-PACK-CODEGEN-001`). The table compares what the registry already has
with what a governed pack adds (`W11-PACK-001`):

| Pack element | Registry today (supported foundation) | Governed pack adds |
| --- | --- | --- |
| Term schema and editors | One schema per asset class, typed conventions, schema-driven browser and WPF editors | Content-hashed pack version that records keep for life |
| Lot units and cash-flow behavior | Owned by the class descriptor | Unchanged; carried into the pack |
| Lifecycle events | Typed corporate-action families per event type | Declared per pack, with validations |
| Projections and storage | Ten of eleven pre-registry writers declarative (Option stays specialized); 30 descriptors, every catalog class projected | Writers bound to the pack version |
| Valuation methods | Not carried | Declared methods with an approved default |
| Accounting rules | Not carried | Bindings to posting rules and journal templates |
| Reporting taxonomy | Not carried | Classification used by report packs |
| Lifecycle | Compile-time table | `Draft → Tested → Reviewed → Approved → Active → Superseded → Retired` (Section 20), activation gated by pack tests and approval |

Pack invariants: activating a new pack version never reinterprets existing records. Migrating
records to a new version is an explicit, audited operation. The coverage tests that lock the
registry to the F# `SecurityKind` union, validators, and storage writers extend to every active
pack.

### 22.3 Planned Direction

Three capabilities the charter already promises have no specification yet. Each is a registered
`planned` row (Section 5.3) and none may be described as shipped.

**Verified Coverage view** (`W11-COVER-001`). A deterministic projection that computes Verified
Coverage exactly as Section 1.5 defines it, per declared entity, book, and period. It shows the
value and count figures together, with drill-through from every excluded item to the reason it is
excluded. It reads Number Passports (22.1) and the unified close-readiness projection
(`W10-SEAM-001`), and computes nothing locally in either workstation. It is the product form of the
north-star metric and the live demo of the promise.

**Shadow-mode onboarding** (`W11-SHADOW-001`). The entry posture of the Control Tower wedge and
the lower-risk adoption claim in Section 1.4:

1. A tenant, entity, or book is designated *shadow*. Shadow records are labeled wherever they
   appear, cannot be published as the official record, and cannot release reports or payments as
   the book of record.
2. Opening balances import from the customer's general ledger or administrator with retained
   source evidence and reconcile against Meridian's records with sided matching (Section 11.6),
   producing a governed opening-balance reconciliation report.
3. Each shadow period reconciles against the official books, and close readiness reports the
   agreement.
4. Promotion to official books is a recorded operator decision with the final reconciliation
   attached, and is itself an audit event.

**Stakeholder verification access** (`W11-STAKE-001`). The distribution wedge in Section 2.4. A
grant binds one external principal (auditor, LP, trustee, advisor) to one delivered package version,
with expiry, grantor, rationale, and an audit event, through the scoped-access model (Section 14).
The recipient can drill read-only from a package line to its passport and retained evidence and
sees nothing outside that frozen package, including later amendments unless separately granted.
Every view and download is recorded on the package's delivery record. A grant can never approve,
comment on, or change a governed record. This is deliberately narrower than the deferred broad
client portal (Section 24).

### 22.4 Direction Registration

`DEC-CHARTER-DIRECTION-001` (2026-10-16) registered the direction above as wave W11, in this rank:
`W11-PASSPORT-001`, `W11-COVER-001`, `W11-STAKE-001`, `W11-SHADOW-001`, `W11-PACK-001`,
`W11-EXEC-001`. Registration is not implementation or acceptance. It does not reopen a deferred
lane or precede production certification, and it leaves every W9 and W10 sequence and the
operator-session plan unchanged.

### 22.5 Fund Operations Depth

`DEC-FUND-OPERATIONS-DIRECTION-001` (2026-10-17) registers five complementary W12 rows for the
user-directed fund-operations revision. The table maps functional intent to existing foundations
and additional proof; status remains in Section 5.3. W12 has no adopted rank, so its rows omit
`sequence`; generated views use stable inventory ordering. The proposed delivery slices in
Section 22.6 can combine bounded parts of several rows without adopting a rank or accepting an
entire row. The current LOT → MARK → SEAM execution queue, historical
operator-session sequence, and production-certification requirements remain governed by the
[implementation and readiness tracker](implementation-todo-list.md); W12 does not alter them.

| Direction | Existing foundation to reuse | Additional operator outcome and proof |
| --- | --- | --- |
| `W12-BOOK-001` — book, basis, and FX controls | Multi-currency journal/translation services, accounting-book context, lot spine, `W9-GOV-008`, `W10-MARK-001`, `W10-LOT-002`, `W10-TAX-001`, `W10-SEAM-001` | Two explicitly supported books preserve their different treatments; a foreign-currency partially settled sale reproduces the basis, timing, and FX bridge with linked approvals and no historical rewrite |
| `W12-CAPITAL-001` — investor capital and allocation lifecycle | Share-class unit register, equalization, partnership allocation and fund-economics kernels (`W9-NAV-006`), partners-capital output (`W9-REPORT-005`) | Different subscription dates, partial redemption, loss/recovery, and a transfer or series conversion reconcile fund → class/series → investor → ledger → statement; fee history, effective participation, and rounding remain reproducible |
| `W12-YEND-001` — fiscal close and opening roll-forward | Year-end close projector, recurring draft infrastructure (`W10-JRNL-001`), close readiness (`W10-SEAM-001`), book controls (`W12-BOOK-001`) | A complete fiscal year ties closing journals to next-year opening balances; omitted periods block, retries recover one receipt, and a late correction retains the original close and its successor chain |
| `W12-FINRPT-001` — financial statement control pack | Financial-statement builders, client-grade rendering (`W9-REPORT-005`), returns (`W10-PERF-001`), shared proof and package access (`W10-PROV-001`, `W11-PASSPORT-001`, `W11-STAKE-001`) | One retained journal set generates mutually reconciled statements, NAV/capital support, and dimensional P&L schedules; a compound cash/noncash journal is classified correctly and an issued package reproduces after later mapping changes |
| `W12-CREDIT-001` — DirectLoan operations and evidence reconciliation | Security Master identity/terms, direct-lending aggregates and services, atomic loan/ledger persistence, servicer-evidence contracts, book/FX controls (`W12-BOOK-001`) | A draw, rate reset, cash/PIK accrual, partial remittance, covenant observation, and governed correction reconcile source → loan → ledger → report; restart/retry cannot apply the same receipt twice |

NAV oversight, valuation/income review, and scheduled report assembly are joined workflows over
the rows named in Sections 6.2.3 and 18.1. They do not create duplicate NAV, return, reporting, or
provenance engines. An end-to-end workflow can be claimed only when its participating capabilities
and specific acceptance evidence support that claim.

All five rows belong to **Accounting and Ledger**, with Financial Operations coordinating review,
Instrument/Contract and Entity/Relationship retaining their respective record authority, and
Reporting owning definitions and delivery. Both workstation surfaces consume shared contracts,
services, identities, calculations, and blockers under the existing seven roots. The initial
operator view exposes the declared scope, source freshness, draft/posted distinction, review state,
and reconciliation result; drill-through reaches terms, calculations, journal, and issued output.
Bulk preview and review preserve per-record approval and failure reasons. Locked, stale, partial,
unsupported, and permission-denied states remain actionable and truthful. The supported deployment
envelope in Section 12.3 continues to govern these workflows.

### 22.6 Delivery, Acceptance, and Rollout

The financial-operations delivery plan begins with one usable monthly-close workflow and adds supported financial
combinations after that workflow is proved. A bounded slice has its own evidence and limitations;
it does not discharge the remaining exit criteria of its parent roadmap rows. Implementation and
operator evidence belong in the existing tracker and registry, not in a second status table here.

#### 22.6.1 First Deliverable and Dependency Boundaries

The first slice combines a supported book under `W12-BOOK-001` with basic monthly statements under
`W12-FINRPT-001`: one company/entity, one book and functional currency, one declared period, and
retained source activity on durable storage. An operator inspects the opening state, resolves a
controlled exception, reviews and approves the proposed accounting result, and produces a tied
trial balance, balance sheet, income statement, and cash bridge with report-line evidence. Changing
a source or mapping invalidates affected pending review; reopening the retained package reproduces
its original figures. An existing supported renderer supplies the output.

| Delivery slice | Required operator result | Dependency boundary |
| --- | --- | --- |
| Monthly-close proof — BOOK and basic FINRPT | One scoped close package with source-to-journal-to-line evidence, a resolved exception, and a reproducible receipt | Authoritative scope, supported book rules, durable approved journals, period controls, and the existing report/provenance contracts used by the slice |
| Book and FX depth — BOOK | A second supported book and a foreign-currency partially settled sale explain basis, timing, lot, market, and FX differences | Common close proof plus the specific lot, valuation, tax, and FX conventions exercised; no inference that every basis is supported |
| Investor capital — CAPITAL | One supported fund/class and investor lifecycle proceeds from dealing through allocation, units, capital, and statement reconciliation before adding graph or series variants | Applicable book controls and `W9-NAV-006`; acceptance uses `W9-REPORT-005`, so the later combined FINRPT pack is not a prerequisite |
| Fiscal close — YEND | Complete constituent periods produce governed closing transfers, post-close balances, and one next-year opening representation | Book/period authority, supported closing policy, and an authorized posting route; investor-capital treatment additionally needs the applicable allocation evidence |
| DirectLoan operations — CREDIT | Declared loan terms, expected obligations, accrual/PIK, remittance, ledger, and retained output agree through correction and recovery | Canonical instrument authority, supported book/FX rules, exact approvals, and the durable loan/ledger boundary; richer statement schedules use applicable FINRPT evidence |
| Combined statements and delivery — FINRPT | Supported class/series, annual, comparative, contribution, return, and recipient views join the basic pack | CAPITAL gates investor economics; YEND gates annual roll-forward; `W10-PERF-001` gates returns; the relevant proof, shadow-promotion, and recipient-access capabilities gate only the outputs or authority changes that use them |

Source foundations establish where implementation starts. Before a slice relies on them, its owner
must link the required contract and behavior evidence for the exact supported configuration.
Missing evidence blocks that dependent operation. Basic monthly statements need neither an annual
close nor external recipient access, but still require their own approval and report-release
controls. A partial pack explicitly identifies unavailable schedules; it cannot be labeled as the
complete registered fund/investor pack.

#### 22.6.2 Readiness and Opening State

Before calculations or posting begin, the owning lane retains a readiness record for the selected
tenant, company/entity, accounts, books, period/calendar, currencies, supported conventions, and
approval roles. It records source cutoffs and revisions, mapping and rule versions, expected row
counts and control totals, unresolved exceptions, and the opening-state reconciliation.

An opening trial balance alone is insufficient. The initial state must include the economic
history required by the next supported operation:

| Area | Required opening-state evidence |
| --- | --- |
| Book and positions | Book/currency balances, open lots and their basis, outstanding accruals and unsettled activity, with retained source identifiers and cutoff |
| Investor capital | Units, capital balances, effective participation, equalization/series history, high-water marks, crystallization state, and applicable fee carryforwards |
| DirectLoan | Commitment and drawn/outstanding principal, interest receivable, PIK, fees, carrying-value components, unapplied receipts, and exact terms/servicing revisions |
| Period and reports | Prior close authority, comparative snapshots, issued-package references, and the rule for carrying balances into the next period |

Imports stage and validate this state before approval. Source row identities, source revisions,
duplicate handling, exclusions, and cutoff boundaries must be reproducible; a revised batch cannot
silently replace an approved opening state. Missing economic history stays an explicit blocker,
even when the trial balance agrees. Detail and control totals must reconcile without unexplained
residuals. Promotion from shadow to official books remains the recorded decision under
`W11-SHADOW-001`; a successful import or rehearsal cannot change that authority.

Both workstations follow the same interaction contract: declare scope, inspect inputs and expected
movements, resolve exceptions, review the proposed result, apply the existing approval policy,
retain the result and receipt, then reproduce or correct it. The current step exposes its blocker,
affected output, and permitted next action. Bulk review retains each record's disposition;
successful rows cannot conceal unresolved rows in the same required posting or reporting set.

#### 22.6.3 Acceptance Evidence and Financial Gates

Each slice retains one acceptance packet identifying its supported scenario and exclusions, source
snapshots, financial scope, policies, independently reviewed expected calculations, control totals,
operator walkthrough, approvals, journals, durable receipts, and report/evidence references.
Implementation checks identify their commit and supported storage configuration. Browser and WPF
walkthroughs must agree on financial results, permissions, and blockers for the declared workflow.

| Acceptance case | Required result |
| --- | --- |
| Changed source, rule, mapping, or participation after review | The authoritative operation refuses stale approval; renewed preview/review identifies the changed operands |
| Missing authority, foreign scope, unsupported convention, or locked period | No unauthorized journal, balance change, or release; the reason and permitted recovery action remain visible |
| Concurrent operators or instances | For the same governed transition, one current approved version commits; a stale competing operation cannot overwrite it or record a second financial effect |
| Duplicate delivery, timeout, or restart after commit | The same command and inputs recover the retained outcome; changed payload under the same command identity is rejected; an uncertain result is reconciled before retry |
| Partial multi-book or dependent completion | The declared required posting set identifies completed and missing effects; dependent release remains blocked and recovery cannot replay completed legs |
| Late correction and subsequent-period impact | The original close and issued package remain reproducible; linked successors identify affected openings, allocations, journals, and reports |
| Financial agreement and complete evidence | Zero unexplained residuals, omissions, or duplicate inclusions; permitted rounding is separately evidenced, and every amount-bearing line and total resolves its retained support |

Row-specific cases remain mandatory. CAPITAL includes full redemption at crystallization and a
later subscription to prove the selected zero-unit and fee-state rules. YEND includes a fixture
with opening equity of 1,000, profit of 100, and no owner flows: reported income remains 100 after
closing transfers and next-year opening equity is 1,100. An approved prior-year correction of +5
creates successor figures of 105 and 1,105 while retaining the original result. An investor-capital
variant verifies that income allocated during the year is not allocated again at fiscal close.
BOOK, cash-flow, and CREDIT examples retain the financial edge cases in Sections 6.2.1, 6.8, and
18.1 and the registered row criteria.

#### 22.6.4 Operator Rehearsal and Controlled Rollout

Start with deterministic worked cases on supported durable storage, then rehearse the same bounded
workflow with retained representative operator data and reconcile it against the current process.
The owner records elapsed completion time, active review time, manual rekeying, exception count and
age, and reproduction results for the same declared workload before and during the rehearsal.
Timing improvements must not come from omitted records, reduced evidence, or bypassed review.
Workload size, latency, and recovery targets are recorded with an agreed acceptance threshold
before the rehearsal; this charter makes no unmeasured percentage or scale promise. These records
support the existing metrics in Section 1.5 without creating a competing metric framework.

Expansion to another basis, currency, participation method, or loan convention requires its own
supported-contract and worked evidence. Missing source completeness or authority, unexplained
financial differences, duplicate effects, and approval or scope breaches stop the affected
operation and any dependent release. Pausing a workflow preserves posted history and receipts;
financial corrections follow the governed adjustment/reopen route. Production use still requires
the current release-certification and operator-readiness gates in Section 24. A passed rehearsal
does not change a roadmap row's status by itself.

### 22.7 Strategy and Order-Management Direction

`DEC-TRADING-STRATEGY-DIRECTION-001` records the user's expanded objectives: Meridian may serve
as an order-management tool and a strategy formulation and execution tool alongside its financial
operations workflows. The direction registers `W13-STRAT-001` and `W13-OMS-001`; their status is
recorded in Section 5.3. Neither row has an adopted delivery rank. Existing acceptance decisions,
the user-recorded financial work queue, and production-release gates retain their scope.

| Direction | Operator outcome | Foundations and boundary |
| --- | --- | --- |
| `W13-STRAT-001` — strategy formulation, validation, and governed execution | Retain a strategy definition and version, inspect data and parameter assumptions, compare reproducible runs, complete supported paper validation, and supervise an authorized execution or an explicit blocked/deferred result. | Reuse Strategy Designer, QuantScript and supported strategy implementations, shared run/evidence stores, promotion services, and execution gateways. `PRD-007`, `PRD-012`, `PRD-020`, and `PRD-106` govern the relevant durability, runtime, activation, and orchestration dependencies. |
| `W13-OMS-001` — order management and execution lifecycle | Prepare an authorized order, inspect pre-trade consequences, submit it through a supported gateway, monitor acknowledgements/fills, amend or cancel it, and reconcile uncertain outcomes after restart. | Reuse the existing OMS, typed gateway contracts, risk and operator controls, recovery journal, fill funnel, and accounting handoff. `PRD-006`, `PRD-007`, and `W11-EXEC-001` govern the relevant lifecycle, durable evidence, and architectural boundaries. |

These outcomes are direct product capabilities. A close package is not a prerequisite for a
strategy experiment or OMS delivery. Conversely, neither an executed strategy nor an order fill
accepts the downstream accounting, close, or reporting workflow. Shared services own domain
decisions; browser and WPF project the same permissions, results, blockers, and evidence through
the existing `Strategy`, `Trading`, `Portfolio`, `Accounting`, `Reporting`, `Data`, and `Settings`
workspaces.

**Development verification.** Follow the [solo-developer workflow](../ai/solo-developer-workflow.md):
use deterministic synthetic data and the narrowest meaningful checks, with separate AI critique
for consequential financial, authorization, storage, or security changes. Routine development
does not require live credentials, institutional operators, or production certification. State
whether evidence is synthetic-verified, live-verified, live-untested, or unsupported; those labels
do not migrate the roadmap schema or satisfy runtime promotion/account authority. AI critique is
not independent human approval, and the developer retains merge and sensitive activation decisions.

**Strategy and account authority.** A run binds the exact strategy version, parameters, universe,
input snapshots, calculation/runtime versions, execution mode, and applicable account scope.
Changing those operands requires a new run or governed revision and renewed dependent review.
An eligible backtest result is not paper acceptance, and paper acceptance is not live authority.
Promotion retains the exact source run, evidence, approved target mode, and authorized execution
account. Unsupported constructs or runtime modes remain visibly blocked or `ActivationDeferred`.
Arbitrary-code execution remains subject to `PRD-012`; a product objective does not enable an
in-process production script runner or change the pre-run validator's live-disabled behavior.

**Operator-directed orders.** Strategy-generated and operator-directed intents must be
distinguishable. Current live order admission requires its retained `runId`, `fundAccountId`,
readiness, and operator-control evidence. A broader manual OMS workflow needs an explicit,
reviewed order-intent and account-authority contract before it can use another admission path.
It must not invent a strategy run, reuse an unrelated promotion, or remove current gates to make
an order admissible. For every supported path, server-owned permissions, account ownership,
credential bindings, broker capabilities, and pre-trade risk determine whether dispatch is allowed.

**Order and financial truth.** Submission intent, broker acknowledgement, partial or complete
fill, amendment request, cancellation request, and confirmed terminal state retain distinct
meaning. An uncertain submission or replacement remains reserved and recoverable; a timeout does
not authorize a blind resubmission. Original and replacement identities survive recovery, and
duplicate or out-of-order observations must not create duplicate fills or accounting effects.
Portfolio effects and journal posting consume the canonical handoff; the OMS and strategy engine
cannot write competing ledger truth or bypass book, period, basis, or approval controls.

**Required acceptance evidence.** Start with a declared strategy family and order workflow on a
named supported account/provider/mode, with retained exclusions and independently reviewed expected
results. Record the source commit, exact host composition, supported storage and recovery ownership,
operator walkthrough, permissions, strategy/order identities, broker or labeled simulator reports,
and portfolio/accounting reconciliation. Exercise changed-input and stale-approval refusal;
missing data, credentials, authority, or risk configuration; partial fills; duplicate and
out-of-order reports; amend/cancel races and unconfirmed replacements; ambiguous dispatch; and
restart before and after broker acknowledgement and accounting handoff. Recovery must reconcile
existing effects before any new dispatch, and browser/WPF evidence must agree for the declared
workflow. A supported simulator proves its stated model, not live broker behavior.

Independent review and the existing P0 and operator-readiness gates apply to any production
envelope containing these capabilities. Live operation additionally requires the established
account, promotion, manual live-control, risk, and credential authority; this documentation does
not authorize a trade. Provider, asset-class, order-type, strategy-language, or deployment expansion
needs its own bounded contract and evidence. Treasury payment release, enterprise risk, broad
portals, generic workflow design, and mobile retain their separate scope boundaries. Execution
tasks and evidence belong in the [implementation tracker](implementation-todo-list.md); this
section creates no second status ledger or unmeasured performance promise.

---

## 23. Foundational Product Slice

The foundational slice — **Data Operations + Reconciliation Foundation** — is the proven product
baseline, not a recommendation. W1-W5 prove it through trusted data, paper validation, research
continuity, ledger reconciliation, accounting records, approvals, multi-asset coverage, and
governed reporting.

**Includes:** tenant profile; entity, account, capital account, ledger account, and journal entry
models; provider setup; file/API import with raw preservation; mapping profiles; validation rules;
normalized transactions, positions, and balances; reconciliation runs; exception queues; workflow
approvals; capital activity evidence; treasury-ledger posting controls; audit events; and a basic
reporting package.

**Existing evidence:** provider validation and data-confidence gates; paper-session readiness and
promotion review; portfolio ledger reconciliation and close-lane casework; governed report-pack
approval, provenance, and export evidence; accounting record summaries linking source data through
report-pack lineage; multi-asset operational coverage; shared Financial Record Explorers; browser
and WPF read models over shared contracts (desktop parity tracked as `W8-WPF-PARITY-001`);
completed statement connectors with completed Evidence Vault and statement-onboarding routes; and the
shared manual journal entry workbench over retained private-capital fund events.

**Remaining expansion work** (explicitly not implied complete): full treasury payment execution;
full alternative asset operations; forecasting and enterprise risk engines; proof-layer expansion
beyond the accepted W5X control-center boundary; complex capital structure modeling; full client
portal; no-code workflow designer; and the strategy/OMS outcomes in Section 22.7 beyond their
bounded existing evidence. Strategy formulation and execution are registered objectives, not
implied complete by this foundational slice. Mobile applications remain a **closed lane**, not a
sequenced expansion item.

**Why this slice works** — it proves the core value chain:

```text
Fragmented data
→ Controlled import
→ Validation
→ Reconciliation
→ Review
→ Approval
→ Evidence
→ Reporting
```

---

## 24. Roadmap Alignment, Scope Gates, and Claim Rules

**Authority follows the question**, as defined in the [Product index](README.md#canonical-product-truth-order):

| Question | Owning source |
| --- | --- |
| Product intent, invariants, and candidate design | This charter; candidates do not establish adopted delivery scope |
| Delivery state, acceptance, sequencing, and adopted scope | `docs/roadmap/data/*.yml`; generated views are derived from it |
| Release-readiness execution and P0 evidence | [Implementation and Readiness Tracker](implementation-todo-list.md) |
| Implemented behavior and physical ownership | Owning source, tests, and [source documentation mesh](../source/README.md) |
| Historical rationale and evaluation inputs | Dated product reviews and plans; recheck against current evidence |

**Active scope gate.** A capability belongs in active scope when current source evidence, roadmap
status, or user direction supports it. Financial operations, strategy formulation and validation,
order management, and governed strategy execution are explicit objectives. Work must strengthen
a declared operator outcome while retaining data confidence, scoped authority, risk controls,
reconciliation, financial integrity, and evidence where applicable. Reuse and activation remain
the default approach; prior baselines and the financial close package are not ceilings or blanket
prerequisites for strategy and OMS work. New delivery slices require registered scope, dependencies,
exit criteria, and evidence. Payments, enterprise risk, forecasting, portals, workflow-designer,
and other deferred lanes retain their separate decisions; mobile remains closed.

**Claim rules.**

* *Complete* — roadmap row done plus generated proof plus operational evidence reference.
* *Supported foundation / experimental* — named in this charter with supporting source or design
  artifacts, no acceptance gate yet.
* *Planned* — registry state explicit; never presented as shipped.
* *Candidate* — proposed design only; neither adopted scope nor a roadmap status. Adoption requires
  an owning lane, bounded outcome, dependencies, exit criteria, and evidence in a registry row.
* Roadmap acceptance is bounded to the named capability; release claims additionally require the
  P0 tracker, packaging, operator preflight, and required GitHub Actions evidence on one commit.

**Deferred lanes** (each reopens only through an explicit registry decision with its minimum
evidence defined in `docs/product/deferred-expansion-boundaries.md`): native live payment
execution; full alternative-asset operations beyond the accepted multi-asset baseline; enterprise
risk; forecasting and scenario engines; complex capital-structure modeling; broad administration
dashboards; broader self-service reporting and analytics beyond the governed platform baseline
(`W9-REPORT-005` client-grade output is delivered; what remains deferred is self-service reporting and analytics beyond it); broad client portal; no-code workflow
designer; document-portal collaboration beyond the Evidence Vault boundary; broad collaboration
tooling; mobile (closed).

**Bounded direction preserves unrelated scope gates.** The W11 rows (Section 22.4) are bounded so they do
not reopen a deferred lane: `W11-STAKE-001` grants read-only access to one delivered package and is
not the broad client portal; `W11-SHADOW-001` reconciles against the customer's books and moves no
money; `W11-PACK-001` governs runtime packs for profile-backed classes and adds no asset-operations lane, and
`W11-PACK-002` changes only how compiled-class plumbing is produced.

The W12 direction (Section 22.5) similarly deepens existing accounting and fund operations:
`W12-CREDIT-001` is bounded to the already-modeled DirectLoan path and retained evidence;
`W12-CAPITAL-001` requires individually supported participation graphs and fee methods;
`W12-FINRPT-001` governs financial definitions and agreement checks on the existing renderer.
These rows do not authorize live payments, new vertical-system adapters, full alternative-asset
operations, unrestricted capital-structure modeling, a broad portal, or a new reporting platform.

The W13 direction (Section 22.7) explicitly expands the product objective to strategy formulation,
order management, and governed strategy execution. It does not accept existing workflow gaps,
change roadmap ranks, authorize live account access, or certify any broker, order type, strategy,
or deployment. W6/W7 and W9 acceptance remains bounded to the evidence originally recorded.

**Prohibited as scope creep:** full cap-table system, outsourced services
operation, live payment processor, broad investor portal, autonomous-agent workflows bypassing
operator evidence.

---

## 25. Design Backlog and Version History

### 25.1 Rewrite Discipline

Version 1.0 is a consolidation, not an expansion: it adds **no** new product scope. It sharpens the
value proposition (Sections 1–2), incorporates registry facts through snapshot 2026-08-03 (the W9
slate, `W8-UX-CONSOL-001`, `W9-ASSET-010`), and encodes the activation-over-expansion, proven-slice,
and truth-discipline doctrines motivated by the 2026-07 adversarial program review. Scope changes
enter through the roadmap registry, never through this document alone. Detailed execution tracking
stays in [`docs/product/implementation-todo-list.md`](implementation-todo-list.md).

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
[adaptation map](../architecture/design-document-adaptation.yml) when versions or referenced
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
review of a proposed expansion ([2026-11-01 review](reviews/value-proposition-review-2026-11-01.md)). It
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

### 25.2 Version History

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

### 25.3 Complementary Capability Candidates

These capabilities — six added in Version 1.4 (25.3.1–25.3.6) and five in Version 1.7
(25.3.8–25.3.12) — extend the value of existing records, evidence, and workflows. They are
**design candidates for evaluation**, not adopted roadmap scope, scheduled work, or implemented
capability claims. Before implementation, an adopted candidate needs a registry row with its owning
lane, bounded outcome, dependencies, exit criteria, and required evidence. Any deferred product
area also needs its explicit reopening decision. A cited foundation may itself be incomplete:
reuse of its contracts does not bypass its acceptance gates.

All candidates use the existing seven workspaces, shared domain services and read models, and
browser/WPF-specific acceptance evidence. They do not expand the current single-company/local
release envelope in Section 12.3 or authorize remote multi-tenant access. They preserve scoped access, evidence retention,
independent approval, posted immutability, and deterministic financial calculations; 25.3.12
proposes a separately labeled attestation path that never reads as independent approval. None
confers new posting, payment, report-release, or cross-tenant authority. Before adopting a candidate,
inspect current source for already-delivered portions and register only the incremental outcome.

#### 25.3.1 Correction Impact and Remediation Preview

**Operator outcome:** see what a corrected source, mapping, or approved accounting rule version
would affect before accepting the change. From `Data`, `Accounting`, or an existing proof drawer,
inspect affected reconciliations, posting candidates, journals, approvals, close checks, report
lines, and delivered packages, with responsible owners and required next actions.

**Composition and boundary:** build on the explorer's existing usage/impact links (`W5X-FREX-001`),
ledger-amount proof (`W10-PROV-001`), generalized passports (`W11-PASSPORT-001`), and
evidence-graph projections (`W5X-OEG-001`). The increment
is a retained, version-bound preview and downstream reassessment workflow, not a second graph.
Financial Operations owns remediation; each source domain retains its own transition authority.
Start with a corrected statement affecting one book/period and one report package.

**Acceptance scenario:** after publication, a corrected statement produces a preview binding old
and replacement versions, affected records, coverage limits, and proposed actions. Accepting the
source correction marks affected open work for reassessment while preserving the published
package. Accounting correction and package amendment remain separately approved. A changed
dependency or permission invalidates the preview; missing lineage is explicit, never "no impact."
The preview cannot automatically reverse journals, reopen periods, post, or reissue packages.

**Adoption decision:** establish the supported dependency coverage and materiality policy with
Financial Operations and Reporting before claiming a complete impact assessment.

#### 25.3.2 Close Dependency Worklist

**Operator outcome:** identify the next eligible action and which close/report outputs it would
unblock, within the existing `Accounting` close cockpit. Show owners, due dates, prerequisite
evidence, and why an apparently urgent action cannot yet proceed.

**Composition and boundary:** deepen the accepted Financial Operations queues/calendars
(`W5X-FINOPS-001`) and shared close-readiness contract (`W10-SEAM-001`). Add dependency-aware
ordering and revalidation, not another readiness score, generic workflow designer, or promise of
a predicted completion time. Financial Operations owns the projection; Workflow owns routing.
Begin with declared import → reconciliation → review → package dependencies for one close.

**Acceptance scenario:** a missing statement blocks reconciliation and package release. The
worklist identifies the permitted source request, names affected outputs, and recomputes after
retained evidence arrives. Cycles, missing contributors, stale assessments, and ambiguous scope
remain visible blockers. Completion of a prerequisite never grants approval of its dependants.
Retain dependency/policy versions and the observations behind each recommendation. Any displayed
coverage reuses `W11-COVER-001`; the worklist does not calculate a competing metric.

**Adoption decision:** select explicit dependency rules and a representative close dataset; prove
that ordering uses the same readiness truth as both workstations and the release checks.

#### 25.3.3 Evidence-Backed Balance Variance Bridges

**Operator outcome:** explain the movement between two retained balance snapshots in `Reporting`
and `Accounting`, with drill-through from each explained component to its supporting records.
Show posted activity, supported valuation/FX movements, approved and posted adjustments, and an explicit
unexplained residual rather than substituting plausible narrative for missing support.

**Composition and boundary:** reuse immutable journals, frozen report versions, deterministic
calculations, and Number Passports (`W11-PASSPORT-001`). Valuation components depend on supported mark policy
(`W10-MARK-001`). Reporting composes the bridge; Ledger and valuation owners supply the amounts.
Start with one comparable account/book/basis and currency. This explains balance changes; it does
not duplicate return calculation (`W10-PERF-001`) or introduce performance attribution/forecasting.
Unposted adjustments belong in a separately labeled preview, outside an official-balance bridge.

**Acceptance scenario:** opening balance 1,000 and closing balance 1,120 have supported net
activity of 100. The bridge shows `1,000 + 100 + 20 unexplained = 1,120`; the residual remains a
review item. The same retained inputs reproduce the same components and total. Declare dates,
scope, currency, basis, sign convention, and rounding; prevent double counting across components.
Incomparable bases or unavailable FX block the affected comparison. AI may draft commentary from
the computed bridge, but cannot manufacture amounts or certify the residual.

**Adoption decision:** agree the first accounting identity and component taxonomy, the treatment
of corrections and rounding, and the evidence required to call a component explained.

#### 25.3.4 Close and Exception Handover Packets

**Operator outcome:** transfer responsibility across preparers, reviewers, shifts, or
administrator/CFO teams without losing unresolved judgments. In existing `Accounting` and
`Reporting` views, retain scope, open items, due dates, evidence links, outgoing/incoming owners,
and acknowledgement of the exact transferred version.

**Composition and boundary:** extend Section 4's evidence packets and RACI, FINOPS assignment/audit
controls, and the shared readiness projection (`W10-SEAM-001`). Financial Operations owns the
handover workflow. The increment is a versioned continuity record, not a new approval system,
messaging platform, or production-certification process. Begin with one incomplete period close.

**Acceptance scenario:** the receiving operator acknowledges a packet naming two unresolved
exceptions. Later material activity makes that acknowledgement stale and requires a new retained
version. The original ownership and acknowledgement history remain inspectable. Only eligible
principals may receive assignments; a handover never inherits the outgoing user's permissions,
approves their work, removes blockers, or releases a report. Missing acknowledgement remains visible.
The outgoing owner remains responsible until the acknowledged assignment is committed; revising
a packet cannot orphan existing case ownership.

**Adoption decision:** define material-change triggers, escalation timing, and acknowledgement
responsibilities without confusing operational continuity with accounting sign-off.

#### 25.3.5 Contract-to-Cash Obligation Monitoring

**Operator outcome:** follow an approved contractual due item from expected amount through actual
receipt/payment evidence, partial settlements, remaining obligation, lateness, and exception owner.
Use the existing `Portfolio` instrument detail and `Accounting` casework surfaces.

**Composition and boundary:** connect Section 6.6's contracts, obligations, and supported schedule
calculations to Section 11.6's expected-to-actual reconciliation and retained bank evidence.
Instruments owns the contractual expectation; Financial Operations owns reconciliation and cases.
Start with one already-supported fixed coupon or loan-interest obligation class, chosen after
source review. This adds an obligation-discharge workflow, not payment execution or a new forecast
engine. An expected amount is never presented as received cash or a posted accrual.

**Acceptance scenario:** a 100 obligation receives 60 in confirmed evidence; show 40 outstanding
and the governing due-date/calendar rule. Duplicate intake cannot settle another 60. An approved
term amendment preserves the original schedule and reassesses affected open items with version
and approval history. Disputed cash, unsupported terms/calendars, missing FX, and unidentified
payments remain unresolved. No synthetic receipt, automatic posting, or bank release is allowed.

**Adoption decision:** choose the supported obligation class, matching/allocation rules, settlement
finality criteria, and treatment of amendments, reversals, and overpayments.

**Current evidence (read-only):** for the direct-lending loan class, `GET /api/loans/{loanId}/obligations`
shows each obligation of the latest completed projection run beside the retained receipts covering it
(oldest-due-first within component and currency), the outstanding remainder, prior-terms expectations
and receipts not counted (overpayment, currency, duplicate, reversal). It is surfaced in the browser
loan book and the desktop Direct Lending workspace. It opens no case and posts nothing, so the
adoption decision above remains open.

#### 25.3.6 Portable Scoped Proof Verification

**Operator outcome:** let an authorized recipient verify the included evidence for a frozen report
package without broad workstation access. `Reporting` prepares a recipient-scoped bundle with
the report version, included-file manifest/digests, calculation references, disclosed omissions,
verification instructions, and export audit record.

**Composition and boundary:** extend governed stakeholder access (`W11-STAKE-001`), Evidence
Vault manifests, and evidence-graph export (`W5X-OEG-001`). Reporting owns packaging; Identity and Document owners enforce
recipient permission and disclosure policy. The addition is a documented verification procedure
and completeness/disclosure contract, not a new investor portal or another evidence store.
Begin with one report package and its permitted retained support.

**Acceptance scenario:** a recipient can reproduce manifest checks, detect an altered or missing
included artifact, and distinguish deliberately omitted/restricted support from a complete proof
chain. A digest proves integrity relative to the manifest, not the manifest's origin; the design
must specify an authenticated manifest delivery or signature-verification mechanism before
claiming authenticity. Recheck scope and permissions before export; record permitted redactions
without changing the original retained evidence.

Offline verification establishes a dated snapshot's integrity within its stated coverage. It does
not prove present freshness, current permission, or continuing correctness of the source facts.
Hosted-grant revocation blocks hosted views and new downloads immediately. Previously downloaded
files cannot be described as remotely revocable, and offline views cannot automatically satisfy
the hosted every-view audit requirement of `W11-STAKE-001`. Missing calculation inputs
limit reproducibility and must be disclosed rather than hidden behind a successful hash check.

**Adoption decision:** agree supported verification tooling, manifest authenticity, recipient
disclosure rules, and the limits of offline verification with Reporting and security owners.
Adopt an explicit offline-export boundary before implementation; do not weaken the registered
hosted revocation/audit requirements or claim this candidate completes `W11-STAKE-001`.

#### 25.3.7 Combined Workflow and Evaluation Order

One late or partial contractual receipt can create a reconciliation case; a corrected statement
can then trigger an impact preview, reprioritize the close dependency worklist, change the balance
bridge, and require a revised handover. After independent review and governed release, the scoped
proof bundle lets the recipient inspect the retained result. The same identities, versions, and
evidence connect these steps; none bypasses the owning domain's controls.

Evaluate correction impact and close dependency work first, then variance bridges and handovers;
evaluate obligation monitoring and portable verification when their source and permission
dependencies are demonstrated. This is a proposed discovery order, not a change to W9/W10/W11 ranking
or an engineering schedule. Product and owning lanes must record adoption separately.

The Version 1.7 candidates form a second chain. A preview (25.3.8) attaches to an order whose trace
(25.3.9) ends in the accounting handoff; the reference slice (25.3.10) exercises both inside the
First Trusted Close; the explanation assistant (25.3.11) follows the variance bridge (25.3.3).
The single-principal decision (25.3.12) was taken first and registered as `W14-ATTEST-001`, because
it determines how every approval reads in the v1 envelope; next evaluate the reference slice, which is mostly activation of existing code;
then the preview and trace together; and the explanation assistant last. This is a discovery order,
not a rank.

For each evaluation, retain one representative operator scenario, current-source overlap review,
failure/permission cases, browser/WPF acceptance scope, and the intended improvement to Section
1.6's measures. Do not invent percentage gains. Generic tolerance replay and learned-rule promotion
remain with `W10-RECON-003` and `W10-RECON-004`; they are dependencies to reuse, not new candidates.

#### 25.3.8 Pre-Trade Financial Impact Preview

**Operator outcome:** before submitting an operator-directed order in `Trading`, or reviewing a
strategy-proposed order in `Strategy`, see its projected effect on cash and settlement, accrued
income, positions and lots, exposure and limit verdicts, and journal lines in the declared scope.
Compare alternatives and retain the chosen preview on the order intent.

**Composition and boundary:** compose existing engines on the server. A non-mutating dry run of the
pre-trade validator (`CompositeRiskValidator` and its rules, which already compute post-order
exposure but only to reject); the asset accounting event spine's `Projected` effects
(`ProjectedAccountingEffectDto`, `W9-ASSET-010`); the account cash forecast and portfolio cash
ladder (`AccountCashForecastEngine`, `PortfolioCashLadderEngine`); and instrument analytics where
supported (`W10-BOND-001`). The preview binds the exact terms version, mark and its freshness under
`W10-MARK-001`, lot-selection method, and policy versions. It is labeled `Projected`, never
`Drafted`, `Approved`, or `Posted`, and it creates no posting candidate, reservation, or approval.
Trading & Execution owns the preview record on the order intent; Risk, Instruments/Asset
Operations, and Financial Operations own their contributions; neither workstation computes a figure
locally. The existing browser order preview, which shows notional and resulting position only,
is replaced on the live path rather than kept beside it (Section 2.1). Start with one supported
instrument class and one account.

**Acceptance scenario:** a proposed purchase of a declared fixed-rate bond shows dirty
consideration (clean price plus purchased accrued interest), cash after settlement, the resulting
face-value lot, concentration and notional verdicts, and projected acquisition journal lines.
After a paper fill at a different price, re-evaluating the retained preview at the fill terms
reproduces the posted effects (Preview Fidelity, Section 1.5). A changed term version, stale mark,
unsupported treatment, or missing forecast input renders the affected component `review-required`
or `blocked` with its reason, never a plausible number. A preview never authorizes dispatch:
admission rechecks risk, authority, and versions at the command boundary.

**Adoption decision:** choose the first instrument class and account, the supported projected
treatments, and whether a preview is optional or required for operator-directed orders; decide
separately whether Preview Fidelity becomes a registered metric.

#### 25.3.9 Decision Trace

**Operator outcome:** from an executed order, a position change, or a posted trade journal, open one
trace showing why the order existed and what happened: the originating intent (operator
instruction or strategy run), an optional investment thesis and its assumptions, the retained
preview, account authority and risk verdict, broker or simulator observations, fills, and the
accounting handoff. A missing link is named, not hidden.

**Composition and boundary:** a read-only composed view, like the Number Passport, over existing
records — the order intent and OMS lifecycle (`W13-OMS-001`), strategy-run and promotion lineage
(`W13-STRAT-001`), the recovery journal and fill funnel, and the ledger handoff — reachable from
passports and the evidence graph (`W5X-OEG-001`). The optional **investment thesis** record
(statement, assumptions, linked evidence, author, review) belongs to Research & Analytics, which
already owns theses (Section 7.1); it is an input to a decision, never authority for one. A trace
grants nothing: it cannot admit, amend, or cancel an order or post an entry. The new durable noun
needs a `docs/domain/` dictionary entry before code (Section 10.2).

**Acceptance scenario:** a partially filled, then amended, order traces its original and replacement
identities, both broker acknowledgements, two fills, and one accounting handoff; a duplicate fill
observation appears once. An operator-directed order shows no strategy lineage rather than an
invented one. A missing preview, broker confirmation, or handoff is shown as a named gap. Scope
and permissions apply to every linked record; restricted links are identified without disclosing
their content.

**Adoption decision:** agree the minimum complete trace for the first supported order workflow,
whether the thesis record ships with it, and how a trace is included in an evidence package.

#### 25.3.10 Decision-to-Proof Reference Slice

**Operator outcome:** demonstrate the Section 1.2 promise end to end on one declared configuration.
Declare a fixed-rate bullet bond, preview its purchase, submit an operator-directed paper order,
record the fill, settlement, and face-value lot, accrue coupon income and amortize premium or
discount through governed posting candidates, reconcile position and cash against an independent
synthetic custodian statement, and produce tied statements whose amounts open their passports.

**Composition and boundary:** this is the First Trusted Close (Section 22.6.1) with a decision at its
head, not a second slice: one entity, one book and functional currency, one period, durable
storage. It composes `W10-BOND-001`, `W10-LOT-002`, `W10-MARK-001`, `W9-PAPER-003`,
`W9-INGEST-009`, `W12-BOOK-001`, `W12-FINRPT-001`, `W10-PROV-001`, and candidates 25.3.8–25.3.9.
The 2026-11-01 review found the remaining seams to be mostly activation work: paper settlement cash
excludes purchased accrued interest (`PaperTradingGateway`); the coupon-accrual posting bridge had
no production caller (`SecurityMasterAmortizationLedgerBridge` is now called by the
`fixed-income-accrual` recurring-journal calculation, accruing each period's share of a coupon;
`SecurityMasterCashFlowService.BuildLedgerPostingsAsync` still has none); bond analytics declare amortization and
posting unsupported (`BondAnalyticsService`); the bond asset class has no basic create workflow;
and no custodian fixture carries bond accrued interest. Bond backtesting is out of scope because
the native engine refuses non-share lot units. No live order, live custodian feed, or new asset
class is involved.

**Acceptance scenario:** a premium bond bought mid-coupon shows purchased accrued interest in
settlement cash, books a lot at clean cost, accrues and amortizes to period end through approved
candidates, receives a coupon, and reconciles to the statement with no unexplained residual. The
trial balance, balance sheet, income statement, and cash bridge tie and reproduce on reopening. A
changed term, stale mark, duplicate fill, or missing statement blocks the dependent step and names
the reason.

**Adoption decision:** confirm the bond terms, dates, and independently worked figures, the posting
treatments for purchased accrued interest and amortization, and which parent rows' exit criteria
the slice evidence may cite. The slice does not discharge any parent row by itself.

#### 25.3.11 Evidence-Grounded Explanation Assistant

**Operator outcome:** ask why a balance, position, or value changed between two dates in
`Accounting`, `Portfolio`, or `Reporting`, and receive a drafted explanation built only from a
computed variance bridge, with each statement linked to its component and records and the
unexplained residual stated.

**Composition and boundary:** depends on the variance bridge (25.3.3) and passports (`W10-PROV-001`,
`W11-PASSPORT-001`). The bridge computes every amount; the assistant only drafts narrative over it.
It follows Section 21's review states and retention (model, version, inputs, reviewer, edits) and
records its drafts under the existing `AssistantDraft` action origin. Meridian has no runtime model
integration today, so adoption also needs a model-hosting and data-egress posture compatible with
the local envelope (Section 12.3) and handling that treats imported document text as untrusted
input. The assistant cannot post, approve, correct, release, or certify a residual.

**Acceptance scenario:** for the bridge `1,000 + 100 + 20 unexplained = 1,120` (25.3.3), the draft
cites the activity components, names the 20 as unexplained, and invents no cause. Removing a
supporting record flags the affected statement as unsupported. An instruction embedded in an
imported document does not change the draft's scope or actions. A reviewer's edit is retained
beside the original draft.

**Adoption decision:** choose the model-hosting posture (local or a governed remote service), the
data that may leave the host, and the first bridge type.

#### 25.3.12 Single-Principal Attestation

**Registered** as `W14-ATTEST-001` under `DEC-SINGLE-PRINCIPAL-001` (2026-11-01); status lives in
Section 5.3. Unlike the other candidates in this section, this is adopted planned direction. The
text below remains the design intent the row's exit criteria were drawn from.

**Operator outcome:** let a self-directed principal — one person who both prepares and approves,
typically in a Single Family Office deployment — complete governed workflows honestly. Source
enforces actor separation for corporate-action approval/posting (`MakerCheckerRequired`),
reconciliation waiver/supersession (`SelfApprovalNotAllowed`), and new Security Master override
approval (`OperatorOverrideSelfApprovalException`). Reconciliation also has an existing privileged
resolver/sign-off exception with a reason. Distinct actor identifiers alone do not prove different
human control. The v1 supported envelope (ADR-019) is a single-operator local workstation with no
supported path for a remote independent approver; a second login controlled by the preparer does
not create independent review.

**Composition and boundary:** an audited, tenant-scoped declaration that a scope operates under
single-principal control. Within it, eligible approvals are recorded as **attestations** by the
preparer rather than independent approvals, and every passport, trace, package, and audit view shows
"attested by preparer — not independently reviewed". Verified Coverage reports attested items
separately and never merges them with independently approved items; whether attested items count
toward the headline is a `W11-COVER-001` adoption decision. Material or high-risk classes named by
policy stay blocked. Identity & Access owns the declaration; each domain keeps its approval rule
and adds the attested path. This candidate changes no ADR or `PRD-000` sign-off; real maker-checker
between distinct principals in a small-team, single-node envelope is a separate envelope decision.

**Acceptance scenario:** with the declaration off, existing guarded approvals and their documented
exceptions behave exactly as today; attestation grants no authority. With it on, an eligible
corporate-action posting completes as an attestation, its package shows the
attestation label, and Verified Coverage lists the item as attested. Turning the declaration on or
off is an audited administrative action. Packages delivered under it reproduce their original
attestation labels after it is withdrawn, and later items require independent approval.

**Adoption decision:** decided on 2026-11-01 — v1 supports single-principal operation only through
this labeled attestation path, never as independent review. Still open under the row: which classes
stay excluded, how stakeholders see attestations in delivered packages, whether attested items count
toward the Verified Coverage headline (`W11-COVER-001`), and the row's sequence relative to a future
small-team envelope decision.

**Draft policy input (2026-11-02):** the
[security and accounting proposal](history/single-principal-attestation-policy-proposal-2026-11-02.md)
and [synthetic acceptance matrix](history/single-principal-attestation-acceptance-matrix-2026-11-02.md)
compare named non-posting attestations with a separately adopted economic-action allowlist,
define proposed exclusions, authority/evidence/withdrawal rules and shared labels, and recommend
separate coverage treatment. The proposed non-posting slice does not complete the posting example
above. Owner decisions and independent Security and Accounting review remain open; these documents
implement no exception, adopt no policy option and change no metric formula or deployment authority.
