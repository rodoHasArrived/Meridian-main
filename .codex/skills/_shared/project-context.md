# Meridian — Shared Project Context

> Codex copy. Use this file for Meridian-specific terminology, product direction, commands, and
> architecture when a Codex skill needs repository grounding without repeating the same facts in
> every `SKILL.md`.
>
> **Last verified:** 2026-12-16
> **Primary grounding docs:** `README.md`, `docs/roadmap/data/*.yml`,
> `docs/roadmap/generated/ROADMAP_SUMMARY.md`, `docs/product/meridian-design-document.md`,
> `docs/architecture/meridian-development-intelligence-framework.md`
>
> The section between the `shared-context` markers is identical in all three copies:
> `.claude/skills/_shared/project-context.md` (canonical, edit it first),
> `.codex/skills/_shared/project-context.md`, and `.agents/skills/_shared/project-context.md`.
> After editing the canonical section, run `python build/scripts/ai/generate-guidance.py --write`.
> Check freshness with `python build/scripts/ai/generate-guidance.py --check`; the existing
> `build/scripts/docs/check-ai-inventory.py` gate also detects drift. Host-specific guidance stays
> outside the generated section and is preserved byte-for-byte.

<!-- shared-context:begin — identical in .claude/, .codex/, and .agents/ copies; check-ai-inventory.py enforces it -->

## Generated file delivery

Run `python build/python/cli/buildctl.py regen --fix` after merging. Commit reviewed views only;
declared machine inventories and workstation builds are CI artifacts. Preserve reviewed source
hashes. See `docs/engineering/generated-output-delivery.md` for the exact ownership policy.

## Platform Snapshot

- Meridian is the self-hosted .NET 10 operating system for a principal-run investment office, where
  one person owns the decisions, records and result (`DEC-PRINCIPAL-OFFICE-001`, charter Section
  0.12). Fund management is a specialization kept for a later stage, not the root model.
- Rank work by the four W15 outcomes, in order: reconciled holdings and returns, entity books and tax
  records, decision records, then a first bounded live strategy. Security, backup and data-integrity
  work always qualifies. Selling Meridian to other firms ranks no work now.
- Do not extend roadmap rows with status `paused` until their `resume_when` event; fix breakage only.
- The repository is public: never put real account data, holdings or personal financial detail in
  source, fixtures, docs, issues or PRs.
- The repo already contains strong provider, storage, replay, backtesting, execution, ledger,
  QuantScript, MCP, and workstation foundations.
- Current delivery direction is evidence-led: use current source, the roadmap registry, and the
  design charter to decide whether a prior baseline, named productization target, or later expansion
  lane is the right scope.
- Treat prior baselines and named productization targets as roadmap/status evidence, not development
  ceilings.
- Expansion lanes such as Backtesting Studio, live-readiness, treasury payment execution,
  alternative asset operations, forecasting/scenario engines, client portal, and
  no-code workflow design can proceed only when they serve a W15 outcome or the user directs them.
- Enterprise risk, research-data provision, and investment advice are in project scope under
  `DEC-SCOPE-EXPANSION-001` (2026-12-14); each enters delivery through registry rows with their own
  licensing, regulatory, and acceptance evidence.
- MDIF is the required context spine for broad generation, domain modeling, workflow design, and
  architecture-sensitive refactors: load the MDIF framework, vision, domain model, relevant domain
  dictionary pages, and context packs before implementation.
- The browser workstation in `src/Meridian.Ui/dashboard/` is the lead operator UI lane; deliver new
  workflows there.
- The WPF desktop workstation in `src/Meridian.Wpf/` is paused (`DEC-UI-LANE-004`): keep it building,
  tested and compatible with shared contracts, and fix breakage, but add no new surfaces or parity
  work until `W8-WPF-PARITY-001` resumes.
- Browser production assets are built into `src/Meridian.Ui/wwwroot/workstation/`.
- `src/Meridian.Ui.Services/` and `src/Meridian.Ui.Shared/` provide shared API/read-model layers
  that should support the browser workstation and the retained WPF workstation without duplicating
  business logic.
- **No mobile development lane:** do not create mobile applications, mobile-specific product
  surfaces, native iOS/Android clients, MAUI clients, React Native clients, Flutter clients, or
  mobile-first workflows. Responsive browser validation is allowed only to keep the browser
  workstation usable at supported viewport sizes.
