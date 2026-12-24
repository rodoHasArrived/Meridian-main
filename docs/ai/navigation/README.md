# AI Navigation Workflow

This guide explains how assistants should orient inside Meridian before they start making changes or doing deep tracing.

---

## Purpose

Meridian is large enough that broad recursive searching creates avoidable cost, misses authoritative docs, and increases architecture mistakes. The navigation layer solves that by publishing the same routing truth for every AI surface:

- generated markdown for humans and prompt-driven tools
- generated JSON for programmatic consumers and explicitly provided MCP integrations
- lightweight agent and skill wrappers that consume the same generated artifacts

---

## Canonical Artifacts

| Artifact | Use |
|----------|-----|
| [`../generated/repo-navigation.json`](../generated/repo-navigation.json) | Canonical machine-readable repo map |
| [`../generated/repo-navigation.md`](../generated/repo-navigation.md) | Human-readable routing digest |
| [`../generated/recent-changes.md`](../generated/recent-changes.md) | Rolling source-file change digest for fast regression/debug context |
| [`../../../build/scripts/docs/generate-ai-navigation.py`](../../../build/scripts/docs/generate-ai-navigation.py) | Generator that refreshes the navigation and recent-change artifacts |

The generator is the source of truth. Do not manually edit the generated files.

---

## Routing Order

1. Identify the likely subsystem with the generated repo map.
2. Match the request to the generated `taskRoutes` entries to locate projects and documents.
3. Read the authoritative docs for that route.
4. Inspect the first entrypoints and contracts named by the route.
5. Hand off to the relevant specialist skill or agent.

This keeps orientation-first work separate from deeper implementation or tracing.

