# Engineering Documentation

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-16

This is the canonical developer and agent entrypoint for Meridian engineering and contribution work.

**Solo-developer quick path:** [Proportional AI-assisted workflow](../ai/solo-developer-workflow.md). Start with the smallest relevant validation, use synthetic data, report actual checks, and reserve full certification for a separate release decision. Existing required GitHub checks remain enforceable; this is not a CI bypass.
It replaces hand-built planning and historical engineering prose with active operating guidance.

## Audience Paths

- **Start first:** [Start](../start/README.md)
- **Product context:** [Product](../product/README.md), including the [Meridian Design Document](../product/meridian-design-document.md)
- **AI policy:** [AI assistant contract](../ai/assistant-workflow-contract.md)
- **Source ownership:** [Source registry](../source/README.md)
- **Roadmap truth:** [Roadmap registry](../roadmap/README.md)
- **Generated output rules:** [Documentation ownership](../documentation-ownership.md)
- **CI-produced files and reviewed snapshots:** [Generated output delivery](generated-output-delivery.md)
- **Detailed implementation and tooling guides:** [Development](../development/README.md)
- **Writing or moving docs:** [Documentation Contribution Guide](../development/documentation-contribution-guide.md)
- **Repository maintainability reviews:** [2026-12-07 cancellation reported as a result, SHA-256 and helper consolidation, and documentation corrections](repository-quality-review-2026-12-07.md), [2026-12-06 cancellation fixes, dead tooling removal and open decisions](repository-quality-review-2026-12-06.md), and [2026-12-05 evidence, selected tooling fixes and remaining opportunities](repository-quality-review-2026-12-05.md) *(dated reviews; roadmap registries remain authoritative)*
- [Financial workflow audit, 2027-01-01](financial-workflow-audit-2027-01-01.md) covers month close, retained journals, opening balances, lot exports and ranked follow-ups across the application.
- **Data layer review (2026-12-24):** [Database, type, storage and data-access findings, proposed type standard and PR roadmap](data-layer-review.md) *(dated; includes the state of each fix)*
- **Dead-code cleanup inventory:** [Dead-Code Inventory](dead-code-inventory.md)
- **Production readiness and test debt:** [Production Readiness Audit 2026-07-27](production-readiness-audit-2026-07-27.md)
- **Security Master architecture review:** [Archived review and October dispositions](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/architecture/security-master-extensibility-review.md#consolidated-october-review-and-dispositions--2026-10-28), with the [remediation working plan](plans/security-master-review-remediation-plan.md). The [2026-08-13 audit](security-master-architecture-audit-2026-08-13.md) remains historical evidence. Dated December reviews, oldest first: [2026-12-08](security-master-review-2026-12-08.md), [2026-12-10](security-master-review-2026-12-10.md), [2026-12-11](security-master-review-2026-12-11.md) and [2026-12-13](plans/security-master-review-2026-12-13.md) *(dated reviews; the remediation plan and roadmap registries remain authoritative)*.
- **Adding a Security Master asset class:** [the file-by-file checklist](security-master-adding-an-asset-class.md) for a new first-class kind or a CustomAsset promotion target.
- **WPF performance and UI/UX audit:** [WPF Performance & UI/UX Refinement Audit 2026-06-14](wpf-perf-uiux-audit-2026-06-14.md) *(dated; its changes were not compiled or run when written)*
- **Release-evidence working ledger:** [Production-Certification Evidence Chain](production-certification-evidence-chain.md)
- **CI/CD ownership and rollout:** [CI/CD validation ownership](ci-cd-optimization.md)
- **Solo-developer CI consolidation:** [Measured removal of duplicate CI execution](solo-developer-ci-consolidation.md) (audit and owner-approval follow-ups; preserves required checks and financial safety coverage)
- [Daily loss distributions and synthetic moment validation](distribution-analytics.md) covers conventions, sampling budgets and reproduction.
- **Pipeline budget measurements (PRD-112):** [Bounded benchmark lane and retained evidence](pipeline-benchmark.md)
- [Partners’ capital binding and retained verification measurements (2026-12-13)](capital-binding-performance-2026-12-13.md)
- [Intercompany close: elimination draft, balance schedule and consolidation measurements (2026-12-23)](intercompany-close-performance-2026-12-23.md)
- **Runtime workload review (2026-12-10):** [Tax-lot basis adjustment measurements, financial regressions and 23 optimization opportunities](runtime-performance-tax-lot-review-2026-12-10.md)
- **Runtime performance review.** [Native backtest finalization and the opportunity portfolio](runtime-performance-review-2026-12-10.md).
- [Competing workstation workloads and regression budgets](workflow-performance.md)
- **Runtime performance review (2026-12-25):** [Curve valuation measurements and financial regressions](runtime-curve-performance-2026-12-25.md), with [23 current optimization opportunities and A–U coverage](runtime-performance-opportunities-2026-12-25.md).
- **Runtime performance review (2026-12-29):** [Reconciliation security preparation, measurements and financial regressions](runtime-reconciliation-performance-2026-12-29.md), with [21 source-supported opportunities and A–U coverage](runtime-performance-opportunities-2026-12-29.md).
- **Runtime performance review (2026-12-29):** [Retained-fill attribution contract, measurements and financial regressions](runtime-fill-attribution-2026-12-29.md), with [22 optimization opportunities, A–U coverage and active-work reconciliation](runtime-fill-attribution-opportunities-2026-12-29.md).
- **Open-source financial technology acquisition (2026-12-07):** [Candidate register, ranked opportunities, and the governed HiGHS optimization batch](open-source-fintech-acquisition-assessment-2026-12-07.md) *(dated assessment; roadmap registries remain authoritative)*
- **Open-source acquisition and numerical integrity (2026-12-10):** [77 scoped candidates, 53 ranked opportunities, independent passes and the Math.NET admission batch](open-source-acquisition-2026-12-10/README.md) *(dated source assessment; validation evidence and limitations are recorded separately)*
- **Open-source acquisition and exact financial interchange (2026-12-11):** [75 components, 56 ranked opportunities, passes A–T and the Apache Arrow decimal batch](open-source-acquisition-2026-12-11/README.md) *(refreshed source evidence; implementation, measured costs and outstanding acceptance are distinguished)*
- **Open-source acquisition and tax-aware lot relief (2026-12-14):** [76-record register refresh, 60 opportunities and the HiGHS mixed-integer lot-relief batch](open-source-acquisition-2026-12-14/README.md) *(carried-forward passes are labelled; validation and mutation evidence recorded separately)*
- **Open-source acquisition and ledger invariants (2026-12-17):** [partial source refresh and FsCheck reversal/reconstruction tests](open-source-acquisition-2026-12-17.md) *(historical candidate records and unrefreshed passes are explicitly identified)*
- **Open-source acquisition and floating-coupon verification (2026-12-22):** [QLNet floating bond cross-check and dependency drift review](open-source-acquisition-2026-12-22.md) *(delta assessment; earlier registers and rankings are carried forward, not repeated)*
- **Open-source acquisition and scenario allocation (2026-12-20):** [73 source-inspected components, 57 opportunities and probability-weighted expected shortfall](open-source-acquisition-2026-12-20/README.md) *(current baseline, exact-version licensing, independent financial checks and measured validation limits)*
- **Seeded synthetic financial test scenarios:** [Generator, independent oracle and reproduction](synthetic-financial-scenarios.md)
- **Open-source financial technology acquisition:** [2026-12-07 assessment, candidate register and QLNet verification batch](open-source-financial-technology-assessment-2026-12-07.md), [2026-12-08 addendum: licence evidence and the opt-in runtime pricing check](open-source-financial-technology-assessment-2026-12-08.md), [2026-12-08 schedule-level addendum: QLNet rebuilds bonds from declared terms](open-source-financial-technology-assessment-2026-12-08-schedule-check.md) *(dated; third-party provenance in [Third-Party Component Records](../reference/third-party-components.md))*
- **Docs regeneration automation constraints:** [Docs Regeneration Automation — Design Constraints](docs-regeneration-automation-design.md)
- **Browser/docs regeneration and generated merge conflicts:** [Prepare an isolated repair and reviewed-hash merge](generated-merge-recovery.md)
- **Free development tools:** [Free Development Tools](free-development-tools.md)
- **C#/WPF market study companion:** [Practical C# and WPF for Financial Markets](practical-csharp-wpf-financial-markets.md)

## Architecture and Module Boundaries

Use the source-module registry and source README workflow before changing code:

- [Source module registry](../source/data/source-modules.yml) *(canonical for engineering ownership)*
- [Source ownership and validation](../source/README.md) *(canonical ownership workflow)*
- [Architecture](../architecture/README.md) *(canonical system design and rationale)*
- [Module map](../architecture/module-map.md) *(maintained boundary reference; module ownership is registered in `source/data/source-modules.yml`)*
- [Language strategy](language-strategy.md) (C# and F# decisions, workstation responsibilities and the historical C++ proposal)
- [Financial backend rule inventory](financial-backend-rule-inventory.md) *(shared rule ownership, backend contracts, and remaining parity work)*
- [Project structure](../architecture/project-structure.md) *(maintained repository overview)*
- [Execution workflows](execution-workflows.md) *(preview, operational journal, alerts, controlled strategy comparison and opt-in paper probe)*
- [Investment strategy lifecycle assessment](strategy-lifecycle-assessment.md) (run evidence, authority boundaries and transition gaps)
- [Live trading engine](live-trading-engine.md) *(promotion → execution loop: feed tap, strategy sessions, OMS routing)*
- [Strategy builder research evidence](strategy-builder-research-evidence.md) *(thesis, revision-bound retained research, re-runs and the readiness review)*
- [Research and execution modernization](plans/research-execution-modernization.md) *(Strategy Builder projects, reproducibility, recovery and the research-only boundary)*
- [Strategy composition](strategy-composition.md) *(groups, ranking and selection, reusable components, staged trades, parameter rules and unit checks in Strategy Builder definitions)*
- [Strategy builder discovery](strategy-builder-discovery.md) *(point-in-time screens, explained rankings, saved screens and frozen research populations)*
- [ETL execution ownership](etl-execution-ownership.md) *(single-run admission, guarded publication, takeover, and commit ordering)*
- [Open-source acquisition: FIX drop copy](open-source-financial-technology-assessment-2026-12-08-fix-drop-copy.md) *(QuickFIX/n read-only drop copy, carried-forward 78-row register and 52 ranked opportunities)*

Canonical ownership rule:

- Keep business logic in application/domain/shared-service layers.
- Keep UI behavior thin in `src/Meridian.Wpf/` and `src/Meridian.Ui/dashboard/`.
- Keep shared UI read-model/service contracts in `src/Meridian.Ui.Services/` and `src/Meridian.Ui.Shared/`.
- Never create duplicate business behavior per surface unless a surface-specific constraint exists.

## Plans and Blueprints

The [Plans and Blueprints Register](blueprints/README.md) indexes
[engineering plans](blueprints/README.md#working-plans) and [technical designs](blueprints/README.md#blueprints).
Use [plan sets](plans/README.md#plan-sets) to identify the starting point for overlapping plans.
[Product Plans](../product/plans/README.md) owns delivery slates and dated prioritization inputs.
The register also records the shared conventions (ledger
migration ordinals, DDL precision, API route prefixes, enum extension, terminology) and the
cross-blueprint contracts that stop two independently written designs from colliding.

## Build/Test/Run

Prefer the narrowest proof lane for the files you change.

- [Runtime audit performance review, 2026-12-10](runtime-audit-performance-review-2026-12-10.md): finite archive verification, synthetic measurements, financial/evidence invariants and validation limits.
- [Runtime performance opportunity portfolio, 2026-12-10](runtime-performance-opportunities-2026-12-10.md): 25 source-backed opportunities, independent investigative passes and ranked follow-up work.

For a short edit/test loop, use the read-only recommendations and launcher diagnostics:

```powershell
python build/python/cli/buildctl.py recommend-validation
npm run dev:doctor
# Fixture mode checks only Node/Vite prerequisites and the browser port:
npm run dev:fixtures -- --doctor
```

Recommendations explain the selected checks and any uncertain coverage; they do not run tests.
.NET recommendations use a stable, project-specific session profile for incremental iteration.
Build-definition changes select a new profile automatically; ordinary source edits keep it warm.
Add `--fresh` to recommend independent outputs for handoff; final checks are reported by risk tier (hosted gates always; the full local `bash scripts/ci.sh` is optional for routine changes and required for CI-tooling paths).
Use `recommend-validation --base origin/main` to include committed branch changes as well as
working-tree changes, or repeat `--changed-file <path>` to preview an explicit scope. The npm
shortcut is `npm run checks:recommend -- --base origin/main`. See the
[focused validation guide](../ai/tooling/throughput-pilot.md#recommend-focused-validation) and
[browser diagnostics](web-development.md) for details. The hosted `quality-gate` remains the authoritative merge result.

Shared assistant context already has a canonical generator. Edit the marked section in
`.claude/skills/_shared/project-context.md`, run `npm run guidance:sync`, then
`npm run guidance:check`. Only the marked sections in the Codex and Agents mirrors are updated;
host-specific instructions remain separate. See [shared guidance generation](../ai/tooling/throughput-pilot.md#generate-shared-guidance).

Enable the [staged-source Git hook](../development/git-hooks.md) with
`./scripts/dev/install-git-hooks.sh` or `make install-hooks`, including in linked worktrees.
The hook checks an isolated snapshot of staged C#/VB whitespace and skips .NET for commits
without supported source files. CI continues to check whitespace across `Meridian.sln`.

For hosted CI cache behavior, artifact locations, and timing comparisons, see
[dependency caches and artifacts](../../.github/workflows/README.md#dependency-caches-and-artifacts).

### Contributor validation path

Run commands from the repository root. Start with the [checkout prerequisites](../start/README.md#prerequisites),
then inspect the environment and any active local .NET validation before choosing a check:

```powershell
python build/python/cli/buildctl.py doctor --quick
python build/python/cli/buildctl.py validation-status --summary
```

`doctor --quick` skips restore and reports missing tooling, services, configuration, and provider
credentials. Warnings also produce a nonzero exit; read which capability is missing before
attempting that lane. Live-provider credentials and PostgreSQL are not prerequisites for a focused
browser or Python check. Doctor is a diagnostic, not proof that the selected lane passes.

A lane is selected by the area you changed; the risk tier (below) decides the minimum local validation. Choose the lane that covers the change while iterating. A lane runs its maintained prerequisites
and checks in order; focused test commands below are useful for a shorter edit/test loop.

| Change or failure | Maintained lane | Additional prerequisites |
| --- | --- | --- |
| .NET source or tests | `bash scripts/ci.sh --lane verify-dotnet` | SDK from `global.json`; the lane restores and builds before testing. |
| Browser dashboard or generated UI contracts | `bash scripts/ci.sh --lane verify-browser` | Node.js 24 and npm; the lane installs dashboard dependencies from the lockfile. |
| Documentation, source registry, roadmap, or AI guidance | `bash scripts/ci.sh --lane verify-docs` | Install `build/scripts/docs/requirements.txt` in the [Python environment](#python-automation-environment); generation can update tracked files, so review the resulting diff. |
| Actions, CI tooling, or repository script tests | `bash scripts/ci.sh --lane verify-workflows` | Install `build/scripts/ci/requirements.txt` in the [Python environment](#python-automation-environment); actionlint 1.7.12 and PowerShell 7 are also required for the recovery suites. |

All lanes require Bash, Git, and Python 3.11 or newer. See the [workflow prerequisites](ci-cd-optimization.md)
for the hosted tool installation. Before retrying a failure, open
`artifacts/ci-summary/<lane>/summary.md`: it lists the failed step, the lane reproduction command,
and focused commands for recognized failures. Retained build logs and .NET shard reports are
under `artifacts/build-logs/` and `artifacts/test-results/dotnet/`. Diagnose resource or lock
contention with `validation-status` and the recovery guidance below before starting another build.

Scale local validation to the risk tier in the [solo-developer workflow](../ai/solo-developer-workflow.md#verification-tiers):

| Tier | Local expectation before opening a PR |
| --- | --- |
| Level 1 - routine (docs, styling, isolated utilities, low-risk UI) | The matching focused lane above. The hosted `quality-gate` provides the full result. |
| Level 2 - financial or architectural | Focused lanes plus targeted tests of the changed invariants (positive and negative); run the PostgreSQL-backed tests for storage or financial-persistence changes. |
| Level 3 - sensitive or destructive | Everything in Level 2, adversarial and fail-closed tests, and the full gate below when practical. |

The full canonical repository gate is optional locally for Level 1 and recommended for Level 2/3:

```powershell
bash scripts/ci.sh
```

State honestly in the PR which checks ran. The local aggregate overlaps .NET and browser verification when resources permit, then runs docs
and workflow verification serially. Use `--jobs 1` for serial execution or `--jobs 2` to request
bounded overlap. Each invocation retains its own lane evidence and waits for all required results.
`bash scripts/ci.sh --cold` measures a full gate with fresh .NET build outputs while retaining
dependency caches. See [local feedback measurements](../development/build-observability.md#local-feedback-latency-and-observed-retries)
for receipts, warm edit-to-result timing, and the exact meaning of cold.

Focused checks and environment diagnostics do not replace the required hosted checks.

GitHub Actions `Meridian CI / quality-gate` is the authoritative merge result. Local work may
happen on `main` when the user explicitly requests it or the checkout is intentionally operating
there. Do not bypass GitHub branch protections; for PR-ready publishing, use a
`codex/<short-task-name>` or `claude/<short-task-name>` branch (either agent prefix is accepted)
and a pull request targeting `main`.

Require a successful `Meridian CI / quality-gate` on the exact PR head SHA before merge.
A pending, cancelled, skipped, or missing check does not qualify.
The four-lane `Meridian CI / quality-gate` keeps its identity. The always-reported
`Meridian CI / integration-gate` companion reports service-backed PostgreSQL tests shared with
Production Certification, including pull requests and merge groups. Rehearse its suites locally
against an isolated loopback PostgreSQL with `python3 build/python/cli/buildctl.py integration-env
run` ([guide](../development/local-integration-gate.md)); the hosted gate stays authoritative.

Eligible PRs use the [hosted repair bot](generated-merge-recovery.md#hosted-pr-repair) for routine
workstation, contract-manifest, and documentation regeneration in one commit. Commit authored
inputs and let the bot repair generated output; required same-commit freshness checks still apply.
The bot must first be [configured by the owner](ci-cd-optimization.md#generated-repair-and-maintenance-activation).
Generator, dependency, and policy changes remain on the contributor review path.

For local tracked-output drift or conflicts after updating from main, prepare a candidate without
changing your branch or index:

```powershell
git fetch origin main
python build/scripts/repair-generated.py --base-ref origin/main --head-ref HEAD --install-dependencies
```

Inspect `artifacts/generated-repair/report.json` and any successful repair patches. Source/prose
conflicts and reviewed module hashes that match neither parent require review. Eligible hosted PRs
can receive an App-backed repair commit with fresh CI; forks retain the contributor path.
See [repair and fallback details](generated-merge-recovery.md) and
[hosted activation](ci-cd-optimization.md#generated-repair-and-maintenance-activation).
Merge-group freshness checks still fail when combined output is stale; refresh the affected
branches and rebuild the group.

Pure contract tests live in `tests/Meridian.Contracts.UnitTests/`; core configuration and
resilience tests live in `tests/Meridian.Core.UnitTests/`. These projects have narrow production
references and retain their original test namespaces. Host-dependent cases remain in
`Meridian.Tests`; the canonical roster includes all three assemblies. A filter for a moved core
or contract test must target its new project.

The .NET lane builds the web host, then all unique default test projects in one generated
solution-filter build for the standard `Release` configuration. The filter follows shared
dependencies and verifies that the solution enables each selected test project in `Release`.
A grouped build failure remains fatal and triggers serial builds for project-specific diagnostics
before stopping. Explicit `--project` overrides and other configurations retain separate builds.
The hosted lane then runs at most two test shards concurrently. Local `scripts/ci.sh` runs retain
the sequential test default; set
`MERIDIAN_CI_TEST_MAX_PARALLEL=2` only when local capacity permits. Each shard uses isolated
temporary files and retains its logs, TRX results, and duration under
`artifacts/test-results/dotnet/`; temporary fixture files are removed after the shard exits.
The project roster, catch-all shard, and failure aggregation remain the same. The serial
`WorkstationEndpointsTests` class runs as three disjoint process shards selected by method-name
prefix; the base shard keeps every method the other two do not name.
Golden Path runs browser, WPF, and pilot harness validation concurrently, then requires
all three successes in the stable `Pilot Acceptance Evidence` gate. See the
[workflow guide](../../.github/workflows/README.md) for the execution and evidence details.

### Prerequisite Checks

Run `python build/python/cli/buildctl.py doctor --profile <profile>` before restoring or building.
The explicit profiles are read-only, including when `--quick` is omitted. Add `--json` for structured
results. Missing or unsupported prerequisites fail even with `--no-fail-on-warn`.

| Profile | Required prerequisites |
| --- | --- |
| `unit-test` | Python 3.11+, the SDK selected by `global.json`, Git, and .NET repository inputs. No provider credentials, runtime configuration, Docker, PostgreSQL, Node, or Python extras. |
| `browser` | Python 3.11+, Node 24 from `.nvmrc` satisfying the dashboard's `engines.node` minimum, npm, Git, and dashboard package manifests/lockfile. Run `npm --prefix src/Meridian.Ui/dashboard ci --include=optional` to install dashboard packages afterward. |
| `desktop` | Python 3.11+, the selected .NET SDK, Git, PowerShell 7+, Windows, and WPF project inputs. |
| `full-quality-gate` | The .NET and browser toolchains, Bash, PowerShell 7+, actionlint 1.7.12, and the pinned Python packages in `build/scripts/ci/requirements.txt`, including its docs requirements. |

`build/python/prerequisites.py` owns these definitions. Both doctor implementations, `scripts/ci.sh`,
and the AI setup scripts consume them. `make setup-dev` and `make verify-setup` use the unit-test
prerequisites before restoring or building. CI checks the complete selected lane before its first restore,
build, or npm install, so missing packages are reported together with the install command for the
running interpreter. The full gate requires PyYAML and Pillow at their requirements-file versions.
Every canonical CI lane checks Bash, including on Windows where Git Bash or WSL supplies it.
The Linux x64 `build/scripts/install/install.sh --agent-tools` bootstrap reads Node's supported
major from `.nvmrc`, installs the CI Python requirements and checksum-verified actionlint release,
then checks the full prerequisite profile before warming restore or reporting setup complete.
Monitoring tools remain advisory for local CI and required under `GITHUB_ACTIONS`; these checks do
not require a Docker daemon. Doctor treats warnings as a nonzero result by default; use
`--no-fail-on-warn` to permit those optional local monitoring warnings. Passing prerequisites
establishes tool readiness; run the actual tests
and gate to verify the change.

Make also exposes `doctor-unit-test`, `doctor-browser`, `doctor-desktop`, and
`doctor-full-quality-gate`, or `make doctor PROFILE=browser`. The unprofiled doctor retains runtime
health diagnostics; a requested restore blocked by prerequisite failures remains a failure even
with `--no-fail-on-warn`. Setup installs a missing .NET SDK before checking its compatibility, honors
`--skip-node` and `--skip-restore`, and stops on prerequisite failures even without `--strict`.

For local .NET tests, prefer the contention-aware runner over raw `dotnet test`:

```powershell
python build/python/cli/buildctl.py validation-status --summary
python build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~<TestClassOrMethod>" --queue
```

The runner serializes local validation, detects active repo-owned build/test/compiler processes,
builds before testing to avoid stale `--no-build` assemblies, uses isolated `artifacts/bin` and
`artifacts/obj` roots by default, and writes run evidence under `.ai/validation-runs/`.
For repeated local edits, add `--profile worktree` or `--profile session:<name>` to a `build` or
`test` command to reuse compatible restore/build outputs. Keep the same project, SDK, framework,
configuration, runtime, and build properties for that profile; incompatible reuse fails before
building. Every test invocation still gets a separate report directory. Omit the profile (the test
default) or use `--fresh` for fresh isolated validation before handing off a change. Both build and
test commands acquire the validation lock; the test command's `--allow-concurrent` flag only
skips detection of external build processes and keeps the lock. See
[persistent build profiles](../development/build-observability.md#persistent-build-profiles)
for compatibility, retention, and reset details.

Each normal run restores, builds once, then invokes `dotnet test --no-build --no-restore`.
To explicitly reuse outputs, pass `--no-build --isolation-key <existing-key>` (the prior run's
`isolationKey` in its evidence JSON), `--no-build --no-isolation` for shared outputs, or
`--no-build --profile <profile>` after a successful compatible profile build.
Reuse skips both restore and compilation and requires the same project, configuration, framework,
runtime, and MSBuild properties used to produce the outputs. It does not check source freshness;
rerun without `--no-build` after source changes or when outputs are missing or incompatible.
The default `auto` isolation key is rejected with `--no-build` because it selects a new output
location. Missing outputs fail the test step without falling back to a build.
An explicit isolation key selects outputs independently of the unique `--run-id` used for evidence;
the two names may match when that run ID has not been used before. `VSTestNoBuild` is managed by
the runner and cannot be overridden through `--property`, so the test phase cannot compile again.

After a timed-out generation, build, or test attempt, run `python build/python/cli/buildctl.py
validation-status --summary`, then `dotnet build-server shutdown`. Stop only abandoned repo-owned
`dotnet`, `MSBuild`, `testhost`, `csc`, or `VBCSCompiler` PIDs after confirming their command lines
point at this checkout; do not kill unrelated local .NET services.

For optional local proof (recommended at Level 2/3) across the highest-value free tools, use:

```powershell
pwsh ./scripts/dev/run-local-quality.ps1
pwsh ./scripts/dev/run-local-quality.ps1 -IncludePlaywrightSmoke
```

When local CPU, memory, disk, package restore, or MSBuild lock contention makes validation
unreliable, push the branch and run the manual GitHub-hosted
`Targeted Test` workflow before retrying broad local scripts. Select a whitelisted `mode`; the
`dotnet-filtered` mode accepts a repo-relative .NET test project under `tests/` plus a required
positive class, method, trait, or fully qualified name filter.

```powershell
gh workflow run targeted-test.yml --ref <branch> `
  -f mode=dotnet-filtered `
  -f dotnet_project=tests/Meridian.Tests/Meridian.Tests.csproj `
  -f dotnet_filter="FullyQualifiedName~<TestClassOrMethod>"
```

Prefer the validated dispatcher when using the CLI from a local branch:

```powershell
python build/scripts/ci/dispatch-targeted-test.py `
  --ref <branch> `
  --mode dotnet-filtered `
  --dotnet-project tests/Meridian.Tests/Meridian.Tests.csproj `
  --dotnet-filter "FullyQualifiedName~<TestClassOrMethod>" `
  --wait
```

### Most common default lanes

Complete [local setup](../start/README.md#first-local-setup) before these checks. Run the .NET
commands for backend work; run the npm commands for browser work after installing both npm
lockfiles. A focused browser test can pass a file path after `--`, for example
`npm --prefix src/Meridian.Ui/dashboard run test -- src/components/ui/button.test.tsx`.

```powershell
dotnet restore Meridian.sln /p:EnableWindowsTargeting=true
dotnet build Meridian.sln -c Release --no-restore /p:EnableWindowsTargeting=true
python build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --queue
npm --prefix src/Meridian.Ui/dashboard run test
npm --prefix src/Meridian.Ui/dashboard run build
```

Tests that call real external market-data providers (`Category=LiveProvider`, such as the Yahoo
Finance integration tests) are excluded from deterministic runs by their `Category` filters
(`Category!=Integration`, `Category!=LiveProvider`). When a run invokes them, an unreachable
provider fails the test instead of passing silently.

### Python automation environment

Create a virtual environment before installing automation requirements, especially on Linux
systems with a managed system Python. Keep it outside the checkout so environment files do not
enter Git status or documentation inventories. Use the activation command for your shell:

```powershell
# Windows / PowerShell
python -m venv ../meridian-venv
../meridian-venv/Scripts/Activate.ps1
```

```bash
# Linux or macOS / Bash
python3 -m venv ../meridian-venv
source ../meridian-venv/bin/activate
```

Install the documentation dependencies in the activated environment:

```sh
python -m pip install --requirement build/scripts/docs/requirements.txt
```

For workflow/script checks, also install
`python -m pip install --requirement build/scripts/ci/requirements.txt`. Other specialist tools
have their own requirements, such as schema control below. Run `deactivate` when finished.

`scripts/ci.sh` prefers a compatible `python3` over `python`. From the Bash shell used for CI,
check `python -c "import sys; print(sys.executable)"` and, if available,
`python3 -c "import sys; print(sys.executable)"`. The interpreter CI selects must have the lane's
dependencies installed. Windows virtual environments normally provide only `python.exe`; a
separate global `python3` can still win selection. When using WSL, create and activate the Linux
environment inside WSL rather than reusing a Windows virtual environment.

### PostgreSQL schema control

SQL migrations remain the authoritative physical schema. The schema-control workflow applies every
registered migration module to disposable PostgreSQL 16, extracts PostgreSQL-specific catalog
metadata, inventories public C# DTOs and related data objects, evaluates database policies, and
checks the generated manifests and Mermaid diagrams for drift.

```powershell
# Resolve and retain the intended comparison baseline.
$baselineSha = git rev-parse --verify 'origin/main^{commit}'

# Local, database-free migration inventory and safety checks
python build/scripts/schema-control.py inventory --base-ref $baselineSha

# Scaffold the next free migration ordinal and regenerate the reservation table
python build/scripts/schema-control.py new-migration --migration-set ledger --name example
python build/scripts/schema-control.py generate-migration-docs --check

# Rebuild and verify with an owned disposable PostgreSQL container (requires Docker)
python -m pip install --requirement tools/schema_control/requirements.txt
python build/scripts/schema-control.py local `
  --base-ref $baselineSha

# Generate a hosted snapshot artifact for review
gh workflow run schema-control.yml --ref <branch> -f mode=snapshot -f baseline_ref=$baselineSha
```

The local command allocates a fresh container, host port, and retained candidate directory for
each run, so consecutive and concurrent worktree checks need no manual database reset or port
selection. It retains verification and PostgreSQL logs and cleans up its owned resources after
completion or cancellation. Use `local --mode snapshot` to prepare a reviewed candidate;
`promote --candidate-root <printed-candidate-directory>` remains an explicit separate command.

PR checks compare against the pull-request event's base SHA. Both manual modes require an explicit
`baseline_ref`, resolved once to a commit. Run evidence records the baseline and the actual
checked-out candidate SHA (normally the GitHub merge commit for PRs). Use that same pair to
reproduce a comparison independently of later `origin/main` advances; see the schema-control guide
for evidence paths and local working-tree details.

The [machine-readable migration reservation register](../../database/migration-reservations.json)
owns pending ordinal claims; the [blueprint table](blueprints/README.md#ledger-migration-ordinals)
is generated from it and existing SQL filenames. `new-migration` advances past the highest
ordinal on disk, on current `main` and in open pull requests, and skips reservations and retired ordinals. An explicit `--ordinal N` also refuses occupied,
reserved, or retired numbers (Security Master `061` and `063` are retired and never reused).
Release a pending claim before scaffolding its implementation, and run
`python build/scripts/schema-control.py generate-migration-docs` after editing reservations.
Preserve applied filenames and ordinals, including the two historical Ledger `008` scripts.
PR-base comparison rejects newly introduced ordinal collisions.

Never point `snapshot` or `verify` at a shared or production database. The workflow's check mode is
read-only with respect to the repository and fails when `database/manifest/**` or
`docs/generated/database/**` is stale. Review a hosted snapshot before using `promote`; the tool
does not infer DDL from DTOs or mutate production state. See the
[schema-control guide](../../tools/schema_control/README.md) and the
[generated database catalog](../generated/database/README.md).

### Browser-workstation slices

For a fresh checkout, restore the solution filter before using `--no-restore`:

```powershell
dotnet restore Meridian.WebWorkstation.slnf -p:EnableWindowsTargeting=true
dotnet build Meridian.WebWorkstation.slnf -c Debug --no-restore -p:EnableWindowsTargeting=true -p:UseAppHost=false
```

To reproduce the [run investigation](../operators/strategy-run-evidence.md) checks from the
repository root, use the dashboard lockfile and generate the route contracts before loading Vite.

```bash
cd src/Meridian.Ui/dashboard
npm ci --include=optional
npx vitest run src/screens/strategy-run-ledger-screen.test.tsx src/screens/portfolio-screen.run-evidence.test.tsx src/screens/portfolio-screen.test.tsx
```

The install runs `prepare`. In a reused checkout, run `npm run generate:contracts` in the
dashboard directory if Vite cannot resolve `ui-api-routes.generated`. The `test:vitest` script
already passes `src` and can select the whole suite even with file arguments. The focused
command above tests client behavior with fixtures. For the server selection and calculation
rules, run this separately from the repository root.

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -p:EnableWindowsTargeting=true --filter "FullyQualifiedName~StrategyRunDrillInTests|FullyQualifiedName~PostedStrategyRunLedgerSourceTests"
```

### Desktop slices

The Windows CI runner prints per-class passed, failed, skipped, and other outcome counts from
the same retained TRX records used by its existing gate. Every theory result row counts separately;
build success or discovered methods do not count as execution. Full records remain in the Windows
validation artifact when detailed transport is available.

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/dev/validate-wpf-dev.ps1 -Restore
pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Development
pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Production -BuildOnly
dotnet restore tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true
dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release --no-restore /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true /p:WindowsPackageType=None
dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj -c Release --no-restore --filter "Category!=Integration" /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true
```

If GNU Make is installed, `make desktop-test-dev` is a convenience wrapper for the WPF development
validation script. In Windows shells where `where.exe make` finds nothing, use the `pwsh` command
above directly.

Use `-AllowConcurrentDotnet` only when the active repo-owned build/test processes have been
inspected and intentional overlap is acceptable. The validation script serializes WPF builds by
default using:

```powershell
dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release --no-restore --no-dependencies /m:1 /nr:false /p:BuildInParallel=false /p:UseSharedCompilation=false /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true /p:WindowsPackageType=None -v:minimal
```

## Local Run

```powershell
npm run dev
npm run dev:fixtures
pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Development
```

For browser development, `npm run dev` coordinates the seeded host, backend watch mode, and
Vite; `npm run dev:fixtures` selects fixture-only API responses. See the
[browser development launcher](web-development.md) for prerequisites, port/data options,
readiness, process ownership, and hot-reload/restart/shutdown acceptance checks. The browser
bundle is a build output, not a tracked file: after `npm --prefix src/Meridian.Ui/dashboard run build`,
serve it directly with a configured host using
`dotnet run --project src/Meridian/Meridian.csproj -- --mode workstation --http-port 8080`.

Use `pwsh ./scripts/dev/run-desktop.ps1 -LaunchMode Production -BuildOnly` for a Release
host/desktop build that does not require database connectivity. Use `-LaunchMode Production`
without `-BuildOnly` only when the production governance persistence variables are configured:
`MERIDIAN_DATABASE_URL`, or `MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING` and
`MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING`.
Development launch mode sets `DOTNET_ENVIRONMENT=Development`,
`ASPNETCORE_ENVIRONMENT=Development`, and `MERIDIAN_USE_INMEMORY_GOVERNANCE=true` for the
launched processes, then restores the caller's environment.

### Persistence

Non-demo host launches need a persistence decision and **fail closed at startup**
without one: `StorageFeatureRegistration` throws, naming the missing variable, rather than silently
running in-memory. Set `MERIDIAN_DATABASE_URL` to persist every store domain to one PostgreSQL
database; per-domain `MERIDIAN_*_CONNECTION_STRING` variables take precedence over it, so
split-database deployments keep working. `MERIDIAN_USE_INMEMORY_GOVERNANCE=true` is an explicit
local/dev fixture opt-in and is refused when the environment is `Production`.

The canonical description of these defaults, including simulated market data and authentication,
is [Start → Persistence and simulation defaults](../start/README.md#persistence-and-simulation-defaults).

## Workstation Architecture Rules

### WPF Workstation

- Keep views focused on rendering.
- Route commands, state, and labels through view models, services, and shared read models.
- Preserve shared session/workflow semantics with browser.

### Browser Workstation

- Keep React screens presentation-focused.
- Reuse shared service/read-model/contracts from `src/Meridian.Ui.Services` and `src/Meridian.Ui.Shared`.
- Keep fixture/demo states explicitly labeled; do not imply production readiness without evidence.

### Shared Pipeline Rule

Any behavior changed at one workstation must be represented once in shared
contracts/read models/endpoints, then surfaced by each UI.

## Documentation and Registry Ownership

- Source-module truth: `docs/source/data/*.yml` and generated source docs.
- Roadmap truth: `docs/roadmap/data/*.yml` and generated roadmap views.
- Generated docs are not hand-edited; update inputs/generators and regenerate.
- Detailed hand-authored guides under `docs/development/` are supporting material reached through
  this canonical lane; archived guides are historical context only.
- Canonical ownership rules are in `../documentation-ownership.md`; this page is only the active
  engineering start lane.

### Required Engineered Canonicality

- This page is the canonical engineering start for WPF/browser/operator-facing implementation work.
- Architecture and build/test claims must be validated through:
  - owning module README
  - `docs/source/data/source-modules.yml`
  - owning roadmap row in `docs/roadmap/data/*.yml`
- If ownership, validation scope, or boundaries change in `src/**`, update:
  - `docs/source/data/source-modules.yml`
  - `docs/source/data/source-todos.yml` (when TODOs change)
  - The nearest source `README.md`
  - `docs/source/data/diagram-index.yml` (when diagrams change)
- If registry ownership or module boundaries change, regenerate affected source docs after stale-doc sync:

```powershell
python build/scripts/docs/mark-stale-docs.py --write --summary
python build/scripts/docs/validate-source-readmes.py --summary
```

Canonical commands:

```powershell
python build/scripts/docs/validate-docs-structure.py --summary
python build/scripts/docs/validate-source-readmes.py --summary
python build/scripts/docs/validate-roadmap-registry.py --summary
python build/scripts/docs/validate-doc-hashes.py --summary
python build/scripts/docs/check-ai-inventory.py --summary
python build/scripts/docs/check-ai-handoff.py --strict
python build/scripts/docs/check-ai-contract-drift.py --canonical docs/ai/contract-policy.json --mirror docs/ai/copilot/contract-policy.mirror.json --mirror docs/ai/claude/contract-policy.mirror.json
python build/scripts/docs/check-codex-skills.py --summary
```

## Source Change Procedure (Required)

Before editing `src/**`:

1. Read the nearest `src/**/README.md`.
2. Verify module in `docs/source/data/source-modules.yml`.
3. Update affected source README/registry items for ownership, validation, boundary, or TODO changes.
4. Run stale-doc hash flow when module docs are changed:

```powershell
python3 build/scripts/docs/mark-stale-docs.py --write --summary
```

## Supporting Detail and Historical Sources

Focused engineering references:

- [C#/TypeScript Contract Parity](contract-type-parity.md) *(registry-driven structural parity gate and exemption ratchet)*
- [Financial Values and Amount Passports](financial-value-pattern.md) *(browser `FinancialValue` entry point and scoped Amount passports)*
- [Financial Numerical Contracts](financial-numerical-contracts.md) *(currency minor-unit rounding, percent-of-par cost factor, cross-currency reconciliation refusal, imported return parsing)*
- [Archive Compression and Replay Safety](archive-compression-replay-safety.md) *(recoverable `.jsonl` → `.jsonl.gz` publication protocol)*

Supporting and historical sources:

- [Development Guides](../development/README.md) *(active supporting implementation detail)*
- [Desktop Testing Guide](../development/desktop-testing-guide.md) *(active supporting WPF detail)*
- [Architecture Documentation](../architecture/README.md) *(canonical system design and rationale)*
- [Developer Quick Guides](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/developer/README.md) *(historical source material)*
- [Older WPF workflow notes](../development/wpf-implementation-notes.md) *(supporting context; verify against current source and parity plan)*

## Canonical Ownership Summary

- Canonical engineering start: this file + nearest module `README.md`.
- Canonical ownership and module map: `docs/source/data/source-modules.yml`, `docs/source/README.md`.
- Canonical roadmap and acceptance: `docs/roadmap/data/*.yml` + generated roadmap outputs.
- Canonical generated engineering docs: outputs under `docs/source/generated/` (do not hand-edit).