- Keep top-level operator navigation to seven workspaces: `Trading`, `Portfolio`, `Accounting`,
  `Reporting`, `Strategy`, `Data`, and `Settings`. Legacy `Research`, `Data Operations`, and
  `Governance` names remain compatibility aliases, not visible root workspaces.

---

## Planning Source Of Truth

Read these before changing skills, agents, or workflow guidance:

- `README.md`
- `docs/README.md`
- `docs/roadmap/README.md`
- `docs/roadmap/data/*.yml`
- `docs/roadmap/generated/ROADMAP_SUMMARY.md`
- `docs/roadmap/generated/roadmap-register.md`
- `docs/product/meridian-design-document.md`
- `docs/product/README.md`
- `docs/engineering/blueprints/README.md` (the single Plans and Blueprints Register)
- `docs/architecture/meridian-development-intelligence-framework.md`
- `docs/architecture/meridian-vision.md`
- `docs/architecture/meridian-domain-model.md`
- `docs/architecture/project-structure.md`
- `docs/architecture/module-map.md`
- `docs/architecture/mvvm-guidelines.md`
- `docs/domain/README.md`
- `docs/ai/context/README.md`
- `docs/prompts/repo-maintenance-prompts.md`
- `docs/status/README.md` for migration routing only

---

## Source Documentation Mesh

- Active documentation is organized around `docs/start/`, `docs/product/`, `docs/engineering/`,
  `docs/operators/`, `docs/ai/`, `docs/roadmap/`, `docs/source/`, `docs/reference/`, and
  `docs/generated/`. Treat `docs/status/` and `docs/development/` as canonical
  only when linked from those indexes or registry-owned workflows. Use the Plans and Blueprints
  Register at `docs/engineering/blueprints/README.md` to find active and historical plans.
- Roadmap truth lives in `docs/roadmap/data/*.yml`; generated roadmap views live in
  `docs/roadmap/generated/`.
- Source/module truth lives in `docs/source/data/*.yml`; registered modules have local
  `src/**/README.md` files with purpose, ownership, diagrams, roadmap traceability, TODOs, and
  validation commands.
- Before editing `src/**`, read the nearest source README, identify the module ID in
  `docs/source/data/source-modules.yml`, and update source README or registry records when behavior,
  validation, ownership, diagrams, or TODO scope changes.
- Do not hand-edit generated roadmap/source docs. Update registry data or renderers under
  `build/scripts/docs/`, then rerun the narrow generator.
- Use `python3 build/scripts/docs/mark-stale-docs.py --write --summary` to mark registered modules
  whose code or README hashes need documentation review.
- Use `python3 build/scripts/docs/validate-doc-hashes.py --summary` to detect code/docs drift for
  registered modules. Refresh reviewed stale module entries with
  `python3 build/scripts/docs/validate-doc-hashes.py --write-module <MODULE_ID> --summary`;
  reserve broad `--write --summary` for a full accepted-baseline review.

---

## Useful Commands

```bash
dotnet restore Meridian.sln /p:EnableWindowsTargeting=true
dotnet build Meridian.sln -c Release --no-restore /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests -c Release /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.FSharp.Tests -c Release /p:EnableWindowsTargeting=true
npm --prefix src/Meridian.Ui/dashboard run test
npm --prefix src/Meridian.Ui/dashboard run build
bash scripts/ci.sh
pwsh ./scripts/dev/desktop-dev.ps1
pwsh ./scripts/dev/run-desktop.ps1 -Fixture
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/dev/validate-wpf-dev.ps1
dotnet run --project src/Meridian/Meridian.csproj -- --mode desktop --http-port 8080
gh workflow run targeted-test.yml --ref <branch> -f mode=dotnet-filtered -f dotnet_project=tests/Meridian.Tests/Meridian.Tests.csproj -f dotnet_filter="FullyQualifiedName~<TestClassOrMethod>"
python3 build/scripts/ai-repo-updater.py known-errors
```

GNU Make targets are optional convenience wrappers. In Windows shells where `where.exe make` finds
nothing, use the direct `dotnet`, `npm`, `pwsh`, and `python` commands above instead of `make ...`.

Prefer the narrowest validation command that matches the touched files.

For incremental .NET iteration, `buildctl.py recommend-validation` selects a stable session profile
per test project; add `--fresh` for independent-output recommendations. The local full gate overlaps
the .NET/browser pair within a bounded resource budget and runs docs/workflows afterward; `--jobs 1`
selects serial execution. `bash scripts/ci.sh --cold` measures fresh build outputs with dependency
caches retained. Warm edit-to-result timing requires an explicit edit-start timestamp. See
`docs/development/build-observability.md` for measurement definitions and retained evidence.

