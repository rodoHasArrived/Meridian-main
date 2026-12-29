---
name: meridian-wpf-workstation
description: Implement and test Meridian WPF desktop workstation changes in src/Meridian.Wpf with MVVM boundaries, shared contracts, and web-UI parity. Use for desktop screens, view models, commands, shell navigation, workspace composition, XAML bindings, WPF parity gaps against the browser workstation (W8-WPF-PARITY-001), or tests in tests/Meridian.Wpf.Tests.
license: See repository LICENSE
compatibility: >
  Portable Agent Skill package for Agent Skills-compatible hosts focused on Meridian's WPF desktop
  workstation lane. Full WPF builds need Windows targeting; WPF tests run on Windows.
metadata:
  owner: meridian-ai
  version: "1.0"
  spec: open-agent-skills-v1
---

# Meridian WPF Workstation

Use this skill when work is centered on the WPF desktop workstation in `src/Meridian.Wpf/` or its
tests in `tests/Meridian.Wpf.Tests/`. The WPF lane is paused
(`DEC-UI-LANE-004`): fix breakage, security issues and shared-contract changes, and keep its tests
passing. Add new screens or parity work only when the user asks for it directly or
`W8-WPF-PARITY-001` has resumed; say so before starting.

Read in order:
1. `../_shared/project-context.md`
2. `../../../docs/engineering/plans/wpf-web-ui-alignment-plan.md` (parity status per browser change)
3. `../../../docs/ai/generated/repo-navigation.md` (route `wpf-workflow`)
4. `../../../docs/development/desktop-testing-guide.md` when adding or running desktop tests

This is the Claude-side counterpart to two Codex skills, `modular-desktop-mvvm` and
`desktop-test-generation` under `.codex/skills/`. It carries their host-neutral workflow; their evals
and check scripts stay Codex-only.

## Use When

- Adding or changing a desktop screen, view model, command, service, or shell route.
- Porting a browser workstation change to WPF, or closing a gap listed in the alignment plan.
- Moving logic out of XAML or code-behind into view models or services.
- Writing or repairing tests for view models, commands, services, bindings, or shell routes.

## Do Not Use When

- The change is only in the browser dashboard: use `meridian-browser-workstation`.
- The task is a design document or spike with no implementation: use `meridian-blueprint`.
- The task is review only: use `meridian-code-review`.
- Tests span non-desktop projects: use `meridian-test-writer`.

## Parity Rules

- Shared seam first. Before composing WPF presentation, find the shared read model, contract, or
  workstation endpoint in `src/Meridian.Ui.Services/`, `src/Meridian.Ui.Shared/`, or
  `src/Meridian.Contracts/`. If the browser already reads one, WPF reads the same one.
- No desktop-local product state. Triage, assignments, approvals, comparisons, counts, and KPI
  definitions come from the shared services the browser uses, never a WPF-only copy.
- Use the server's figures. Variance percentages, period comparisons, and provider-health counts are
  computed once in shared code; WPF displays them and does not recompute them.
- Keep top-level navigation to `Trading`, `Portfolio`, `Accounting`, `Reporting`, `Strategy`,
  `Data`, and `Settings`. Do not add mobile-specific surfaces.
- When a parity item lands, update its row in `docs/engineering/plans/wpf-web-ui-alignment-plan.md`
  with what was ported, where, and how it was validated. Do not mark an item ported on build
  success alone.

## MVVM Rules

- Keep XAML declarative. Labels, disabled reasons, validation, and progress belong in view models;
  workflow orchestration belongs in services.
- No business logic in code-behind event handlers.
- Async commands need cancellation, a duplicate-execution guard, progress, and a recovery state.
- Reuse existing controls, styles, and view-model sections before adding screen-specific ones.
- Preserve routes, automation IDs, public contracts, and operator copy unless the change is meant to
  alter them.
- Use virtualization or paging for large collections, avoid blocking calls on the UI thread, and
  dispose subscriptions when a workspace closes.

## Workflow

1. Find the parity row or request, and the nearest view, view model, service, shell registration,
   shared control, and test.
2. Identify the shared seam (see Parity Rules). If none exists, add it in the shared project first,
   with its own tests, rather than in `src/Meridian.Wpf/`.
3. Make the smallest view-model and service change that consumes the seam; keep XAML thin.
4. Add or update focused tests: view-model state, command can-execute, busy, cancel, failure and
   recovery, and binding smoke tests only where an important binding changed.
5. Validate (below), then update the alignment plan row and summarize.

## Testing

- Prefer view-model and service tests that do not launch the UI.
- Cover success and at least one failure or recovery path; include cancellation for long work.
- No live providers, real credentials, network, sleeps, or wall-clock assertions.
- Shared seams consumed by both clients get tests in their own project (for example
  `tests/Meridian.Ui.Tests`), not only in WPF tests.

## Validation

- On Windows, run the narrowest WPF test filter:
  `dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj --filter "<focused filter>" /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true`
- `pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/dev/validate-wpf-dev.ps1` for the desktop
  dev loop, and `pwsh ./tools/codex/mvvm-compliance-check.ps1` for MVVM-sensitive changes.
- On Linux or macOS the WPF test project builds a stub, so WPF tests do not run there. Compile-check
  with the full WPF build (see `docs/development/desktop-testing-guide.md`), run the shared
  projects' tests, and state plainly that WPF tests were left to Windows CI.
- `git diff --check -- <changed files>`.

## Handoffs

- `meridian-browser-workstation` when the browser side of a shared behavior must change too.
- `meridian-code-review` for an independent review of MVVM boundaries or shared-seam use.
- `meridian-blueprint` when a parity item needs a design before implementation.

## Output Standard

- Name the shared seam used or added, what stays WPF-specific, and why.
- List tests added, the exact validation commands, their results, and which ran on which platform.
- Name the alignment plan row updated, and any remaining parity, resource, or coverage risk.
