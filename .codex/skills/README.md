# Meridian Codex Skills

This folder contains Meridian's repo-local Codex skills. These are the primary project-scoped
skills for the current AI workflow. Ground them in Meridian's current operational-finance and
trading-platform charter, active desktop and browser workstations, shared contracts, source evidence,
and no-mobile development policy. Historical delivery waves describe evidence, not scope ceilings.

Last verified against `README.md`, `docs/roadmap/data/*.yml`,
`docs/roadmap/generated/ROADMAP_SUMMARY.md`, and `docs/ai/assistant-workflow-contract.md`:
2026-07-19.

## Current Skills

| Skill | Entry Point | Purpose |
|-------|-------------|---------|
| `meridian-blueprint` | [`SKILL.md`](meridian-blueprint/SKILL.md) | Create implementation-ready Meridian technical blueprints |
| `meridian-brainstorm` | [`SKILL.md`](meridian-brainstorm/SKILL.md) | Generate Meridian-native product and architecture ideas |
| `meridian-browser-workstation` | [`SKILL.md`](meridian-browser-workstation/SKILL.md) | Implement and review browser workstation TypeScript/React changes |
| `meridian-cleanup` | [`SKILL.md`](meridian-cleanup/SKILL.md) | Clean up code and docs without behavior changes |
| `meridian-code-architecture` | [`SKILL.md`](meridian-code-architecture/SKILL.md) | Review architecture conformance, module boundaries, dependencies, and ADR/source-doc alignment |
| `meridian-code-review` | [`SKILL.md`](meridian-code-review/SKILL.md) | Review changes for bugs, regressions, and architecture drift |
| `meridian-contract-governance` | [`SKILL.md`](meridian-contract-governance/SKILL.md) | Trace shared contract impact across services, UI surfaces, tests, and docs |
| `meridian-accounting-posting-controls` | [`SKILL.md`](meridian-accounting-posting-controls/SKILL.md) | Review accounting posting gates, approval, period locks, idempotency, and reversal/rebook safeguards |
| `meridian-event-accounting-architecture` | [`SKILL.md`](meridian-event-accounting-architecture/SKILL.md) | Design event-based accounting architecture, immutable journals, ledger projections, and evidence-backed controls |
| `meridian-ledger-projection-replay-review` | [`SKILL.md`](meridian-ledger-projection-replay-review/SKILL.md) | Review ledger projection, replay ordering, rebuild, versioning, and report handoff risk |
| `meridian-codex-skill-builder` | [`SKILL.md`](meridian-codex-skill-builder/SKILL.md) | Package Codex skills with scripts, evals, profiles, catalogs, and route coverage |
| `meridian-docs` | [`SKILL.md`](meridian-docs/SKILL.md) | Maintain Meridian documentation with repo-grounded evidence |
| `meridian-implementation-assurance` | [`SKILL.md`](meridian-implementation-assurance/SKILL.md) | Implement, certify, and improve changes with acceptance evidence, risk-based checks, explicit verification gaps, and docs sync |
| `meridian-provider-builder` | [`SKILL.md`](meridian-provider-builder/SKILL.md) | Build and extend provider integrations |
| `meridian-repo-navigation` | [`SKILL.md`](meridian-repo-navigation/SKILL.md) | Orient large-repo tasks before specialist work |
| `meridian-roadmap-strategist` | [`SKILL.md`](meridian-roadmap-strategist/SKILL.md) | Refresh roadmap, delivery-plan, and target-state docs |
| `meridian-simulated-user-panel` | [`SKILL.md`](meridian-simulated-user-panel/SKILL.md) | Run evidence-led, explicitly simulated reviews with canonical Persona Matrix panels and fail-closed release gates |
| `meridian-test-writer` | [`SKILL.md`](meridian-test-writer/SKILL.md) | Write scenario-first Meridian tests |
| `modular-desktop-mvvm` | [`SKILL.md`](modular-desktop-mvvm/SKILL.md) | Implement modular WPF MVVM workstation changes |
| `workstation-screen-composition` | [`SKILL.md`](workstation-screen-composition/SKILL.md) | Compose desktop screens from shared workstation primitives |
| `shared-component-extraction` | [`SKILL.md`](shared-component-extraction/SKILL.md) | Extract repeated desktop patterns into reusable components |
| `provider-management-workflow` | [`SKILL.md`](provider-management-workflow/SKILL.md) | Build secure provider setup, health, credential, and recovery workflows |
| `research-data-acquisition` | [`SKILL.md`](research-data-acquisition/SKILL.md) | Build research acquisition, preview, validation, and lineage workflows |
| `dense-data-grid-inspector-panel` | [`SKILL.md`](dense-data-grid-inspector-panel/SKILL.md) | Build scalable dense grids and inspector panels |
| `diagnostics-audit-timeline` | [`SKILL.md`](diagnostics-audit-timeline/SKILL.md) | Build diagnostics panels, audit timelines, and evidence trails |
| `performance-resource-review` | [`SKILL.md`](performance-resource-review/SKILL.md) | Review memory, CPU, I/O, rendering, concurrency, and lifecycle risks |
| `safe-refactoring` | [`SKILL.md`](safe-refactoring/SKILL.md) | Refactor desktop code incrementally without behavior drift |
| `desktop-test-generation` | [`SKILL.md`](desktop-test-generation/SKILL.md) | Generate focused WPF view-model, command, service, and binding tests |