For host tracing configuration or disconnected pipeline/backfill spans, start with
[Distributed Tracing Operations](../../operators/distributed-tracing.md) and the
[`Tracing` configuration contract](../../reference/appsettings-schema.md#tracing), then inspect
`src/Meridian.Platform/Tracing/`, shared host composition under
`src/Meridian.Application/Composition/`, and the pipeline/backfill owners in the source registry.

For provider pricing, see [Modeled acquisition cost](../../operators/provider-backfill-operations.md#modeled-acquisition-cost) and `ProviderPricingSchedule` in `Meridian.Application/Backfill`.

For workstation backfill quotas, start with [Provider Backfill Operations](../../operators/provider-backfill-operations.md#workstation-quota-and-receipts).
`BackfillQuotaPlanner` and `WorkstationBackfillQueue` in `Meridian.Application/Backfill` own the
estimate and admission. `BackfillExecutionContractProjection` exposes tenant-scoped execution
receipts to the Data workstation.

For Evidence Vault storage quotas, start with
[`Meridian.Documents`](../../../src/Meridian.Documents/README.md#evidence-storage-quota-configuration):
`EvidenceStorageQuotaCoordinator` owns admission, durable reservations, and recovery leases.
[`FileEvidenceArtifactStore`](../../../src/Meridian.Ui.Shared/Evidence/FileEvidenceArtifactStore.cs)
and its `StorageQuota`/`Export` partials adapt retained usage, staging cleanup, and index-last
publication. Intake/export coverage lives in `FileEvidenceArtifactStoreQuotaTests`; coordinator
concurrency and recovery coverage lives in `EvidenceStorageQuotaCoordinatorTests`.

For PRD-112 pipeline budgets, start with [the bounded benchmark lane](../../engineering/pipeline-benchmark.md).
`build/scripts/ci/benchmark-pipeline.py` records the profile and commit, runs the fixed
`PipelineBudgetBenchmarks` stages, and invokes `build/scripts/validate_budget.py`.
Failure propagation coverage lives in `tests/scripts/test_benchmark_pipeline.py`;
sustained-load soak remains separate.

---

## Coverage and financial ownership

The JSON `projectIndex` inventories source and test projects independently of curated routing.
The `dependencies` graph contains every declared **source-to-source** `ProjectReference` edge in
that index, including projects without navigation seeds. Test references remain in the index's
`projectReferences` and `covers` fields; they do not become production graph edges. These are XML
declarations, not evaluated MSBuild dependencies, and do not prove test coverage or runtime activation.

Existing hand-written project seeds and task routes remain curated starting points. Three
additional financial routes select module IDs from `docs/source/data/source-modules.yml`, then
read current project identity, path, purpose and README from the registered owners:

| Task | Start owners | Boundary to preserve |
| --- | --- | --- |
| Accounting preparation, reconciliation and close | FinancialOperations, Storage.Accounting, Ledger | Prepared instructions and projections do not become posted accounting truth. |
| Instrument economics and cash-flow projections | Instruments, ReferenceData | Economic projections retain Security Master identity and do not grant execution or posting authority. |
| Governed reporting and retained populations | Reporting, Reporting.ReadModels | Reporting consumes retained evidence and keeps release/restatement controls. |

These registry-backed owners also classify their recent source changes. Updating a selected
module's path, purpose or README updates its navigation record on regeneration; do not duplicate
those fields in a second registry. An owner without its project and README is not advertised.
Other unseeded projects stay visible in the full index and graph even when they have no task route.

Every seeded subsystem has at least one curated task route, and the cross-cutting skills have one
each, so a task in these areas returns docs, a start symbol and a skill instead of no route:

| Route | Use for | Boundary stated in the route |
| --- | --- | --- |
| `order-execution` | Order management, gateways, paper or live execution, kill switch | An accepted request is not a confirmed external outcome; a signal is not an authorized order. |
| `pre-trade-risk` | Risk rules, limits, margin and buying-power checks, circuit breakers | Buying power is not available cash; passing a rule does not authorize execution. |
| `backtesting-work` | Replay engine, fill models, walk-forward, QuantScript research | Simulated results are not actual results. |
| `strategy-lifecycle` | Strategy runs, reviews, review queue, promotion | Promotion eligibility is not execution authority. |
| `ci-workflows` | Red checks, workflows, ratchets | CI governance changes require human review. |
| `documentation` | Docs, generated docs, assistant guidance | Change the generator or source, not a generated output. |
| `test-writing` | Missing coverage, flaky tests, fixtures | A run that executed zero tests is not evidence. |
| `security-master` | Security identity, identifiers, asset packs, corporate-action cases | An identifier is not an identity; an announced corporate action is not a posted one. |
| `direct-lending` | Loan and facility servicing, accruals, servicer statements | A financing liability is not economic exposure; nothing here authorizes a drawdown or repayment. |
| `portfolio-records` | Positions, holdings, account records, broker and margin snapshots | A broker-reported balance is not a reconciled balance; a missing value is not zero. |
| `entities-identity` | Fund structure, legal entities, roles, sessions, scoped access | A permitted role does not approve an individual action. |
| `audit-evidence` | Evidence packets, audit hashes, compliance checks | Reading or exporting evidence approves nothing. |
| `data-integration` | ETL, canonicalization, data quality and SLA monitoring | Report a gap as a gap. |
| `portfolio-optimization` | Optimizer, allocation, cash-flow matching, lot relief | An optimal solution is a proposal, not an order. |
| `operator-workflows` | Workflow definitions, operator actions, runbooks | An available step is not a permitted one. |
| `platform-runtime` | Runtime mode, scheduling, trading calendar, cluster leases | none |

Every `src/` project belongs to a subsystem, and
`tests/scripts/test_ai_navigation_completeness.py` fails when a new one does not. Give a new
project a `PROJECT_SEEDS` entry, or name its source-registry module in `FINANCIAL_ROUTES`.

Routing is literal keyword matching. `tests/scripts/fixtures/ai-navigation-routing.json` records the
expected subsystem and route for representative tasks, including ones that must return no route,
and both the Python consumer and the MCP `route_task` tool are tested against it. Add a case there
when adding a route or keyword; a case may list `targetFiles`.

A route is chosen on its own evidence: a keyword in the task, a target file under one of the
route's `startPaths`, or a target file under one of its start projects when the route also claims
the chosen subsystem. Sharing a subsystem is not evidence, because several routes share one. A
keyword-less task in such a subsystem returns the subsystem and no route. `startPaths` name the
owning folders when the work lives inside a project several routes start from, such as
`src/Meridian.Application/SecurityMaster`.

Validate navigation changes with deterministic synthetic workspaces, current-source assertions,
and checks that committed source edges and route payloads match the generator. Volatile timestamps
and recent-change history are excluded from those artifact checks:

```bash
python3 -m unittest tests.scripts.test_ai_navigation_completeness
python3 -m unittest discover -s build/scripts/tests -p test_generate_ai_navigation.py
```

---

## MCP Surface

The repository MCP host (`src/Meridian.Mcp/`) serves the committed JSON through
`RepoNavigationResources` and the read-only `RepoNavigationTools`. Answers come only from the
committed dataset, carry its `generatedAt` stamp, and say so when nothing matches; scoring mirrors
`build/scripts/ai/context_budget.py`, so the MCP tools and the Python task-context workflow agree.
Use the catalog's domain terms. Matching is case-insensitive and uses literal words and phrases.
ASCII letters and digits belong to the same term. Punctuation and underscores separate terms, so
`ui` does not match inside `liquidity`. Each distinct target path adds evidence once. Both slash styles
are supported, and dot-directories such as `.github` keep their leading dot.
Hosts without the Meridian MCP server should read the generated artifacts directly.
`tests/Meridian.Tests/Mcp/McpGuidanceDriftTests.cs` fails if this table, or any skill or agent,
names a tool or `mdc://` resource the host does not register.

| Type | Name | Purpose |
|------|------|---------|
| Resource | `mdc://repo-navigation/catalog` | Full generated navigation dataset |
| Resource | `mdc://repo-navigation/quick-start` | Condensed orientation view |
| Tool | `find_subsystem` | Match a topic to a subsystem |
| Tool | `route_task` | Route a natural-language task to projects, docs, and specialist guidance |
| Tool | `find_entrypoints` | Find key contracts, shell files, and coordinator files |
| Tool | `find_related_projects` | Surface cross-project edges and neighboring projects |
| Tool | `find_authoritative_docs` | Return the docs that should be read first |

---

## AI Surface Mapping

| Surface | Navigation layer |
|---------|------------------|
| Codex | [`.codex/skills/meridian-repo-navigation/SKILL.md`](../../../.codex/skills/meridian-repo-navigation/SKILL.md) |
| Copilot | [`.github/agents/repo-navigation-agent.md`](../../../.github/agents/repo-navigation-agent.md) |
| Claude | [`.claude/agents/meridian-repo-navigation.md`](../../../.claude/agents/meridian-repo-navigation.md) |
| MCP integrations | `src/Meridian.Mcp` resources and tools listed above |

---

## Refreshing the Repo Map

Run:

```bash
python3 build/scripts/docs/generate-ai-navigation.py \
  --json-output docs/ai/generated/repo-navigation.json \
  --markdown-output docs/ai/generated/repo-navigation.md \
  --recent-changes-output docs/ai/generated/recent-changes.md \
  --summary
```

This generator is a separate refresh step; the general `buildctl.py regen --fix` command does not
refresh these three navigation artifacts. Run the command above before maintained regeneration
when changing navigation inputs.

Refresh the repo map whenever:

- projects are added, moved, or renamed
- authoritative docs change meaningfully
- new high-signal contracts or task routes should become discoverable
- new AI navigation agents or skills are added

---

## Decision Rule

If the user’s question is mainly about finding the right owner, files, docs, or starting point, use navigation first. If the task is already scoped to a concrete subsystem and file set, skip directly to the specialist guidance.

---

The generated artifacts in `../generated/` are governed by the same generated-doc policy as other registry outputs. Do not hand-edit them.

_Last Updated: 2026-12-05_
