---
name: meridian-brainstorm
description: Generate high-value ideas for Meridian features, UX improvements, architecture changes, onboarding, growth, or technical debt. Use when the user asks to brainstorm, wants ideas, explores what to build next, describes a pain point or persona, compares Meridian to competitors, or asks for quick wins, product bets, refactoring directions, or browser workstation opportunities.
---

# Meridian Brainstorm

Generate ideas that feel native to Meridian's current platform and product direction, not generic trading-app feature lists.

Read `../_shared/project-context.md` and `../_shared/codex-execution-contract.md` before proposing
implementation hooks or naming concrete abstractions. Read `references/competitive-landscape.md`
when the user asks for differentiation, market positioning, or competitor-informed ideas.

## Use When

Use this skill when the user wants Meridian-native ideas, options, quick wins, product bets, UX
improvements, architecture directions, or persona-informed opportunity generation.

Trigger examples:

- "Brainstorm improvements to the reconciliation break queue."
- "What should we build next in the browser workstation?"
- "Give me quick wins for operator trust."
- "What's already built that we could just wire up?"

## Do Not Use When

Use `meridian-blueprint` after one idea is selected, `meridian-roadmap-strategist` for committed
delivery sequencing, and `meridian-code-review` for bug-risk assessment of an actual change.

Non-trigger examples:

- "Write the technical design for idea #2."
- "Update the roadmap document."
- "Review this diff for regressions."

## Workflow

1. Detect the mode: open exploration, problem-focused, activation, role-focused, quick wins, architecture, evidence and governance, adoption, UX, or technical debt.
2. State the detected mode in the skill selection receipt.
3. Start the brainstorm body with a compact summary table so the user can triage quickly. Use grouped audience codes: OPS, ACCT, INV, GOV, EXEC, STAKE, ADMIN (roles in `docs/product/meridian-design-document.md` §4.2).
4. Record the inspected revision and relevant source/PR evidence, then write ideas as short narratives connecting the user problem, Meridian anchor points, implementation shape, and tradeoffs. Label proposed, partially implemented, and verified capabilities separately.
5. End with synthesis: highest-leverage idea, enabling bets, roadmap fit, and suggested sequencing.

## Handoffs

- Hand off to `meridian-blueprint` when the user selects one idea for implementation design.
- Hand off to `meridian-roadmap-strategist` when ideas need sequencing into roadmap waves.
- Hand off to `meridian-simulated-user-panel` when ideas need persona critique before selection.

## Validation

- Ground ideas in current repo capabilities and known product direction before proposing new surfaces.
- Take recorded roadmap status from `docs/roadmap/data/*.yml` and its generated views; take product framing from `docs/product/meridian-design-document.md`. Verify implementation claims against current source, consumers, and test evidence. A registry status is not runtime proof; disclose conflicts and inaccessible evidence.
- Search or read relevant docs only as far as needed to avoid stale or generic suggestions.
- Do not claim delivery status or implementation completeness from brainstorming output; a capability that exists in source is not therefore on the live operator path.
- Check current overlapping PRs before recommending implementation when access is available. Date external competitive claims and verify them from primary sources; treat bundled competitor notes as research prompts.

## Automation Scripts

- `scripts/brainstorm_output_check.py` validates that brainstorm responses start with the skill
  selection receipt and a populated compact idea triage table. This is an output-shape check,
  not evidence of idea quality, factual accuracy, or model behavior.
- `scripts/run_evals.py` runs deterministic output-shape eval fixtures by default and only runs live
  Codex traces with `--live-run`.
- `scripts/score_eval.py` scores brainstorm outputs for receipt/mode, triage, Meridian grounding,
  tradeoff clarity, and handoff quality.

## Idea Standards

Every strong idea should include:

- The anchor: what existing Meridian capability or abstraction it extends or wires up
- The operator moment: what the operator sees, clicks, resolves, or approves, and in which workspace
- The implementation shape: enough detail to scope follow-up work
- The evidence and governance impact: what proof it creates or exposes, what it blocks when absent, what approval it requires
- Honest tradeoffs: complexity, migration cost, or prerequisites
- Audience and effort: who benefits and roughly how big the work is