## Routing Model

Pick the narrowest lane that answers the request, then hand off only when the next phase is
different work:

| Lane | Skill | Boundary |
| --- | --- | --- |
| Orient | `meridian-repo-navigation` | Route first, name owner files/docs, then exit. |
| Ideate | `meridian-brainstorm` | Generate options and tradeoffs; do not write specs. |
| Plan | `meridian-blueprint` | Turn one selected idea into a code-ready design. |
| Architecture | `meridian-code-architecture` | Check module boundaries, dependency direction, ADR/source-doc alignment, and public seams. |
| Contract governance | `meridian-contract-governance` | Trace DTO, route, provider-interface, and read-model impact across consumers. |
| Accounting posting controls | `meridian-accounting-posting-controls` | Review posting gates, approval, period locks, idempotency, double-entry, and reversal/rebook safeguards. |
| Event accounting architecture | `meridian-event-accounting-architecture` | Design event-based accounting, immutable journals, projection/replay, and evidence-backed posting controls. |
| Ledger projection replay | `meridian-ledger-projection-replay-review` | Review replay ordering, duplicate handling, projection rebuilds, versioning, drift, and report handoff. |
| Codex skill builder | `meridian-codex-skill-builder` | Create or audit Codex skill packages with scripts, evals, profiles, catalogs, and routes. |
| Implement or verify | `meridian-implementation-assurance` | Build or certify work with evidence and docs sync. |
| Review | `meridian-code-review` | Findings first; no implementation unless asked. |
| Docs | `meridian-docs` | Update docs, guidance, and indexes with current repo evidence. |
| Browser workstation | `meridian-browser-workstation` | Implement or review TypeScript/React dashboard changes in `src/Meridian.Ui/dashboard/`. |
| Test | `meridian-test-writer` | Add scenario-first tests in the right project. |
| Provider | `meridian-provider-builder` | Build provider adapters, then use assurance for rollout proof. |
| Roadmap | `meridian-roadmap-strategist` | Reconcile plans, delivery waves, and target state. |
| Cleanup | `meridian-cleanup` | Preserve behavior while improving maintainability. |
| Simulated user review | `meridian-simulated-user-panel` | Run evidence-led multi-persona critique; label simulation and hold release gates when proof is insufficient. |
| Desktop implementation | `modular-desktop-mvvm` | Implement WPF changes with MVVM, shared seams, tests, and resource guardrails. |
| Desktop composition | `workstation-screen-composition` | Shape new workspaces, tabs, panels, and command surfaces from shared primitives. |
| Component extraction | `shared-component-extraction` | Consolidate repeated controls, templates, commands, view models, and services. |
| Provider workflow | `provider-management-workflow` | Implement secure provider setup, health, credential, validation, and recovery flows. |
| Research acquisition | `research-data-acquisition` | Implement bounded research ingestion, preview, validation, lineage, and handoff flows. |
| Dense data UI | `dense-data-grid-inspector-panel` | Implement virtualized grids, row models, selection, detail tabs, and inspectors. |
| Diagnostics and audit | `diagnostics-audit-timeline` | Implement diagnostics panels, evidence trails, and audit timelines. |
| Resource review | `performance-resource-review` | Review and reduce memory, CPU, I/O, rendering, concurrency, and lifecycle risk. |
| Safe refactor | `safe-refactoring` | Preserve behavior while extracting, consolidating, and simplifying desktop code. |
| Desktop tests | `desktop-test-generation` | Add focused WPF tests for view models, commands, services, bindings, and shell routes. |

