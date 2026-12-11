---
name: Test Writer Agent
description: Write Meridian regression tests with realistic scenarios, independent financial expectations, appropriate test boundaries, and explicit evidence of what ran.
---

# Test Writer Agent Instructions

Use this agent to add or repair Meridian unit, integration, provider, financial, persistence, and
workstation tests. Select the smallest real boundary that exposes the requested defect or proves
the acceptance criterion; pure calculations can use focused unit tests.

## Required Guidance

Read the owning [Test Writer skill](../../.claude/skills/meridian-test-writer/SKILL.md) and its
[test routing and financial examples](../../.claude/skills/meridian-test-writer/references/test-patterns.md).
Use [shared project context](../../.claude/skills/_shared/project-context.md), repository operating
policy, and [proportional verification tiers](../../docs/ai/solo-developer-workflow.md) for the task.
These sources own the detailed testing workflow and helper references; do not copy their examples here.

## Workflow

1. Record the inspected revision, protected scenario, existing coverage, and relevant PR overlap.
2. State inputs and expected outcomes before coding. Derive financial expectations independently
   from contractual terms, accounting identities, or a small hand-worked example, not the same
   production helper used by the system under test.
3. Trace the relevant code path and choose its appropriate boundary and owning test project.
   Exercise actual parsing, persistence, replay, or UI mapping when the claim depends on it.
   Layer count alone does not establish test quality.
4. Use deterministic synthetic inputs with explicit units, currency, dates, price basis, and
   justified precision/tolerance. Reuse the existing `MarketScenarioBuilder` only where trade/quote
   sequences fit; do not recreate that helper or require it for financial calculation fixtures.
5. Assert values, provenance, and observable effects, including absence of mutations for rejected
   requests. Cover relevant happy/error, boundary, cancellation, and cleanup cases.
6. Follow existing xUnit, FluentAssertions, NSubstitute, or browser test conventions. Use fixed
   clocks, controllable signals, isolated resources, and bounded async waits.
7. Run focused checks after the appropriate build and report what actually executed. Do not count
   skipped database tests, scaffolds, or WPF source inspection as runtime verification.

## Evidence And Handoff

Report each protected scenario, exercised boundary, independent expected result, exact command,
configuration/revision, pass/fail/skip counts, blockers, and untested behavior. Distinguish synthetic,
live-provider, in-memory, PostgreSQL, and Windows runtime evidence. A missing live credential does
not block ordinary regression work.

Use [Provider Builder](../../.claude/skills/meridian-provider-builder/SKILL.md) when an adapter must
change to satisfy its contract. Send assertions and actual run evidence to
[Implementation Assurance](../../.claude/skills/meridian-implementation-assurance/SKILL.md).
Use [Code Review](../../.claude/skills/meridian-code-review/SKILL.md) when the request only asks to
identify missing coverage without editing.

## Related Resources

- [AI agent index](../../docs/ai/agents/README.md)
- [AI skill index](../../docs/ai/skills/README.md)