Scale local validation to the risk tier in `docs/ai/solo-developer-workflow.md#verification-tiers`:
the full `bash scripts/ci.sh` aggregate is optional at Level 1, recommended at Level 2, and run when
practical at Level 3 or for build/CI-tooling changes; state which checks ran and which did not.
GitHub Actions `Meridian CI / quality-gate` is the authoritative merge result. Local work may happen on `main` when the user explicitly requests
it or the checkout is intentionally operating there, but PR-ready publishing should flow through a
`codex/<short-task-name>` or `claude/<short-task-name>` branch (either agent prefix is accepted)
and PR targeting `main` unless GitHub repository rules explicitly
allow the requested protected-branch flow.
When local CPU, memory, disk, dependency restore, or MSBuild lock contention makes validation
unreliable, push the branch and use the GitHub-hosted `Targeted Test` workflow as the remote proof
tool before retrying broad local scripts. Select a whitelisted `mode`; for .NET slices, use
`mode=dotnet-filtered` with a repo-relative test project under `tests/` plus `dotnet_filter`.
After a timed-out generation, build, or test attempt, run
`python build/python/cli/buildctl.py validation-status --summary`, then `dotnet build-server
shutdown`; stop only abandoned repo-owned `dotnet`, `MSBuild`, `testhost`, `csc`, or
`VBCSCompiler` PIDs whose command lines clearly point at this checkout before retrying local
validation.

---

## Solution Map

- `src/Meridian/`: primary host entry point, CLI, desktop-local API host
- `src/Meridian.Application/`: orchestration, pipeline, commands, config
- `src/Meridian.Contracts/`: DTOs and cross-project contracts
- `src/Meridian.Core/`: configuration, exceptions, logging, serialization
- `src/Meridian.Domain/`: collectors, events, domain logic
- `src/Meridian.FSharp/`: F# domain models and calculations
- `src/Meridian.Infrastructure/`: provider adapters, resilience, HTTP integration
- `src/Meridian.ProviderSdk/`: provider-facing contracts such as `IMarketDataClient`
- `src/Meridian.Storage/`: WAL, sinks, archival, lineage, packaging
- `src/Meridian.Backtesting/`, `src/Meridian.Backtesting.Sdk/`: replay and backtesting SDK
- `src/Meridian.Execution/`, `src/Meridian.Execution.Sdk/`: execution and broker abstractions
- `src/Meridian.Ledger/`, `src/Meridian.FSharp.Ledger/`: ledger and accounting surfaces
- `src/Meridian.Risk/`: pre-trade risk validation
- `src/Meridian.Strategies/`: strategy lifecycle, run storage, shared read models
- `src/Meridian.QuantScript/`: strategy analytics scripting and charting-oriented tooling
- `src/Meridian.Mcp/`: active MCP host, tools, and resources
- `src/Meridian.Ui/dashboard/`: browser-based operator workstation
- `src/Meridian.Ui/wwwroot/workstation/`: built web workstation assets served by the
  `src/Meridian/` host (`src/Meridian.Ui/` is a folder with no project file)
- `src/Meridian.Ui.Services/`, `src/Meridian.Ui.Shared/`, `src/Meridian.Wpf/`: shared UI
  services, workstation endpoints, and the active WPF desktop shell
- `tests/`: cross-platform, F#, UI-service, and WPF test projects
- `benchmarks/`: BenchmarkDotNet performance suites

The retired Chief of Staff runtime and `Meridian.McpServer` are not part of the tree: their archive
copies were removed by the 2026-09-11 archive cleanup (`982eea2d`) and are recoverable from commit
`8a420730`. Do not route new implementation work to them.

---

## Verified Entry Points

- Main host: `src/Meridian/Meridian.csproj`
- Minimal MCP host: `src/Meridian.Mcp/Meridian.Mcp.csproj`
- Ledger reads over MCP: for a question about a strategy run's ledger (keyed by `runId`), use
  `get_run_trial_balance`, `get_ledger_trial_balance`, `get_ledger_accounts`,
  `get_ledger_running_balance`, `get_ledger_journal`, `get_symbol_ledger` or
  `get_run_ledger_integrity`. For the posted accounting books (keyed by `periodId`), use
  `get_posted_ledger_journal`, `get_posted_trial_balance`, `get_posted_running_balance` or
  `get_ledger_completeness`. To see which accounting policy and rule posting would select for a fund
  scope, use `explain_accounting_policy_resolution`; to compare two policy versions, use
  `compare_accounting_policy_versions`. All are read-only and go through the workstation API. Never read journal
  files directly. The question-to-tool table is under "Ledger tool routing" in
  `src/Meridian.Mcp/README.md`.
