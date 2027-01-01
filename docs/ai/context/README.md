# AI Context Packs

**Status:** active guidance
**Owner:** core-team
**Reviewed:** 2026-10-30

This directory contains compact Meridian Development Intelligence Framework context packs. Load these after repo navigation and before generating or reviewing code for the matching workflow.

## Packs

For linked economic previews, protected receipts and rollout controls, see [connected economic comparisons](../../reference/decision-studies.md#connected-economic-comparisons).

For linked portfolios and short-cover reviews, see [connected decision studies](../../reference/decision-studies.md#connected-workstations). For offline advisory scenarios, see the [decision study input and scope rules](../../examples/decision-studies/README.md).
The CLI checks caller-declared evidence times and has no order or posting authority.

| Context pack | Use when |
| --- | --- |
| [Accounting Context](accounting-context.md) | Ledgers, journal entries, capital accounts, close workflows, accounting balances, reversals, approvals, and accounting evidence. |
| [Operational Evidence Context](operational-evidence-context.md) | Source evidence, strategy/run lineage, order intent and broker outcomes, reconciliation, exception casework, close readiness, report provenance, delivery, and audit support. |

Keep packs short and rule-oriented. Do not duplicate full architecture or product documents here; link to the canonical source when a task needs deeper context.

Cash-flow scenario work also reads [Contractual Cash-Flow Projection](../../domain/contractual-cash-flow-projection.md)
for calculation contracts, optionality, forecast assumptions, replay and nonpostability boundaries.

For contractual strategy research, see the [income portfolio study](../../examples/contractual-income/README.md) for packet requirements, scenario ranking, funding and nonpostable attribution.
To let issuers, borrowers and investors decide their own redemptions, see the [embedded-option study](../../examples/embedded-options/README.md).

The [current charter](../../product/meridian-design-document.md#227-strategy-and-order-management-direction)
includes strategy formulation, order management, and governed execution alongside financial
operations. Load the [strategy, order, and execution dictionary](../../domain/strategy-order-execution.md)
for business meanings and the [expanded-objective tracker](../../product/history/production-readiness-2026-11-14.md#expanded-strategy-and-order-management-objectives)
for remaining work. Earlier baselines and the close package do not exclude these objectives.

## Execution boundary context

For the browser [strategy workspace](../../../src/Meridian.Ui/dashboard/src/features/strategy-workspace/) and Builder projects, start with the [research handoff](../../engineering/plans/research-execution-progress.md)
and [validation record](../../engineering/plans/research-execution-validation.md). A published
Builder run is research-only. Resolve its source by exact scoped IDs. Preserve the distinction
between a saved definition revision, a Designer draft, a registry version and a retained run.
Use `researchFrom` and `researchTo` for research dates. The shell owns `from` and `to`.

For shared paper depth and cumulative reports, see [partial fills](../../../src/Meridian.Execution/README.md#partial-fills-and-shared-paper-liquidity). For historical sensitivity, see the [offline execution comparison](../../../src/Meridian.Execution/README.md#comparing-decisions-with-executable-results).

For order-entry and pre-trade risk changes, read the
[execution workflow contract](../../../src/Meridian.Execution/README.md#important-workflows) and
[SDK typed-order contract](../../../src/Meridian.Execution.Sdk/README.md#important-workflows).
New submissions require structural validation and gateway-resolved sizing before risk; the
legacy risk-request adapter does not replace gateway authority. Amendments and recovery retain
separate contracts and reservation semantics.

For strategy authoring, run evidence, or promotion changes, also read the
[strategy module workflows](../../../src/Meridian.Strategies/README.md#important-workflows) and
[strategy engine foundation](../../architecture/strategy-engine-foundation.md). Keep exact strategy,
input, mode, and applicable execution-account identity through review and recovery. A pre-run
validation or eligible backtest does not authorize paper promotion or live dispatch.

Model output remains a reviewed suggestion. Approved deterministic strategies execute only
through the supported runtime, account, promotion, risk, credential, and live operator-control
gates. Current live order admission retains its run/account/readiness boundary; a broader manual
OMS path requires an explicit reviewed order-intent contract rather than a fabricated run.
