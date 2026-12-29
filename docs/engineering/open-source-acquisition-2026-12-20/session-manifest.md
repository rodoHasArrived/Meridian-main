# Acquisition investigation and implementation coordination

Review date: 2026-12-20 (America/Phoenix). Mode: Deep Review. Risk: Level 2.
Coordinator and final validation owner: root implementation agent.
Baseline: `ead94e5918cab13d6f59a82480c7d6f9a6380a7e` on `origin/main`.
Branch: `codex/open-source-financial-verification`. Draft PR only; no merge authorization.

## Acceptance and boundaries

Inspect at least 60 reusable candidates and rank at least 40 distinct opportunities, with independent
findings for passes A–T. Implement one coherent financial capability, retain exact upstream provenance,
prove synthetic expected outcomes and failures, and open one draft PR. External libraries do not gain
posting, order, approval, Security Master or portfolio authority. All estimates are judgments unless
explicitly tied to a retained measurement.

## Disjoint lanes

| Lane | Owner / validation owner | Owned outputs | First proof |
| --- | --- | --- | --- |
| Analytics, contracts, optimization | analytics_contracts_optimization / root | `analytics-contracts-optimization.md`, `analytics-candidates.json`, `analytics-opportunities.json` | Exact source/license/test references and JSON schema/count checks |
| Data, connectivity, reference | data_connectivity_reference / root | `data-connectivity-reference.md`, `data-candidates.json`, `data-opportunities.json` | Exact source/license/test references and JSON schema/count checks |
| Verification, research, infrastructure | verification_research_infrastructure / root | `verification-research-infrastructure.md`, `verification-candidates.json`, `verification-opportunities.json` | Exact source/license/test references and JSON schema/count checks |
| Implementation and integration | root / root plus separate agent critique | Optimization/QuantScript source and tests; consolidated assessment, provenance, validation | `dotnet test tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj -c Release` |

The three research lanes do not edit production code, tests, shared indexes, governance or git state.
Root integrates the independent pass findings after inspection, validates all outputs, and owns the PR.
Separate AI critique is not independent human approval.

## Loaded inputs and inspected source

`AGENTS.md`, `CLAUDE.md`, solo-developer workflow, work modes, handoff checklist, navigation and generated
repo map, source-module registry, MDIF framework/vision/domain model, operational-evidence context,
strategy/order dictionary, current roadmap, source READMEs, root package pins and PR template.
The implementation lane reads the repository Test Writer skill and its shared execution/test guidance.
Existing acquisition reports are discovery leads, never substituted for current source evidence.

## Validated facts and decisions

- Baseline was fetched and matched the live GitHub main SHA. The isolated checkout starts clean.
- The git-hook installer succeeded. Repository validation and independent review remain in force.
- Native HiGHS, Math.NET, QLNet, FsCheck, Arrow, DuckDB, FIX drop-copy and several provider acquisitions
  already exist; adding those packages again would not acquire a new capability.
- Existing optimization templates cover minimum variance, dated cash-flow matching and tax-lot relief.
- The untouched Optimization test project compiled and passed 119 tests, zero failures/skips.
- Selected batch: probability-weighted expected-shortfall portfolio allocation through existing HiGHS
  and QuantScript, with independently recomputed decimal financial constraints and weighted tails.
- No new authoritative store, execution path, external financial mutation or universal integration
  framework is part of this batch. Existing QuantScript activation/isolation restrictions remain.

## Integration order and rollback

Implement contracts/model and financial verification; add financial and adversarial fixtures; connect
QuantScript; obtain separate critique; integrate independent research and indexes; run final generation,
build/test, package and documentation checks; commit/push; open a draft PR. Revert the task's commits
if acceptance fails; there is no migration or live state to undo. Do not revert unrelated work.

## Drift, evidence reuse and open work

Raw local command logs are temporary work artifacts. The final validation document owns exact commands,
counts, exclusions and resource measurements. Baseline tests prove the baseline only; rerun after edits.
Reuse research evidence only for the recorded commits. Refresh overlap metadata before opening the PR.
Root records known limitations and next batches in the assessment; no proposal is marked implemented
without source and execution evidence. Current upstream ownership/license changes must be recorded
per reviewed version. Human financial-policy and license review remain required before merge.
