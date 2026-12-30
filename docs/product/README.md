# Product Documentation

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28

Start here for Meridian's product direction, delivery evidence, and release-readiness questions.
This page routes stakeholders to the owning document; it does not maintain a second status tracker.

Meridian is the operating system for a principal-run investment office
(`DEC-PRINCIPAL-OFFICE-001`). Work is ranked by four outcomes: reconciled holdings
(`W15-HOLDINGS-001`), entity books and tax records (`W15-BOOKS-001`), decision records
(`W15-DECIDE-001`), then a first bounded live strategy (`W15-LIVE-001`). Family-office and
outside-investor work waits for its stage to open, and selling Meridian is a later option that ranks
no work now. The [operating direction](meridian-design-document.md#012-operating-direction-a-principal-run-investment-office)
owns the order and the stages.

## What a Stakeholder Should Read Here

[Run investigation and WPF consistency audit](run-investigation.md) covers research, attribution, execution evidence and deployment handoffs.

| Your question | Start here |
| --- | --- |
| What is Meridian for, and who does it serve? | [Meridian Design Document](meridian-design-document.md) |
| Does a strategy result explain the posted account balance? | [Run evidence](../operators/strategy-run-evidence.md) distinguishes simulated results, retained audit records and attributed postings. Even an attributed subset can omit opening balances and unrelated cash flows. |
| What can I try, and what does the workflow demonstrate? | [Common Workflows](../start/common-workflows.md) and the [Validation and Evidence Map](../testing/validation-evidence-map.md) |
| What has been delivered, accepted, or planned? | [Generated Roadmap Summary](../roadmap/generated/ROADMAP_SUMMARY.md) and [Roadmap Register](../roadmap/generated/roadmap-register.md) |
| What blocks a production release? | [Implementation and Readiness Tracker](implementation-todo-list.md) |
| Which financial decisions could Meridian improve? | [Workflow investigation](financial-workflow-investigation.md), [60 opportunities](financial-opportunities.md), [receipt dependency analysis](receipt-dependency-review.md) and [payment timing assessment](reviews/payment-timing/README.md) |
| What should we work on next? | The [operating direction](meridian-design-document.md#012-operating-direction-a-principal-run-investment-office) and the [roadmap registry](../roadmap/README.md). The latest [next-work determination](plans/README.md#next-work-determinations) predates this direction |
| What work follows from the strategy and OMS scope expansion? | [Expanded strategy and order-management objectives](history/production-readiness-2026-11-14.md#expanded-strategy-and-order-management-objectives) |
| Why was a direction chosen, or what did a review find? | [Product Review and Decision History](review-history.md) |
| Where is a technical plan or blueprint? | [Plans and Blueprints Register](../engineering/blueprints/README.md) |
| What evidence is needed before expanding scope? | [Deferred Expansion Boundaries](deferred-expansion-boundaries.md) |
| How do I operate or deploy the product? | [Operators](../operators/README.md) |

## Folder Layout

| Location | Contents |
| --- | --- |
| `docs/product/` (top level) | Canonical sources only: this page, the [design document](meridian-design-document.md), the [readiness tracker](implementation-todo-list.md), [deferred expansion boundaries](deferred-expansion-boundaries.md), and the [review history index](review-history.md) |
| [`plans/`](plans/README.md) | Delivery plans, priority slates, remediation plans, and next-work determinations |
| `reviews/` | Dated program, product, and strategy reviews; `reviews/financial-connectivity/` holds the external financial connectivity review series |
| [`brainstorms/`](brainstorms/README.md) | The brainstorm register and consolidated opportunity backlog, plus the active fund-capital opportunity assessment |
| `history/` | Acceptance, closure, attestation, and production-readiness records |

All dated documents are indexed in [Review History](review-history.md) or the [Product Plans index](plans/README.md).

## Current Project Snapshot

Read the [Generated Roadmap Summary](../roadmap/generated/ROADMAP_SUMMARY.md) for the current
program snapshot and the [Roadmap Register](../roadmap/generated/roadmap-register.md) for individual
rows. Their inputs are the [program-state registry](../roadmap/data/program-state.yml) and
[roadmap-item registry](../roadmap/data/roadmap-items.yml).

Check the [Implementation and Readiness Tracker](implementation-todo-list.md) separately for the
P0 production release gate. A capability's acceptance is bounded by its recorded evidence; it does not certify
a production release. For a production release candidate only, release claims require the tracker,
roadmap evidence, packaging, operator preflight, and required GitHub Actions evidence to agree on the
same release commit. Development verification on synthetic data does not wait on operator acceptance or
production certification; see the [Solo-developer workflow](../ai/solo-developer-workflow.md) for tiers and vocabulary.

## Canonical Product Design Charter

The [Meridian Design Document](meridian-design-document.md) owns product scope, customer needs,
operating principles, and capability intent. Start there before changing stakeholder narrative.
Its [strategy and OMS direction](meridian-design-document.md#227-strategy-and-order-management-direction)
records `DEC-TRADING-STRATEGY-DIRECTION-001` and the W13 objectives. Scope registration does not
establish implemented coverage, operator acceptance, a delivery rank, or permission to trade live.
The [strategy, order, and execution dictionary](../domain/strategy-order-execution.md) defines the
shared concepts and authority boundaries.
Use the [Core Extensibility Model](../architecture/core-extensibility-model.md) for the engineering
boundary between shared financial-operations objects and governed tenant configuration.

## Canonical Product Truth Order

Use the source that owns the question:

| Question | Authoritative source |
| --- | --- |
| Delivery state, acceptance, and sequencing | [Roadmap Registry](../roadmap/README.md); canonical data lives in `docs/roadmap/data/*.yml`, and generated views summarize it |
| Product scope and design intent | [Meridian Design Document](meridian-design-document.md) |
| Production-readiness execution and P0 evidence | [Implementation and Readiness Tracker](implementation-todo-list.md) |
| Implemented module behavior and ownership | [Source Documentation Mesh](../source/README.md) and the owning source README |
| Prioritization rationale and historical findings | [Product Plans](plans/README.md) and [Review History](review-history.md); recheck their dated evidence before acting |

## Stakeholder Claim Rules

- Describe a capability as closed or done only when its roadmap row and supporting evidence agree.
- Describe work as planned only when the registry records that state.
- Record implementation, scoped development verification, independent review, operator acceptance
  and production certification as distinct evidence. Use the exact commit, environment and workflow
  population when making a verification or acceptance claim.
- In prose, the [solo-developer completion vocabulary](../ai/solo-developer-workflow.md#completion-vocabulary)
  (Planned, In progress, Verified for a stated scope, Released) is communication guidance only; roadmap
  statuses are unchanged. For providers, say `synthetic-verified`, `live-verified`, `live-untested`, or
  `unsupported`.
- Link claims to their roadmap evidence and the relevant [operator procedure](../operators/README.md)
  or [reference contract](../reference/README.md).
- Treat a review, brainstorm, prototype, or delivery plan as a dated input; it does not change status.

Check claims against the evidence path for the declared workflow:

| Outcome | Connected evidence |
| --- | --- |
| Financial operations | Source intake, validation, reconciliation, reviewed accounting, approval, close, and reporting |
| Strategy formulation and validation | Strategy version, parameters, data and runtime assumptions, run results, paper evidence, and promotion decision |
| Order management and execution | Authorized operator or strategy intent, account and pre-trade checks, broker observations, recovery, and portfolio/accounting reconciliation |

A completed stage does not approve its successor. Order intent is distinct from broker-confirmed
state, and execution evidence is distinct from journal-posting authority. Model suggestions cannot
grant their own approval or live authority; approved deterministic strategies remain subject to
the supported runtime, promotion, account, risk, and operator-control gates.

## Product-Owner Validation

When updating this lane, follow the [Documentation Ownership Contract](../documentation-ownership.md).
Update the owning registry or charter before changing a claim; generated views remain generator-owned.
Use the [Engineering documentation checks](../engineering/README.md#documentation-and-registry-ownership)
for the affected surface. Keep dated reviews discoverable through [Review History](review-history.md)
and update the [Product Plans index](plans/README.md) when prioritization changes.