## Shared Resources

- [`_shared/project-context.md`](_shared/project-context.md) — current product framing, solution
  map, key abstractions, and review guardrails
- [`_shared/codex-execution-contract.md`](_shared/codex-execution-contract.md) — Codex-only
  execution gates for workflow disclosure, safe concurrency, narrow validation, cosmetic-churn
  avoidance, docs sync, AI tooling gates, and final response shape
- [`docs/ai/codex/quickstart.md`](../../docs/ai/codex/quickstart.md) — first-10-minutes Codex task
  routing, workflow disclosure startup, proof matrix, read budget, and dirty-worktree protocol
- [`docs/ai/codex/route-cards.md`](../../docs/ai/codex/route-cards.md) — compact subsystem cards
  for owner projects, first docs, entrypoints, and validation lanes
- [`docs/ai/codex/README.md`](../../docs/ai/codex/README.md) — Codex-specific AI docs index,
  skill validation commands, and required/advisory/maintenance tooling split
- [`../AGENTS.md`](../AGENTS.md) — Codex-specific desktop workstation implementation rules
- [`../prompts/`](../prompts) and [`../checklists/`](../checklists) — reusable desktop prompts and
  modularity, MVVM, resource, definition-of-done, and safe-refactor checklists
- [`docs/ai/agent-handoff-checklist.md`](../../docs/ai/agent-handoff-checklist.md) — multi-agent
  handoff format, context minimization, and validation handoff schema for cross-host workflows

## Maintenance Rules

- Keep each skill's `description` aligned with the current `README.md`, roadmap registry
  (`docs/roadmap/data/*.yml`), and generated roadmap views, not with older market-data-only
  phrasing or migrated status stubs.
- Every current Codex skill must reference `_shared/project-context.md` and
  `_shared/codex-execution-contract.md` so execution behavior stays consistent without duplicating
  the full contract in each skill.
- Every current Codex skill must include these decision sections: `Use When`, `Do Not Use When`,
  `Workflow`, `Handoffs`, `Validation`, and `Output Standards`.
- Every current Codex skill must include lightweight trigger and non-trigger examples so routing
  boundaries remain inspectable without running a full eval harness.
- Treat `src/Meridian.Ui/dashboard/` and `/workstation/` as active browser workstation surfaces.
  Treat `src/Meridian.Wpf/` as a paused workstation lane (`DEC-UI-LANE-004`) and preserve shared service and
  read-model ownership; use the current project context for its delivery priorities.
- For browser workstation visual or interaction checks, keep package tests as the proof baseline
  and use the Codex Browser plugin only for scoped unauthenticated local routes or file-backed
  previews that need rendered-state evidence.
- Evaluate product examples and expansion against current source, the charter, roadmap evidence,
  and the user's request. Do not copy stale wave/count snapshots into skills or treat planned,
  registered, implemented, tested, and released capabilities as interchangeable.
- Do not introduce mobile development guidance unless the roadmap or user explicitly reopens that
  lane.
- Keep `agents/openai.yaml` synchronized with the skill text so Codex UI metadata stays current.
- Mirror shared workflow changes into the corresponding Claude and GitHub agent surfaces when a
  specialist workflow is meant to stay host-consistent.
