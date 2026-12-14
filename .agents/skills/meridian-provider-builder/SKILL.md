---
name: meridian-provider-builder
description: >
  Build, extend, or repair Meridian provider adapters and ProviderSdk-compliant integrations.
  Use for streaming, historical data, options chains, symbol search, pagination, observation
  integrity, provider-module registration, or existing brokerage/account-sync capabilities.
license: See repository LICENSE
compatibility: >
  Portable Agent Skill package for Agent Skills-compatible hosts. Requires repository source access
  and optionally reads reference patterns plus companion review/test skills when deeper guidance is needed.
metadata:
  owner: meridian-ai
  version: "1.1"
  spec: open-agent-skills-v1
---

# Meridian Provider Builder

Build and repair ProviderSdk-compliant integrations using current contracts and explicit acquisition outcomes.

Read `../_shared/project-context.md` before starting.
Follow the repository operating policy and proportional verification tiers.
Read `references/provider-patterns.md` for current source anchors and adversarial admission cases.

## Use When

Use this skill for a new provider capability or a correction to an existing adapter, including
streaming, historical data, options chains, symbol search, and provider-module wiring. Route
brokerage, account-sync, banking, or accounting-system requests to their existing capability
contracts before choosing an adapter; a market-data interface does not grant execution authority.

Trigger examples:

- "Fix incomplete Polygon options-chain pagination."
- "Add a historical provider and preserve its price basis."
- "Extend an existing provider's account-sync capability."

## Do Not Use When

Use `meridian-blueprint` for architecture design, `meridian-code-review` for a read-only audit,
and `meridian-test-writer` when only regression tests are requested.

Non-trigger examples:

- "Design a provider selection architecture."
- "Review this provider without modifying it."
- "Write tests for the existing provider only."

## Workflow

1. Record the inspected branch/commit, requested capability, affected consumers, and relevant
   open-PR overlap. Verify remembered defects against current source before changing anything.
2. Read the contract and nearest source README. Select the closest working implementation and
   applicable template; check their signatures against current source before copying code.
3. Trace request -> transport -> envelope admission -> mapping -> consumer. Write the expected
   outcomes for complete, complete-empty, unavailable, incomplete, and cancelled acquisition
   using the owning contract's existing statuses or exceptions. Identify any contract gap.
4. Verify the provider's official docs and existing recorded fixtures for this exact endpoint,
   feed, API version, identity fields, timestamp units, and continuation rules. Keep synthetic
   fixtures faithful to that shape; record unresolved vendor semantics instead of inventing them.
5. Implement the smallest coherent change in options, DTOs, adapter, DI/module wiring, consumers,
   and tests. Reuse existing rate limiting, pagination, resilience, provenance, and Security
   Master terms. A compilable scaffold is unfinished when behavior was requested.
6. Add deterministic regression cases from the admission matrix in the reference. Include the
   downstream consumer when its fallback, caching, valuation, or UI semantics could erase the
   corrected outcome. Run focused checks and report their actual scope.

## Admission And Financial Meaning

- Validate the requested instrument, dataset, expiration, and native contract identity against the
  response. Preserve exercise style, multiplier, instrument classification, currency, and units;
  never infer unsupported contractual defaults from ticker shape alone.
- Require evidence of exhausted pagination before claiming completeness. Bound pages and rows,
  reject repeated cursors and untrusted continuation destinations, and preserve partial-response
  failure after earlier pages succeeded. Missing fields do not automatically mean empty results.
- Preserve source observation time separately from receipt time, feed delay, and freshness.
  Do not replace a missing source timestamp with the local clock or a missing price with zero.
- Preserve explicit raw/adjusted/unknown price basis and each complete OHLC set. Optional adjusted
  prices do not prove raw availability; retain coverage/feed identity through fallback and resume.
- Propagate caller cancellation through rate-limit waits, HTTP, parsing, pagination, and retry.
  Distinguish provider timeout from caller cancellation; neither is successful empty data.
- Do not log credential-bearing URLs, request bodies, or raw exceptions containing secrets.
  Reuse redaction and trusted-origin helpers before adding credentials to continuation requests.

## Provider Rules

- Use `IOptionsMonitor<T>` where the owning provider configuration pattern requires hot reload.
- Use source-generated JSON contexts for typed DTOs; locate the owning context rather than
  putting adapter DTOs into a lower-layer project that cannot reference them.
- Forward the real `CancellationToken`. Use bounded shutdown and await owned receive loops;
  shutdown must not trigger reconnect or leak subscriptions.
- Use existing rate limiting and WebSocket reconnect/resubscribe infrastructure. Verify what the
  base class actually supplies; do not assume inheritance implements retries or completeness.
- Keep discovery and ADR attributes aligned with the implemented capability and current peers.
- Register through the existing DI/module pattern. Verify concrete factory/lifetime and interface
  forwarding semantics against `IProviderModule`; exercise discovery as well as construction.
- Advertise only implemented capabilities. Preserve disabled, unsupported, credential-unavailable,
  and simulated states; registration is not proof that a provider works.

## Handoffs

- Use `meridian-blueprint` when shared contract design is required before implementation.
- Use `meridian-test-writer` for independent expected outcomes and broader regression coverage.
- Use `meridian-implementation-assurance` for final acceptance evidence and documentation sync.

## Validation

- Run the narrowest relevant build and provider tests, expanding only for consumer or contract risk.
- Verify malformed JSON/CSV, missing versus zero, wrong identity, pagination limits, later-page
  failure, delayed feeds, adjusted contracts, cancellation, and safe diagnostic output as applicable.
- Keep synthetic tests independent of live credentials. Report passed, failed, skipped, blocked,
  and not-run checks separately; do not count a test scaffold or skipped test as verification.
- For skill changes, run package/inventory checks and owning deterministic evals. Text and example
  checks verify guidance only; they do not prove provider implementation or live compatibility.

## Output Standards

- State the baseline, capability contract, reused implementation/helper, and consumer behavior.
- Summarize acquisition outcomes, provenance, configuration, DI, tests, and material limitations.
- Label provider evidence as `synthetic-verified`, `live-verified`, `live-untested`, or `unsupported`
  for each stated capability/run. Mock-server tests and recorded fixtures are synthetic evidence;
  a missing live credential does not block ordinary development. Only a separately authorized,
  dated real-provider run supports `live-verified`; do not request secrets in chat.