- Operations reads over MCP: to triage a session or investigate an exception, use
  `get_operator_inbox`, `get_page_readiness`, `get_feature_capabilities`, `list_reconciliation_breaks`, `get_reconciliation_break`,
  `get_reconciliation_break_history`, `get_close_readiness`, `search_security_master`,
  `get_security_master_record`, `get_security_master_history` or `search_audit_trail`. They are
  GET-only through the operator's own workstation session; none assigns, resolves, approves or
  posts. A "not found or not visible" answer is not evidence that a record does not exist. The
  question-to-tool table is under "Operations tool routing" in `src/Meridian.Mcp/README.md`.
- Capability reads over MCP: before proposing an order or a data, pricing or accounting action, use
  `get_execution_order_terms`, `get_execution_gateway_health`, `get_provider_capability_matrix`,
  `get_instrument_capability_availability`, `get_backtest_support` or `get_multi_asset_coverage` to check what the routed
  gateway accepts, whether it is connected, which provider implements a capability for an instrument
  type, whether that capability is usable here now, whether a symbol can be backtested, and which workflows an asset class is ready for. Declared support is not configuration, entitlement, connection or authority; use
  `get_setup_readiness` for prerequisites. The table is under "Capability tool routing" in
  `src/Meridian.Mcp/README.md`.
- Portfolio reads over MCP: to answer what the operator's accounts hold, how exposed they are, whether
  the trading desk is ready, or which cash-ladder scenarios exist, use `get_portfolio_positions`,
  `get_portfolio_exposure`, `get_symbol_exposure`, `get_trading_readiness` or
  `get_cash_ladder_scenarios`. They are GET-only through the operator's session. Exposure is cost
  basis times multiplier. Readiness is never authority to trade. The
  table is under "Portfolio tool routing" in `src/Meridian.Mcp/README.md`.
- Strategy-run reads over MCP: to find runs or ask whether a paper or live run is behaving like its
  research, use `list_strategy_runs`, `compare_run_with_research`,
  `get_strategy_revision_assessment`, `get_strategy_version_diff`, `get_strategy_run_attribution` or
  `get_strategy_run_review_packet`. To read the reviews retained for a run or ask which deployed runs
  need a reviewer, use `get_strategy_run_reviews` or `get_strategy_run_review_queue`; neither can
  record a review. To read what a run has done so far, while it runs, use
  `get_strategy_run_monitoring`; it cannot pause or stop a run. To read the deployment draft a run was approved under, or whether a draft can
  be cited by a promotion, use `get_strategy_run_deployment_drafts` or
  `get_strategy_deployment_draft`; neither can write a draft. They are GET-only through the operator's session; none starts,
  stops, promotes or approves a run. Comparison readings are observations, not a statistical test or
  a cause. The question-to-tool table is under "Strategy-run tool routing" in
  `src/Meridian.Mcp/README.md`.
- Paper-session reads over MCP: to list paper sessions or explain what a session's fills cost, use
  `list_paper_sessions` or `get_paper_session_tca`. They are GET-only through the operator's
  session. Relay the commission rate over fills that reported a commission when coverage is
  partial; the analysis has no arrival-price or market-impact benchmark. The table is under
  "Paper-session tool routing" in `src/Meridian.Mcp/README.md`.
- Web workstation dashboard: `src/Meridian.Ui/dashboard`
- Host-served workstation route: `http://localhost:8080/workstation/`
- Active WPF desktop workstation: `src/Meridian.Wpf/Meridian.Wpf.csproj`

---

## Desktop Persistence Baseline

- Installed WPF builds store runtime config at `%LocalAppData%\\Meridian\\appsettings.json`; the
  repo-local `config/appsettings.json` path is the normal CLI, server, and development config
  surface.
- Relative `DataRoot` values resolve from the active config file base via
  `MeridianPathDefaults.ResolveDataRoot`, not from the executable directory.
- `Storage.BaseDirectory` is legacy migration input only; new code and docs should prefer top-level
  `DataRoot`.
