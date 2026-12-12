---
name: meridian-codex-skill-builder
description: Create, audit, package, and validate Meridian repo-local Codex skills with SKILL.md guidance, OpenAI metadata, deterministic scripts, eval fixtures, Codex agent profiles, catalog entries, and prompt-route coverage. Use when Codex is adding or improving Meridian Codex skills, eval rubrics, skill-owned scripts, or skill discovery.
---

# Meridian Codex Skill Builder

Build Codex-only Meridian skills as validated packages, not loose prompt files.

Read `../_shared/project-context.md` and `../_shared/codex-execution-contract.md` before changing
skills, agent profiles, route rules, or Codex catalogs. Read `references/skill-package-checklist.md`
before creating a new skill or changing eval/script packaging.

## Use When

Use this skill when adding, auditing, or improving repo-local Codex skills under `.codex/skills/`,
their `agents/openai.yaml` metadata, deterministic scripts, eval fixtures, Codex agent profiles,
catalog entries, or prompt-route rules.

Trigger examples:

- "Use $meridian-codex-skill-builder to add a full Codex skill with scripts and evals."
- "Audit this skill package for missing metadata, route coverage, and dry-run evals."
- "Add a skill-owned helper script and update the eval baseline."

## Do Not Use When

Use the system `$skill-creator` instructions for generic skill-format rules. Use
`meridian-implementation-assurance` when the work is broader implementation certification, and
`meridian-docs` when the only deliverable is documentation wording.

Non-trigger examples:

- "Explain how Agent Skills work in general."
- "Certify this provider implementation."
- "Fix a typo in one Codex README."

## Workflow

1. Record the inspected revision and requested outcome. Confirm whether the target is a repository
   package or a personally installed skill; use the host's `skill-creator` workflow for personal
   installation. For repo work, identify Codex-only versus shared behavior before editing.
2. Run the system `skill-creator` initializer for new skills, then replace placeholders.
3. Add `SKILL.md`, `agents/openai.yaml`, skill-owned `references/`, deterministic `scripts/`, and `evals/`.
4. Add or update `.codex/agents/<skill>.toml`, `.codex/config.toml`, `.codex/skills/README.md`,
   `docs/ai/codex/README.md`, `docs/ai/skills/README.md`, and prompt-route rules when discovery changes.
5. Capture a concrete weakness before changing instructions: a failed task, stale source reference,
   unsafe example, contradictory handoff, or a negative fixture incorrectly accepted by a helper.
   Keep existing names and reusable resources; do not add new packages or rules for cosmetic symmetry.
6. Update canonical `.claude/skills/` files for shared behavior, then run
   `python build/scripts/ai/generate-guidance.py --write`. Keep Codex-only helpers/evals in `.codex/`.
   Align thin agent guidance when it repeats the changed rule; do not hand-edit `.agents/` mirrors.
7. Run the package audit, affected helper regressions, and owning skill evals. For a shared helper,
   run every package that consumes it and preserve any intentionally unsupported modes.
8. Forward-test changed instructions on representative tasks with a fresh agent where available.
   Give the task and raw inputs, not the expected answer or diagnosis. Review the response against
   observable criteria; preserve historical behavioral scores unless comparable evidence supports
   promotion. Finish with explicit validation scope and remaining gaps.

## Handoffs

- Hand off to `meridian-implementation-assurance` for final rollout evidence.
- Hand off to `meridian-docs` when catalog/index wording becomes the main deliverable.
- Hand off to the owning specialist skill when the package audit finds domain-specific content gaps.

## Validation

- Run `python .codex/skills/meridian-codex-skill-builder/scripts/skill_package_audit.py --skill <skill> --summary`.
- Run `python .codex/skills/meridian-codex-skill-builder/scripts/run_evals.py --all --dry-run --summary`.
- Run `python build/scripts/docs/check-codex-skills.py --summary`.
- Run `python build/scripts/docs/check-ai-inventory.py --summary`.
- Run `python build/scripts/docs/prompt-route-linter.py --summary` when route rules change.
- For shared runner or package-audit changes, run
  `python -m unittest tests.scripts.test_simple_skill_eval_runner tests.scripts.test_skill_package_audit`.

## Evaluation Evidence

- A package audit proves declared package/fixture consistency; it does not execute the task.
- A deterministic fixture proves only its explicit assertions. Text/shape checks cannot establish
  financial correctness, useful recommendations, or actual skill selection.
- Use the shared `../_shared/scripts/simple_skill_eval_runner.py` for standard deterministic JSON
  fixtures instead of copying its implementation. Declare an expected exit code and meaningful
  assertions; pair positive cases with realistic negative controls. Do not generate the expected
  output using the code under test.
- Treat missing output, malformed JSON, wrong types, missing paths, empty suites, duplicate IDs,
  launch failures, and timeouts as failed or invalid evidence. Keep literal JSON command arguments
  intact. Use `--timeout-seconds` to bound expensive fixtures deliberately.
- A successful live process collects a trace; it is not a behavioral pass. The shared runner marks
  completed live traces `unreviewed` and exits 3 until a separate assertion/evidence review. It does
  not compare those traces with deterministic fixture baselines. See the checklist for exit codes.

## Automation Scripts

- `scripts/skill_package_audit.py` checks package surfaces, fixture/baseline content, Python syntax,
  profile/catalog/route references; it does not execute bundled commands or promote baselines.
- `scripts/run_evals.py` runs deterministic package-audit fixtures by default and only runs live
  Codex traces with `--live-run`.
- `scripts/score_eval.py` scores skill-builder work for package structure, eval quality, script
  quality, catalog/route coverage, and traceability.

## Output Standards

- Report package surfaces changed: skill, scripts, evals, profile, config, catalogs, and routes.
- Distinguish Codex-only changes from host-neutral mirrored changes.
- Include the package audit, dry-run evals, Codex skill checker, AI inventory checker, route linter,
  and residual package risks.
- Distinguish fixture results, observed scenario behavior, unreviewed traces, and unavailable proof.
  Report what changed and why it helps without presenting structural scores as model performance.
