# AI Navigation Workflow

This guide explains how assistants should orient inside Meridian before they start making changes or doing deep tracing.

---

## Purpose

Meridian is large enough that broad recursive searching creates avoidable cost, misses authoritative docs, and increases architecture mistakes. The navigation layer solves that by publishing the same routing truth for every AI surface:

- generated markdown for humans and prompt-driven tools
- generated JSON for MCP resources/tools and programmatic consumers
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

1. Identify the likely subsystem with the generated repo map or the MCP `find-subsystem` tool.
2. Use `route-task` to map the natural-language request to a high-signal route.
3. Read the authoritative docs for that route.
4. Inspect the first entrypoints and contracts named by the route.
5. Hand off to the relevant specialist skill or agent.

This keeps orientation-first work separate from deeper implementation or tracing.

For host tracing configuration or disconnected pipeline/backfill spans, start with
[Distributed Tracing Operations](../../operators/distributed-tracing.md) and the
[`Tracing` configuration contract](../../reference/appsettings-schema.md#tracing), then inspect
`src/Meridian.Platform/Tracing/`, shared host composition under
`src/Meridian.Application/Composition/`, and the pipeline/backfill owners in the source registry.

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

## MCP Surface

If MCP is available, prefer these navigation resources/tools:

| Type | Name | Purpose |
|------|------|---------|
| Resource | `mdc://repo-navigation/catalog` | Full generated navigation dataset |
| Resource | `mdc://repo-navigation/quick-start` | Condensed orientation view |
| Tool | `find-subsystem` | Match a topic to a subsystem |
| Tool | `route-task` | Route a natural-language task to projects, docs, and specialist guidance |
| Tool | `find-entrypoints` | Find key contracts, shell files, and coordinator files |
| Tool | `find-related-projects` | Surface cross-project edges and neighboring projects |
| Tool | `find-authoritative-docs` | Return the docs that should be read first |

---

## AI Surface Mapping

| Surface | Navigation layer |
|---------|------------------|
| Codex | [`.codex/skills/meridian-repo-navigation/SKILL.md`](../../../.codex/skills/meridian-repo-navigation/SKILL.md) |
| Copilot | [`.github/agents/repo-navigation-agent.md`](../../../.github/agents/repo-navigation-agent.md) |
| Claude | [`.claude/agents/meridian-repo-navigation.md`](../../../.claude/agents/meridian-repo-navigation.md) |
| MCP clients | `RepoNavigationResources` and `RepoNavigationTools` in `src/Meridian.Mcp/` |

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

_Last Updated: 2026-05-31_

For WPF personal batch sensitivity drafts, start with
`src/Meridian.Wpf/ViewModels/BatchBacktestViewModel.Sensitivity.cs` and the shared
`src/Meridian.Ui.Services/Services/BatchSensitivityStore.cs`. Effective per-attempt request evidence
is produced by `BatchBacktestService`; personal records do not grant host run or promotion authority.