- Desktop-retained artifacts such as workspace state, watchlists, credentials, activity logs,
  collection sessions, symbol mappings, schema dictionaries, and catalog metadata should stay under
  the resolved external config and data roots so upgrades do not depend on the install directory.
- Provider credentials saved by browser workstation flows use the shared encrypted
  `IProviderCredentialStore` under the resolved data root; environment variables are read-only
  legacy fallback and new flows must not write provider secrets to user-level env vars.
- Wizard review/save flows should use `AppConfigJsonOptions` plus `ConfigStore` so previewed JSON
  and persisted config share the same serializer and resolved config path.
- Paper-session order history is lifecycle-sensitive metadata; await the durable append before
  treating an order update as committed.

---

## Key Abstractions

- `src/Meridian.ProviderSdk/IMarketDataClient.cs`: streaming provider contract
- `src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs`: historical/backfill
  provider contract
- `src/Meridian.Storage/Interfaces/IStorageSink.cs`: persistence sink contract
- `src/Meridian.Application/Pipeline/EventPipeline.cs`: hot-path channel coordinator
- `src/Meridian.Storage/Archival/WriteAheadLog.cs`: WAL durability
- `src/Meridian.Storage/Archival/AtomicFileWriter.cs`: crash-safe file writes
- `src/Meridian.Core/Serialization/MarketDataJsonContext.cs`: source-generated JSON context
- `src/Meridian.Execution/Interfaces/IOrderGateway.cs`: order routing abstraction
- `src/Meridian.Risk/IRiskRule.cs`: pre-trade rule contract
- `src/Meridian.Strategies/Interfaces/IStrategyLifecycle.cs`: strategy lifecycle contract
- `src/Meridian.Strategies/Services/StrategyRunReadService.cs`: shared run read-model seam
- `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs`: shared workstation surface
- `src/Meridian.Wpf/Shell/`: WPF shell route, launch, session, refresh, and presentation seams
- `src/Meridian.Wpf/ViewModels/MainPageViewModel.cs`: WPF desktop shell view model and
  workstation navigation anchor

---

## Review Guardrails

- Preserve `CancellationToken`, nullability, and async flow.
- Use structured logging, not string interpolation inside log calls.
- Use `IOptionsMonitor<T>` for runtime-mutable configuration.
- Use ADR-014 source-generated JSON serialization.
- Use `EventPipelinePolicy.*.CreateChannel<T>()`, not ad hoc channels.
- Route durable storage through WAL or `AtomicFileWriter`, not direct file writes.
- Avoid constructor sync-over-async and fire-and-forget persistence on lifecycle-sensitive
  services; await initialization and terminal metadata writes at the service boundary.
- Do not add package versions directly to project files; central package management lives in
  `Directory.Packages.props`.

CI/CD ownership: Meridian CI runs the four canonical `scripts/ci.sh` lanes; legacy CI
runs Secret Scan and nightly/manual coverage. See `docs/engineering/ci-cd-optimization.md`
for measurement gates, human governance review, and the separate administrator rollout.

Require a successful `Meridian CI / quality-gate` on the exact PR head SHA before merge.
A pending, cancelled, skipped, or missing check does not qualify.
The four-lane `Meridian CI / quality-gate` keeps its identity. The always-reported
`Meridian CI / integration-gate` companion reports service-backed PostgreSQL tests shared with
Production Certification, including pull requests and merge groups.

<!-- shared-context:end -->

---

## Codex-Specific Guidance

Everything below applies only to Codex hosts and is not mirrored.

### Codex Planning Anchors

Use these together before changing AI guidance, routing, or workflow-oriented skills:

- `AGENTS.md`
- `CLAUDE.md`
- `.codex/AGENTS.md`
- `.codex/skills/_shared/codex-execution-contract.md`
- `docs/ai/codex/memory-system.md`
- `.codex/memory/index.yml`
- `.codex/memory/tasks/*.yml`
- `.codex/memory/goals/*.yml`
- `.github/copilot-instructions.md`
- `.github/agents/implementation-assurance-agent.md`
- `.github/workflows/README.md`
- `.claude/skills/_shared/project-context.md`
- `.agents/skills/_shared/project-context.md`
- `README.md`
- `docs/README.md`
- `docs/start/README.md`
- `docs/product/README.md`
- `docs/product/meridian-design-document.md`
- `docs/architecture/meridian-development-intelligence-framework.md`
- `docs/architecture/meridian-vision.md`
- `docs/architecture/meridian-domain-model.md`
- `docs/domain/README.md`
- `docs/ai/context/README.md`
- `docs/engineering/README.md`
- `docs/operators/README.md`
- `docs/documentation-ownership.md`
- `docs/architecture/project-structure.md`
- `docs/architecture/module-map.md`
- `docs/architecture/mvvm-guidelines.md`
- `docs/prompts/repo-maintenance-prompts.md`
- `docs/roadmap/README.md`
- `docs/roadmap/data/roadmap-items.yml`

