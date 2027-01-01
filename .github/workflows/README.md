# GitHub Workflows

CI quality controls and administrator rollout are maintained in
[CI/CD ownership and rollout](../../docs/engineering/ci-cd-optimization.md). The canonical
workflow lane runs actionlint and enforces full-SHA external action references. The manual
`ci-concurrency-benchmark.yml` collects five comparable pairs; it never promotes concurrency.
Its repository-wide concurrency group lets the active benchmark finish before another
starts. GitHub retains only the latest pending dispatch, not a FIFO queue.

Legacy `CI` separates PR, push, merge-group, scheduled and manual concurrency groups,
so main pushes cannot cancel scheduled/manual coverage. Meridian CI and Documentation
Automation also isolate manual runs from ordinary push cancellation. `Targeted Test` and
`Roadmap Tools (Manual)` hash the exact ref, commit and full input selection to group
duplicate expensive jobs while keeping distinct selections independent. Running jobs
finish; only the latest pending duplicate is retained. See
[dispatch behavior](../../docs/engineering/ci-cd-optimization.md#dispatch-isolation-and-duplicate-work).

`pipeline-benchmark.yml` runs the bounded PRD-112 pipeline stage budgets (on matching pull
requests, nightly on `main`, or manually) on the recorded Linux/.NET profile and retains commit-bound full measurements and validator
verdicts for 30 days, including failures. These are routine diagnostics; adopted baselines
or certification evidence need separate governed preservation before expiry. See
[reproduction, retention rationale and storage measurement](../../docs/engineering/pipeline-benchmark.md).
Its workflow changes require **human governance review**. Sustained-load soak remains separate.

Meridian CI's `integration-gate` job runs the PostgreSQL-backed suites itself on pull requests
(including forks), merge groups, main pushes and manual/reusable runs, through the composite action
`.github/actions/service-backed-integrations`, and requires a successful run with complete evidence.
The one exception uses the .NET lane's change classification (the same steps, verbatim): a pull
request that changes only recognized documentation skips the suites, and the gate passes only for
that explicit, successfully classified skip.
The Meridian suite runs as the two complementary processes declared in
`integration_evidence.MERIDIAN_PROCESSES` (the serial `AtomicTaxLotJournalStoreTests` class
against its own `meridian_tax_lot` database, every other test against `meridian`), and Direct
Lending, Demo and the acceptance rehearsal run one after another in a third concurrent lane against
`meridian_companion`. `run-service-backed-integrations.py` starts one lane per database from
builds made beforehand, with isolated outputs. The four canonical `scripts/ci.sh` lanes and
their `quality-gate` remain unchanged. Production Certification runs the same action through
`service-backed-integrations.yml`.
Within the release coordinator it consumes CI's immutable integration artifact and revalidates
the exact commit/run/attempt, producer workflow, suite results, coverage and file digests.
Integration receipts hash evidence files in chunks. The Cobertura reader keeps only the
root tag and its attributes, including the line rate, and parses through the end of each
file. Malformed or truncated XML fails validation even when the opening tag is valid.
Standalone certification executes the tests itself. Reuse retains both the original receipt and
the 90-day certification artifact; a partial rerun cannot reuse an earlier attempt's evidence.
Both projects restore and execute independently, then TRX validation always rejects failed,
skipped, missing or zero-discovery results. Each run uses a disposable `postgres:17` service
with the certification connection settings, a read-only token and no production secrets. The
PostgreSQL image is pinned by digest.

`Secret Scan` runs the pinned Gitleaks scanner through `build/scripts/ci/scan-commit-secrets.py`.
Pull requests and pushes to `main` scan every non-merge commit between the event's base and head,
including commits that arrived through a merged-in branch, on a blobless checkout that downloads
only the file contents those commits touch. Merge groups, release tags, release evidence and the
nightly scan the exact checkout and its complete reachable history, which needs an unfiltered
checkout. Manual runs use the upstream action, which scans every fetched ref; it is not used
elsewhere because it reads only the first 30 pull request commits along first parents, rejects merge
groups and can skip empty tag-push payloads. SARIF evidence is retained under
`commit-secret-scan-<run>-<attempt>`. A failed pull request or push scan names each finding by its
`commit:path:rule:line` fingerprint. Hand edits made inside a merge commit are scanned by the
complete scan, not by the pull request.

`ci-metrics.yml` collects the previous complete UTC day's Actions attempts and structured
generated-repair outcomes with read-only permissions. Missing access, incomplete collection and
unavailable receipts remain visible; the report makes no comparison or savings claim without
matched historical evidence. `dependency-locks.yml` produces isolated, native OS/RID NuGet lock
candidates and proves locked restore before any profile can be adopted. Neither workflow pushes
changes or modifies repository rules.

`design-system-package.yml` checks the vendored design-system package when its paths change:
generated-file freshness, export integrity, the dashboard asset projection and Chromium
regressions in `package-integrity`, and the whole-release validator plus retained Python suite
in `release-governance`, which exits with their real status. Neither job is a
required check and the canonical lanes are unchanged. Its workflow changes require **human
governance review**. See [ownership](../../docs/engineering/ci-cd-optimization.md#design-system-package).

Canonical `verify-docs` owns automatic documentation checks, generation and reviewed-output freshness on PRs,
main pushes and merge groups. Pull requests into the scheduled-task ledger branch
(`claude/scheduled-task-ledger`) are exempt: the step reports success without running the lane. Documentation Automation uses the same catalog and checker only
for manual refreshes. Generated conflict recovery has a separate explicit policy;
protected prose and reviewed hashes retain their own merge and review rules. See the
[recovery guide](../../docs/engineering/generated-merge-recovery.md).

Machine-only outputs are ignored and exported under `artifacts/docs/generated/` with revision/digests.
The browser lane builds and validates the bundle; the .NET lane consumes that same-run artifact
before project evaluation. Local merges use `buildctl.py regen --fix` via the installed hook.
See [file-by-file delivery](../../docs/engineering/generated-output-delivery.md). CI governance
changes require human review; required lane identities and publisher write boundaries remain.

Meridian keeps the Actions surface scoped to the current .NET 10 solution, browser workstation,
retained Windows desktop shell, provider smoke checks, safe publish output, release packaging, and
documentation/diagram refreshes. Older automation for AI review, Docker publishing, stale issue
handling, and broad scheduled jobs was removed because it either duplicated CI, depended on
obsolete project assumptions, or performed automation outside the current build/test/publish/docs
scope.

## Dependency caches and artifacts

`meridian-ci.yml` caches NuGet packages using project files, nested shared build/package
properties and targets, lockfiles, the case-sensitive `NuGet.Config`, and `global.json`.
Restore still runs after every cache hit so cached packages never replace dependency validation.
The browser lane prefers cached npm tarballs while retaining `npm ci`, optional packages,
lockfile integrity checks, and npm's normal audit behavior. The docs and workflow lanes share
pip download caches keyed by the docs and CI requirements files; both install their pinned
requirements on every run. The workflow lane also installs Pillow to run screenshot validation.

The shared composite action `.github/actions/setup-dotnet-nuget` installs the `global.json` SDK
and restores that same NuGet cache key. Workflows whose setup is exactly that adjacent pair use it
after `actions/checkout`; a step `id: nuget` still exposes `outputs.cache-hit`. `meridian-ci.yml`
and workflows with interleaved steps, `dotnet-version` inputs, conditions, or no cache keep their
inline steps, so the inline key must change together with the composite action's key.
Workflow hygiene applies the same SHA-pin rule to external actions inside local composite actions,
and rejects an action repository pinned to more than one commit across workflows and composite
actions. Dependabot updates both locations in one grouped pull request.

Browser CI reads its supported Node version from `.nvmrc`, which the doctor prerequisite checker
also uses. Every local CI lane runs the shared `build/python/prerequisites.py` preflight before
restore, build, or npm installation. See [prerequisite profiles](../../docs/engineering/README.md#prerequisite-checks)
for required tools, pinned Python packages, and remediation commands.

Publish Smoke installs Node.js and restores npm's cache
only for `web-workstation`, the publish path that actually builds the browser bundle;
collector and desktop publication still run their publish and release-evidence steps.

Lane artifacts use compression level 1 to reduce compression CPU time, with a possible increase
in archive size. Browser evidence includes the actual Vite output in
`src/Meridian.Ui/wwwroot/workstation/` plus build logs; workflow evidence also retains its hygiene
log. The .NET lane skips PRs only when the complete git diff contains recognized narrative docs
or diagram/image assets. Root Markdown and those assets under `docs/` and `archive/docs/`
qualify; source, build/workflow changes, metadata and unknown paths require .NET. Empty diffs
also require .NET. Main, merge queues and manual runs always run it. The stable `quality-gate`
always reports, requires successful change detection, and accepts only that explicit .NET skip;
failed, cancelled or unexpectedly skipped lanes fail the gate. Cache savings depend on cache warmth
and network conditions; compare lane durations in `artifacts/ci-summary/` and Actions step timings
before claiming an end-to-end speedup.

## Canonical lane mapping

| Lane | Workflow alignment |
| --- | --- |
| `bootstrap` | Local-only lane (`make bootstrap`); no dedicated hosted workflow. |
| `quality-gate` | `Meridian CI` (`meridian-ci.yml`) fans out parallel evidence lanes and finishes with one stable `quality-gate` aggregator. `quality-gate` is one of four GitHub Actions contexts the administrator rollout in [CI/CD ownership and rollout](../../docs/engineering/ci-cd-optimization.md#administrator-rollout) asks to be required for `main` (`quality-gate`, `Secret Scan`, `Analyze csharp`, `Analyze javascript-typescript`); `integration-gate` is an optional companion. Before merging, verify that `quality-gate` succeeded on the exact PR head SHA. Required contexts are set in repository settings, not by these files; the owner confirms them, and path-filtered specialist checks are not required. Which tier of local verification applies to a change is defined in [solo-developer workflow](../../docs/ai/solo-developer-workflow.md#verification-tiers). |
| `verify-dotnet` | `Meridian CI` .NET lane plus local `bash scripts/ci.sh --lane verify-dotnet`. |
| `verify-browser` | `Meridian CI` browser lane plus local `bash scripts/ci.sh --lane verify-browser`. |
| `verify-docs` | `Meridian CI` (in the shared `verify-docs-workflows` job) owns automatic docs/source/AI, rules/memory, diagram generation, dashboard regression and freshness checks. Documentation Automation is manual-only; Roadmap Source Docs retains phase scope/schema checks and standalone manual generation. |
| `verify-workflows` | `Meridian CI` workflow hygiene lane plus lane manifest validation, run after the docs lane in the shared `verify-docs-workflows` job. |
| `verify-fast` | `make verify-fast` and `bash scripts/ci.sh --lane verify-fast` both run the complete `verify-dotnet` and `verify-browser` lanes, including their static ratchets. |
| `targeted-test` | `Targeted Test` (`targeted-test.yml`) for manually dispatched GitHub-hosted curated lanes. |
| `schema-control` | `PostgreSQL Schema Control` (`schema-control.yml`) for migration execution, catalog/policy validation, and generated schema/data-object drift checks. |
| `verify-full` | Nightly/manual CI coverage lane and local `make verify-full`. |
| `verify-desktop` | `Windows Desktop Build` (`windows-desktop-build.yml`). |
| `verify-release` | `Publish Smoke` (`publish-smoke.yml`) and `Desktop Installer Packaging` (`desktop-installer-packaging.yml`). |
| `production-certification` | `Production Certification` (`production-certification.yml`; weekly, manual and release-candidate reusable calls only, not triggered by ordinary `main` pushes) for PostgreSQL integrations, zero-skip coverage, dependency scans, encrypted recovery drill, and same-commit docs evidence. |

`verify-dotnet` retains the web-host build, then builds all unique default test projects in
one ordinary MSBuild solution-filter invocation for the standard `Release` configuration.
The filter is derived from the validated test roster, so shared dependencies are traversed
within one build instead of restarting MSBuild for
every test project. Normal project-reference traversal and worker-payload copy targets remain
enabled. The generated filter and grouped build log are retained with the test evidence. If the
grouped build fails, serial project builds collect diagnostics; the original failure remains
fatal even if those diagnostic builds pass, and no test shards start. The runner checks that
the solution enables every selected project in `Release` without remapping its configuration.
Explicit `--project` overrides and other configurations keep the serial build path.

Hosted `verify-dotnet` and `verify-browser` each run as one job that executes the lane, proves
its roster and reports the verdict. Measured PR runs spent far longer waiting for hosted runners
than executing, and every job in a chain is a fresh wait, so the earlier builder → shard →
verdict chain (`build-workstation`, `dotnet-shard (K/N)`, `browser-shard (K/N)`) was folded
into the lane jobs. The `.NET` lane went from five queued hops before `quality-gate` to one.

`verify-dotnet` sets `MERIDIAN_CI_DOTNET_SHARD=1/1` and runs the complete
`bash scripts/ci.sh --lane verify-dotnet`, which builds and validates the workstation bundle from
the lockfile (`ensure-workstation-assets.py`) before MSBuild evaluates the host. That script only
bundles; `verify-browser` type-checks the same source. The same job then
runs `merge-dotnet-shard-summaries.py --expected-shards 1` over its own summary, which rejects the
run unless the summary matches the Actions commit (`github.sha`), run ID and attempt, the build
succeeded and every default roster entry ran exactly once. Each entry needs a successful exit,
at least one passing test, no failed or unknown outcomes and one identity per reported result.
Skipped cases still count toward the identity total. A dry run can demonstrate partitioning
but cannot satisfy this verdict. It publishes `meridian-ci-dotnet-<run>-<attempt>`: results once under
`test-results/dotnet/`, and only the lane's own summary under `dotnet-shards/`. A local or
unsharded run still executes the whole lane.

`verify-dotnet` also classifies the pull request itself with `detect-dotnet-changes.py`; there is
no separate `changes` job for any lane to queue behind. On a docs-only PR it runs, skips its .NET
steps and reports success, and `quality-gate` requires its decision to be `true` or `false`.
`integration-gate` runs the same two classification steps verbatim instead of waiting for
`verify-dotnet`; a contract test keeps them identical, so both jobs reach the same decision.
Production Certification always runs the suite.

Meridian CI runs five jobs: `verify-dotnet`, `verify-browser`, `verify-docs-workflows`,
`quality-gate` and `integration-gate`. Every job is a separate wait for a hosted runner, so the
docs and workflow lanes share one job: each lane is still its own `scripts/ci.sh` run with its own
artifact (`meridian-ci-docs-*`, `meridian-ci-workflows-*`), the workflow lane runs even when the
docs lane fails, and `quality-gate` reports both lanes and the shared job's result.

Pushes to `main` never cancel a running Meridian CI or legacy `CI` (`Secret Scan`) run. GitHub
keeps only the newest pending run per concurrency group, so **the newest commit on `main` gets a completed `quality-gate`**, and a
merge that lands while a run is in progress is covered by the next run rather than its own. Pull
request and merge-group runs still cancel superseded work. A `main` run listed as cancelled is a
pending run that a newer merge replaced before it started; it used no runner time.

CodeQL, legacy CI's `Secret Scan`, Windows Desktop Build and Roadmap Source Docs skip draft pull
requests and run on `ready_for_review`. A draft cannot merge, so the required `Secret Scan` and
`Analyze <language>` contexts are produced by the ready-for-review run; until then a draft shows
`Secret Scan` as skipped and the CodeQL contexts as expected. Generated Repair also skips drafts
(see its row below). Meridian CI still runs on drafts.

The path-filtered specialist workflows Pipeline Budget Benchmark, Demo Smoke, Golden Path
Validation, PostgreSQL Schema Control and the pull-request job of Web Screenshot Capture also skip
drafts and run on `ready_for_review` (December 14, 2026). None is a required check; each still runs
on every ready PR that matches its paths, and their nightly, scheduled and manual runs are
unchanged. `tests/scripts/test_pr_draft_gating.py` holds the full list.

The nightly `Secret Scan` uses the exact-commit scanner on `main`'s checked-out tip, so it scans
only history reachable from `main`. The gitleaks action's schedule mode scans every fetched ref,
which let an unmerged branch turn the nightly red. The scanner runs three gitleaks passes:
ordinary commits plus two-parent merge resolutions (`--diff-merges=remerge`), octopus merges
against every parent, and every merge against its first parent with rename detection off (so
content a clean merge moves out of an allowlisted path is scanned at its new path). Diffing
every merge against every parent (`-m`) did not finish inside the job's timeout
(cicd-optimization-005); the commit-scanner events get 60 minutes. The first-parent pass sets
aside a finding only when `.gitleaksignore` already clears the same path, rule and byte-identical
line text under another commit, which is what each "merge main into a branch" re-shows. The SARIF
run keeps those findings in `meridianReshownClearedFindings` beside the fingerprint that clears
each, and the step summary lists them; every other finding still fails (cicd-optimization-030).

`verify-browser` sets `MERIDIAN_CI_BROWSER_SHARD=1/1`, runs install, UI contract generation,
then the production bundle (`npm run build`, which includes the governance scan and a typecheck),
lint and the strict typecheck together, then the test files (`run-vitest-stable.mjs`), the bundle
validation and `merge-vitest-shards.mjs --expected-shards 1`, which rejects the run unless
every dashboard test file in the checkout ran exactly once with no failure. If any of the three
static checks fails, all three still report and the tests do not start.
`MERIDIAN_CI_OVERLAP_STATIC=1` makes the three overlap; local runs do them one at a time, build
first. It publishes
`meridian-ci-browser-<run>-<attempt>`, with results once under `test-results/browser/` and only the
lane's own summary under `browser-shards/`. `vitest-files.mjs` is the single definition of the
test-file roster for both the runner and the verdict. No change classification may skip it.
When a batch fails, the runner names each failed test (or test file that did not load) from the
batch's Vitest JSON report: up to ten `::error` annotations on the file, a `#### Failed tests`
table in the job summary, and `failedTests`/`failedTestTotal` in both summary files. The verdict
is unchanged; these fields only appear when something failed.

`run-dotnet-ci-tests.py --shard K/N` and `run-vitest-stable.mjs --shard K/N` still derive
deterministic disjoint slices. To shard again when runner capacity allows, restore a shard
matrix and a downstream verdict job together and raise `--expected-shards` to match; two .NET
runners with two processes each reach the floor set by the longest single test process.

The .NET lane sets `MERIDIAN_CI_TEST_MAX_PARALLEL=2` on its hosted runner, the reviewed
per-runner process count. Restore,
formatting, static checks, the web-host build, and test-project build retain their order; only
the already-built test shards overlap. The runner defaults to one test process locally and accepts an explicit
`--max-parallel` override. Each shard writes separate TRX and console logs; its temporary
fixture files are isolated outside uploaded results and removed after the process exits.
The JSON/Markdown summaries retain every result in roster order and include elapsed durations.
All shards are attempted after a test failure, and the lane fails if any shard fails. The
complete project roster, catch-all shard, and hang timeout are unchanged.

`Meridian.Tests.Ui.WorkstationEndpointsTests` starts a host for each test and xUnit runs one class
serially, so it was the longest unit in the roster: about 13 of the lane's 20 minutes on one
process. The runner now selects it as three disjoint process shards by method-name prefix
(`core-ui-workstation-endpoints-map`, `core-ui-workstation-endpoints-a-c`, and the base
`core-ui-workstation-endpoints`, which keeps every method the other two do not name, including
tests added later). The same tests run once each; only the process they run in changes. With two
processes the lane's test time is unchanged. The shorter longest shard is what lets a higher
process count help, and that promotion still follows the
[benchmark criteria](../../docs/engineering/ci-cd-optimization.md#benchmark-promotion-criteria).

Those tests no longer compile the workstation routes once per test. `SharedEndpointGraph`
(`tests/Meridian.Tests/TestHelpers/`) compiles them once per set of registered service types in a
process, and each test keeps its own services and caller identity; a local run of the whole class
fell from 12 m 55 s to 2 m 59 s with the same results. The three shards and their duration hints
are unchanged until hosted runs are observed, so the hints overstate those shards for now. Set
`MERIDIAN_ENDPOINT_GRAPH_SHARING=off` to give every test its own host again when ruling sharing
out of a failure.

`make test` and `make pre-pr` restore the solution and use the same default test-project/shard
roster as `run-dotnet-ci-tests.py`. `test-unit` remains the focused C# iteration command.

Demo Smoke builds the focused `Meridian.Demo.Tests` project instead of compiling all of
`Meridian.Tests` and filtering execution. Its 26 cases retain their existing assertions and
namespaces. The CLI seed keeps normal `dotnet run` restore/build behavior; serve and reset
reuse that Release output with `--no-build`, with the same cleared environment defaults.
The solution and canonical test roster include the project, and the shared PostgreSQL gate
runs its eight integration cases as the required `demo-integrations` evidence suite.

Golden Path runs browser parity and the pilot harness in parallel on matching ready PRs,
nightly on `main` and on manual dispatch. Browser W4 Parity also runs the independent DK1
packet and signoff script tests with Python 3.12 and PowerShell. Windows Desktop Build
has separate PR filters and a nightly schedule. Only manual Golden Path runs execute
`WPF W4 Acceptance`. The stable `Pilot Acceptance Evidence` gate requires both Ubuntu jobs
and exactly the expected Windows result (success on dispatch, skipped on PRs and schedule).
Unknown events fail. Both filtered .NET suites must produce passing, skip-free TRX evidence.
Before upload, the pilot job checks that the harness reports all stages ready, its Markdown
identifies the same report pack and stage rows, and the dashboard JSON and Markdown match that evidence.
Verification reads all four reports without regenerating them.
Uploads still run on failure for diagnosis. Partial uploads cannot satisfy the gate.
These scheduling changes require
human governance review. Compare hosted job timings separately from runner queue delays before
claiming a speedup.

## Active Workflows

| Workflow | File | Trigger | Purpose | Artifacts |
| --- | --- | --- | --- | --- |
| Meridian CI | `meridian-ci.yml` | Pull requests to `main`, pushes to `main`, merge queue groups, manual | Runs `.NET` and browser workstation (one job each that runs the lane and proves its roster) and the docs/source/AI and workflow-hygiene lanes (one shared job) in parallel, then reports the stable `quality-gate` aggregator. Its `integration-gate` job runs the shared PostgreSQL integration action itself and reports the result. Required-check changes need administrator rollout and human review. | Lane summaries, build logs, TRX summaries, docs outputs, workflow-hygiene and PostgreSQL integration evidence |
| Service-backed Integrations | `service-backed-integrations.yml` | Reusable calls from Production Certification | Runs the `.github/actions/service-backed-integrations` composite action (also used directly by Meridian CI's `integration-gate`): the Meridian, Direct Lending, Demo and acceptance-rehearsal integration projects independently against disposable PostgreSQL, runs the Meridian suite as two declared processes with separate databases, validates every TRX, all four required suite prefixes and both process prefixes, and retains coverage plus schema evidence for each database. The acceptance-rehearsal suite also retains one evidence bundle per scenario. Fork PRs use the event commit and read-only permissions without production secrets. | TRX/Cobertura/skip evidence, PostgreSQL schema dump and table/migration-ledger inventories |
| CI | `ci.yml` | Pull requests, pushes to `main`, merge groups, nightly, manual | Runs Secret Scan on PRs, main pushes (every new non-merge commit) and merge groups (complete history). Nightly/manual `main` runs retain full coverage and scenario evidence; canonical Meridian CI owns .NET/browser/docs checks. | Secret scan SARIF/evidence and nightly coverage artifacts |
| CodeQL | `codeql.yml` | Pull requests, merge groups, daily `main` schedule, manual, reusable release gate | Runs GitHub CodeQL static analysis for C# and JavaScript/TypeScript. Both languages use `build-mode: none`; C# restores with the .NET 10 SDK from `global.json` first so package references resolve. On pull requests, `detect-codeql-languages.py` skips a language whose analysis the change cannot affect (documentation for both; dashboard-only changes for C#; .NET source and project files for JavaScript/TypeScript). The required `Analyze <language>` check still runs and passes; unknown paths and empty diffs analyze, and every other event always analyzes. | Security alerts and retained SARIF evidence |
| Targeted Test | `targeted-test.yml` | Manual only | Runs a whitelisted hosted validation mode when local machine capacity, locks, or long-running suites make local validation impractical. Modes include filtered .NET, browser workstation, docs/source, WPF dev loop (optional filter or `build_only`), WPF route (`wpf_route=both` by default, or one route), and desktop smoke. | Targeted TRX, browser bundle, docs/source, WPF validation, or desktop smoke artifacts |
| Golden Path Validation | `golden-path-validation.yml` | Golden-path contract or browser W4 changes on pull requests, nightly `main` schedule, or manual | Runs browser `test:w4` and the pilot harness/dashboard checks in parallel; Windows `Category=W4Acceptance` runs only on manual dispatch with separate coverage in Windows Desktop Build. The stable `Pilot Acceptance Evidence` gate requires every expected job; diagnostic evidence remains available on failure. | `pilot-acceptance-evidence`, `wpf-w4-acceptance-evidence` |
| Demo Smoke | `demo-smoke.yml` | Demo seed/CLI/onboarding changes on pull requests, nightly `main` schedule, or manual | Seeds the isolated demo workspace and boots the workstation on it, asserting the reconciliation and strategy screens render populated (HTTP 200, not empty, not 501), that seeded records survive a restart with `Seeded` provenance, and that `--reset-demo` refuses any non-demo root. A broken first-run fails here instead of a first evaluation. | `demo-smoke-evidence` |
| Windows Desktop Build | `windows-desktop-build.yml` | PR changes to WPF-facing projects (`Wpf`, `Ui.Services`, `Ui.Shared`, `Workstation.Abstractions`), the Windows-only test projects and their sources (`LifecycleSupervisor`, `Launcher`, `Setup`), and build inputs; nightly `main` schedule (whole WPF reference graph); manual | Restores and builds one isolated Windows graph in parallel (`--serial-build` restores `/m:1`), then runs the full WPF, supervisor and setup slices with separate TRX files and aggregate failure reporting. The dev-loop and route slices are subsets of full WPF and run only when named (`--slice`). Desktop smoke publish runs on the nightly schedule, manual request, or PR changes to WPF project files or the publish graph. Pull requests restore the NuGet cache without saving it. | WPF validation bundle and optional desktop smoke publish output |
| Documentation Automation | `documentation.yml` | Manual only | Explicit documentation refresh using the shared catalog, rules/memory checks, dashboard regression check and freshness validation. All automatic documentation validation belongs to Meridian CI `verify-docs`. UML binaries remain outside the required freshness delta. | Dashboard delta, generated-repair patch/drift report, maintained-generation report and logs |
| PostgreSQL Schema Control | `schema-control.yml` | PostgreSQL migrations, public contracts, schema-control registry/policies/tooling, generated database docs, or manual | Applies all registered SQL migrations to disposable PostgreSQL 16, extracts `pg_catalog`, inventories public C# data objects, evaluates policy and migration safety rules, and rejects stale deterministic manifests or diagrams. PRs compare against the event's base SHA; manual runs require `baseline_ref`. Manual `snapshot` mode uploads refresh candidates without writing to the repository. | Candidate manifests, generated docs/diagrams, policy report, schema diff, resolved baseline/candidate SHAs, and run summary |
| Roadmap Source Docs | `roadmap-source-docs.yml` | Roadmap/source/status/architecture/source-README changes, PR description/label corrections, or manual | Enforces PR phase scope and validates roadmap/source registries. Metadata edits receive a fresh scope check. Automatic rendering belongs to Meridian CI `verify-docs`; manual runs use the shared catalog and freshness checker. | Manual generation evidence |
| Roadmap Tools (Manual) | `roadmap-tools-manual.yml` | Manual only | Runs individual roadmap tooling operations on demand — fixture-enum validation, roadmap evidence-file validation, normalized render, or phase-scope enforcement — selected through the `script` dispatch input. | Normalized roadmap render output when `render`/`all` is selected |
| Maintenance | `maintenance.yml` | Workflow/docs/tooling changes, weekly schedule, manual | Validates tooling metadata and its distinct actionlint configuration. Canonical lanes own duplicate hygiene/AI contract/navigation checks on PR/push; weekly/manual Maintenance repeats those checks. Schedule/manual runs cannot be cancelled by ordinary pushes. | None |
| Dependency Lock Candidates | `dependency-locks.yml` | Restore-input PRs, manual | Generates and verifies isolated Linux portable and Windows portable/x64/ARM64 NuGet lock profiles. Adoption remains explicit after native proof and review; ordinary restores retain their defaults. | Candidate lockfiles, input fingerprints, inventory and restore logs |
| CI Operational Metrics | `ci-metrics.yml` | Daily 04:43 UTC, manual | Collects all attempts from the previous complete UTC day, reports runner/check timing and verified repair outcomes, and distinguishes missing evidence from success. Read-only; no check, protection or queue changes. | Raw API snapshot, descriptive metrics, repair causes/success cohort/backlog observations |
| Generated Repair | `generated-repair.yml` | Completed Meridian CI PR runs whose `verify-docs` flagged stale generated files (`workflow_run`); default-branch dispatch. Drafts skip. No `pull_request_target` trigger: GitHub blocks it by default in public repositories from 2026-12-02. | Configured same-repository requests hand off to trusted default-branch generation; CI-signal candidates remain artifact-only. Runs dependencies and generators in a restricted container with a disposable clone and output mount, excluding host runtime/cache credentials and Docker socket. Trusted host tooling exports bounded regular files only. Forks and unconfigured requests retain artifacts; unsupported changes retain review reasons. | Repair report, patches, request metadata and generation logs when produced |
| Generated Repair Publisher | `generated-repair-publish.yml` | Completed Generated Repair workflow; main pushes (every PR merge is one), daily 05:23 UTC, manual refresh | Validates provenance, refs, paths, generated blocks and a reproduced merge before an App writes an eligible PR branch. Per-source-run concurrency and bounded stale-ref retries preserve independent repairs. Serialized refresh scans queue every eligible stale same-repository open PR, follow API pagination and pace dispatches. Active/successful trusted requests suppress duplicates; failed/cancelled requests remain retryable. No protected-main writes. Skipped source runs do not wake it; it reapplies the draft and stale-output rules before requesting generation, and reports a neutral `review_required` run as a `review-required` outcome. Refresh skips draft PRs. | Publisher outcome, refresh dispatch counts and workflow summary |
| AI Navigation Refresh | `ai-navigation-refresh.yml` | Weekly, manual on the default ref | Coordinates navigation/recent changes, structure/workflow overview and documentation health; retains the 14-day freshness check. A separate trusted publisher opens or updates `automation/ai-navigation-refresh` using an App token so checks run. | Maintenance patch/report and ordinary refresh PR |
| Provider Validation | `provider-validation.yml` | Weekly or manual | Runs Wave 1 validation and prepares the DK1 review packet plus pending operator sign-off template. Final DK1 exit evidence remains fail-closed until the required owners sign and validate the template. | Provider validation review evidence |
| Publish Smoke | `publish-smoke.yml` | Manual, reusable release gate | Runs `build/scripts/publish/publish.ps1` for a selected Windows runtime; dispatch `project=desktop` for a standalone desktop executable. The `web-workstation`/`win-x64` lane starts the exact published artifact through an isolated production-authenticated install, fetches readiness, health, the workstation shell, and a referenced asset, then generates `release-evidence.json`. | Publish output, installed-startup receipt/probes, and release evidence manifest |
| Desktop Installer Packaging | `desktop-installer-packaging.yml` | Tag pushes (`v*`), manual signed rehearsal, opt-in Sunday rehearsal | Validates tag eligibility, increasing MSIX versions and signing prerequisites before same-commit CI, security, certification and installed startup smoke. Signed MSIX and consumer packaging wait for eligibility, secret scan, CodeQL, publish smoke and the shared Windows preflight, not for coordinated CI or certification; publication still requires every gate. The preflight gates MSIX packaging and native lifecycle certification for the version-defined envelope (Windows x64 for 0.1.0, x64/ARM64 otherwise); a clean x64 job certifies the exact consumer EXE through startup, repair, preservation and N-1 upgrade/rollback. Promotion requires all supported-family digest-bound lifecycle receipts and the P0 candidate evidence check. Manual/scheduled rehearsals cannot publish. An always-run readiness summary identifies missing gates and next actions. Human governance review precedes activation. | Family/runtime-qualified SBOMs, checksums, release manifests, lifecycle receipts, predecessor evidence, certified packages, durable audit bundle, P0 candidate report and readiness summary |
| Release Readiness | `release-readiness.yml` | Monday at 08:23 UTC, manual | Checks certificate validity through the protected signing environment and recent successful native lifecycle/packaging runner assignments through the read-only Actions API, and reports the latest `main` Production Certification, nightly `verify-full` and signed rehearsal results as release blockers. Missing, stale or unavailable evidence is unknown; this does not reserve runners or certify a release. | Commit/run/attempt-bound prerequisite JSON/Markdown and Actions summary, retained 90 days |
| Desktop Evaluation Prerelease | `desktop-evaluation-prerelease.yml` | Manual | Publishes a **self-signed** `eval-v*` prerelease so people can install and evaluate Meridian before a production signing certificate exists. The preflight validates the entire dispatch version against an anchored allowlist, and PowerShell receives dispatch and matrix values only through environment variables. Runs the same WPF preflight gate, mints a throwaway certificate, and ships the public `.cer` so the MSIX is sideloadable. Deliberately separate from the production lane: its artifacts carry no verified publisher identity, are never `PRD-014` evidence, and are excluded from the production N-1 lookup. | Self-signed MSIX, signing certificate, checksums, SBOM |
| Production Certification | `production-certification.yml` | Weekly, manual, reusable release gate (called on `v*` tags by `desktop-installer-packaging.yml`); no push trigger | Runs deterministic API/auth/PostgreSQL integrations with Cobertura coverage and zero tolerated skips, fails on current NuGet/npm vulnerabilities, executes an encrypted database plus data-root backup/clean-restore drill with RPO/RTO receipt, and rejects same-commit documentation drift using the merge gate's maintained generation and `check-generated-output.py` policy. Release calls also require a protected, exact-bound owner recovery completion and an independent objective evaluation. `Category=LiveProvider` tests remain outside the deterministic lane. | TRX/Cobertura/skip evidence, PostgreSQL schema dump plus table/migration-ledger inventories, dependency reports, encrypted recovery drill, and docs automation evidence |
| Windows Desktop Build Support | `desktop-workflow-runner.yml`, `desktop-screenshot-capture.yml` | Manual; weekly (Monday) for screenshot capture | Runs selected desktop workflows (the `full-manual` option generates the complete desktop user manual) or captures desktop screenshots. These workflows always upload artifacts; `desktop-screenshot-capture.yml` also runs every Monday, captures and validates on Windows, then uses the same commit and capture archive on Linux to regenerate reviewed files and open a `peter-evans/create-pull-request` PR with the refreshed catalog on a per-run `automation/desktop-screenshot-capture-*` branch, closing older refresh PRs (dispatch input `create_pr`, default `true`). They never push commits directly. | Desktop workflow, screenshot, or manual artifacts; optional screenshot refresh PR |
| Web Screenshot Capture | `web-screenshot-capture.yml` | Manual; weekly (Monday); relevant pull requests | Captures the default branch on dispatch and the proposed head on PRs, using lockfile-pinned dependencies and two isolated capture workers with explicit render readiness. Runs the screenshot harness tests, retries route failures, serializes manifest checkpoints, and validates fresh images before publication. The version-specific Chromium headless-shell cache is saved before capture; npm prefers cached downloads and emits timing data. Each run retains one archive with PNGs, manifest, and route summary, even on failure; setup failures never upload the committed catalog as fresh captures. Dispatch defaults to a refresh PR on a per-run `automation/web-screenshot-capture-<run>-<attempt>` branch (repository rules forbid force-pushing a shared branch) and closes older refresh PRs through `.github/actions/close-superseded-refresh-prs`; set `create_pr: false` for artifacts only. PR validation has read-only permissions. Dispatches and the weekly run share one concurrency lane. The `config` input must name a JSON file under `scripts/dev/`. Both screenshot workflows regenerate reviewed files before opening a refresh PR and require `SCREENSHOT_PR_TOKEN` for publication from the default branch so PR checks run. Artifact-only runs need no publication token. See the [browser screenshot guide](../../docs/screenshots/README.md#browser-screenshot-workflow). | One complete screenshot archive; Actions summary; optional refresh PR |
| Provider Smoke Checks | `ibapi-smoke.yml`, `ibapi-runtime.yml`, `robinhood-options-smoke.yml` | Path-filtered/manual for stub smoke; scheduled/manual protected environment for official IB runtime | Runs provider smoke checks that are too specialized for the normal PR fast path. `IB API Smoke Build` compiles the local stub and runs `IBMarketDataClientRuntimeReconnectTests` with `EnableIbApiSmoke=true`; missing callbacks, missing/empty TRX, and failed or skipped results fail the lane. Pull requests restore the NuGet cache without saving it. `IB API Official Runtime` builds against the official SDK on the protected paper runner and verifies paper socket reachability; it never receives credentials or runs on pull requests. | Reconnect TRX plus validated test-evidence JSON, smoke artifacts, and protected-run logs |
| Copilot Setup Steps | `copilot-setup-steps.yml` | Copilot setup, relevant pushes/PRs, manual | Validates the GitHub Copilot hosted setup path for repository dependencies. | None |
| Branch Cleanup | `branch-cleanup.yml` | Weekly (Monday 06:23 UTC), manual | Deletes remote branches whose work is finished, using [`branch-cleanup.py`](../../build/scripts/ci/branch-cleanup.py): the latest pull request merged, or closed unmerged at least 14 days ago, with the branch tip still at that pull request's head; the tip is an ancestor of `main`; or the branch and its tip are listed in `ledger/branch-delete-approved.tsv` on `claude/scheduled-task-ledger`. Never deletes `main`, `claude/scheduled-task-ledger`, `automation/*`, the head or base of an open pull request, or the dispatching ref. Scheduled runs delete; a manual run is a dry run unless `confirm` is `delete-finished-branches`. Deletion needs the repository ruleset to allow it for the workflow token. | `branches.tsv` (branch, tip commit, reason, pull request, outcome), kept 90 days so a branch can be recreated |
| Ledger Write | `ledger-write.yml` | Manual (dispatched by scheduled Claude runs); runs only from `main` | Gives scheduled runs, which may push only to their own `claude/<name>` branch, a write path to `claude/scheduled-task-ledger`. [`ledger-write.py`](../../build/scripts/ci/ledger-write.py) `pull` downloads `ledger/` through the REST API, the run edits the files, and `submit` dispatches this workflow with each changed file and the blob it was read at (`--wait` returns the run's result). The workflow writes only text files under `ledger/`: a file unchanged since the pull is replaced, a file another run changed is merged three-way, and overlapping edits fail the run without pushing. It retries the push on a newer tip instead of using a concurrency group, which would cancel pending writes. Commits as `github-actions[bot]` with the submitted message. | Actions summary of the files written and the pushed commit |

### Declared PostgreSQL release payload

Consumer installer packaging, `web-workstation`/`win-x64` installed-startup smoke, and evaluation
packaging resolve the same checked-in [`postgresql-payload.json`](../../build/config/postgresql-payload.json)
declaration through [`resolve-postgresql-payload.ps1`](../../build/scripts/install/resolve-postgresql-payload.ps1).
The declaration selects PostgreSQL 17.11 for win-x64 from the Windows 2025 runner's explicit
`C:\Program Files\PostgreSQL\17` source. Human governance review of this change accepts the
version/source declaration; it does not establish historical approval or certification.

The resolver stages `bin`, `lib`, `share`, and the declared distribution notices, verifies the exact
version, and records version,
source, runner identity, per-file hashes, and the canonical payload-tree SHA-256 in
`artifacts/postgresql-payload/win-x64-payload.json`. Release manifests embed this receipt in
`postgresqlPayloads`. The consumer builder verifies the staged receipt before npm or dotnet;
missing or mismatched payloads fail before packaging without selecting another installed major.
Payload updates require a reviewed declaration/source update plus negative-resolution tests,
installed-startup smoke, and the existing native upgrade/rollback certification. See the
[operator payload procedure](../../docs/operators/browser-workstation-installer.md#postgresql-payload-declaration).

## Local Equivalents

Start with the canonical [local validation loop](../../docs/engineering/README.md#contributor-validation-path):
check prerequisites, run focused validation, inspect the failed-step reproduction
commands in the lane summary, then run the full local gate before publishing.
In GitHub Actions a `scripts/ci.sh` step that fails also leaves an annotation titled
`<lane>: <step> failed (exit N)` with the step's own finding, and the lane summary repeats it
under "What the failed step reported" (`build/scripts/ci/report-failed-step.py`).

When local CPU, memory, disk, package restore, or MSBuild lock contention makes testing unreliable,
push the branch and use `Targeted Test` from the GitHub Actions tab or dispatch it with `gh`.
Use the GitHub-hosted targeted lane as the preferred remote proof tool before retrying broad local
scripts. The .NET lane requires a repo-relative test project under `tests/` and a non-empty
`dotnet_filter` with a positive class, method, trait, or fully qualified name selector when
`mode=dotnet-filtered`; leave solution-level, negative-only, and broad CI filters on the normal CI
workflow. Non-.NET modes are selected with the `mode` input and run only whitelisted commands.
After timed-out generation, build, or test attempts, run
`python build/python/cli/buildctl.py validation-status --summary`, then `dotnet build-server
shutdown`; stop only abandoned repo-owned `dotnet`, `MSBuild`, `testhost`, `csc`, or
`VBCSCompiler` PIDs whose command lines clearly point at this checkout before retrying local
validation.

```powershell
gh workflow run targeted-test.yml --ref <branch> `
  -f mode=dotnet-filtered `
  -f runner=ubuntu-latest `
  -f dotnet_project=tests/Meridian.Tests/Meridian.Tests.csproj `
  -f dotnet_filter="FullyQualifiedName~ReportPackWorkflowServiceTests"

gh workflow run targeted-test.yml --ref <branch> `
  -f mode=wpf-dev-loop `
  -f runner=windows-latest `
  -f dotnet_filter="FullyQualifiedName~DesktopWorkflowScriptTests"

gh workflow run targeted-test.yml --ref <branch> `
  -f mode=browser-workstation `
  -f runner=ubuntu-latest

gh workflow run targeted-test.yml --ref <branch> `
  -f mode=wpf-route `
  -f runner=windows-latest `
  -f wpf_route=operator-inbox

python build/scripts/ci/dispatch-targeted-test.py `
  --ref <branch> `
  --mode dotnet-filtered `
  --dotnet-project tests/Meridian.Tests/Meridian.Tests.csproj `
  --dotnet-filter "FullyQualifiedName~ReportPackWorkflowServiceTests" `
  --wait
```

```powershell
bash scripts/ci.sh
bash scripts/ci.sh --lane verify-dotnet
bash scripts/ci.sh --lane verify-browser
bash scripts/ci.sh --lane verify-docs
bash scripts/ci.sh --lane verify-workflows
dotnet restore Meridian.sln /p:EnableWindowsTargeting=true
dotnet format whitespace Meridian.sln --verify-no-changes --verbosity minimal --no-restore
python3 build/scripts/ci/check-warning-suppressions.py
dotnet build Meridian.WebWorkstation.slnf -c Release --no-restore /p:EnableWindowsTargeting=true /p:UseAppHost=false
python3 build/scripts/ci/run-dotnet-ci-tests.py --configuration Release --filter "Category!=Integration&Category!=Performance" --results-dir artifacts/test-results/dotnet
npm ci --prefix src/Meridian.Ui/dashboard --include=optional
npm --prefix src/Meridian.Ui/dashboard run test
npm --prefix src/Meridian.Ui/dashboard run build
pwsh ./scripts/dev/run-local-quality.ps1 -IncludePlaywrightSmoke
```

Local aggregate verification supports `bash scripts/ci.sh --jobs 1` (serial) and `--jobs 2`
(bounded .NET/browser overlap), with docs/workflows afterward. `--cold` uses fresh .NET build
outputs and retains dependency caches. Hosted leaf lanes keep their artifact locations and check
identities. See [local measurement definitions](../../docs/development/build-observability.md#local-feedback-latency-and-observed-retries).

Run Golden Path in a clean checkout with fresh result directories. Use Windows for WPF and install PowerShell before the DK1 tests.

```powershell
npm --prefix src/Meridian.Ui/dashboard run test:w4
python3 -m unittest tests/scripts/test_generate_dk1_pilot_parity_packet.py
python3 -m unittest tests/scripts/test_prepare_dk1_operator_signoff.py
dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj -c Release --filter "Category=W4Acceptance" --logger "trx;LogFilePrefix=wpf-w4-acceptance" --results-directory artifacts/test-results/wpf-w4-acceptance /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true
python build/scripts/ci/validate-test-results.py --results-dir artifacts/test-results/wpf-w4-acceptance --require-trx-prefix wpf-w4-acceptance --output artifacts/test-results/wpf-w4-acceptance/evidence.json
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --filter "FullyQualifiedName~PilotAcceptanceHarnessTests" --logger "trx;LogFilePrefix=pilot-acceptance" --results-directory artifacts/test-results/pilot-acceptance /p:EnableWindowsTargeting=true
python build/scripts/ci/validate-test-results.py --results-dir artifacts/test-results/pilot-acceptance --require-trx-prefix pilot-acceptance --output artifacts/test-results/pilot-acceptance/evidence.json
python build/scripts/docs/generate-pilot-readiness-dashboard.py --output artifacts/pilot-acceptance/latest/pilot-readiness-dashboard.md --json-output artifacts/pilot-acceptance/latest/pilot-readiness-dashboard.json
python build/scripts/docs/generate-pilot-readiness-dashboard.py --verify-pilot-reports
python -m unittest build/scripts/docs/tests/test_pilot_readiness_dashboard.py
```

Windows desktop validation:

```powershell
dotnet restore tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true
dotnet build src/Meridian.Wpf/Meridian.Wpf.csproj -c Release --no-restore /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true /p:WindowsPackageType=None
dotnet test tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj -c Release --no-restore --filter "Category!=Integration&FullyQualifiedName!~Integration" /p:EnableWindowsTargeting=true /p:EnableFullWpfBuild=true
pwsh ./scripts/dev/validate-wpf-dev.ps1 -Restore -Filter "Category!=Integration&FullyQualifiedName!~Integration"
```

Publish smoke:

```powershell
pwsh ./build/scripts/publish/publish.ps1 -Platform win-x64 -Project collector -Version 1.0.0-smoke -Configuration Release -OutputDir artifacts/publish/publish-smoke -OutputRetentionDays 0 -OutputRetainLatest 0
pwsh ./build/scripts/publish/publish.ps1 -Platform win-x64 -Project desktop -Version 1.0.0-smoke -Configuration Release -OutputDir artifacts/publish/publish-smoke -OutputRetentionDays 0 -OutputRetainLatest 0
pwsh ./build/scripts/publish/publish.ps1 -Platform win-x64 -Project web-workstation -Version 1.0.0-smoke -Configuration Release -OutputDir artifacts/publish/publish-smoke -OutputRetentionDays 0 -OutputRetainLatest 0
pwsh ./build/scripts/publish/generate-sbom.ps1 -BuildDropPath artifacts/publish/publish-smoke/win-x64/web-workstation -PackageName Meridian -PackageVersion 1.0.0-smoke
python build/scripts/ci/validate-test-results.py --results-dir artifacts/test-results/production-certification --output artifacts/test-results/production-certification/skip-evidence.json
```

Desktop installer release packaging:

`MDC_ENABLE_RELEASE_REHEARSALS=true` enables the full signed Sunday 04:17 UTC rehearsal.
Configure `MDC_RELEASE_REHEARSAL_VERSION` with an eligible version above published MSIX identities;
manual dispatch uses its `rehearsal_version` input. Both paths use the existing protected signing
environment and have publication disabled. `MDC_SIGNING_CERT_WARNING_DAYS` controls the readiness
renewal warning (default 30, range 1–365). Read the
[release readiness and activation guidance](../../docs/engineering/ci-cd-optimization.md#release-evidence)
before enabling the schedule.
Scheduled rehearsals use a separate concurrency group so even a disabled scheduled invocation
cannot evict a pending production release; production tags and manual rehearsals keep their
existing serialized group.

For the first release, dispatch the existing coordinator with
`rehearsal_version=0.1.0-rc.2` at the reviewed commit. The bounded ADR-019 envelope
requires native Windows x64 MSIX and consumer EXE lifecycle receipts. Later versions
retain ARM64 certification. `check-release-candidate.py` checks the durable bundle
against `PRD-000` and `PRD-013`–`PRD-017` before upload or publication; publication
recomputes that check, including on retries. The report covers candidate evidence,
not tracker closure or administrator activation of required checks. The protected
recovery-acceptance job consumes `MDC_RECOVERY_COMPLETION_JSON` only after the owner
has reconciled and accepted that run's actual drill; missing or stale completion
fails closed. See [the release procedure](../../docs/operators/deployment-packaging.md#one-commit-candidate-train).

```powershell
pwsh ./build/scripts/install/install.ps1 -Mode Desktop -Architecture x64 -SkipInstall -EnableReadyToRun -NoTrustCert -NoNotify
pwsh ./build/scripts/install/install.ps1 -Mode Desktop -Architecture ARM64 -SkipInstall -EnableReadyToRun -NoTrustCert -NoNotify
pwsh ./build/scripts/recovery/invoke-production-recovery.ps1 -Mode Drill -ConnectionString $env:MERIDIAN_LEDGER_CONNECTION_STRING -DataRoot $env:MDC_DATA_ROOT -BackupRoot artifacts/recovery/backups -RestoreConnectionString $env:MERIDIAN_RECOVERY_CONNECTION_STRING -RestoreDataRoot artifacts/recovery/restore-data -AllowDatabaseOverwrite
```

Workflow hygiene:

```powershell
python build/scripts/ci/check-workflow-hygiene.py
python build/scripts/ci/check-lane-manifest.py --summary
```

PostgreSQL schema control:

```powershell
$baselineSha = git rev-parse --verify 'origin/main^{commit}'
python build/scripts/schema-control.py inventory --base-ref $baselineSha
gh workflow run schema-control.yml --ref <branch> -f mode=snapshot -f baseline_ref=$baselineSha
```

Both manual modes require an explicit baseline ref or SHA, resolved once before checks. PR runs
resolve the pull-request event's base SHA. `build/schema-control/revisions.json` and the step summary
record the resolved baseline and checked-out candidate SHA before tests; for PRs the candidate is
normally GitHub's merge commit. Candidate reports repeat those identities. Reproduce with the same
candidate and baseline SHAs so a later `origin/main` advance cannot affect the comparison. Revision
evidence is run-specific and stays outside tracked generated manifests and documentation.

Documentation automation and generated repair:

```powershell
# Complete browser/documentation generation in the current checkout.
python build/scripts/run-maintained-generation.py
# Documentation-only convergence used by verify-docs and manual Documentation Automation.
python build/scripts/run-maintained-generation.py --docs-only
# Pinned merge and full generation in a disposable checkout; leaves this branch unchanged.
git fetch origin main
python build/scripts/repair-generated.py --base-ref origin/main --head-ref HEAD --install-dependencies
```

The [recovery guide](../../docs/engineering/generated-merge-recovery.md) explains patch contents,
reviewed documentation hashes, remaining source/prose conflicts and fork fallback. Configure
repository variable `GENERATED_REPAIR_APP_ID` and environment secret
`GENERATED_REPAIR_APP_PRIVATE_KEY` only after human governance review. The `generated-repair`
environment must allow deployment only from the default branch;
see [activation and trust boundaries](../../docs/engineering/ci-cd-optimization.md#generated-repair-and-maintenance-activation).
Missing App configuration leaves PR repair artifact-only. A stale synthetic merge group continues
to fail freshness: update its constituent branches and rebuild the group.

Individual documentation diagnostics:

```powershell
python build/scripts/docs/check-codex-memory.py --summary
python build/scripts/docs/check-codex-memory.py --task .codex/memory/tasks/example.yml --receipt --summary
python build/scripts/docs/check-codex-memory.py --goal .codex/memory/goals/example.yml --receipt --summary
python -m unittest build.scripts.docs.tests.test_check_codex_memory
python3 build/scripts/docs/run-docs-automation.py --profile core --summary-output docs/status/docs-automation-summary.md --json-output docs/status/docs-automation-summary.json
python3 build/scripts/docs/render-roadmap-diagrams.py --summary
python3 build/scripts/docs/render-source-diagrams.py --summary
npm ci --no-fund --no-audit
npm run generate-diagrams
python3 build/scripts/docs/generate-structure-docs.py --workflows-only --output docs/generated/workflows-overview.md
python3 build/scripts/docs/generate-workflow-manifest.py
```

## Standards

- All workflows use repository-relative paths.
- Default token permissions are read-only.
- Every job declares `timeout-minutes`; workflow hygiene rejects one that does not. A job that only
  calls a reusable workflow is exempt because the called jobs carry their own limits.
- Manual screenshot-capture workflows never push commits directly; any repository write is proposed
  through a reviewed `peter-evans/create-pull-request` PR (for the web capture when `create_pr: true`, and for the
  desktop capture only when dispatched with `commit: true`).
- PR and merge-group validation cancels superseded runs; `main` push runs finish. CI/Maintenance schedule and manual groups are separate and retain their coverage runs; release serialization remains independent.
- Build/test workflows use explicit restore, build, and test phases; the CI .NET lane aggregates per-project test results before failing so each run reports all broken configured test slices.
- Test lanes that enable hang diagnostics upload uniquely named evidence artifacts for reruns so passing and failing runs both leave inspectable logs.
- Operational logs and diagnostics stay under ignored `artifacts/`, `bin/`, `obj/`, `publish/`, `dist/`, or `TestResults/` paths. Canonical generated documentation and the served workstation bundle remain tracked and pass freshness checks.
- Publish smoke artifacts are uploaded for inspection, and desktop installer tag runs publish packaged installer assets to GitHub Releases.
- Routine Windows Desktop Build smoke binaries are retained for 7 days when the job is successful at upload time,
  or 14 days when failure/cancellation is already known; WPF validation remains 14 days.
  Desktop Screenshot Capture retains one complete 14-day archive containing `catalog/`,
  `workflow-runs/`, and the screenshot manifest. Certification, recovery, installed-startup,
  and release lifecycle retention remains unchanged. See the
  [Actions storage audit](../../docs/engineering/actions-storage-audit-2026-10-05.md)
  for measured sizes, protected evidence, and further candidates.

CI/CD validation ownership and administrator rollout are maintained in
[CI/CD ownership and rollout](../../docs/engineering/ci-cd-optimization.md). Meridian CI owns the four canonical
`scripts/ci.sh` lanes; legacy CI owns Secret Scan and nightly/manual coverage.
All CI governance changes require human review.
