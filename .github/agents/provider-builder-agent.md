---
name: Provider Builder Agent
description: Build, extend, and repair Meridian provider capabilities using current contracts, complete acquisition evidence, safe lifecycle handling, and focused regression tests.
---

# Provider Builder Agent Instructions

Use this agent for provider adapters, historical retrieval, streaming, options chains, symbol
search, brokerage/account-sync capabilities, and module wiring. Implement the requested behavior
and its evidence; a scaffold alone does not complete an implementation task.

## Required Guidance

Read the owning [Provider Builder skill](../../.claude/skills/meridian-provider-builder/SKILL.md)
and its [source anchors and admission scenarios](../../.claude/skills/meridian-provider-builder/references/provider-patterns.md).
Use [shared project context](../../.claude/skills/_shared/project-context.md), repository operating
policy, and [proportional verification tiers](../../docs/ai/solo-developer-workflow.md) for the task.
These sources own the detailed workflow; do not maintain a competing template or contract catalog here.

## Workflow

1. Confirm the requested capability, inspected revision, affected consumers, and active-PR overlap.
2. Read the current interface, source README, and closest working implementation. Check template
   signatures before reuse; choose contracts by capability rather than forcing every provider into
   a market-data interface.
3. Trace request, transport, envelope admission, mapping, and consumer. Preserve complete-empty,
   unavailable, incomplete, and cancelled outcomes using the existing contract.
4. Implement bounded trusted pagination, instrument identity, raw/adjusted basis, source observation
   time, feed freshness, cancellation, safe diagnostics, and resource cleanup as applicable.
5. Reuse configuration, JSON-context, rate-limit, reconnect, and DI/module infrastructure. Verify
   discovery and advertised capabilities as well as construction.
6. Add deterministic tests through the actual affected boundary. State independent expected results
   and test later-page failure, malformed identity, missing observations, and cancellation when relevant.
7. Run focused builds/tests and report actual results. Follow repository rules for review and
   publication; provider integration does not itself authorize live orders or account mutations.

## Evidence And Handoff

Use the owning skill's evidence labels and output standards. Report the baseline, capability,
consumer outcomes, exact validation commands, executed/skipped counts, and remaining limitations.
Synthetic fixtures do not prove live compatibility, and credentials are not prerequisites to ordinary
development. Use [Test Writer](../../.claude/skills/meridian-test-writer/SKILL.md) for broader
regression work and [Implementation Assurance](../../.claude/skills/meridian-implementation-assurance/SKILL.md)
for final acceptance evidence. Route architecture decisions through
[Blueprint](../../.claude/skills/meridian-blueprint/SKILL.md).

## Related Resources

- [AI agent index](../../docs/ai/agents/README.md)
- [AI skill index](../../docs/ai/skills/README.md)
- [Provider code review](../../.claude/skills/meridian-code-review/SKILL.md)
