# AI Tooling And Validation Index

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-06-02

Use this index when an AI task needs a script, validator, generator, or maintenance lane. It is the
shared discoverability surface for Codex, Claude, Copilot, MCP clients, and local automation runs.

Load this page after `docs/ai/assistant-workflow-contract.md` when the task involves AI guidance,
agent orchestration, prompt routing, repository navigation artifacts, or AI-maintenance scripts.

## Fast Selection

| Need | Start here | Typical proof lane |
| --- | --- | --- |
| Validate Codex memory index, entries, task routing, and stale review dates | `build/scripts/docs/check-codex-memory.py` | `python build/scripts/docs/check-codex-memory.py --summary` |
| Inventory AI surfaces or catch missing indexes | `build/scripts/docs/check-ai-inventory.py` | `python build/scripts/docs/check-ai-inventory.py --summary` |
| Validate portable skill manifests and bundled resource directories | `build/scripts/docs/validate-skill-packages.py` | `python build/scripts/docs/validate-skill-packages.py` |
| Validate Codex skill metadata and docs links | `build/scripts/docs/check-codex-skills.py` | `python build/scripts/docs/check-codex-skills.py --summary` |
| Validate shared handoff/parallel guidance | `build/scripts/docs/check-ai-handoff.py` | `python build/scripts/docs/check-ai-handoff.py --strict` |
| Validate shared policy mirrors | `build/scripts/docs/check-ai-contract-drift.py` | `python build/scripts/docs/check-ai-contract-drift.py --canonical docs/ai/contract-policy.json --mirror docs/ai/copilot/contract-policy.mirror.json --mirror docs/ai/claude/contract-policy.mirror.json` |
| Route a prompt into lane, mode, and validation floor | `build/scripts/docs/prompt-route-linter.py` | `python build/scripts/docs/prompt-route-linter.py --summary` |
| Emit a compact handoff packet from route evidence | `build/scripts/docs/handoff-packet-generator.py` | `python build/scripts/docs/handoff-packet-generator.py --summary --route-json docs/status/prompt-route-lint-report.json` |
| Check handoff packet schema and validation floor | `build/scripts/docs/check-handoff-packet-schema.py`, `build/scripts/docs/check-validation-floor.py`, `build/scripts/docs/check-mode-escalation.py` | Run the matching `docs/status/*` checks after route or handoff changes |
| Refresh repo-navigation artifacts | `build/scripts/docs/generate-ai-navigation.py` | `python build/scripts/docs/generate-ai-navigation.py --json-output docs/ai/generated/repo-navigation.json --markdown-output docs/ai/generated/repo-navigation.md --recent-changes-output docs/ai/generated/recent-changes.md --summary` |
| Validate only AI-doc lifecycle metadata without repo-wide docs noise | `build/scripts/docs/validate-docs-structure.py` | `python build/scripts/docs/validate-docs-structure.py --top-level ai --summary` |
| Run local .NET tests without parallel-output collisions | `build/python/cli/buildctl.py test` | `python build/python/cli/buildctl.py test --project <project> --filter "<filter>" --queue`; prints errors and failed tests, [full output in `.ai/build-logs/`](../../development/build-observability.md#what-build-and-test-print) |
| Find database-gated tests a change needs, and whether a focused run skipped them | `build/python/cli/buildctl.py gated-tests` | `python build/python/cli/buildctl.py gated-tests --base origin/main`; see [local dev tools](../../development/local-dev-tools.md#database-gated-tests-gated-tests) |
| See which projects, WPF files, browser mirrors and financial review lanes name a changed or removed type | `build/python/cli/buildctl.py impact` | `python build/python/cli/buildctl.py impact --base origin/main`; see [local dev tools](../../development/local-dev-tools.md#who-names-what-you-changed-impact) |
| Run only the test classes that name a changed type first (fast feedback, not proof) | `build/python/cli/buildctl.py first-ring` | `python build/python/cli/buildctl.py first-ring --from-git --explain`; see [local dev tools](../../development/local-dev-tools.md#tests-that-name-your-change-first-ring) |
| Turn a red Meridian CI run into its failing tests and focused rerun commands | `build/python/cli/buildctl.py ci-failures` | `python build/python/cli/buildctl.py ci-failures --pr <n> [--compare] [--run-local] [--find-prs]`; `--compare` says whether `main` or other branches fail the same way; see [local dev tools](../../development/local-dev-tools.md#failing-tests-of-a-red-ci-run-ci-failures) |
| Find breaks, including stale generated files, that exist only once a branch is merged with `main` | `build/python/cli/buildctl.py push-readiness --merge-preview` | `git fetch origin main`, then `python build/python/cli/buildctl.py push-readiness --merge-preview`; see [git hooks](../../development/git-hooks.md) |
| Check or restore a reproducible development profile | `build/python/cli/buildctl.py environment` | See [browser development setup](../../engineering/web-development.md#install-and-choose-a-mode) |
| Measure local validation feedback, queue time, and explicit task retries | `build/python/cli/buildctl.py validation-metrics` | See [local feedback measurements](../../development/build-observability.md#local-feedback-latency-and-observed-retries) |
| Run tests on GitHub when local capacity blocks proof | `.github/workflows/targeted-test.yml` | `gh workflow run targeted-test.yml --ref <branch> -f mode=dotnet-filtered -f dotnet_project=<project> -f dotnet_filter="<filter>"` |
| Apply deterministic scoped text edits | `build/scripts/ai/ai-edit-tool.py` | Preview with `plan`, then apply the saved plan |
| Build token-capped orientation packs | `build/scripts/ai/context-budget.py` | `python build/scripts/ai/context-budget.py --task "<task>" --target-file <path> --summary` |
| Assemble hash-bound task context and check freshness | `build/scripts/ai/task-context.py` | See [task context and throughput pilot](throughput-pilot.md) |
| Describe a task by observable outcomes and explicit ownership | `build/scripts/ai/task-context.py --brief-file <json>` | See [task briefs](throughput-pilot.md#describe-the-observable-outcome) |
| Recommend focused checks from changed files and project dependencies | `build/python/cli/buildctl.py recommend-validation` | See [focused validation](throughput-pilot.md#recommend-focused-validation) |
| Synchronize shared project guidance (preserving host-specific sections) and the `.agents/skills/` mirror | `build/scripts/ai/generate-guidance.py` | `python build/scripts/ai/generate-guidance.py --check --summary` |
| Diagnose browser launcher prerequisites and port conflicts without starting services | `scripts/dev/web-dev.mjs --doctor` | `npm run dev:doctor` or `npm run dev:fixtures -- --doctor` |
| Record task events and compare matched pilot trials | `build/scripts/ai/throughput-metrics.py` | See [metric definitions and pilot procedure](throughput-pilot.md) |
| Generate read-only Promptfoo eval artifacts | `build/scripts/ai/promptfoo-adapter.py` | `python build/scripts/ai/promptfoo-adapter.py --eval-id 1 --summary` |
| Run broader AI maintenance audits | `build/scripts/ai-repo-updater.py`, `make/ai.mk`, `scripts/ai/*.sh` | Pick the narrowest `audit`, `verify`, or maintenance lane |
| Run Codex-specific desktop quality scans | `tools/codex/*.ps1` | Use the nearest focused PowerShell tool, then report exact command/results |

## Minimal-Discovery Selection Flow

Use this flow before adding a tool or running a broad script batch:

1. Read [`../ai-systems-inventory.md`](../ai-systems-inventory.md) and identify which AI systems/surfaces your task touches.
2. Choose the smallest command set from the Fast Selection table that matches that surface.
3. If a required validator is unavailable, record that gate as `not-run` or blocked in the handoff
   packet. A narrower check may provide diagnostic evidence, but it does not replace the required gate.
4. Re-run only commands whose prerequisites changed after the edit (for example, no need to rerun inventory on a pure command-path update).

This keeps token and runner usage proportional to evidence gained: minimal first, then expand only when required by failure gates.

## Tool Families

### Inventory And Catalog Drift

Use these before claiming an AI surface is current:

- `build/scripts/docs/check-codex-memory.py`
  - Validates `.codex/memory/index.yml`, indexed Markdown entry metadata, source references,
    stale review dates, disabled tiers, unindexed files, task descriptors, goal inventories,
    negative routing guards, and selective routing by goal, task, path, tag, skill, intent, or
    branch.
- `build/scripts/docs/check-ai-inventory.py`
  - Inventories root assistant shims, Codex/Claude/Copilot surfaces, prompts, tools, and optional
    IDE entrypoints.
- `build/scripts/docs/check-codex-skills.py`
  - Validates Codex skill structure, metadata, and linked docs.
- `build/scripts/docs/validate-skill-packages.py`
  - Checks portable skill packages mirrored for non-Codex hosts.

### Orchestration, Handoff, And Routing

Use these for multi-agent, parallel, or route-aware work:

- `build/scripts/docs/check-ai-handoff.py`
  - Verifies handoff and manifest guidance. Use `--strict` for shared AI-doc changes.
- `build/scripts/docs/prompt-route-linter.py`
  - Maps prompt intent to lane, skill, mode, validation floor, telemetry, and escalation triggers.
- `build/scripts/docs/handoff-packet-generator.py`
  - Emits `docs/status/ai-handoff-packet.json` from route evidence.
- `build/scripts/docs/check-handoff-packet-schema.py`
  - Verifies the emitted handoff packet schema.
- `build/scripts/docs/check-validation-floor.py`
  - Confirms the route's required validation floor was satisfied.
- `build/scripts/docs/check-mode-escalation.py`
  - Flags mode/context mismatches between route evidence and executed work.
- `build/scripts/docs/check-ai-routing-parity.py`
  - Confirms route and handoff rules stay aligned.

### Navigation And Generated AI Artifacts

- `build/scripts/docs/generate-ai-navigation.py`
  - Regenerates `docs/ai/generated/repo-navigation.json`,
    `docs/ai/generated/repo-navigation.md`, and `docs/ai/generated/recent-changes.md`.
- `build/scripts/docs/check-ai-navigation-freshness.py`
  - Detects stale navigation artifacts.
- `build/scripts/docs/repair-links.py`
  - Fast docs-link hygiene after AI-doc changes.
- `build/scripts/docs/validate-docs-structure.py`
  - Detects documentation tree drift for active lanes.
  - Use `--top-level ai` for narrow AI-doc lifecycle checks when repo-wide migration warnings are not relevant to the current batch.

### Scoped Edit And Maintenance Helpers

- `build/python/cli/buildctl.py test`
  - Contention-aware local .NET validation runner for agents and Make targets.
  - Serializes local validation with `.ai/locks/validation.lock`, detects active repo-owned
    build/test/compiler processes, builds once before testing by default, and uses isolated
    `artifacts/bin/<run-id>` plus `artifacts/obj/<run-id>` outputs.
  - Explicit `--no-build` reuses compatible outputs without restore or compilation. The runner
    owns `VSTestNoBuild`; see [output reuse](../../engineering/README.md) for selection rules.
  - Writes run evidence under `.ai/validation-runs/` and test results under `.ai/test-results/`.
  - Use `--queue` when another validation run is expected to finish soon; use `--allow-concurrent`
    only after confirming overlap is intentional.

- `.github/workflows/targeted-test.yml`
  - Manual GitHub-hosted proof lane for constrained local machines.
  - Select a whitelisted `mode`; for .NET slices, use `mode=dotnet-filtered` with `dotnet_project`
    under `tests/` and `dotnet_filter` with the failing class, method, trait, or fully qualified
    name slice. Negative-only filters are left to normal CI because they do not identify the failing
    slice.
  - Inputs are constrained to curated validation modes, repo-relative test project paths, normal
    `dotnet test --filter` expressions, and WPF route choices, not arbitrary shell commands.

- `build/scripts/ai/ai-edit-tool.py`
  - Preview-first text rewrite tool for deterministic, reviewable repository edits.
- `build/scripts/ai/context-budget.py`
  - Generates subsystem-aware, token-capped context packs from task text and touched files.
- `build/scripts/ai/promptfoo-adapter.py`
  - Converts selected canonical skill `evals.json` cases into a read-only Promptfoo
    `promptfooconfig.yaml`, `trace_output_provider.py`, `trace_outputs.json`, and
    `adapter_result.json` under `artifacts/ai/promptfoo/`.
  - Keeps `.codex/skills/*/scripts/run_evals.py` as the canonical harness. Use `--run` only after
    trace outputs exist for every selected case; the default mode never executes live Codex.
- `build/scripts/ai-repo-updater.py`
  - Broader repository audit and maintenance helper.
- `build/scripts/docs/check-codex-memory.py --write-stub`
  - Creates a reviewed memory-entry stub and index entry; repo-tier stubs require source
    references and refuse existing or out-of-root paths.
- `build/scripts/docs/check-codex-memory.py --task .codex/memory/tasks/example.yml --explain`
  - Shows selected and skipped memory decisions for a scoped Codex task descriptor.
- `build/scripts/docs/check-codex-memory.py --goal .codex/memory/goals/example.yml --explain`
  - Shows goal progress inventory plus routing through the goal's active task descriptor.
- `build/scripts/docs/check-codex-memory.py --task .codex/memory/tasks/example.yml --receipt`
  - Prints the user-facing reference/dereference receipt: loaded memory IDs, skipped memory IDs,
    match reasons, stale warnings, and active task or goal context.
- `build/scripts/docs/check-codex-memory.py --json-output <path>`
  - Emits selected entries, routing decisions, the same memory receipt, task-scope conflicts, stale
    warnings, and validation findings for downstream inspection.
- `build/scripts/docs/check-codex-memory.py --goal <file> --record-goal-progress <id>`
  - Creates or updates one long-goal progress item with explicit status, summary, evidence refs,
    and optional next actions or open questions. The command validates the updated inventory before
    writing and prints a compact memory-update notice.
- `build/scripts/docs/check-codex-memory.py --promote-session`
  - Reviews session-to-task, session-to-branch, or session-to-repo promotion. It is dry-run unless
    `--apply` is passed; repo promotion requires source references.
- `scripts/ai/setup.sh`, `scripts/ai/setup-ai-agent.sh`
  - Local AI environment/bootstrap helpers.
- `scripts/ai/maintenance-light.sh`, `scripts/ai/maintenance-full.sh`
  - Light/full maintenance wrappers.
- `scripts/ai/route-maintenance.sh`
  - Route-maintenance helper lane.
- `make/ai.mk`
  - Canonical make wrappers for common AI audit, maintenance, docs-map, and skill checks.

### Codex-Focused PowerShell Tools

Use only when the task is Codex-specific and the narrower docs validators are not enough:

- `tools/codex/run-codex-quality-suite.ps1`
- `tools/codex/architecture-scan.ps1`
- `tools/codex/component-inventory.ps1`
- `tools/codex/desktop-workspace-generator.ps1`
- `tools/codex/mvvm-compliance-check.ps1`
- `tools/codex/refactor-plan-generator.ps1`
- `tools/codex/resource-review.ps1`
- `tools/codex/shared-pattern-suggest.ps1`

## Token And Cost Discipline

- Start with the smallest validator that proves the change; do not default to full maintenance runs.
- Prefer generated summaries, packet artifacts, and inventories over pasting raw logs into prompts.
- Reuse route artifacts and handoff packets instead of re-scanning the same AI docs in a new lane.
- Record inspected files, validation reuse, and rerun triggers in the handoff packet or manifest so
  the next lane does not repeat discovery.
- Use `ai-edit-tool.py plan` before broad text rewrites to keep prompt size, file count, and edit
  count explicit.

## Safe Usage Rules

- Do not hand-edit generated outputs under `docs/ai/generated/`; regenerate them.
- Prefer `--summary` and artifact outputs over verbose console dumps.
- Treat `make ai-maintenance-full`, `make ai-verify`, and broader audits as expanded-cost lanes:
  run them only when the touched surfaces justify the wider proof.
- Keep host-specific docs aligned with the shared contract when a tool or validation lane changes.

## Related Resources

- [`../README.md`](../README.md)
- [`../assistant-workflow-contract.md`](../assistant-workflow-contract.md)
- [`../agent-handoff-checklist.md`](../agent-handoff-checklist.md)
- [`../parallel-task-manifest-template.md`](../parallel-task-manifest-template.md)
- [`../work-modes.md`](../work-modes.md)
- [`../ai-systems-inventory.md`](../ai-systems-inventory.md)
- [`../codex/quickstart.md`](../codex/quickstart.md)