For ranked opportunities, assess problem frequency and financial/operational severity, existing
alternatives and switching costs, data coverage, external-provider dependencies, maintenance burden,
fit with existing architecture, and a synthetic scenario that would demonstrate value. Reject an
idea without a credible user problem or implementation path; novelty alone earns no priority.

When scoring is useful or requested, declare the scale and weights, apply them consistently, and
explain the high-ranked scores and uncertainty. Treat scores as prioritization judgments, never
validated demand. Distinguish an observed problem from a hypothesized one; specify the smallest
experiment or user evidence that could change the ranking. Keep a short request short rather than
requiring a full portfolio or scorecard.

## Output Shape

```md
**Skill Selection**
- Skill: `meridian-brainstorm`
- Mode: `<detected mode>`
- Reason: <why this is ideation>
- Required Opening: compact triage table first

## Ideas at a Glance
| # | Idea | Effort | Audience | Impact | Depends On |

## Idea 1
...

## Synthesis
...
```

## Meridian-Specific Guidance

- Meridian is the operating system for a principal-run investment office (charter Section 0.12). Rank
  ideas by the four W15 outcomes and name the later stage of any idea that serves only a family
  office or outside investors.
- Meridian produces proven numbers: every figure carries a reconstructable chain from source evidence
  through validation, reconciliation, ledger impact, approval, report usage, and delivery. Favor
  ideas that shorten, strengthen, or expose that chain along the operator spine
  (`Import → Validate → Reconcile → Investigate → Approve → Report`).
- Compare activation and expansion by user value and verified prerequisites. Trace a dormant
  capability to its intended caller before calling it a quick win; incomplete economics, data,
  persistence, or authority can make wiring substantial work. Use the current charter's activation
  guidance without treating prior baselines as development ceilings.
- For UI-facing ideas, start from the browser workstation in `src/Meridian.Ui/dashboard/`. The WPF
  desktop in `src/Meridian.Wpf/` is paused; both consume the shared
  `Meridian.Ui.Services` / `Meridian.Ui.Shared` / `Meridian.Contracts` seam and neither may fork
  product state. Describe screen hierarchy and operator flow, not just backend plumbing.
- For workstation-related ideas, map them to the seven visible operator workspaces: Trading,
  Portfolio, Accounting, Reporting, Strategy, Data, or Settings. Never propose an eighth root.
- For refactoring ideas, reference real seams such as `EventPipeline`, `IStorageSink`,
  `BindableBase`, `WorkstationEndpoints`, provider contracts, or orchestration services.
- For competitive questions, focus on patterns Meridian can adapt naturally rather than
  cargo-culting product surfaces. Read `references/competitive-landscape.md` first.
- Respect truth discipline: simulated data stays loudly labeled, unsupported persistence fails
  closed, and missing evidence renders as `review-required` or `blocked`. Never propose a feature
  that makes unwired capability look finished.
- Respect governed autonomy: AI may extract, match, summarize, detect, and draft, but never bypass
  operator approval, retained evidence, ledger controls, period locks, segregation of duties,
  report release checks, or payment controls.
- Check current scope and reopening criteria in `docs/product/deferred-expansion-boundaries.md`
  against the charter, roadmap, and explicit user direction. Explain required evidence and authority
  for a proposed expansion; an idea or scope expansion does not authorize live activation.
- Exclude mobile app ideas unless the user or roadmap explicitly asks to reopen mobile product
  development.

## Avoid

- Generic feature dumps with no Meridian anchor
- Ideas that require replacing the whole platform
- Backend-only proposals that never explain the user-facing value
- Repeating the same persona or same effort tier across the entire output unless the request demands it

## Output Standards

- Lead with the skill selection receipt, then a compact idea table for triage.
- For each idea, include user value, Meridian anchor, likely implementation shape, tradeoffs, audience, and effort.
- End with the strongest recommendation and the next skill or artifact that should follow.
