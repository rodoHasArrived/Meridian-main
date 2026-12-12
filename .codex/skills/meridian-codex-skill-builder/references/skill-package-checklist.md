# Codex Skill Package Checklist

Use this checklist when creating or auditing Meridian repo-local Codex skills.

## Required Surfaces

- `.codex/skills/<skill>/SKILL.md` with `name` and `description` frontmatter only.
- `agents/openai.yaml` with `display_name`, `short_description`, and a `default_prompt` that names
  `$<skill>`.
- Required sections: `Use When`, `Do Not Use When`, `Workflow`, `Handoffs`, `Validation`, and
  `Output Standards`.
- Trigger and non-trigger examples.
- Links to `../_shared/project-context.md` and `../_shared/codex-execution-contract.md`.
- Skill-owned `scripts/`, `references/`, and `evals/` when the workflow has deterministic checks or
  reusable detail.
- `.codex/agents/<skill>.toml` plus `.codex/config.toml` registration when the skill should be a
  specialist profile.
- `.codex/skills/README.md`, `docs/ai/codex/README.md`, `docs/ai/skills/README.md`, and
  `docs/ai/codex/prompt-route-rules.json` entries when discovery changes.

## Eval Policy

- Deterministic dry-run fixtures are the default proof lane.
- Live `codex exec` runs must be opt-in with `--live-run` and should warn that they require an
  isolated worktree or scratch clone.
- Keep eval assertions tied to visible outputs such as JSON fields, script exit codes, catalog
  entries, or route matches.
- Use standard shared-runner wrappers for deterministic packages; preserve specialized runners
  where their evidence contract differs. Include at least one negative control for a material
  failure mode rather than testing only that expected words appear.
- The package audit parses fixture JSON, verifies nonempty/unique case IDs, explicit exit codes,
  supported expectation types, declared skill identity and baseline references, and checks Python
  syntax. Legacy files without `skill_name` retain identity from their owning directory. It does
  not execute commands, verify external links, or prove that assertion content is useful.
- Record fixture results as `deterministic-fixture` with behavior `not-evaluated`. Existing accepted
  statuses are fixture regression expectations, not measured demand or model-quality scores.
- For instruction changes, forward-test the actual skill with a fresh agent and raw task inputs.
  Keep expected answers and the author's diagnosis out of its prompt. Record the criteria checked
  and any gaps; a few successful scenarios do not establish an aggregate performance gain.

## Shared Runner Results

| Exit | Meaning | Follow-up |
| --- | --- | --- |
| `0` | Selected deterministic fixtures met their assertions and baseline expectations | Report the fixture scope; do not infer behavior beyond it. |
| `1` | A command, assertion, trace, or fixture regression failed | Inspect the concrete failure; repair behavior without weakening the expectation. |
| `2` | Invalid input, malformed fixture/baseline, unknown case, or unsupported mode | Repair the package/input before evaluating it. |
| `3` | Live trace collected but behavioral assertions remain unreviewed | Review the task output, commands, and artifacts; no automatic baseline promotion. |

The shared runner uses a 120-second per-command timeout by default; set `--timeout-seconds` when a
fixture needs a justified different limit. Blueprint and roadmap packages retain their disabled
live mode. Specialized assurance and simulated-panel runners keep their own documented contracts.

## Output Checks

- Report package coverage by surface, not just files changed.
- Distinguish Codex-only updates from mirrored host-neutral skill behavior.
- Run the package audit, owning skill evals, Codex skill check, AI inventory check, and route linter.