### Codex Memory Routing

- For memory-aware Codex tasks, inspect `.codex/memory/index.yml` before loading durable memory.
- Use `.codex/memory/tasks/<task-id>.yml` descriptors when the task has a named scope, prompt
  family, issue, or planned-path boundary; use `.codex/memory/goals/<goal-id>.yml` inventories for
  long-running goals that need progress, evidence, blockers, next actions, and promotion candidates
  across compaction or continuation.
- Load only memory entries selected by the descriptor, current intent, selected skill, changed
  paths, branch, or explicit tags. Do not load the full memory store as startup context.
- Canonical docs, source code, tests, scripts, applicable `AGENTS.md` files, and selected
  `SKILL.md` files remain authoritative when memory is stale or conflicts.
- When memory routing is used, include a compact receipt with selected memory IDs, match reasons,
  stale warnings, active-goal progress count, and task or branch entries skipped because scope did
  not match.
- After changing `.codex/memory/index.yml`, indexed Markdown entries, task descriptors, goal
  inventories, or memory validation tooling, run `python build/scripts/docs/check-codex-memory.py
  --summary`; use `--task <descriptor> --receipt --summary` or `--goal <inventory> --receipt
  --summary` when validating task or goal routing.

### Codex Validation Stack

For Codex skill, catalog, prompt, docs-automation, or AI workflow changes, prefer this deterministic
validation stack before broad build or test runs:

```bash
python build/scripts/docs/check-codex-skills.py --summary
python build/scripts/docs/check-codex-memory.py --summary
python build/scripts/docs/check-codex-memory.py --task .codex/memory/tasks/example.yml --receipt --summary
python build/scripts/docs/check-codex-memory.py --goal .codex/memory/goals/example.yml --receipt --summary
python -m unittest build.scripts.docs.tests.test_check_codex_memory
python build/scripts/docs/check-ai-inventory.py --summary
python build/scripts/docs/validate-skill-packages.py
python build/scripts/docs/validate-roadmap-registry.py --summary
python build/scripts/docs/validate-source-readmes.py --summary
python build/scripts/docs/scan-source-todos.py --summary
python build/scripts/docs/mark-stale-docs.py --write --summary
python build/scripts/docs/validate-doc-hashes.py --summary
python .codex/skills/meridian-implementation-assurance/scripts/run_evals.py --all --dry-run --json
git diff --check
```

If `make` is unavailable in the local Windows shell, run the underlying Python command directly and
report that the wrapper was not available.

### Codex Skill Routing

Use `.codex/skills/` as the canonical repo-local Codex skill set. Keep the public skill names stable
and choose the narrowest lane that matches the user's request:

| Lane | Skill | Boundary |
| --- | --- | --- |
| Orient | `meridian-repo-navigation` | Route the task, name owners and docs, then hand off. |
| Ideate | `meridian-brainstorm` | Generate options; do not turn one option into a spec. |
| Plan | `meridian-blueprint` | Turn one selected idea into a decision-complete technical design. |
| Implement or verify | `meridian-implementation-assurance` | Build or certify work with evidence, docs sync, and deterministic gates. |
| Review | `meridian-code-review` | Report bugs, regressions, missing tests, and architecture drift before summaries. |
| Test | `meridian-test-writer` | Add scenario-first tests in the right project and validation lane. |
| Provider | `meridian-provider-builder` | Build or extend provider adapters and hand off to assurance for rollout proof. |
| Roadmap | `meridian-roadmap-strategist` | Reconcile product direction, waves, and target-state docs from repo evidence. |
| Cleanup | `meridian-cleanup` | Preserve behavior while removing dead code, duplication, or stale guidance. |
| Simulated user review | `meridian-simulated-user-panel` | Critique concrete artifacts with canonical roles, label simulation, and separate verified evidence, inference, and missing proof. |