- For Codex-only implementation workflow changes, keep the edit in `.codex/skills/`, preserve
  disjoint-worker ownership, run narrow validation first, skip purposeless cosmetic churn, and keep
  code/doc evidence paired in the final response.
- Keep workflow disclosure concise and aligned to the canonical AI User Notification template:
  state phase, intent understood, current action, evidence/source, next gate, and validation intent
  without emitting full command transcripts unless requested.
- After selecting the narrowest applicable skill, include the skill selection receipt from
  `_shared/codex-execution-contract.md` in the first substantive response: selected skill or
  `none`, mode, reason, and required opening shape in the four-field `Skill Selection` block. For
  `meridian-brainstorm`, the receipt carries the detected mode and is immediately followed by the
  compact triage table.
- Treat `make ai-verify`, `make ai-arch-check`, and the CI `Validate AI contract drift` step as
  required gates for AI/tooling changes. Keep `ai-audit*`, `ai-report`, docs-drift/freshness, and
  archive/maintenance targets as advisory or reporting lanes unless a task explicitly promotes them.
- Use
  `python .codex/skills/meridian-codex-skill-builder/scripts/skill_package_audit.py --skill <skill> --summary`
  for repo-local Codex package completeness. Use `python build/scripts/docs/validate-skill-packages.py`
  for portable Agent Skills and Claude mirror packages unless that script is explicitly changed.
- For source/docs alignment, run `python build/scripts/docs/validate-doc-hashes.py --summary`.
  Refresh reviewed stale module entries with
  `python build/scripts/docs/validate-doc-hashes.py --write-module <MODULE_ID> --summary`; reserve
  broad `--write --summary` for a full accepted-baseline review.
- When source READMEs need extra context, prefer conditional sections such as plans, end-user value,
  benchmarks/performance, operational evidence, security/credentials, API/contracts, or
  migration/archive notes. Skip empty optional sections.
- Validate Codex skill drift with `python build/scripts/docs/check-codex-skills.py --summary`
  after changing repo-local Codex skills, their `agents/openai.yaml` metadata, or Codex docs.
- Validate catalog drift with `python build/scripts/docs/check-ai-inventory.py --summary` after
  changing Codex skill metadata or shared context.
- Preserve `.agents/skills/` and `.claude/skills/` as host-neutral mirrors. Update them only when
  the changed workflow is shared across hosts, not when the change is Codex-specific structure or
  execution guidance.
- Keep Codex-only package hardening in `.codex/skills/`: skill-owned evals, scripts, Codex agent profiles, route coverage, and package-audit fixtures are not mirrored into `.agents/skills/` or `.claude/skills/` unless a host-neutral package contract is explicitly introduced.

## Skill Evaluation Evidence

Standard deterministic packages share `_shared/scripts/simple_skill_eval_runner.py`; nine former
copies use the same wrapper as the other compact packages. A fixture pass proves only the declared
checks. Shape/keyword checks and mocked workflows do not measure agent quality or live integration.
The runner fails missing JSON evidence and malformed fixtures, bounds commands, and identifies live
traces as unreviewed instead of passing from a successful process exit. See
[`skill-package-checklist.md`](meridian-codex-skill-builder/references/skill-package-checklist.md)
for result codes, legacy metadata compatibility, and the distinction from specialized runners.

When changing shared validation, run its regression checks and every consuming package's fixtures:

```bash
python -m unittest tests.scripts.test_simple_skill_eval_runner tests.scripts.test_skill_package_audit
python .codex/skills/<skill>/scripts/run_evals.py --all --dry-run --summary
```

For substantive instruction changes, also use independent representative tasks and review their
observed outputs. Keep historical behavioral baselines unless comparable evidence supports a
change; report unmeasured behavior explicitly.

## Recommended Flow

1. `meridian-repo-navigation`
2. the relevant specialist skill
3. `meridian-implementation-assurance` when the change needs explicit validation
