# CI/CD validation ownership and rollout

**Status:** staged implementation; human governance review required  
**Owner:** core-team  
**Reviewed:** 2026-10-20

## Coverage ownership

The canonical local command remains `bash scripts/ci.sh`. GitHub Actions is the merge
authority. Consolidation removes duplicate execution, never a validation purpose.

| Validation before consolidation | Owner after consolidation |
| --- | --- |
| Legacy CI and Meridian CI restore, formatting, warning/file-size gates, web build and complete non-integration test roster | Meridian CI `verify-dotnet`, through `scripts/ci.sh` |
| Legacy browser install, generated contracts, lint, strict types, tests, production bundle and bundle freshness | Meridian CI `verify-browser`, through `scripts/ci.sh` |
| Legacy delivery/staleness claims, provider tooling tests, TODO registry, AI contract/navigation/handoff checks, generated-doc drift and escalation/floor guards | Meridian CI `verify-docs`, through `scripts/ci.sh` |
| Legacy roadmap/source determinism | Meridian CI `verify-docs`; Roadmap Source Docs retains phase scope and diagram validation |
| Secret Scan | CI on PR, main, merge group and standalone/reusable invocations |
| Nightly full coverage/scenarios | CI nightly/manual main; retained filters and coverage evidence |
| WPF desktop, dev-loop and both route filters | One automatic Windows build; dev-loop and route filters are subsets of full WPF, so they run only when named; manual wrappers retained |
| Lifecycle supervisor and installer setup tests | Automatic Windows validation; release preflight remains |
| Golden Path, schema control, providers and deterministic integrations/recovery | Existing specialist owners; production certification also callable by releases |
| Workflow syntax, hygiene, manifest, skips and script tests | Meridian CI `verify-workflows` |
| Design-system package freshness, export integrity, dashboard asset projection and Chromium regressions (previously run by hand) | Design System Package `package-integrity`, path-filtered; not a required check |
| Design-system whole-release validator, token parity and retained Python suite | Design System Package `release-governance`, path-filtered; exits with the gates' real status; not a required check |

Meridian CI retains the four verification lanes and both gate identities. `verify-docs` owns
all automatic docs rules, memory validation, maintained generation, dashboard regression and
freshness checks on PRs to any branch, main pushes and merge groups. Documentation Automation
is now an explicit manual refresh using the same catalog and checker. The dashboard baseline
uses the preceding commit; a `health_score` drop of more than 10 points still fails when the
baseline exists. New generated files and deletions remain part of the drift check, with repair
patches and generation evidence uploaded by the docs lane.

For PRs, a complete local git diff classifies only root Markdown and recognized narrative,
diagram and image assets under `docs/` and `archive/docs/` as documentation-only. Source,
build inputs, workflows, metadata and unknown paths still run .NET, as do empty diffs.
Main pushes, merge groups, manual and reusable release gates always run the full .NET lane.
Change detection is a required dependency of the always-reporting quality gate: detection
failure, a missing decision, failed/cancelled lanes or unexpected skips cannot turn green.
Only a successful docs-only classification permits the .NET lane's skipped result.

Maintenance PR/push runs delegate workflow hygiene, AI contract drift and navigation validation to
the canonical lanes. Scheduled/manual Maintenance still repeats those checks; tooling metadata
and its distinct actionlint configuration remain on every Maintenance run. Roadmap Source Docs
retains phase scope, schema and diagram evidence. Similar names alone do not establish duplicate
coverage.

CI and Maintenance concurrency separates event types. Scheduled/manual runs are not cancelled by
ordinary pushes; manual runs have distinct run IDs. This avoids losing scheduled coverage while
preserving cancellation of superseded PR/push validation. It does not establish additional runner
capacity or alter release serialization. Meridian CI and, since 2026-12-07, legacy CI never cancel
a running `main` push run (see the November 25 runner-saturation entry below). Legacy CI runs only
`Secret Scan` on a push, about three minutes, and that scan covers only the push's own commits, so
cancelling it left those commits unscanned until the nightly full-history scan.

Meridian CI retains exactly its four canonical `scripts/ci.sh` lanes and the existing
`quality-gate` aggregation; the docs and workflow lanes run in one shared job. Its always-reported
`integration-gate` job runs the `.github/actions/service-backed-integrations` composite action,
the same implementation Production Certification runs through `service-backed-integrations.yml`,
and fails for failed, cancelled or skipped integration execution or incomplete evidence, with one
exception: a pull request that the job classifies as documentation-only, with the same steps as
`verify-dotnet`, skips the suites, and the gate accepts exactly that result. It uses no path
filters; main pushes, merge groups and manual/reusable calls always classify as requiring the tests.

The shared implementation uses the certification `postgres:17` service, health checks and
eight domain connection strings. The database and credentials are disposable within each
job; no production secrets or privileged PR event are used. Checkout uses the event SHA with
credentials persistence disabled and `contents: read`. Meridian, Direct Lending, Demo and
acceptance-rehearsal project restores, builds and test runs are attempted independently, so one
failure cannot hide another result. The acceptance-rehearsal suite (`rehearsal-integrations`,
`W9-REHEARSAL-012`) writes one evidence bundle per scenario inside its results directory, so the
integration receipt's file inventory binds the bundles to the commit and run attempt. The
Meridian suite is built once and run as two concurrent processes (see the November 25 record
below); the other three suites run one after another in a third concurrent lane against their own
database (see the December 6 record below). TRX validation
runs after failures and rejects missing required suite prefixes, failed/skipped/unknown
outcomes and every file with zero discovered tests. Coverage and schema evidence retain the
existing certification artifact contract (90 days); CI companion evidence is retained 14 days.
Each suite keeps one Cobertura report per process, in the collector's `<guid>/` directory. The TRX
logger also copies every report into `<run>/In/<machine>/`; once every process has finished, the
runner deletes each copy whose bytes match a kept report, and keeps any copy without one. On run
51159795649 (December 22) that removed 629 MiB of the 1.3 GB evidence: the artifact fell from
70.7 MB to 36.0 MB and local receipt hashing from 64 s to 38 s, with identical suite verdicts. The
TRX files' attachment links to `In/` then point at removed files. To roll back, revert the
`remove_trx_coverage_copies` call in `build/scripts/ci/run-service-backed-integrations.py`.

Demo Smoke uses the focused `Meridian.Demo.Tests` project for the same 26 demo cases, avoiding
compilation of the unrelated monolithic test sources. The solution and canonical runner retain
the ordinary cases, while the shared PostgreSQL gate retains all eight demo integration cases
in its required `demo-integrations` TRX and coverage suite. Evidence creation and reuse both
require that suite. The CLI seed keeps normal restore/build behavior; serve and reset reuse
the Release output with `--no-build`. Runner class, NuGet caching and check identities stay
the same. Compare equivalent hosted runs before claiming a timing improvement.

Administrators may add `integration-gate` as a required companion check after human governance
review and a successful PR/merge-group rollout. This change does not alter repository rulesets
or replace the existing `quality-gate` requirement.

### Design System Package

`design-system-package.yml` runs when a pull request or `main` push changes
`Meridian Design System/**`, the dashboard asset synchronization script, the native files its
parity and contrast checks hold to the tokens (`src/Meridian.Wpf/Styles/ThemeTokens.xaml`,
`src/Meridian.Ui.Services/Services/ColorPalette.cs`, `src/Meridian.Ui/dashboard/src/styles/**`),
or the workflow itself.
It adds hosted coverage that did not exist; it replaces no lane and leaves the four canonical
`scripts/ci.sh` lanes, `quality-gate` and `integration-gate` unchanged. It uses `contents: read`,
no secrets, and a checkout without persisted credentials.

`package-integrity` runs `build:check`, `release:check`, the release integrity tests, the
dashboard asset projection check and its tests, then the Chromium regressions (`test:patches`,
`test:agency`, `test:browser`). Chromium comes from the Playwright version in the package
lockfile, installed with up to three attempts and cached by lockfile hash. It runs no apt
step, so a package-mirror outage cannot fail the job before a test starts.

`release-governance` runs the whole-release validator, the token-parity check and the retained Python suite and exits
with their real status. It carries no `continue-on-error`, baseline or skip: a green result
there has to mean the gates passed. Both passed with zero findings when this workflow was
last revised.

Neither job is a required check. Administrators may add `package-integrity` as a required
check for design-system paths after human governance review, and `release-governance` once
it has stayed green on `main`. Rollback is deleting the workflow file.

### Complete CodeQL comparisons

The daily baseline includes both `/language:csharp` and `/language:javascript-typescript`.
For a pull request that can affect shipped code, `build/scripts/ci/detect-codeql-languages.py`
requests both reports even when only one language changed. The two jobs can skip together for
recognized documentation and the excluded `tests/` tree. Unknown paths and empty diffs run both.

Wait for both **Perform CodeQL analysis** steps and GitHub's **CodeQL** comparison to complete
on the final commit before merging a code change. A green matrix job can have skipped its
upload. A neutral comparison with a missing configuration is incomplete. Check which report
was processed and the head SHA. If the pull request is already closed, a manual CodeQL run on
the same commit can supply both reports for comparison with the scheduled baseline. Preserve
the links to that run and the original result separately.

## Local verification execution

The local aggregate `scripts/ci.sh` schedules .NET and browser verification with at most two
concurrent lanes and a resource-aware serial fallback; `--jobs 1` selects serial execution.
Docs generation and workflow/script tests run after both lanes, preserving their shared-file
ordering. Each aggregate invocation owns separate artifact roots and records every required lane
result. The four canonical check identities remain stable; hosted .NET execution follows the PR
change classification above.

`--cold` measures a full gate with independent .NET build outputs while keeping dependency caches.
Warm-profile recommendations and explicit edit-start timing are documented in
[build observability](../development/build-observability.md#local-feedback-latency-and-observed-retries).
`make verify-fast` delegates to the same full .NET/browser aggregate as `scripts/ci.sh`.
`make test` and `make pre-pr` restore and invoke the default CI test runner roster; use
`test-unit` for focused C# iteration.
The canonical .NET roster includes `Meridian.Contracts.UnitTests` and `Meridian.Core.UnitTests`;
the moved cases retain their namespaces and assertions, and host-dependent tests remain in
`Meridian.Tests`. These execution changes require human governance review before merge.

## Desktop workflow reuse

SDK/cache setup already lives in `.github/actions/setup-dotnet-nuget`, and the automatic
Windows build shares test slices through `run-windows-ci-tests.py`. A further reusable
read-only validation workflow could expose full, dev-loop and routes modes. Keep signing,
evaluation releases and screenshot PR publication separate: their permissions, protected
environments and artifact/evidence contracts differ. This incremental change keeps those
boundaries and does not combine release workflows.

## Measurement and promotion

The October 20 implementation adds policy-driven generated conflict recovery and version 2
reviewed README fingerprints. The coverage report's protected handwritten suffix is merged
three ways rather than replaced with an incoming generated file. The shared maintained-generation
catalog now owns canonical and hosted documentation generation; Roadmap Source Docs retains
phase/schema validation and uses shared generation for standalone manual runs.

Meridian CI and Documentation Automation separate manual execution from ordinary push cancellation.
Coordinated releases reuse Meridian CI's integration receipt through the service-backed workflow,
which revalidates raw test results, coverage, schema evidence, file digests, exact commit, caller
workflow, run and attempt. Standalone certification still executes its integrations. Production
certification waits for the coordinated CI result; reduced execution duplication does not by itself
prove reduced release latency. A partial rerun cannot reuse an earlier attempt's receipt.

Generated-repair publisher and refresh results retain a structured `outcome` separately from
legacy routing `status`: `published`, `noop`, `ineligible`, `review-required`, `stale-retry`,
`trusted-generation-requested`, `configuration-missing`, and `failed` distinguish operational reasons. Readiness/generation and
refresh results remain distinct. Outcomes are retained for 30 days in
`generated-repair-outcome-publish-<run>-<attempt>` and
`generated-repair-outcome-refresh-<run>-<attempt>` artifacts. A published repair is not proof
that its resulting revision passed authoritative CI.

`CI Operational Metrics` runs daily at 04:43 UTC and on manual dispatch. It collects every attempt
from the previous complete UTC day and retains raw API evidence and reports for 30 days.
Missing workflow, attempt, job or check evidence fails reporting. Unreadable protection policy
and unavailable historical change boundaries remain explicit unavailable data with the original
collection errors retained; they cannot establish required-check success or comparative savings.
Repair outcome counts verify each publisher artifact's run,
attempt and revision. Repair success is evaluated only when the published commit can be linked to
complete, applicable, App-bound required-check evidence. Reports identify the observed cohort,
policy provenance, evaluated denominator and unavailable observations; publication success is not
a substitute. Backlog age is a lower bound from consecutive observed head/base pairs within the
collected window, not an inferred timestamp for when a PR first became stale.

Dependabot groups weekly pip updates across the four maintained requirements directories.
`Dependency Lock Candidates` validates restore-input PRs and manual runs on Linux portable,
Windows portable, Windows x64 and Windows ARM64 profiles. It generates candidates and proves
locked restore in disposable checkouts before uploading manifests, lockfiles and logs.
Ordinary restores remain unchanged until native profiles are reviewed and adopted:

```bash
python build/scripts/ci/dependency-locks.py generate --profile linux-portable --output artifacts/locks-candidate
python build/scripts/ci/dependency-locks.py adopt --candidate artifacts/locks-candidate
python build/scripts/ci/dependency-locks.py verify --profile linux-portable --output artifacts/locks-verified
```

Use a fresh output directory for each command. Adoption checks the pinned revision, all tracked
restore inputs, complete solution coverage and every lock digest. After adoption, the explicit
`-p:MeridianNuGetLockProfile=linux-portable` selects that profile; each native Windows profile
needs its own proof before adoption or enforcement. Caches include the profile lockfile names.

The approved rollout still requires administrator verification of the App/environment and all
effective protection settings, plus a successful eligible repair and merge-group check.
Configuration changes, protected-rule changes, and production releases are not performed by these
implementation workflows.

The [October 5 Actions storage audit](actions-storage-audit-2026-10-05.md) inventories workflow
uploads, measures recent artifacts, and separates routine retention savings from protected
certification/recovery evidence. Its snapshot is bounded and does not reconcile account billing.
The [October 5 rollout measurement](actions-rollout-measurement-2026-10-05.md) retains 24
comparable completed post-rollout PR observations, unsuccessful-attempt accounting and the
strict matched-cohort decision. Six baseline matches do not establish either improvement target.
The [October 15 follow-up](actions-workflow-followup-2026-10-15.md) retains a fresh 59-run,
attempt-complete diagnostic sample, live integration-gate cancellation evidence, and assigned
administrator follow-ups. Current protection enforcement and merge-group success remain
unverified; the sample does not establish savings or justify higher concurrency defaults.

Collect a bounded Actions history with `build/scripts/ci/collect-actions.py`, then pass its
snapshot to `ci-metrics.py`. Collection is read-only: it does not dispatch, rerun, cancel or
delete workflows, modify checks or protections, or change concurrency. Keep the raw snapshot
with the report so workflow/run/attempt/job IDs and collection gaps can be audited. A first-page
or latest-attempt-only export is insufficient for rollout acceptance. For completed runs with
change attribution fields and a valid attempt count, the collector uses the listing to avoid
one extra run lookup. Active or sparse records still get a direct lookup. Each attempt and its
jobs are fetched separately. A conflicting run ID, head SHA, event or attempt number makes
the export incomplete, even when the listing reports success. After collecting jobs,
the collector pages the same creation window again to verify run IDs and latest attempt numbers
together. A changed inventory, retry counter or unreadable page marks run data incomplete and
retains the observations already collected.

The report separates PRs, main pushes and other events. It measures time from the first workflow
creation for a change until all configured required checks finish, quality-gate latency,
quality-gate execution, job queue delay and total runner minutes. Median and nearest-rank p95
describe latency distributions; runner minutes sum job execution intervals across workflows and
attempts, including unsuccessful work. They are elapsed runner usage, not a billable-minutes or
dollar estimate. Missing timestamps remain unavailable rather than becoming zero-duration jobs.

Quality-gate execution is the union of execution intervals for the configured gate-job roster up
to completion of `quality-gate`, across all attempts. Without a roster, all jobs in its workflow
provide a proxy. Overlapping intervals count once; idle queue and manual-retry gaps do not count
as execution. It is distinct from the brief aggregation job
itself and from creation-to-completion latency. Required-check completion includes checks owned by
other workflows. Unfinished, failed and cancelled attempts remain in waste and reliability
accounting even when a later retry succeeds. Retry time overlaps failure/cancellation time;
use the report's failure/cancellation/retry union instead of adding overlapping categories.

Before evaluating rollout targets, supply disjoint baseline and rollout windows and the
required-check policy that actually applied in those windows. A current branch-rule read
does not prove historical settings. Match changes within each event using complete change
categories and equivalent check, runner, attempt and optional-workflow evidence; report unmatched
and excluded samples explicitly. Dropping a specialist workflow must not count as savings. If an
intentional consolidation changes that workflow set, retain the mismatch until its coverage
equivalence is established separately. Similar categories are observational cohorts, not identical-commit
benchmarks or proof that optimization alone caused a difference.

Run from the repository root with GitHub CLI read access to Actions, checks and the relevant
repository rules:

```bash
python build/scripts/ci/collect-actions.py \
  --repo rodoHasArrived/Meridian-main \
  --since 2026-09-26T00:00:00Z --until 2026-10-04T23:59:59Z \
  --output artifacts/actions-rollout/runs.json
python build/scripts/ci/ci-metrics.py \
  --input artifacts/actions-rollout/runs.json \
  --comparison artifacts/actions-rollout/comparison-policy.json \
  --output artifacts/actions-rollout/report.json \
  --markdown artifacts/actions-rollout/report.md
```

The collector's `--since` and `--until` bounds are inclusive UTC timestamps. It paginates
repository runs and attempt-specific jobs, splits windows that reach the Actions 1,000-run
search cap, and reports incomplete collection with a nonzero exit. The snapshot is still written
with separate completeness flags and access errors, preserving successfully collected run evidence.
`--api-cache` replays an endpoint-to-JSON map exported through another read-only API client,
with no network fallback
for missing responses. Preserve API failures in that map as `{"error": "reason"}`.
`--push-base-map` accepts verified push head-to-before SHA mappings: Actions run metadata
alone does not identify the full diff of a multi-commit push.

Historical Actions PR associations can reflect a later head or a reused branch. PR categories
therefore require the actual tested merge commit, recovered from a reusable-workflow reference
or retained checkout evidence, with its parents verified against the run's head SHA. A live PR
file list or the current base branch is not a substitute for that boundary.
Use `--checkout-evidence` for a saved-log manifest when reusable references are unavailable;
the collector verifies the log digest, exact fetch and checked-out commit, source job ownership,
and merge parents. Log paths resolve relative to the manifest. Failed verification remains
unavailable evidence and cannot establish a comparison category.
Each manifest entry supplies `runId`, `jobId`, `headSha`, `pullNumber`, `checkoutMergeSha`,
`checkoutRef`, `jobLogUrl`, `logSha256` and `logPath`; the same log bytes may instead come from
the API cache. None of these assertions replaces the collector's ownership and commit checks.

The comparison policy contains `baseline` and `rollout` objects with timezone-qualified
`start` and `end` (half-open intervals), plus `requiredChecks` entries containing `name`,
`workflow` and, when required, `appId`. `qualityGate` selects the gate's name and workflow;
its `executionJobs` can identify the four canonical lanes and `quality-gate`, excluding the
independent integration companion from quality-gate execution. `requiredChecksEvidence`
must cite verified historical check equivalence. Omit it when that equivalence is unknown:
the report still shows observations and match counts but does not evaluate savings targets.

### Queue, execution, retries and cancellations

`python build/scripts/ci/ci-metrics.py --input runs.json --output artifacts/ci-metrics.json`
accepts `{"observed_at": "<UTC export timestamp>", "workflow_runs": [...]}`. Embed a `jobs`
array on **each run attempt**, retaining the original API fields, including job `status`,
`conclusion`, timestamps, `run_attempt`, `labels`, runner identity and `steps`. Export all job
pages from `/repos/{owner}/{repo}/actions/runs/{id}/attempts/{attempt}/jobs`; pair them with
metadata from `/actions/runs/{id}/attempts/{attempt}`. Enumerate attempts 1 through the latest
`run_attempt` for each selected run. Do not attach latest-attempt jobs to earlier attempts or
assume the default jobs endpoint contains retry history. Use a bounded creation window and
record its limits; GitHub's run search can cap matching results at 1,000, so split larger windows.

For example, collect one attempt with an authenticated, read-only GitHub CLI session:

```bash
gh api repos/rodoHasArrived/Meridian-main/actions/runs/RUN_ID/attempts/ATTEMPT > attempt.json
gh api --paginate --slurp \
  'repos/rodoHasArrived/Meridian-main/actions/runs/RUN_ID/attempts/ATTEMPT/jobs?per_page=100' \
  > job-pages.json
```

Flatten each page's `jobs` array, verify its length against `total_count`, and attach it to the
attempt metadata before adding that object to `workflow_runs`. Failed API reads are missing
evidence, never an empty successful export. Include cancelled, skipped, pending and zero-job
runs. `jobs: []` records an explicitly empty API result; omitted/null `jobs` means unavailable.
A fixed, timezone-qualified `observed_at` permits repeatable waiting-time measurements for
still-queued jobs. No system clock is substituted when it is absent.

The timing report is **schema version 2**; the independent `--paired-benchmark` report stays at
version 1. Existing workflow/event/attempt groups, `runs`, `successfulSamples` and
`medianRunnerSeconds` remain, with these semantics:

| Evidence | Interpretation |
| --- | --- |
| `queueSeconds` | Job creation to an evidenced start. This observed interval can include scheduling and dependency waits; it is not a pure runner-scheduler delay or proof of runner saturation. |
| `waitSeconds`, `waitEnd` | Creation to an evidenced start, completion of a never-started job, or fixed observation for a still-queued job. `waitEnd` distinguishes `started`, `completed` and `observed`; these populations must not be treated as interchangeable queue samples. |
| `executionSeconds` | Valid start-to-completion time for fresh execution in this attempt. In-progress, never-started, invalid and carried-forward execution is null. |
| `startState`, `timingIssue` | Distinguish `started`, `not_started` and `unknown`, and preserve invalid-start or start-before-creation evidence. GitHub can synthesize `started_at` for jobs with no assigned runner and no executed steps. |
| `runnerSeconds` | Sum only when every job has measurable execution; otherwise null, including empty jobs. This is aggregate job time, not wall-clock latency or billed runner time. |
| `knownRunnerSeconds` | Sum of available fresh execution, or null when none is measurable. Partial evidence, never a complete-cost claim. |
| `summary` | Top-level and per-group sample counts/medians for queue, wait and execution; run-attempt/retry/cancellation counts; job, queued, never-started and unavailable-execution counts. Mixed-outcome descriptive distributions are separate from the successful performance cohort. |
| `cancelledRunKnownRunnerSeconds`, `retryKnownRunnerSeconds` | Available fresh execution in cancelled run attempts or attempts numbered above 1. These can overlap; neither is a complete waste total or an attribution of cancellation cause. |
| `retryHistory` | Observed and missing attempt numbers per run. `retryAttempts` counts exported retry attempts, not inferred missing attempts, retried steps or job retries. |

The rollout cost ledger is separate from raw measured execution. `accountedExecutionSeconds`,
`accountedRunnerSeconds` and `accountedKnownRunnerSeconds` feed `runnerMinutes` and
`knownRunnerMinutes`. Proven terminal jobs that never started, explicit skips, and verified
inherited work add zero new runner cost while their raw execution timing remains null.
An inherited row retains `inheritedFromAttempt` and must match prior execution evidence;
missing evidence never becomes measured execution or a zero-cost assertion.

Rows retain job IDs, raw timestamps, status, conclusion, runner identity and requested labels.
Legacy timestamp-only exports remain readable but cannot distinguish synthetic starts; use the
original runner/step metadata before drawing availability or waste conclusions.
Partial reruns can copy successful results under **new job IDs and the new attempt number**,
with their execution timestamps before their new creation timestamp. These rows remain visible
as `started_before_created` and contribute no timing to the new attempt. Missing, malformed,
timezone-naive or reversed timestamps remain unavailable; they are never clamped to zero.
Duplicate run/attempt rows are rejected. Earlier-attempt jobs must be bound to matching prior-attempt evidence before being treated as inherited; other mismatches are rejected. The tool cannot
prove that an externally prepared job list is fully paginated or that later attempts were not
omitted: retain export coverage alongside the report. Successful medians require a successful
run and successful, measurable jobs; cancelled/incomplete/inherited rows cannot improve them.

### Runner and concurrency review — October 5, 2026

Read-only review of workflow declarations at `73030f0634d045faf65fc5ef6ab3dfe2b93f46ee`,
with separate Actions queries around 20:28–20:29 UTC (13:28–13:29 Arizona time):

- The queued-run endpoint returned all **58 queued runs**; a separate query returned four
  in-progress runs. These are workflow statuses, not counts of active or available runners,
  and the requests are not an atomic snapshot.
- [IB runtime run 37269613950](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37269613950)
  had an unassigned `self-hosted, Windows` job created at 05:51:16 UTC, about **14h38m waiting**.
  Its runner service health, labels/group access and protected-environment eligibility require
  administrator inspection; the queue alone does not identify the cause.
- Two March 27 queued runs,
  [23662997318](https://github.com/rodoHasArrived/Meridian-main/actions/runs/23662997318) and
  [23662972493](https://github.com/rodoHasArrived/Meridian-main/actions/runs/23662972493),
  returned zero job rows. They remain run-only evidence and merit separate inspection.
- Runner inventory and account-wide hosted concurrency/usage were unavailable through the
  authorized interfaces. The connector does not support the runners endpoint, and shell API
  access was unavailable. No runner outage, purchased capacity or binding quota is established.

A bounded sample selected the first 20 completed runs from the latest-100 listing (API creation
order), then fetched every latest-attempt job page and verified the returned counts. Those runs
were created between 19:07:42 and 20:20:19 UTC: nine succeeded, seven failed and four were
cancelled. This includes only latest attempts, so historical retry coverage is incomplete.

| Completed-sample evidence | Observed value |
| --- | --- |
| Job rows | 42: 20 fresh executions, one carried-forward success, 15 cancelled without a runner/steps, six skipped |
| Queue, fresh executions | n=20; median 618.5s, minimum 45s, maximum 2,370s |
| Ubuntu fresh executions | n=17; median queue 820s; median execution 98s |
| Windows fresh executions | n=3; median queue 125s; median execution 812s |
| Available fresh execution | 6,759s across the mixed-outcome sample |

This small selected cohort shows queue delay and cancellations before assignment. It is neither
an account-capacity measurement nor the successful benchmark cohort needed to promote tuning.
API edge cases were verified against
[cancelled run 37366708311](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37366708311)
(992s waiting with a synthetic start) and
[partial retry 37361146289](https://github.com/rodoHasArrived/Meridian-main/actions/runs/37361146289/attempts/2)
(five copied successful jobs). Its attempt-1 `integration-gate` queued 759s and executed for 4s;
the required gate remains necessary even when its scheduling delay dominates its execution.

Configured scheduling explains demand, without establishing available capacity:

- Meridian CI can make four Ubuntu validation lanes and one reusable Ubuntu integration job
  runnable together. Secret Scan and two CodeQL language jobs can bring the ordinary CI/security
  graph to eight initial Ubuntu jobs, before path-filtered specialists. The two Meridian gates
  are additional dependent jobs.
- PR/ref concurrency groups with `cancel-in-progress: true` cancel superseded work within each
  group. They neither add runners nor cap repository/owner-wide demand. Legacy CI's main push,
  scheduled and manual invocations shared a group at the October 5 snapshot: a main push could
  cancel nightly/manual coverage. The October 15 event-specific groups address that configuration
  risk; the historical sample does not establish it as the cause of any recorded cancellation.
- IB runtime is the sole self-hosted Windows requirement and retains its protected paper
  environment. Production release serialization across tags and certification's non-interruption
  policy must be preserved. Cancellation disabled does not imply durable FIFO queuing of every
  pending request. Hosted `windows-11-arm` availability also needs administrator confirmation
  before signed release rehearsals.
- At the October 5 snapshot, benchmark `max-parallel: 2` applied within one dispatch, so repeated
  benchmark dispatches could overlap. Targeted Test and Roadmap Tools included `github.run_id`
  in their concurrency keys, allowing separate dispatches to overlap. The dispatch isolation
  below now bounds repeated work. In-runner .NET/Vitest parallelism is a different layer and
  does not resolve scheduler waits.

**Human governance follow-up:** inspect the unassigned IB job and effective owner-wide hosted
capacity first; review the two stale queued records; gather attempt-complete metrics by workflow,
event and runner label. Consider event-specific legacy coverage groups and repeated-dispatch
limits only as separate reviewed scheduling changes. This metrics change does not alter runner
configuration, workflow fan-out, concurrency, required checks, protections or release policy.

### Dispatch isolation and duplicate work

Legacy `CI` concurrency now separates events as well as PR/ref identity. A main push
cannot cancel nightly or manually requested coverage. PR, push and merge-group runs
still cancel superseded work within their own group; scheduled and manual runs finish
once started. Each manual CI coverage request also includes its run ID in the group,
so another manual request cannot replace it while pending.

`Targeted Test` and `Roadmap Tools (Manual)` compute a SHA-256 key from the exact ref,
commit and complete input selection before scheduling their expensive job. Identical
requests share one running slot and one pending slot; distinct filters, projects,
runners, modes, refs or commits remain independent. Hashing preserves case distinctions
despite GitHub's case-insensitive concurrency groups and bounds the group length.
Inputs enter through environment variables and JSON, never interpolated shell code.

The concurrency benchmark uses one repository-wide group so separate dispatches cannot
overlap and contaminate paired measurements. These three workflows use
`cancel-in-progress: false`: running work completes, but GitHub may replace an older
pending request with a newer request in the same concurrency group. For benchmarks,
that includes distinct subjects, refs and commits. This is not a durable FIFO queue. Operators
who need every request executed must wait for completion before submitting the next.
Production certification and release serialization retain their existing policies.

### Merges that re-show cleared lines no longer turn the nightly red — December 29, 2026 (cicd-optimization-030)

**Measured problem.** The nightly `Secret Scan` was red on five of the ten nights from December 20
to 29 (runs 51226147730, 51489720076, 51707860110, 52208265100 and 52432685723; the December 20
and 22 failures were `verify-full`). All 58 findings came from the third pass, merges against their
first parent; the first two passes were clean every night. Each finding re-showed a line that
`.gitleaksignore` already cleared under the commit that wrote it: the acquisition-register
`LGPL-3.0-or-later` line (68c3d46f5) under 18 merges, then, on December 28 and 29, the Design
System `localStorage` key names, the SettingsAdmin fixture `idempotencyKey` and a test variable
name (bdf83bec5, 186c7fc54) under merge e92c9d9ca. This is the residual risk recorded with
cicd-optimization-007: clearing by exact fingerprint means every "merge main into a branch" can
bring the same line back under a new merge SHA. It cost a fix on December 25, a red nightly
that hid the scan's real signal on the other four nights, and `.gitleaksignore` has grown to
1,509 lines, most of them merge duplicates.

**Change.** `build/scripts/ci/scan-commit-secrets.py` checks each third-pass finding against
`.gitleaksignore`. A finding is set aside only when a commit-bound fingerprint there names the same
path and rule, and that fingerprint's commit holds byte-identical text at its line (read with
`git cat-file`). Gitleaks decides a finding on the line and the path alone, so such a finding is
one the owner already cleared. A set-aside finding stays in the SARIF run's
`meridianReshownClearedFindings` beside the fingerprint that clears it, and the step summary and
log list it. If no finding is left, the pass counts as clean. Every other finding still fails the
scan, including the same text at another path (the rename case this pass exists for), another
rule, changed text, and a fingerprint whose commit git cannot show. The first two passes and the
pull request and push range scans are unchanged, and `.gitleaksignore` and `.gitleaks.toml` are
untouched.

**Validated locally.** Applied to the five failed nights' retained SARIF files with the current
`.gitleaksignore` and full `main` history, the change set aside all 58 findings (14, 18, 18, 4, 4)
and kept none. Gitleaks 8.25.1 (the pinned checksum), run with the third pass's options on merge
e92c9d9ca alone, reported the same four findings; all four were set aside, one cleared by a
fingerprint at a different line number with the same text. `ReshownClearedFindingTests` in
`tests/scripts/test_scan_commit_secrets.py` builds a real repository whose first-parent pass
re-shows a cleared line. It covers the set-aside case, each kept case above, a new finding beside
a re-shown one (the scan fails and reports only the new one) and the first two passes (never set
aside). Seven of its cases fail against the previous scanner. The complete three-pass history scan
was not run locally; the next nightly is the hosted check.

**Measure** the next seven nightly runs: `Secret Scan` green unless a finding is new, with the
re-shown fingerprints listed in the step summary. **Rollback:** revert the commit; the nightly
then fails on the four e92c9d9ca findings until they are added to `.gitleaksignore`.

### Failed script tests keep their finding — December 28, 2026 (cicd-optimization-029)

**Measured problem.** Every failed `Run repo script test suite (quarantine-aware)` step in
`verify-workflows` annotated `The step printed nothing before it failed; see the job log.` (all
12 such jobs among the 282 failed Meridian CI runs from December 14 to 28, for example run
52350633937, whose log names two `FAIL:` tests and a duplicate migration ordinal). In Actions,
`scripts/ci.sh` tees the running step into `$RUNNER_TEMP/meridian-ci-<lane>-step.log`.
`tests/scripts/test_doctor_profiles.py` and `test_documentation_workflow.py` run `scripts/ci.sh`
with the job's environment, so their `run_step` removed the same fixed-name file while the outer
step was still writing it, and `report-failed-step.py` (cicd-optimization-021) read nothing. Run
locally with `GITHUB_ACTIONS=true` and a scratch `RUNNER_TEMP`, the doctor tests alone deleted the
`verify-dotnet`, `verify-browser`, `verify-docs` and `verify-workflows` capture files.

**Change.** `scripts/ci.sh` takes its capture file from `mktemp`, one per process, and its exit
trap removes it. Both test modules drop `GITHUB_ACTIONS`, `GITHUB_STEP_SUMMARY` and `RUNNER_TEMP`
before running `scripts/ci.sh`, so a nested run cannot write into the outer job's summary or temp
directory either. No workflow, check, test selection or verdict changed; the reporter still
always exits 0.

**Validated locally.** A new `RunStepCaptureTests` case runs the unchanged `run_step` block inside
a failing step: it fails against the old `scripts/ci.sh` (the annotation said "printed nothing")
and passes now. With runner variables set, the doctor, documentation-workflow and report tests
leave sentinel capture files and the step summary untouched.

**Measure** the next failed script-test step: its annotation should name the failed test.
**Rollback:** revert the commit.

### Failed browser assertions show their diff — December 26, 2026 (cicd-optimization-028)

**Measured problem.** `main` has been red since run 51958363637 (December 26, 14:03Z), and six
pull request runs failed the same way that afternoon. Every one failed the design-system ratchet
test, and every annotation said only `expected [ …(2) ] to deeply equal []`. The two findings,
`isoTimestampsInJsx` and `rawScreenTextareas` in `src/screens/strategy-designer-screen.tsx`, were
in the raw log, in the diff Vitest prints under the assertion. Vitest's JSON report keeps the
error's stack, not its diff, so the per-test annotation (cicd-optimization-010) cannot show it,
and the failed-step annotation (-021) showed the `FAIL` line alone. From December 19 to 26, 21
failed `verify-browser` jobs named a failed test; in 11 of them (10 of those the ratchet) the
message elided what had to be fixed as `[ …(N) ]` or `[ Array(N) ]`.

**Change.** `build/scripts/ci/report-failed-step.py` follows each Vitest `FAIL` line with the
changed lines of that test's `- Expected / + Received` diff. Lines that hold only brackets or
punctuation are dropped, and a diff is never taken from past the next `FAIL` line. Every failed
test is still named first; diff lines use only the room left in the same eight-line limit. The
reporter still always exits 0, and no workflow, check, test or verdict changed.

**Validated locally.** Replaying the old and new reporter over the logs of those 21 jobs: all 11
elided failures now name their files or values (for example the four `margin-control-center`
screens behind one ratchet failure, and the `prepayments` field a panel test expected). Two
string comparisons gain the received value, which their message already held. Eight are
unchanged, including the one with more failed tests than lines, which still lists only names. Four new
cases in `tests/scripts/test_report_failed_step.py` cover a ratchet diff, an object diff with
unchanged lines, many failures and adjacent failures.

**Measure** the next 20 failed `verify-browser` jobs whose message elides its value: the
failed-step annotation should name the finding. **Rollback:** revert the commit.

### Browser static checks before the tests — December 24, 2026 (cicd-optimization-026)

**Measured problem.** From December 24 05:40Z the hosted 20-job ceiling was full for most of the
day. Fully green pull request runs (n=106) waited a median of 37 to 40 minutes for each lane, and
35% of Meridian CI runner time (about 4,500 of 12,700 minutes) went to runs that a newer push
cancelled. Many of those had already failed, so a late failure costs a second full run.

`verify-browser` ran the dashboard governance scan, the `tsc` in `npm run build` and Vite after
about eleven minutes of tests. In that day, 14 of its 17 failed jobs stopped there, a median of 14
minutes into the lane, all on governance findings the scan itself reports in about five seconds.
The .NET lane used to report them within two minutes, until -023 removed its duplicate copy.

**Change.** The bundle build, lint and strict typecheck run before the tests. On the hosted lane
they also run at the same time: between `begin_overlap` and `finish_overlap`, `run_step` in
`scripts/ci.sh` starts each command in the background, then replays its output in order and records
its own duration and exit code. All three finish and report before the lane fails, and a step that
dies without recording a result counts as failed. Locally the same steps run one at a time, which
keeps local memory use as it was. The three contract generators, which each of these npm scripts
runs first, no longer rewrite a file that is already current, so one step cannot read a file
another is writing. `buildctl ci-failures` reads each overlapped step's own exit code. No check,
test, step name or verdict was removed. When a static check fails, that run no longer reports test
results; lint and the strict typecheck already behaved this way.

**Measured locally** (four vCPUs, slower than the hosted runner). Lint, strict typecheck and build
took 42, 92 and 95 s one after another and 105 s together, with memory peaking at 6.8 GB of the
16 GB a hosted runner has.

**Measured hosted, one run** (51736852436). The three took 90 s together. Across 29 earlier green
runs they took a median of 163 s one after another (fastest 117 s).

**Expected effect (estimate).** A governance failure is reported about twelve minutes sooner and
frees the runner for that time. A green browser job is about 70 s shorter. The lane is not usually
the last to finish, so the merge gate itself gains little except through shorter queues.
**Measure** 30 successful runs: a median under 110 s from the start of the three checks to "Run
dashboard tests", and no out-of-memory failure. **Rollback:** remove `MERIDIAN_CI_OVERLAP_STATIC`
to run the checks one at a time.

**Tried and dropped (-027).** `test_production_recovery` is the longest script-test module, a median
of 332 s in a 340 s step (44 runs). Running it as two processes saved 26 s and 0 s in two paired
local runs of the whole suite, because it is CPU-bound and shares the four cores with the other
workers. Cut the work in that module instead: each recovery-script start compiles C#.

### Disposable PostgreSQL durability off, and the nightly secret-scan false positive — December 25, 2026

**Problem: the shared PostgreSQL server stalls.** Service-backed tests give each test a clone of a
migrated template database and drop it with `DROP DATABASE ... WITH (FORCE)`, about 550 times per
`integration-gate` job. Each forced drop requests an immediate checkpoint. In one retained server
log, a checkpoint spent 33.051 s syncing 3,973 files. While it ran, a clone teardown hit Npgsql's
30 s command timeout (run 47750862671), and the reporting deployment probe's 2 s deadline expired on
whatever statement was running. That probe failure (`REPORTING_POSTGRES_UNREACHABLE` in
`ReportingDistributionStoreTests.DeploymentProbe_IsNotBlockedByLockedSameNamedTablesInAnotherSchema`)
happened four times from December 18 to 24, once on `main` (51368511945).

**Change.** Before any suite runs, the shared `service-backed-integrations` action turns off
`fsync`, `synchronous_commit` and `full_page_writes` on the service with `ALTER SYSTEM` and a
reload. It then fails unless `SHOW` reports each setting as `off`. The container is disposable and
no test restarts or crashes it, so these settings protect nothing there. Production Certification
runs the same action and gets the same settings. The probe deadline, the teardown timeout and the
test contracts are unchanged.

**Validated locally.** The step's script ran against a PostgreSQL 16 cluster (with a `docker exec`
shim) and left all three settings `off`. On that machine, 15 clone-and-forced-drop cycles of a
400-table template took 2.9 s with durability on and 2.1 s with it off. That disk syncs fast; the
hosted runner's 33 s sync is where the larger saving is expected. **Measure:** the
`checkpoint complete` sync times in the integration-gate PostgreSQL log, and seven days without
`REPORTING_POSTGRES_UNREACHABLE` or a teardown `TimeoutException`. **Rollback:** remove the step.

**Problem: the nightly secret scan reports a false positive.** The complete Secret Scan was red on
December 23 and 24 with `leaks found: 18`. All 18 are one prose line: row DATA-23 of
`docs/engineering/open-source-acquisition-2026-12-20/acquisition-register.csv` says "no credential
logs." beside its `LGPL-3.0-or-later` license column, and `generic-api-key` reads "credential" as a
key name. `.gitleaksignore` already lists this finding for the commit that added it, 68c3d46f5. The
complete scan's merge pass reports the line again for each of 18 merge commits, each under its
own fingerprint.

**Change.** `.gitleaks.toml` adds one exception to `generic-api-key`, bound to that file's path and
to the stopword `LGPL-3.0-or-later`. Gitleaks 8.25.1 reported the line before the change and
nothing after it. A synthetic key appended to the same file is still reported.

### Duplicate type-check, integration split and browser batches — December 24, 2026 (cicd-optimization-008, -023, -024, -025)

Hosted jobs ran against a ceiling of 20 at once for most of December 24. In fully green pull
request runs since December 22 (n=289), each lane waited a median of seven to eight minutes for a
runner. While that holds, runner time saved anywhere shortens every queue.

**Duplicate type-check (-023).** `ensure-workstation-assets.py` prepares the bundle that .NET
embeds. It ran the dashboard's full `npm run build`, whose governance scan and `tsc` took 46 to 81
of its 51 to 91 seconds in six hosted runs; Vite took about two. It now runs `build:bundle`, which
is the same preparation and the same `vite build` without those two checks. Both builds produced
224 byte-identical files. The checks themselves stay in `npm run build`, which `verify-browser`
runs for every change and `quality-gate` requires, beside the strict typecheck. A contract test
holds the two scripts together. Demo Smoke, the nightly coverage run and Targeted Test use the
same script. Installers and publishing call `npm run build` and are unchanged.

**Integration split reverted (-024).** The December 24 experiment gave `Meridian.Tests.Storage` its
own process, to be reverted unless hosted runs were at least 20 s faster with no process slower than
the old remainder. From `integration-gate` logs of successful runs, December 23 to 24:

| Median seconds | Before (69 runs) | With the split (70 runs) |
| --- | --- | --- |
| Test step | 517 | 567 |
| remainder | 516 | 515 |
| tax-lot-journal | 404 | 533 |
| storage | — | 515 |

The step was slower at every decile, and 6.5% slower relative to the same runs' .NET lane. The
runner has four vCPUs; a fourth process slowed the others and the remainder gained nothing. The
suite again runs as `tax-lot-journal` and `remainder`, whose filters are exact complements. Do not
add processes here again without first cutting per-process start-up.

**Overlapping browser batches (-025), measured but not adopted.** The dashboard's test files run in
batches of eight, one Vitest process at a time with two workers. `DASHBOARD_VITEST_PARALLEL_BATCHES`
lets that many batches run at once; the default is 1 everywhere, including hosted CI. On a four-vCPU
container, one sixteenth of the roster (645 tests) left about 40% of the CPU idle at the default.

| Setting | Wall seconds | CPU busy |
| --- | --- | --- |
| Default | 46.5, 50.6, 47.1 | 61% |
| Four workers in one batch | 40.2, 39.3 | 78% |
| Two batches at once | 30.2, 32.5 | 91% |

Every figure is one run over the same files with the same 645 tests passing. The last row ran them
as two concurrent shards. **Next step for the owner:** dispatch **CI Concurrency Benchmark** with
`subject=vitest-overlap`. If it meets the [promotion criteria](#benchmark-promotion-criteria), set
the variable to `2` on the browser lane in a separate reviewed change.

**Missing lane results (-008).** `quality-gate` read an empty docs or workflow result as the shared
job's result, so a renamed step id could have passed unnoticed. An empty result is now `missing` and
fails. No hosted false pass was found.

**Expected effect (estimate).** About 65 s less in each .NET lane and Demo Smoke run, and 30 to 50 s
less in each integration job. **Measure** 30 successful runs of each: the lane's "Prepare
workstation assets" step (target under 15 s) and the integration test step (target the earlier
517 s or less). **Rollback:** each change is its own commit.
### Failed lane steps named on the checks page — December 24, 2026 (cicd-optimization-021)

**Measured problem.** cicd-optimization-008 and -010 name failed tests, but a lane that stops
before or outside its test step still left one annotation, "Process completed with exit code 1".
Of 191 failed lane jobs in 142 failed Meridian CI runs from 2026-12-18 to 2026-12-24, 123 (64%)
had no other failure annotation: all 58 failed `verify-docs-workflows` jobs, 43 of 55
`verify-browser`, 19 of 53 `verify-dotnet` and 3 of 25 `integration-gate`. Twenty-eight of the
142 runs were `main` pushes. The cause was in the log only, for example `main` run 51605717683,
where two new `bareMoneyFormatter` uses failed dashboard governance and the annotations were the
exit code and the verdict step's 30 "roster entry … did not run" lines, or run 51374089934, where a
2,001-line file failed the god-file ratchet on line 948 of 1,094.

**Change.** In GitHub Actions only, `run_step` in `scripts/ci.sh` also writes the running step's
combined output to `$RUNNER_TEMP` (not an uploaded artifact) and deletes it when the step ends.
When the step fails, `build/scripts/ci/report-failed-step.py` emits one `::error` annotation
titled `<lane>: <step> failed (exit N)` and writes `failed-step.md`, which the lane summary shows
under "What the failed step reported". It picks Vitest `FAIL <file> > <test>` lines first, then
`ci_triage.diagnose`, the rule set `buildctl ci-failures` already applies to downloaded logs
(compiler errors, else the check's first finding block, else its last lines), and adds the
file-naming lines directly above a one-line verdict. A test's own `stdout |`/`stderr |` console
output is ignored, at most eight lines are shown, workflow commands in the output are dropped and
the message is escaped, and credential-shaped text is redacted with `ci_failures.redact`. The
reporter always exits 0; the step's exit code comes from `PIPESTATUS[0]` and is recorded and
returned unchanged. Local runs neither capture nor annotate. No workflow, check name, permission,
lane step, test or verdict changed.

**Validated locally.** Replaying the reporter over the logs of the 123 generic-only jobs, 119
stopped in a `scripts/ci.sh` step and all 119 got a specific finding: 50 stale generated files,
35 named Vitest failures, 13 dashboard-governance violations with their files, 7 failed script
tests, 6 god-file ratchet findings, 3 restore errors (`NU1109`), 2 .NET test-build failures, 2
`npm ERESOLVE` errors and 1 contract-parity mismatch. The other 4
failed in a workflow step outside `scripts/ci.sh`, which this does not cover. `bash scripts/ci.sh
--lane verify-workflows` with `GITHUB_ACTIONS=true` and an `actionlint` stub that writes to stderr
and exits 3 annotated the stub's finding, kept exit code 3 and removed the captured output.
Piping `dotnet build` through `tee` returned as soon as the build finished although the compiler
server stayed alive, and the lane's existing `dotnet build … | tee` step shows no delay in
hosted logs, so a build server does not hold the capture open.

**Expected effect.** The failing check's finding appears on the PR checks page and in the run
summary instead of only in the raw log. No runner-minute change; one extra Python start per
failed lane. **Measure** the share of failed lane jobs whose only failure annotation is the exit
code over the next 50 failed runs.

**Rollback.** Revert the commit; nothing else depends on the annotation or `failed-step.md`.

### Complete pull request secret scans on a blobless checkout — December 24, 2026 (cicd-optimization-017, -019, -020)

**Defect (-020).** `Secret Scan` could pass without reading the commits it reported on. For a pull
request the gitleaks action asks the API for the commit list, takes one page (30 commits), and
scans `first^..last` with `--no-merges --first-parent`. Commits after the thirtieth and commits
that arrived through a merged-in branch are outside that range. For a push it applies the same
options to the push payload, so an ordinary pull request merge contributes no commits.

- PR #4215 merged with a green `Secret Scan` (run 49136476740) whose log says `0 commits scanned`.
  It added 43 non-merge commits.
- Recomputing the action's range for the final head of all 594 pull requests merged December 10 to
  24, 44 had unread commits: 578 of 2,230 non-merge commits (26%). 28 of those 44 had 30 commits or
  fewer. Some were read on another pull request or an earlier head; that was not traced.
- Of 24 sampled green `main` push scans, 15 logged `0 commits scanned`.

The nightly complete scan covers all of `main`, but only after the merge, and it was red on
December 23 and 24 for false positives, which would hide a real finding.

**Change.** Pull requests and `main` pushes run `scan-commit-secrets.py --base --head`: one
gitleaks pass over every non-merge commit reachable from the head and not from the base
(`--full-history --no-merges --no-renames --text`), using the scanner version, checksum,
configuration and ignore file the complete scan already uses. It refuses shallow history, missing
or all-zero boundaries, a base that does not exist, a head outside the checkout, and a missing
SARIF report. `--text` also reads files that a NUL byte or a `.gitattributes` `-diff` entry makes
git print as "Binary files differ", which gitleaks skips. Findings stay redacted and are named by
fingerprint in the log and job summary. The check name, events, draft rule, permissions and
10-minute timeout are unchanged. The complete scan and the manual all-refs scan are unchanged.

Gitleaks ignores the exit code of the git it starts, so a log cut short partway would pass. The
scan therefore fails unless `git log` exited 0 and gitleaks read exactly the commits in the range
that add or change a file. That count matched gitleaks for all 594 replayed pull requests, and
killing git during a real scan now fails the check.

**Checkout (-017).** The scan reads only its own commits, but the job downloaded 2.2 GB of history:
median 75 s of an 83 s pull request job and 72 s of a 79 s push job (60 sampled runs each). The
range scan now uses `filter: blob:none`. The complete scan must stay unfiltered, because its
re-merge pass writes missing-object errors. Gitleaks treats any git stderr output as a failure, so
the script also turns off git's automatic maintenance. A contract test evaluates the step
conditions for ten event cases and requires exactly one scanner for each, with the filter only on
range scans.

**IB API smoke cache (-019).** Pull request runs saved a NuGet cache of about 1 GB that no other
branch can read: 44 of 77 measured runs, 79 runner-minutes in 14 days. They now restore only, as
Windows Desktop Build does. Main pushes still save.

**Validated locally.** The new range was replayed with Gitleaks 8.25.1 over all 594 merged pull
requests: no findings and no scanner errors, so the wider coverage would not have blocked any of
them (with today's ignore file). For five of them, `git log -p --full-index` was byte-identical on
blobless and full clones. On a checkout fetched like `actions/checkout` (16 s), 32 commits took 11
s and a merge push 1 s before `--text`. With it, #4215's 43 commits took 21 s and the largest range
in the window, 71 commits, 33 s. A key planted on a merged-in branch, where the action's range is
empty, was reported and redacted.

**Expected effect (estimate).** About 55 s less per pull request or push scan with a few new
commits, roughly 22 runner-hours per 14 days at the December volume (about 1,460 successful runs).
There is no change to the Meridian CI critical path. **Measure** 30 pull request and 30 push scans:
checkout and job medians, and that the summary's commit count is above zero for merge pushes.

**Remaining limits.** Hand edits inside a merge commit are still first read by the nightly. The
complete scan does not pass `--text` or check git's exit code, so it still skips binary-marked
files and trusts a truncated log; changing it needs a timing and false-positive measurement over
all history first. Pushes superseded while pending are not scanned on `main`, but their pull
requests now are. About 0.5 s per commit means a range near 1,200 commits would reach the 10-minute
timeout, which fails the check. Reading file contents without a token needs the repository to stay
public, or the checkout to keep its credentials; otherwise the scan fails rather than passing.

**Rollback.** Each change reverts independently. Revert the filter alone if a run reports git
errors on valid history; keep the range scan.

### Single-copy lane evidence, provider evidence ownership and lazy repair history — December 23, 2026 (cicd-optimization-011, -012, -013)

**Duplicate lane results (-011).** Since the lanes became one job each, `verify-dotnet` and
`verify-browser` copied their whole result directory into `artifacts/*-shards/shard-1/` for the
merge step, and the upload included both. In run 51503806742, 15.5 MB of the 33.7 MB .NET artifact
and 0.6 MB of the 5.1 MB browser artifact were byte-identical copies. The merge scripts read only
the lane summary, so the step now copies only `ci-dotnet-test-summary.*` or `summary.*`. Those were
the only files that existed solely in the copy, because the merged summary replaces the original.
Roster checks, artifact names, retention and the failure on a missing summary are unchanged.

**Provider Validation claims (-012).** The weekly workflow failed on every recorded run. Two steps
passed their process exit but claimed evidence that never ran: the Parquet suites moved to
`tests/Meridian.Storage.Tests` while the filter still ran `tests/Meridian.Tests` (0 tests), and two
TradeStation scenarios were named under `PaperSessionPersistenceServiceTests` but belong to
`PaperSessionReplayTests` in the same file. The runner now builds and runs the owning project and
names the right class. `ClaimedEvidenceOwnershipTests` checks every claimed suite against the
project that compiles it, using `first_ring.compile_ownership`, so the next move fails on its own
pull request. No claim was removed and the fail-closed receipt rules are unchanged.

**Generated Repair history (-013).** Both skip decisions ("is this run about stale
generated files?") need only the API, yet each job first downloaded the full 2.2 GB history: median
68 s in Generated Repair and 70 s in the publisher (40 sampled runs each), while 4 of 40 repair runs
went on to generate. The jobs now check out one commit. `complete_history` in `generated_repair.py`
fetches the full history before any revision is read, refuses to continue if it stays incomplete,
and keeps the result under a ref so that the next fetch does not download it again. A run
that does generate still downloads the history once; outside Actions that took 135 s against 113 s for
an ordinary full fetch, so those runs may get slightly slower.

**Expected effect.** About 16 MB less storage per full Meridian CI run, and roughly 8 runner-hours
less per 14 days at the December volume (estimate from step medians). Neither changes the merge-gate
critical path. **Measure** artifact sizes and Generated Repair checkout time over 30 runs, and the
next two Provider Validation runs. **Rollback:** each change reverts independently.

### Failed browser tests named in annotations and job summaries — December 21, 2026 (cicd-optimization-010)

**Measured problem.** cicd-optimization-008 named failed .NET and integration tests; the browser
lane still did not. Of 76 failed Meridian CI runs sampled from 2026-12-17 to 2026-12-21, 36 had a
failed `verify-browser` job, and every sampled one carried only "Process completed with exit code
1" annotations. The job summary said "Browser report records a failure." per batch. On
2026-12-21 `main` was red from 17:22Z to 19:34Z (runs 50856952747 to 50881944330) and the same
test failed on every PR in that window. The failure was
`design-system-ratchets.test.ts > … raw ISO timestamps`, regressed by
`statement-import-preview.tsx` and `account-asset-liability-panel.tsx`. It was only visible on
about line 4,790 of a 4,960-line log. The Vitest JSON report that names the test was already
written for each batch, but the runner discarded everything after "the batch failed".

**Change.** `vitest-evidence.mjs` gains `failedTests`, which reads failed assertions from a
batch's Vitest JSON report: file, full test name and the error text before the stack (400
characters, ANSI stripped). A test file that failed to load (for example an unresolved import)
has no assertions and is named once as `(test file failed to load or run)`.
`run-vitest-stable.mjs` records `failedTests` and `failedTestTotal` on the failed batch and in
`summary.json`, and adds a `#### Failed tests` table (up to 50 rows) to `summary.md` and the job
summary. When `GITHUB_ACTIONS=true` it also emits at most ten `::error` annotations, each with a
repository-relative `file=`, so they attach to the test file on the pull request.
`merge-vitest-shards.mjs` carries the list and the count into the lane verdict. Workflow-command
data and properties are escaped as in `test_evidence.py`.

Pass/fail decisions, counts, identity digests, the stop-at-first-failed-batch rule, artifact
names, the workflow and check names are unchanged. The new fields appear only when a test
failed.

**Validated locally.** `node --test` on `vitest-evidence.test.mjs` and `merge-vitest-shards.test.mjs`
(10 tests) covers assertion and load failures, stack and ANSI trimming, command-injection
escaping, the ten-annotation cap with an overflow line, table escaping, and the merged verdict.
An end-to-end runner run on two throwaway failing files exited 1 and named both. A passing run of
`design-system-ratchets.test.ts` exited 0 with no annotations and no `failedTests` key.

**Expected effect.** The failing browser test and its assertion appear on the PR checks page,
on the test file in the diff, and in the run summary, not just in the raw log. No runner-minute
change.

**Rollback.** Revert the commit. No workflow, permission, secret or required check changed.

### Sparse change-detection checkouts — December 19, 2026 (cicd-optimization-009)

**Measured problem.** Every pull request classifies its change from a second checkout,
`Check out PR history for change detection`: full history with `filter: blob:none`, then a full
working tree. Materializing that tree lazily downloads every blob of the head commit a second
time, although the detectors only run `git diff --name-only` on commits and trees. The step runs
in `verify-dotnet`, `integration-gate` and both CodeQL matrix jobs, four times per PR run, and
took 14–20 s per job across eight sampled runs on 2026-12-18, while the job's real checkout took
4–13 s. On 2026-12-18 the lazy blob fetch timed out after 300 s (run 50384817931, `verify-dotnet`:
"Connection timed out after 300036 milliseconds … could not fetch … from promisor remote"),
which failed `quality-gate` before any build or test started.

**Change.** The four detection checkouts (Meridian CI `verify-dotnet` and `integration-gate`,
the reusable `service-backed-integrations.yml` and CodeQL `analyze`) add a non-cone
`sparse-checkout` of just the detector scripts. Ref, full history, the `blob:none` filter,
`persist-credentials: false`, the detector, its inputs and every decision rule are unchanged.
`tests/scripts/test_change_detection_checkout.py` pins the sparse lists, fails if a detector
starts loading a repository file the list omits, and classifies docs-only and source changes
from a sparse partial clone whose remote is unreachable after checkout, proving no blob fetch is
needed.

**Observed locally (projected for hosted runs).** Against this repository, a sparse partial
clone checked out in 1 s instead of 9 s, held 36 MB instead of 98 MB of objects and wrote 2
files instead of 17,894. `git diff --name-only` over the latest 40 `main` merges was
byte-identical, as were both detectors' decisions. Expected hosted effect: roughly 8–10 s and
about 60 MB of transfer less per detection job (four per PR run), and no lazy whole-tree blob
fetch that can time out. Compare equivalent hosted runs before claiming a timing improvement.

**Rollback.** Revert the commit; no permission, secret, trigger, job or required check changed.

### Failed tests named in annotations and job summaries — December 16, 2026 (cicd-optimization-008)

**Measured problem.** A red .NET or service-backed integration lane did not say which test
failed. On 2026-12-16 `main` went red three times (runs 49711727724, 49720248355, 49734209405)
and nine PR runs failed between 03:23Z and 03:48Z. The check-run annotations of the failed
`verify-dotnet` and `integration-gate` jobs were "Process completed with exit code 1" plus ten
compiler warnings; the integration validator printed only "production certification contains 1
failed tests". The test name (for example
`ReportingDistributionStoreTests.DeploymentProbe_IsNotBlockedByLockedSameNamedTablesInAnotherSchema`)
was on line 2941 of an 8,074-line log, most of it PostgreSQL service-container output, and the
.NET summary table counted failures per shard without naming them.

**Change.** `build/scripts/ci/test_evidence.py` reads failed `UnitTestResult` entries from the TRX
files the lanes already write: test name, result file and the first message line (400 characters).
`run-dotnet-ci-tests.py` (the `verify-dotnet` lane, local `scripts/ci.sh`, Targeted Test) and
`validate-test-results.py` (the `integration-gate` and Production Certification service-backed
suites, and IB API smoke) use it to:

- emit at most ten `::error` annotations per step, the GitHub per-step limit, with the tenth
  pointing at the summary when more tests failed; only when `GITHUB_ACTIONS=true`;
- add a `#### Failed tests` table (up to 50 rows per evidence set) to the job summary and the
  retained `ci-dotnet-test-summary.md`;
- record `failedTests` in `ci-dotnet-test-summary.json` and `skip-evidence.json`.

Test names and messages are escaped as workflow-command data, so a newline in a message cannot
start another command. Pass/fail decisions, totals, identity digests, required-suite rules and
check names are unchanged; the new fields are only written when a test failed.

**Expected effect.** The failing test and its assertion appear on the PR checks page and the run
summary instead of only in the raw log. No runner-minute change.

**Rollback.** Revert the commit; no workflow, permission, secret or required check changed.

### Blocked `pull_request_target` triggers removed — December 14, 2026 (cicd-optimization-006)

**Measured problem.** GitHub blocks `pull_request_target` by default in public repositories from
2026-12-02 unless an Actions event policy allows it
([changelog](https://github.blog/changelog/2026-11-02-pull_request_target-blocked-by-default-december-2)).
Meridian has no such policy. Every `pull_request_target` run of Generated Repair and Generated
Repair Publisher since 2026-12-03T04:03Z ended in `startup_failure` with no job and no run name;
the last non-blocked run was 2026-12-02T20:22Z, and the five runs inside the 2026-11-16
16:00–18:00Z brownout also ended in `startup_failure`. The API reported 1,305
`pull_request_target` runs for 2026-12-08 to 2026-12-14, all `startup_failure`. Each attaches a failed `Generated Repair` check suite to the PR head
commit, so every open PR showed a red, non-required check, and `ci-metrics.py` and
`release-readiness.py` count `startup_failure` as a failure.

Nothing was lost by the block: the `generated-repair` label that gated the Generated Repair path
has never been applied to any PR, and the publisher's `closed` trigger duplicated its `push: main`
trigger, which every merge produces.

**Change.** Both workflows drop `pull_request_target`. Generated Repair keeps its CI-signal
`workflow_run` and default-branch `workflow_dispatch` paths; the publisher's refresh runs on
push, schedule and dispatch. Because the label path can no longer run, the trusted script no
longer makes a labelled PR defer to it on the CI-signal path; a labelled PR now follows the same
stale-output rule as any other. A stray `pull_request_target` source run still needs the label
before the publisher relays it. No required check, permission, secret or environment changed.

**Expected effect.** No more `startup_failure` runs or failed check suites from these triggers
(about 186 a day over the last week). They used no runner minutes, so there are none to save.

**Rollback.** Revert this change and allow `pull_request_target` for
`.github/workflows/generated-repair.yml` and `.github/workflows/generated-repair-publish.yml` in
an Actions event policy. The policy is a repository-owner settings change and is out of scope here.

### Docs/workflow lane: one fewer generation pass, four script-test processes — December 7, 2026

`verify-docs-workflows` took 13–15 minutes in one job: docs generation 6.6 and the repository
script test suite 7.1 (run 47874446911).

- *Generation converges in two passes, not three.* A fresh checkout's second pass changed only
  `docs/status/example-validation.md`. `validate-examples.py` counted its own previous report,
  and ran mid-profile, before nine Markdown outputs of the same `core` profile existed. It now
  excludes its own report and runs last in `core`. A fresh worktree went from three passes
  (4m38s) to two (3m28s), with the same files scanned less its own report.
- *Script tests use four module processes in hosted CI.* The suite is about 805 module-seconds
  led by `test_production_recovery` (247 s) and `test_recovery_evidence` (174 s), which already
  start first. Two processes took about seven minutes; four approach the 247 s floor. Meridian
  CI sets `MERIDIAN_CI_SCRIPT_TEST_WORKERS=4`; local runs keep two. Each module stays in its own
  spawned interpreter with its own pwsh cache. This is not the .NET-process or Vitest-batch
  promotion governed below; that is being measured separately by CI Concurrency Benchmark.

Expected job time is about 9 minutes; confirm on post-merge runs.

### Test-free CodeQL and copilot-setup hardening — December 14, 2026

Evidence from the 1,000 most recent workflow runs (14:47–20:11Z, December 14) and per-workflow
history since December 1:

- *CodeQL no longer analyzes `tests/`.* `Analyze csharp` ran 46 times at a median 25.9 minutes
  (1,159 of 5,762 runner-minutes, about 20%); its analysis step alone took a median 25.0 minutes,
  and 43 of 44 runs analyzed. `tests/` holds 1.05M of 2.38M C# lines and ships in no product.
  `paths-ignore` applies to C# because both languages use `build-mode: none`. A test-only PR now
  keeps both required `Analyze <language>` checks green without analysis, as for documentation.
  Shipped sources under `src/` keep full coverage. Confirm the per-run saving on post-merge runs;
  revert by removing the `tests` entry and the detector's `TESTS_ROOT` rule.
- `copilot-setup-steps.yml`, the one workflow without top-level permissions or
  `persist-credentials: false`, now has both.

### Main-push fan-out and CodeQL build removal — December 7, 2026

Runner queueing, not job execution, set PR wall-clock. Measured Meridian CI runs on December 7
waited up to 175 minutes for a hosted runner and then ran for 10–18 minutes per job. In a
2.25-hour window (17:21–19:36Z) the repository used 1,813 runner-minutes outside Meridian CI:

- 649 (36%) went to runs started by pushes to `main` and cancelled by the next merge
  (77 merges in 24 hours; CodeQL alone lost 194 minutes this way).
- CodeQL used 591 (33%). `Analyze csharp` took a median 31 minutes, of which the traced
  Release build was 12–19 minutes.
- Windows Desktop Build used 428 (24%) on `windows-latest`.

Changes, with no check renamed and Meridian CI unchanged:

- CodeQL, Windows Desktop Build, Demo Smoke, Golden Path Validation and Pipeline Budget
  Benchmark no longer run on every push to `main`. CodeQL analyzes `main` daily (the baseline
  pull request alerts compare with) and the other four run nightly. Roadmap Source Docs is
  pull-request and manual only; Meridian CI `verify-docs` still validates every `main` push.
  Windows Desktop Build's smoke publish moved from `push` to the nightly `schedule`.
- CodeQL C# uses `build-mode: none`. The SDK and restore remain so package references resolve.
  Trade-off: source-generator output is no longer extracted; authored sources are.

Meridian CI still validates every push to `main`, and the PR paths of every changed workflow are
unchanged. Promote or revert using the same measurement on runs after the change.

### Runner saturation relief — November 25, 2026 (ci-health-013)

On November 25 every one of 16 pushes to `main` was cancelled by the next merge before
`quality-gate` ran, so `main` had no completed Meridian CI run after November 24 12:16Z.
Hosted jobs waited 60–76 minutes for a runner while 23 open PRs created about 300 workflow
runs in 85 minutes, and the median wall-clock of a successful run grew from 29–43 to 160
minutes. Three changes reduce demand without changing any check identity:

- *Main is always verified.* Meridian CI no longer cancels in-progress `push` runs. GitHub still
  replaces an older *pending* run in the group with the newest, so a burst of merges cannot queue
  without bound. PR and merge-group runs still cancel superseded work. *Correction (November 26):*
  this does not give every merge its own run; a merge that lands while a run is in progress is
  covered only by the next run (see below).
- *One fewer runner wait per run.* The `changes` job is gone. The reusable integration job
  classifies the change in-job when Meridian CI passes `skip-when-docs-only: true`, using the same
  detector as `verify-dotnet`; `integration-gate` requires the two decisions to agree, and
  `evidence-gate` accepts a missing evidence artifact only for that opted-in docs-only decision.
  The integration path drops from four serial runner waits to three. A docs-only PR now starts the
  integration job (and its PostgreSQL service container) before its steps skip.
- *Drafts skip high-volume workflows.* CodeQL, `Secret Scan`, Windows Desktop Build and Roadmap
  Source Docs skip draft PRs at job level and run on `ready_for_review`. This deliberately accepts
  what the step-level CodeQL skip below avoids for ready PRs: on a draft, the skipped matrix job
  reports an unexpanded name, so the required `Analyze <language>` contexts stay expected until the
  PR is marked ready. A draft cannot merge, so no merge can pass on a skipped scan. Meridian CI
  and Generated Repair continue to run on drafts.

Confirm with: a completed `quality-gate` for every merge to `main`, runner waits under five
minutes, and successful-run wall-clock back in the 30–40 minute range. (Superseded by the
November 26 target below.)

### Specialist PR workflows skip drafts — December 14, 2026

**Evidence.** At 20:45Z on December 14, 32 Meridian CI runs, 17 CodeQL, 17 Golden Path Validation,
10 Pipeline Budget Benchmark, 10 PostgreSQL Schema Control, 8 Demo Smoke and 7 Web Screenshot
Capture runs were queued for hosted runners. Across pull-request runs created December 11–14
(matched to each PR's `ready_for_review`/`convert_to_draft` timeline), about 30% of the runs of
five path-filtered specialist workflows came from draft PRs:

| Workflow | Draft-PR runs | Ready-PR runs | Median job-minutes per run |
|---|---:|---:|---:|
| Pipeline Budget Benchmark | 20 | 45 | 11.4 |
| Golden Path Validation | 21 | 46 | 6.5 (2–3 jobs) |
| Demo Smoke | 19 | 41 | 6.0 |
| Web Screenshot Capture | 13 | 38 | 4.7 |
| PostgreSQL Schema Control | 18 | 42 | 1.3 |

That is about 91 draft runs, roughly 110 jobs and 560 job-minutes, in under four days.

**Change.** The five workflows join the existing draft skip (CodeQL, `Secret Scan`, Windows Desktop
Build, Roadmap Source Docs). Each `pull_request` trigger lists
`opened, synchronize, reopened, ready_for_review`, and the PR-run jobs carry the job-level draft
guard. Golden Path's `Pilot Acceptance Evidence` gate becomes
`always() && (<draft guard>)`, so it still reports any outcome of its inputs on ready PRs but does
not run, and fail, when its inputs skip on a draft. Meridian CI (`quality-gate`,
`integration-gate`) keeps running on drafts, so compile, test and integration feedback is
unchanged while a PR is a draft.

**Coverage.** Before: every PR update matching a workflow's paths ran it. After: every update to a
ready PR matching those paths runs it, and marking a draft ready runs it once on the current head.
Path filters on `pull_request` compare the whole PR against its base, so a ready-for-review run
sees every file the draft changed. Nightly, scheduled and manual runs are unchanged. None of these
workflows is a documented required check, and a draft cannot merge, so no merge can pass on a
skipped run. Financial checks they hold (schema migration safety, pilot ledger/execution
acceptance, demo reconciliation rendering, pipeline budgets) are deferred to the ready PR, not
removed.

**Not changed.** IB API Smoke Build (6 runs) and Dependency Lock Candidates (8 runs) had too few
draft runs to justify it; Maintenance's Workflow Hygiene takes under a minute and gives early
feedback on workflow edits.

**Rollback.** Remove the job-level `if:` guards (restore `if: always()` on `Pilot Acceptance
Evidence` and `github.event_name == 'pull_request'` on the Web Screenshot PR job) and the new
entries in `tests/scripts/test_pr_draft_gating.py`. The added `ready_for_review` type is harmless
on its own.

Confirm with: no runs of these five workflows' PR jobs on draft heads, one run per workflow when a
matching PR is marked ready, and lower queued-run counts during agent PR bursts.

### Fewer jobs per run, newest-only main verification — November 26, 2026 (ci-health-013)

The first nightly after the November 25 change showed `main` completing runs again, but not
every merge: runs for be2baba0, cb8be679, d91b5506 and ffff0037 were replaced while pending.
Run 45742891814 at 983a2058 waited 56 minutes for the previous run in its group, its jobs waited
23–49 minutes for runners, and `quality-gate` waited 30 minutes; execution itself took about
23 minutes, so the 2 h 35 min wall-clock was almost all queueing. Two decisions follow:

- *Newest-only verification of `main` is accepted.* The newest commit on `main` gets a completed
  `quality-gate`; a merge that lands while a run is in progress is covered by the next run.
- *Fewer jobs per run.* Meridian CI drops from eight jobs (plus a skipped reuse job) to five:
  - `verify-docs` and `verify-workflows` run as one job, `verify-docs-workflows`. Both lanes are
    short and Python-only. Each lane is still its own `scripts/ci.sh` run with its own artifact,
    which release promotion requires; the workflow lane runs even when the docs lane fails; and
    `quality-gate` reports both lanes and the shared job's result.
  - `integration-gate` runs the service-backed suites itself, through the new
    `.github/actions/service-backed-integrations` composite action, and validates its own evidence.
    The integration path drops from three serial runner waits to one. Production Certification
    runs the same action through `service-backed-integrations.yml`; its jobs, reuse and
    `evidence-gate` are unchanged. The integration receipt's producer fingerprint now covers the
    action, which holds the suite commands.
  - `integration-gate` no longer waits for `verify-dotnet` to compare change decisions. It runs
    `verify-dotnet`'s classification steps verbatim, and a contract test keeps them identical.

The checks `verify-docs`, `verify-workflows` and the two `service-backed-integrations / …` checks
no longer appear on Meridian CI runs. None is a documented required check; `quality-gate` and
`integration-gate` keep their names.

Confirm with: the newest commit on `main` gets a completed `quality-gate`, and Meridian CI jobs
start within five minutes of being created.

### Runner demand and hand-off cuts — November 26, 2026 (ci-health-013, -014, -019, -020, -021)

The November 25 relief did not clear the queue. Every queued job waited 20 minutes to 3 hours,
the two post-fix `main` runs took 7.2 h and 2.6 h for about 23 minutes of work, and 4 of 6 `main`
merges went unchecked. The working hypothesis (medium confidence) is that PR fan-out saturates
the account's concurrent-job limit: Generated Repair ran about 100 times in 9 hours and Meridian
CI ran 341 PR runs on November 25. Each dependent-job hand-off adds a full queue wait.

- *Generated Repair runs on request only (ci-health-013).* A PR update no longer starts it. It runs
  for a ready PR labelled `generated-repair`, or when a PR's Meridian CI run fails because
  `verify-docs` found stale generated files. The new `verify-docs` step
  `Flag stale generated files for Generated Repair` fails only in that case, and Generated Repair's
  `workflow_run` trigger reads it through the API. Drafts are skipped, extending #3781's draft skip.
  The job condition is evaluated without a runner. The publisher ignores skipped runs and reapplies
  the same rules (`generated_repair.relay_skip_reason`) before requesting a trusted dispatch, which
  previously happened for every PR update. The main-advance refresh also skips drafts.
- *One fewer integration hand-off (ci-health-013).* `integration-gate` verifies the fresh
  integration job's completion (`fresh-succeeded`, set by a final implicit-success step, since
  reusable-workflow outputs cannot expose a job result) and evidence outputs itself
  (`caller-verifies-evidence: true`), so
  `service-backed-integrations / require verified integration evidence` skips in Meridian CI.
  The integration path goes from three serial runner waits to two. No check is renamed.
  *Superseded by the five-job layout above:* `integration-gate` now runs the suites itself
  through the composite action, so Meridian CI no longer calls the reusable workflow and the
  `caller-verifies-evidence` input and `fresh-*` outputs were removed. The stale-files step now
  lives in `verify-docs-workflows`, directly after the docs lane, and
  `generated_repair.CI_DOCS_JOB` names that job.
- *`review_required` is neutral (ci-health-019).* About 35% of Generated Repair runs failed on the
  sandbox's own `review_required` status, and every failure re-queued work. The sandbox now
  reports it in the job summary and exits 0. The publisher records a `review-required` outcome and
  publishes nothing. The cause was confirmed: a branch created before #3778 (9293ac60) keeps
  reviewed hashes in `source-hash-manifest.json`, which the merger did not read. Such a branch
  that refreshed a module's hash also hit a modify/delete conflict outside the per-module
  directory. The merger now reads the legacy file as the same evidence and retires it when the
  incoming branch has the per-module layout. A combination that matches neither reviewed parent
  still requires review.
- *Nightly secret scan covers `main` only (ci-health-014).* Scheduled runs use
  `scan-commit-secrets.py` on the checked-out `main` tip
  (originally `--log-opts=--full-history -m <sha>`; three cheaper passes since
  cicd-optimization-005, below) instead of the action's all-refs scan. The fixture
  finding from an unmerged branch is addressed in its own PR (#3807).
- *No single-package Microsoft.Extensions/AspNetCore majors (ci-health-020).* Every NuGet
  Dependabot entry ignores `version-update:semver-major` for `Microsoft.Extensions.*` and
  `Microsoft.AspNetCore.*` until the planned .NET 11 move.
- *Testing-group update (ci-health-021).* #3795 bumps Moq 4.20.72 to 4.21.0. Moq 4.21 annotates
  `IInvocation.Arguments` as nullable, so one test's `Arguments[2].ToString()!` became CS8602 and
  the whole default roster failed to build (no test started). That line was made null-safe at the
  source. The build error hid the real failure: Moq 4.21 also pulls Castle.Core 5.2.1, whose
  proxies cannot invoke interface default members (castleproject/Core#684). With it,
  `Meridian.Tests` failed 1,456 of 30,873 tests. 940 threw inside Castle's
  `InheritanceInvocation`, and nearly all the rest were NSubstitute argument-matcher errors those
  calls left behind. The mock setups were not wrong, and NSubstitute 6.2.0 does not avoid it.
  5.2.1 is the newest Castle.Core. *Correction (2026-11-29):* this entry first described a
  mock-setup fix. The resolution is to remove Moq: every test now uses NSubstitute, which depends
  on Castle.Core 5.1.1. `tests/scripts/test_central_package_versions.py` keeps Moq out, and
  `SubstituteProxyCompatibilityTests` fails if a dependency moves Castle.Core onto an affected
  version. #3795 and #3802 are obsolete.

Confirm with: `main` runs finishing in 30–40 minutes, job creation-to-start gaps under five
minutes, a `quality-gate` for every `main` merge, a Generated Repair failure rate near 0% with
`review_required` only in run summaries, a passing nightly `Secret Scan`, and no new
single-package Microsoft.Extensions 11 PRs.

### Critical-path restructuring — November 25, 2026

Job timings from pull-request run
[45483483086](https://github.com/rodoHasArrived/Meridian-main/actions/runs/45483483086)
(31 minutes to `quality-gate`) showed that the gate's length was scheduling, not work:
`verify-dotnet` (17 minutes) declared `needs: verify-browser` (13 minutes) only to obtain
the workstation bundle; its 11.75 minutes of tests ran as about 1,420 process-seconds
through two processes on one runner; and about 11 of the browser lane's 13 minutes were 84
sequential ten-second Vitest batches. The changes below follow from those observations;
none removes or narrows a validation.

- **`build-workstation`** builds and validates the bundle with
  `build/scripts/ensure-workstation-assets.py` and uploads it by immutable artifact ID. The
  .NET shards consume it and start without waiting for browser tests. The browser lane still
  builds, validates and retains its own bundle, and `quality-gate` still requires both lanes.
- **`dotnet-shards`** runs the unchanged roster on two runners, each a complete
  `scripts/ci.sh --lane verify-dotnet` restricted to a deterministic slice by
  `MERIDIAN_CI_DOTNET_SHARD`. Shard 1 owns formatting, ratchets and the web-host build.
- **`browser-shards`** runs the unchanged test files on two runners, each a complete
  `scripts/ci.sh --lane verify-browser` restricted by `MERIDIAN_CI_BROWSER_SHARD`. Shard 1
  owns lint, the strict typecheck and the production bundle.
- **`verify-dotnet` and `verify-browser`** keep their names, their evidence artifact names
  and their places in `quality-gate`. Each is now the verdict over its shards and fails
  unless they together ran the complete roster, or every test file, exactly once.
- **Pipeline Budget Benchmark** cancels the superseded run when a pull request receives a
  newer push. Main pushes and manual dispatches still run to completion.

This is runner fan-out, not the process-count or batch-size promotion governed below: every
.NET runner keeps two test processes, Vitest keeps two workers and eight files per batch,
and `tests/xunit.runner.json` is unchanged.

**Shard counts are deliberately two.** A lane cannot finish before its longest test process
(about 360 seconds for `core-ui-workstation-endpoints-map`), and two runners with two
processes each already reach that floor; a third .NET runner would repeat the restore and
build for no gain. Each additional shard repeats setup (about four minutes of restore and
build for .NET, under a minute of install for the browser lane).

**Fan-out helps only when runners are available.** While this change was prepared, the
account had about 120 queued and 16 running workflow runs across roughly twenty open pull
requests, and this change's own jobs waited in the queue. Under that saturation, run latency
is set by total runner-seconds demanded, which this change raises slightly, not by any one
run's critical path. A run that needs .NET now occupies up to five runners at once in these
lanes instead of two, plus `build-workstation` and two short verdict jobs. If queueing
dominates again, set a lane's `shard` matrix, its `K/N` suffix, its outputs and
`--expected-shards` back to one together; the workflow contract tests keep them consistent.
Rollback is reverting this change. The expected gate time is an estimate from one run until
post-merge runs are measured.

**Integration lane.** `service-backed-integrations` took 19 minutes in the same run: a
five-minute build and one 11.5-minute `Meridian.Tests` step. Its TRX showed 1,290
test-seconds, of which one class, `Meridian.Tests.Storage.AtomicTaxLotJournalStoreTests`
(196 tests), took 445; xUnit runs a class serially, so that class alone was two thirds of
the step's wall time. Two changes follow.

- The suite now runs as two complementary processes declared once in
  `integration_evidence.MERIDIAN_PROCESSES`: that class against a second database,
  `meridian_tax_lot`, and every other test against `meridian`. The project is built once;
  `run-meridian-integrations.py` (now `run-service-backed-integrations.py`) gives the second
  process a copy of the built output, because
  the coverage collector instruments assemblies in place, plus a private temporary directory
  and rewritten connection strings. The receipt requires TRX and coverage from both
  processes, rejects a test that ran in the wrong process, and requires schema evidence for
  both databases. Expected test time is about 7.5 minutes (estimate; the class remains the
  floor), for a job of about 15.
- Documentation-only pull requests skip the job through the existing change classification.

The schema evidence deserves a separate note. In the measured run the retained
`database-table-inventory.csv` and `migration-ledger-inventory.csv` held only their header
rows and `database-schema.sql` contained no `CREATE TABLE`: the tests create and remove
their own schemas, so the dump records an empty database. Splitting the suite across two
databases therefore changes the file set, not what the evidence proves. Whether
certification should instead dump a freshly migrated database is an open owner decision
that this change does not make.

**Pre-migrated ledger template database — December 2026.** Every ledger integration test used
to create a fresh schema and run the full ledger migration set (about 1.5 s), and the
amortization and lot-reference fixtures also ran the Security Master and Asset Operations
sets. `LedgerPostgresTestDatabase` and the tax-lot `AmortFixture` now clone a template instead:

- **What it is.** `PostgresDatabaseTemplate` (in `tests/Meridian.TestSupport/`) builds, once per
  server, a database named `meridian_tpl_ledger_full_<hash12>`. It holds the `ledger`,
  `lot_security` and `lot_positions` schemas, migrated by the production runners.
  `LedgerTestTemplate` defines it. The hash covers the three migration directories' file names and
  bytes, the runner assemblies' MVIDs and a layout version, so any migration or runner change
  builds a new template.
- **Per test.** Each test gets `CREATE DATABASE meridian_t_<guid> TEMPLATE ...`, which is
  dropped `WITH (FORCE)` on dispose, together with any schemas the test added. The ledger runner
  still runs against the clone as a no-op verification. A whole-database clone is used instead
  of a schema copy because migrated function bodies embed their literal schema name.
- **Concurrency.** Concurrent processes (CI's two integration processes) each build under a
  private `_b<guid>` name and rename it into place; the loser of the rename drops its copy. The
  loser can see either `duplicate_database` (42P04) or a unique violation on
  `pg_database_datname_index` (23505) when both renames land at once; only the rename treats
  either as "another builder published first", and migration errors stay real failures. No
  advisory locks are involved.
- **Fallback.** Tests keep the old per-schema path when the server is container-backed, when
  `MERIDIAN_TEST_POSTGRES_TEMPLATES=false`, or when the role lacks `CREATEDB`. CI's `postgres`
  superuser needs no workflow change.
- **Local cleanup.** Templates persist on a long-lived local server. Remove a stale one with
  `ALTER DATABASE <name> IS_TEMPLATE false; DROP DATABASE <name>;`. A clone left by a killed
  test process is a plain `meridian_t_*` database.
- **Schema evidence is unaffected.** The certification dump lists every database in
  `integration_evidence.DATABASES` by name.

**Shard counts set to one — November 25, 2026.** After the change merged, none of the 40
most recent Meridian CI runs (10:38 to 13:11 UTC) had completed: every run was cancelled,
queued or pending, and the merge commit's own run was superseded before it started. With
no free runner, a second shard buys no wall-clock time and repeats setup, so both lanes now
run one shard. `build-workstation`, the verdict jobs, the two-process integration suite and
the documentation-only skip are unchanged, and `quality-gate` no longer waits for browser
tests before starting .NET. Restore two shards per lane, as described above, once runs start
within a minute or two of being created.

Two causes were visible and neither is addressed here. Pushes outpaced the queue: `main`
received five pushes in about thirty minutes, each cancelling the previous run. And a
cancelled run does not release its concurrency group until its `if: always()` gate jobs
have themselves obtained a runner, so each supersession costs a full queue wait before the
next run for that branch can start. The verdict jobs added on November 25 are two more such
jobs per run. Skipping gates on cancellation is not a safe fix, because GitHub treats a
skipped required check as passing.

### Companion integration suites in their own lane — December 6, 2026 (cicd-optimization-002)

**Measured problem.** Over 2026-11-22 to 2026-12-06, 253 attempt-one, full (non-docs-only)
successful Meridian CI runs in the current job shape (192 pull requests, 61 main pushes) put
`integration-gate` at a median of 19.2 minutes for pull requests (p90 24.3) against 16.2 for
`verify-dotnet`; it was the last required check to finish in 48% of pull-request runs and 57% of
main pushes. In main run 47600833993 (December 6) the job's composite step ran: setup and
restores 31 s, `Meridian.Tests` build 3 min 58 s, the two concurrent Meridian processes 5 min
11 s, then Direct Lending 49 s, Demo 1 min 29 s and the acceptance rehearsal 1 min 38 s one
after another. Those three suites reported 3, 12 and 22 seconds of test time; the rest of their
3 min 56 s was each project's incremental build and, mostly, coverage instrumentation of the
Meridian assemblies in its output. They waited behind the Meridian processes only because they
shared the `meridian` database.

**Change.** `integration_evidence.SUITES` now gives every suite a database. The Meridian
processes keep `meridian` and `meridian_tax_lot`; Direct Lending, Demo and the rehearsal use
`meridian_companion`. `run-service-backed-integrations.py` (which replaces
`run-meridian-integrations.py`) starts one lane per database: lanes run concurrently and a
lane runs its processes one at a time in declaration order, so no two processes ever share a
database at once. At most three test processes run, against two today. The action builds every
suite's project in its own independent step first, so the runner only runs `dotnet test
--no-build`, and creates both secondary databases. Each suite keeps its project, filter,
results directory, TRX prefix, coverage settings and, for the rehearsal, its bundle directory.
The runner attempts every process even after another fails or cannot be prepared, and fails if
any did. All three suites migrate their own schemas against `TestServer` hosts, so they need
nothing the Meridian suite leaves behind.

**Evidence that stays the same.** Every TRX prefix, the zero-test, skip and failure rejection,
per-suite coverage, the receipt's process ownership checks, the producer-file digest and the
`integration-gate` and Production Certification callers are unchanged. The receipt now also
requires schema evidence for `meridian_companion`, and the contract test keeps the workflow's
database lists equal to `integration_evidence.DATABASES`.

**Expected effect (estimate, not measured).** About 2.5 to 3.5 minutes off `integration-gate`
(the serial 3 min 56 s, less any slowdown from a third concurrent process on the four-vCPU
runner), and the same off Production Certification's integration job. In December pull
requests (n=129) `integration-gate` had a median of 20.0 minutes against 16.5 for
`verify-dotnet` and finished last in 56% of runs, so once it drops below `verify-dotnet` the .NET
lane becomes the floor: the expected reduction in time to all required checks is about 1.5 to 3
minutes at the median. Raw runner time falls by the same 2.5 to 3.5 minutes per full run.

**Local same-machine comparison (not hosted evidence).** On one four-vCPU Linux container with a
local PostgreSQL 16 server (CI uses 17), with warm ledger template databases and identical builds:
the previous order (the two Meridian processes, then the three suites one after another, each
`dotnet test` building incrementally) took 758 s; the new runner took 441 s, plus 18 s for the
three incremental builds now done beforehand. The Meridian `remainder` process slowed from 399 s
to 441 s under the extra process. The three suites passed on `meridian_companion` (20, 8 and 2
tests). In both runs one `remainder` test failed and eight were skipped because the container
has no Docker daemon for Testcontainers; hosted runners do.

**Acceptance and rollback.** Accept after at least 30 attempt-one, full pull-request runs if
the `integration-gate` median falls by at least 1.5 minutes against the 19.2-minute baseline
with no new integration failure attributable to concurrency or database isolation. Revert the
change if a companion suite fails only when run concurrently, if PostgreSQL connection limits
are reached, or if the Meridian processes slow by more than the companion lane saves.

### Nightly commit secret scan within its timeout — December 6, 2026 (cicd-optimization-005, ci-health-014)

**Measured problem.** Every nightly CI run from 2026-11-23 to 2026-12-06 was red because of
`Secret Scan` alone (`verify-full` passed on all 14). On the last 10 nights the scan was cancelled
at its 10-minute job timeout (runs 45927446188 to 47597412292, each job 10.2 to 10.3 minutes) and
produced no SARIF evidence, so the evidence upload also failed. The same scanner runs for merge
groups, tags and `release-evidence` calls, and `verify-release-promotion.py` requires the
`commit-secret-scan` artifact, so a release-evidence run would have timed out the same way.

The scanner passed `--full-history -m <sha>`: every merge was diffed against every parent.
Meridian's `main` history has 15,993 commits, 5,415 of them merges (2,498 pull-request merges and
about 700 "merge main into branch" commits), so `-m` re-scans each branch's whole delta against
the other parent. Measured locally on a four-vCPU container against a full clone of `main` at
d3e32339, Gitleaks 8.25.1, the repository's `.gitleaks.toml`:

| `--log-opts` | Wall time | Patch bytes | Findings |
|---|---|---|---|
| `--full-history -m` (previous) | 37 min 24 s | 16.5 GB | 1,604 |
| `--full-history --diff-merges=first-parent` | 22 min 46 s | 10.4 GB | 1,392 |
| `--full-history --diff-merges=remerge` | 10 min 12 s | 3.1 GB | 79 |
| `--full-history --min-parents=3 -m` (4 octopus merges) | 8 s | 63 MB | 0 |
| `--full-history --min-parents=2 --diff-merges=first-parent --no-renames` (merges only) | 17 min 40 s | 9.3 GB | 1,400 |

**Change.** `scan-commit-secrets.py` runs three passes and folds their SARIF runs into the one
`commit-secrets.sarif` file, each run tagged with its pass name, log options and exit code. Every
pass always runs, so a failing night's evidence lists every pass's findings, and the scan fails
with the first nonzero Gitleaks exit code:

1. `--full-history --diff-merges=remerge <sha>`: every ordinary commit's own patch, plus, for each
   two-parent merge, the difference between Git's automatic re-merge of its parents and the
   recorded merge, which is the conflict resolution and any other hand edit made in the merge.
2. `--full-history --min-parents=3 -m <sha>`: octopus merges against every parent, because
   `remerge` shows nothing for them.
3. `--full-history --min-parents=2 --diff-merges=first-parent --no-renames <sha>`: every merge
   against its first parent, without rename detection.

Every line a parent carries was introduced by some other reachable commit, which pass 1 scans on
its own, so passes 1 and 2 cover the content `-m` covered, but not always under the same path.
Codex review on #3957 showed the gap: one branch renames `allowed/c.json` to `moved/c.json`,
the other adds a secret to `allowed/c.json`, and the merge is clean. The secret was only ever
scanned under the allowlisted path, the rename shows no content, and `remerge` shows nothing for
a clean merge, while `-m` showed the line under `moved/`. The owner chose pass 3 to close it: it
shows every file a merge changed relative to its first parent in full at its merged path.
`RenameAcrossAllowlistCoverageTests` reproduces the case with the rename on either side and
checks that `-m` and pass 3 show the secret at `moved/c.json` and passes 1 and 2 do not. A
rename in an ordinary (non-merge) commit is still shown without content, by `-m` as before.
`ScanPassCoverageTests` builds a real
repository with a secret added and removed on a merged branch, one written only in a conflict
resolution, and one written only in an octopus merge, and checks that the passes show all three
and that `remerge` alone would miss the octopus one. Gitleaks exits 1 when Git writes to stderr,
so a Git without `--diff-merges=remerge` (before 2.36) fails the scan instead of passing it.

The job timeout stays 10 minutes for the scans of an event's own commits (pull requests, main
pushes; `workflow_dispatch` runs the gitleaks action) and is 60 minutes for the events that run the full-history scanner,
using the scanner step's own condition. A contract test keeps the two conditions identical.

**What the complete scan now reports (owner decision needed).** The full-history scan has never
completed on this history, so these were never reported. Pass 1 reports 79 findings, all inside
merge commits, and pass 3 reports 1,400 (mostly the same evidence files seen through first-parent
merge diffs: 1,120 in the BLAKE3 test vectors, 150 in a WAL receipt, the rest in documentation,
design-system templates and tests). Pass 1:

- 70 `generic-api-key` hits in
  `docs/testing/evidence/wal-checksum-2026-10-07/components/native/blake3-1.8.2-test-vectors.json`,
  which merge ea846ee8 (2026-10-07) added during the merge itself; pull-request scans never saw it.
  The values are BLAKE3 test-vector hashes.
- 9 hits in `Meridian Design System/_ds_bundle.js` (8 merges on 2026-11-11) and
  `tests/Meridian.Tests/Ui/ProviderDataProjectionEndpointsTests.cs` (merge b75f303d), files that
  `.gitleaks.toml` already allowlists. For a conflicted file, Git's `remerge CONFLICT` header line
  makes Gitleaks' diff parser keep the `b/` prefix in the path, so anchored path allowlists do not
  match. Content is still scanned; the error can only add findings, not hide them.

**Owner decision (2026-12-06): cleared by exact fingerprint.** At the owner's request, every
finding was verified as a non-credential and its exact `commit:path:rule:line` fingerprint was
added to `.gitleaksignore` (1,409 fingerprints; 70 findings appear in both pass 1 and pass 3).
The 1,120 BLAKE3 fingerprints were each checked against upstream `test_vectors/test_vectors.json`
at BLAKE3 tag 1.8.2. The rest are SHA-256 file digests in evidence receipts, values
`.gitleaks.toml` already allowlists but reported under the `b/` path, design-system key names,
test placeholders, credential-attribute names and a code comment. No path allowlist was widened,
so new commits that touch these files are still scanned. A local rerun of passes 1 and 3 with the
updated ignore file at 72ae0a0b reported zero findings (pass 2 reports none either way).

**Expected effect (estimate).** Nightly `Secret Scan` completes in roughly 29 to 31 minutes
(10 min 12 s + 8 s + 17 min 40 s of scanning measured locally, plus about 1 minute of checkout),
against 37 minutes for `-m`; hosted speed is not yet measured. Raw runner time per night rises
from 10.3 cancelled minutes to about 30 completed ones.
No required pull-request check changes.

**Acceptance and rollback.** Accept after three consecutive nightly runs in which `Secret Scan`
completes (success or findings) within 60 minutes and uploads `commit-secret-scan-*`. Revert if a
hosted run times out at 60 minutes, if Gitleaks reports a partial scan, or if a reviewer shows
content that `-m` reports and the three passes do not.

### Line-scoped secret-scan exceptions — December 15, 2026 (cicd-optimization-007)

**Measured problem.** The nightly `Secret Scan` was red on December 13, 14 and 15 (runs
49055838126, 49197803380, 49445879466; `verify-full` passed each night), and the main-push scan
failed at b8a594ea (run 49629991793). Run 49445879466's SARIF held 106 `generic-api-key`
findings across eight files, all non-credentials: SHA-256 project digests in
`build/nuget-locks/*/manifest.json` (737f1195, cf8a7570), SHA-256 reproducibility keys in
`docs/testing/evidence/external-engine-interop-2026-12-11/` (990a1b55), and two labelled
synthetic secrets in the declarative connector tests (04653ad3, 0e606bd1).

Reproducing them locally exposed a larger defect. Gitleaks 8.25.1 skips a whole file when any
top-level `[[allowlists]]` entry's `paths` match it, before any rule runs, even when the entry
also sets `condition = "AND"` with `regexes` or `stopwords` (`--log-level trace` prints
`Skipping file due to global allowlist`). Fifteen of the sixteen entries in `.gitleaks.toml`
were written as line-scoped exceptions ("match the whole JSON entry, so a non-hash string in
these files still reports"), but each one left every other line of its files unscanned. A
high-entropy `apiKey` planted beside the excused value in an allowlisted test file, design-system
manifest, NuGet lock manifest or evidence manifest was not reported.

**Change.**

- Line-scoped exceptions move under `[[rules]] id = "generic-api-key"` as
  `[[rules.allowlists]]`. Extending the default rule keeps its regex, entropy and keywords; a path
  match now excuses only the listed placeholder or digest line. Paths, stopwords and regexes are
  unchanged, so nothing new is excused in the existing entries.
- Three entries cover the new findings, in the existing style: digest-only JSON lines in the NuGet
  lock manifests and in dated `external-engine-interop-*` evidence manifests, and the two exact
  synthetic secrets in the declarative connector tests.
- The only top-level allowlist left is the paths-only whole-file exclusion for the generated
  `database/manifest/catalog.json`.
- `tests/scripts/test_gitleaks_config.py` fails if a top-level allowlist sets `condition`,
  `regexes`, `regexTarget`, `stopwords` or `commits`, if a new whole-file exclusion appears, if
  the generic rule's detection is redefined, or if a rule exception lacks a path or a placeholder.

**Verification.** Planted keys beside excused values in four of the affected file families report
with the new configuration and are skipped with the old one; the excused digests and placeholders
stay quiet. The complete three-pass history scan (`scan-commit-secrets.py`, Gitleaks 8.25.1, a
full clone of `main` at f9286ef7, four vCPUs) took 26 minutes. Pass 1 (14,078 commits, 10 min)
and pass 2 reported nothing; the old configuration's pass 1 reported nine. Pass 3 reported four
findings from merge 865889263 ("merge main into a branch", December 14), which re-shows Design
System localStorage key names, the SettingsAdmin fixture idempotency label and a test variable
name that `.gitleaksignore` already clears at the same lines under other merges. They are
non-credentials and are cleared the same way, by exact fingerprint, following the December 6
owner decision. Moving the exceptions under the rule surfaced no other finding in the files the
old entries skipped whole.

**Residual risk.** Every "merge main into a branch" commit can re-show already-cleared lines in
pass 3 under a new merge SHA, so the nightly can turn red again without a new credential. A
fingerprint that ignores the commit (or a pass-3 exception for lines pass 1 already cleared) would
remove that recurring cost and is a candidate follow-up. The Finnhub and Plaid exceptions now
apply only to `generic-api-key`; the history scan shows no `finnhub-access-token` or
`plaid-client-id` finding outside `.gitleaksignore`, and a new one would report in the pull
request that adds it.

**Rollback.** Revert `.gitleaks.toml` and the test. The nightly scan returns to red on the 106
findings and the allowlisted files return to being skipped whole.

### Benchmark promotion criteria

Hosted defaults remain two .NET test processes and eight browser files per batch; local .NET
remains sequential. Compare 2/4 processes and 8/16 files using five distinct paired runs on
identical commits, runners and selected test identities. Record passed/skipped/failed counts,
test durations and hang/OOM evidence. Evaluate with `--paired-benchmark`; adoption requires
at least 15% median paired improvement and no coverage or reliability regression. Promotion
is a separate reviewed change, never an automatic reaction to timing noise.

Dispatch **CI Concurrency Benchmark** at a fixed commit with `subject=dotnet`, `browser`,
`vitest-overlap` (one or two browser batches at once) or `both` (`dotnet` and `browser`). Five
pairs alternate execution order on the same hosted runner within each pair.
Decision artifacts include discovered-test digests, counts and test-only wall time. Failed or
incomplete samples reject promotion. Vitest retains two workers and process recycling.

The .NET candidate depends on roster shape as well as process count. A lane cannot finish
before its longest shard, and `WorkstationEndpointsTests` ran as one serial process for about
800 of the 867 test seconds in main run 43964213788, so four processes could not have met the
15% rule there. The class now runs as three disjoint process shards (see the
[workflow README](../../.github/workflows/README.md)); the hosted default stays at two until a
paired benchmark on a commit that contains the split is reviewed.

For local diagnostics, `benchmark-ci.py --local` records the actual checkout, local runner
identity, worktree state and fresh per-variant evidence. Local measurements cannot authorize
hosted-default promotion. Keep local failures and missing discovery/timing in the decision
artifacts; never substitute synthetic Actions IDs or call the local machine `ubuntu-latest`.

The workflow lane requires actionlint 1.7.12 on PATH and Python dependencies from
`build/scripts/ci/requirements.txt`. Hosted installation verifies the actionlint archive digest.
External actions use verified full commit SHAs with version comments; Dependabot maintains
the pins. CodeQL uses no-build C# extraction (December 7) and keeps its measured cold-restore policy.
SVGs, the dashboard HTML input and generated workstation text assets use LF checkout line
endings so embedded bytes, bundle hashes and freshness checks match on Windows and Linux.

Required .NET/Windows slices need fresh TRX evidence and nonzero passing discovery. Browser
batches need fresh JSON evidence for every selected file. Existing summary fields are retained,
with added counts, identities, durations, attempts and cache status. Missing cache and queue
information is explicitly unavailable, never reported as a hit or zero.

## Script-test quarantine

`build/scripts/ci/script-test-quarantine.json` remains the tracked defect register, with
no excluded modules after the October 15 restoration. All seven former modules execute
in the ordinary script lane. Expired, missing or untracked entries still fail the lane.

- Source README validation already passed; its stale exclusion is removed.
- Desktop checklist validation points to an active twenty-screen reference rather than
  an archive redirect, with negative fixtures for missing headings and redirect stubs.
- Manual-override route checks read the canonical provider capability reference.
- Archive tombstone checks exercise valid and executable-code fixtures even when the
  historical archive tree is absent; the build-graph exclusion remains checked.
- Screenshot dependency checks follow the maintained CI lane and pinned Pillow install.
- Contract compatibility fixtures use isolated temporary repository roots, including
  invocation outside the checkout, without changing the production gate.
- Export checks enforce the maintained commit-bound publish outputs and reject revival
  of the retired generic repository-export workflow.

Pillow is now explicit. Screenshot diff and screenshot capture validation suites run in the
ordinary script lane. New exclusions require an owner, reason, deadline, tracked defect and
human governance review; a test failure cannot add an exclusion automatically.

After rollout, require at least twenty comparable completed successful change observations in
each evaluated event cohort, with an equally sized matched baseline. Count a change once across
its relevant workflows; retries do not increase the sample count. Targets remain 25% lower
median quality-gate execution and 30% fewer aggregate runner minutes across those matched
observations, including their earlier attempts. These targets are separate from the 15%
five-pair concurrency adoption rule. Insufficient, incomplete or unmatched samples produce an
unevaluated target, never a savings claim. Failed and cancelled final outcomes remain separately
visible and cannot enter successful performance cohorts.

## Unimplemented-surface register

`build/scripts/ci/check-unimplemented-surfaces.py` runs in the workflows lane next to the test
skip register. A route or task that refuses honestly because nothing implements it is an
unimplemented surface. That covers `ApiProblemDetails.NotImplemented(...)`, a
`BuildNotImplementedResult(...)` maintenance task, or a 501 whose title or detail says "not
implemented". The source file of each one must be listed as `evidence.path` on a roadmap row in
`docs/roadmap/data/roadmap-items.yml`. Otherwise it needs an entry with a reason in
`build/scripts/ci/unimplemented-surface-baseline.json`.

A 501 returned only because an optional service is not registered is a host configuration
refusal and is out of scope. Baseline entries that stop matching, or that a roadmap row now
covers, fail the gate. Removing an entry from the baseline needs a roadmap row first.

## Review sequence and rollback

The initial consolidation was organized into baseline/ownership, duplicate-work removal,
scheduling/Windows reuse, quality controls, and release orchestration stages. The generated-repair
follow-up adds isolated repair, reviewed-hash reconciliation, split hosted generation/publication,
coordinated maintenance and release readiness. Review the final implementation and validation
evidence together; workflow changes remain designated for human governance review.
Never bypass a failed check. Revert the responsible optimization if selected test identities,
reliability or released package hashes regress; keep the previous evidence until equivalence
has been demonstrated.

## Administrator rollout

After checks are green, a repository administrator inspects all existing rules and protection
settings and adds required GitHub Actions contexts `quality-gate`, `Secret Scan`, `Analyze csharp`
and `Analyze javascript-typescript`. Preserve other protections. Do not require a path-filtered
specialist check that may never report. Keep human governance review without introducing a
blanket non-author approval rule. These instructions do not change repository settings.
Bind each context to the GitHub Actions application's ID from its successful check-run record,
then verify PR and merge-group events report all four contexts. Inspect classic branch protection
as an administrator as well as rulesets; the planning account received HTTP 403 for classic
protection, so readable rulesets are not a complete inventory of existing requirements.

For `main-protection`, pair the required `quality-gate` check with a merge queue or require
branches to be up to date before merging. Confirm that new commits invalidate earlier results
and that a PR with a missing or cancelled check cannot merge.

### Generated repair and maintenance activation

The maintained producer catalog covers the workstation bundle (a CI artifact, not committed),
generated UI contracts, source-derived schema-control contract/dependency manifests and database
documentation, roadmap views, structured production readiness, and program-state summaries. PR authors edit source and
registry fields; the configured repair bot batches deterministic output into one commit. The
schema-control physical catalog and migration/policy snapshots still use their existing review
and promotion workflow. Reviewed source-module hashes remain attestations, not a mechanical
freshness timestamp. See [repair ownership and exceptions](generated-merge-recovery.md#hosted-pr-repair).

Catalog and output-policy changes need human governance review before adoption. This change does
not modify required checks, repository rules, bot credentials, or environment restrictions. A PR
that changes a generator or its policy uses the contributor path until those changes are reviewed
and available on the default branch. Same-commit drift checks still reject stale output.

The local [repair command](generated-merge-recovery.md) works without a GitHub App and never writes
to a remote. Hosted automatic writes require the reviewed workflows to be on the default branch
and the following configuration:

| Setting | Purpose |
| --- | --- |
| Repository variable `GENERATED_REPAIR_APP_ID` | Nonsecret ID of the GitHub App installed only on the intended repository; visible to the read-only generator as a dispatch capability signal. |
| Environment `generated-repair` | Restrict allowed deployment branches to the default branch (`main`); both trusted publishers use this environment. |
| Environment secret `GENERATED_REPAIR_APP_PRIVATE_KEY` | App private key stored only in `generated-repair`, so unreviewed branch workflows cannot access it. |
| App repository permissions | Contents: write and Pull requests: write for repair/maintenance commits and maintenance PRs; Actions: write for bounded repair re-dispatch. |

PR repair itself needs only Pull requests: read; the coordinated maintenance publisher additionally
creates or updates its maintenance PR. Restrict installation and minted tokens to this repository.
Do not store the private key as a repository-wide secret. Per-run environment approval is optional
administrator policy; the default-branch deployment restriction is required.
Do not use a default `GITHUB_TOKEN` push as a fallback: its commits do not trigger the fresh checks
required on repaired revisions. No App permission allows a workflow to bypass branch protections.

`generated-repair.yml` accepts read-only requests from ready (non-draft) PRs labelled
`generated-repair` on open, synchronize, reopen, ready-for-review and labelling, including
conflicted PRs, and from completed Meridian CI PR runs whose `verify-docs` flagged stale generated
files. With the repository App variable configured, an eligible same-repository request event
requests generation dispatched on the default branch. Forks and unconfigured requests
still produce artifact-only candidates. The publisher never publishes a target-event candidate.
Only a default-branch dispatch whose server-owned execution SHA/repository/ref match the version 2
run metadata and trusted workflow bytes can authorize publication. PR head/base inputs remain
separate from that execution identity; the target event's REST `head_sha` is not workflow-origin
proof. Orchestration checkout pins `github.workflow_sha`.

Candidate dependencies and generators run in a restricted container with only a disposable
clone and raw output mounts, excluding host Actions/cache credentials and the Docker socket. The
trusted host exports only bounded regular files without links after the container exits.
`generated-repair-publish.yml` validates the completed run and artifact using trusted base tooling,
recreates the pinned merge, independently derives the generated delta and rereads head/base before a
normal branch push. App writes require these checks; the initial trusted-generation dispatch
does not consume a stale-ref retry. A post-push base reread catches a base
advance in the final write window and requeues within the retry bound; GitHub offers no atomic
comparison-and-update transaction across both refs. Stale revisions allow at most two automatic
requeues. Repair commit markers suppress self-triggered loops only for an already-current base;
later base advances can repair the branch again. Publisher concurrency is scoped to each source
run so an unrelated PR cannot evict pending repair work from a global group.

On PR merges into `main`, main pushes, daily at 05:23 UTC and on manual dispatch, the publisher
scans all open same-repository PRs for a stale base, including drafts and conflicted PRs. Unmerged
closures are excluded. Each scan reads the latest base, follows API pagination and dispatches every
eligible head/base pair, pacing writes one second apart instead of leaving a daily backlog.
Overlapping refresh jobs are serialized; pending scans can coalesce because each scans the latest
base and all open PRs. Candidate publication retains independent per-source-run concurrency.
Only active or successful trusted default-branch generation requests suppress duplicates; failed
or cancelled requests remain eligible for a later scan. API failures are explicit. This discovery
is separate from each repair's two stale-ref retries.

Without App configuration, PR repair provides artifacts only. Forks, source/handwritten conflicts,
uncertain reviewed module hashes, and changes to generators/dependencies/automation policy retain
the local contributor path. A valid candidate includes `repair.patch`; a refusal includes its
reason in `report.json`. Changes to the reviewed source-hash baseline are not blindly recomputed.

The weekly/manual AI Navigation Refresh coordinates navigation, recent changes, repository
structure, workflow overview and documentation health output. Its trusted publisher maintains
`automation/ai-navigation-refresh` through ordinary non-force updates and an App-created PR.
Generation and publishing remain separate. The 14-day navigation freshness requirement still
applies; missing App configuration leaves downloadable evidence and an explicit publication
failure rather than a maintenance PR whose required checks never run. Handwritten edits or stale
branch/base evidence refuse publication. A branch/base race allows one automatic fresh-base
maintenance re-dispatch (`retry_count` 0 then 1); further races require inspection instead of a loop.

Before enabling writes, exercise an eligible same-repository PR, a fork fallback, changes to the
head and base during generation, and unauthorized file/prose changes. Check that the first repaired
revision receives fresh required checks. Keep freshness failing for stale synthetic merge groups;
refresh constituent branches and rebuild the group. Administrators may evaluate one-PR groups if
combined output repeatedly conflicts, but no workflow changes queue policy or bypasses its checks.

Report automatic success, manual-review reasons, stale retries and non-convergence separately from
queue delay and execution cost. The main repair measure is the fraction of first repaired
revisions passing authoritative CI without manual regeneration, with unchanged validation coverage.

## Release evidence

Release promotion retains a digest-bound upstream evidence bundle alongside the certified
packages. Tag publication stages a draft, verifies the exact asset inventory and downloaded bytes,
and verifies package attestations before making the release visible. Existing conflicting bytes
are refused rather than overwritten. Failed publication retries must reuse the original validated
artifact and certification attempt; a publication attempt is recorded separately. Manual and
scheduled signed rehearsals cannot publish production releases.

Rerun the failed tag-publication job to restore its original same-run `validated-release` archive.
Missing or expired certification evidence stops recovery. An empty GitHub `starter` asset from an
interrupted upload also stops publication with its asset ID: a release owner must inspect and
remove that incomplete upload before retrying. Automation never deletes or replaces a release
asset. The retained bundle includes upstream CI/security/certification archives and package
attestations, so the published release remains auditable after Actions retention expires.

`release-readiness.yml` runs Monday at 08:23 UTC and on manual dispatch. It checks signing
certificate metadata through the existing protected `desktop-release-signing` environment and
observes the last 14 days of successful, assigned native x64/ARM64 lifecycle and consumer
packaging jobs through the read-only Actions API. Historical runner assignment is evidence of a
recent capability, not a reservation or proof of current spare capacity. Missing, stale or
inaccessible evidence is `unknown`, not a success.

The same read-only job also reports release blockers that fail outside a tag run: the newest
scheduled or manual `main` result of Production Certification (with its failed job names), of the
nightly `verify-full` job in `ci.yml`, and of a signed coordinator rehearsal. A failure is
`blocked`; certification older than 14 days or nightly verification older than 3 days is
`unknown`. No completed rehearsal is a `warning`, because rehearsals are opt-in.

Set `MDC_SIGNING_CERT_WARNING_DAYS` to a value from 1 to 365 to change the default 30-day renewal
warning. Invalid, expired or missing signing evidence blocks readiness; an approaching-expiry
warning remains visible without failing otherwise valid prerequisites. No private key or password
is retained in the report. Existing signing environment restrictions and approvals still apply.

The release coordinator also runs `release-readiness-summary` after its dependencies finish,
including failures and skips. It identifies each missing gate or receipt and the next action,
binding the summary to the exact commit, workflow run and attempt. Both workflows retain
`release-readiness-<run>-<attempt>` JSON/Markdown and an Actions summary for 90 days. A summary is
diagnostic evidence, not a replacement for the existing promotion and package-digest checks.

The release coordinator must bind CI, security, deterministic production certification and
web-workstation/win-x64 installed-startup proof to the tag's exact commit. Publication depends
on those checks plus packaging and native x64/ARM64 lifecycle evidence. Signed MSIX and consumer
packaging start once eligibility, secret scan, CodeQL, publish smoke and the Windows preflight
pass; they do not wait for the coordinated Meridian CI run or production certification (including
its owner recovery approval). Those packages stay run artifacts until `release`, which still needs
every gate. Packages are promoted without rebuilding; family/runtime-qualified evidence names prevent release asset collisions.
Evaluation prereleases remain separate and do not establish production certification.

The coordinator is `desktop-installer-packaging.yml`. Same-repository reusable workflow
references and explicit SHA checkouts bind the called implementation and validation to the
coordinator commit. Production certification retains weekly, manual and reusable release entry points (the push-to-`main` trigger was removed under the solo-developer cadence change; see [consolidation](solo-developer-ci-consolidation.md));
the coordinator replaces its independent tag invocation. Signing and release publication
permissions stay in the release jobs; validation workflows receive no signing secrets.

The early eligibility job requires the tag commit to be an ancestor of main, validates the PFX,
password, private key, publisher and validity period, and compares MSIX identity versions from
published production packages. Production prereleases count in this comparison. `v1.2.3-rc.1`
and `v1.2.3` both map to `1.2.3.0`, so the second is rejected before compilation; use a higher
package version. `eval-v*` artifacts remain in their separate evaluation channel.
One release concurrency group serializes eligibility through publication across tags so two
concurrent candidates cannot both pass the version check against the same older release.

For a rehearsal, manually dispatch the coordinator on the reviewed branch with a valid
`rehearsal_version` greater than existing package versions. It requires the existing protected
`desktop-release-signing` environment and signing secrets, runs every release dependency,
and retains `validated-release-<run>-<attempt>` without publishing. The old unsigned manual
lifecycle shortcut is replaced by this full signed rehearsal; the standalone evaluation channel
still provides self-signed evaluation packages.

Weekly signed rehearsals run Sunday at 04:17 UTC only when repository variable
`MDC_ENABLE_RELEASE_REHEARSALS` is exactly `true`. Set `MDC_RELEASE_REHEARSAL_VERSION` to an
eligible SemVer whose MSIX identity is greater than every published production package. The
scheduled event pins the default branch's event SHA and executes the same signing, install,
upgrade, repair, rollback and digest-bound validation graph. Scheduling never publishes a release;
publication remains restricted to eligible `v*` tag pushes. Scheduled runs use the separate
`desktop-installer-rehearsal` concurrency group, including when opt-in is disabled, so they cannot
evict a pending production release. Production tags and manual rehearsals retain
`desktop-installer-release`; production publication remains serialized. Enable the schedule after
human governance review and a successful manual rehearsal, with the existing signing environment
available.

Publication verifies every gate, both native MSIX architecture receipts, the consumer EXE receipt, installed-startup evidence,
source commits, run IDs, run attempts and SHA-256 digests, then copies the certified MSIX files
and certified consumer package into a fresh flat directory. It performs no builds or signing.
Each package family/runtime has its own SBOM, checksum file and release manifest. The gate
manifest links validation results and each package's lifecycle receipt to the exact promoted bytes.
`certify-installed-consumer` downloads `Meridian-Setup.exe` from the current run attempt onto a
fresh Windows x64 runner. It validates its production Authenticode publisher and payload, installs
that EXE, exercises authenticated startup and the installed bundled PostgreSQL process, damages
and repairs the installed payload, restarts, uninstalls, and verifies preserved configuration,
file data and database state. Existing PostgreSQL installations on the runner cannot supply the
bundled-database proof.

`consumer-setup-win-x64-lifecycle.json` must pass and match the consumer family, x64 runtime,
EXE SHA-256, source commit, workflow run and attempt. Promotion rejects a missing, failed,
incomplete or mismatched consumer receipt even when both MSIX receipts and publish smoke pass.
MSIX-only lifecycle evidence cannot promote the EXE.

The consumer predecessor lookup includes published production `v*` releases, including signed
release candidates, and excludes the evaluation channel. It downloads the previous consumer
EXE and verifies its release checksum before exercising upgrade and rollback. If no published
consumer predecessor exists (including a history containing only MSIX releases), it records an
explicit first-consumer-release exception for each N-1 leg and retains the repository lookup
receipt. Failed queries, downloads or checksum verification remain fatal. A configured prior tag
must identify an eligible published consumer release; it cannot force a first-release exception.

The consumer certification workflow and promotion dependency changes are designated for human
governance review. Human approval of the workflow changes precedes signed rehearsal activation.

The administrator should dispatch a signed rehearsal after human review and before enabling
publication for a new production tag. A successful rehearsal is required operational evidence;
static workflow tests cannot establish certificate availability or native installation success.

The pinned Gitleaks action does not support merge-group events and may skip tag pushes with
empty commit arrays. Those events use the same Gitleaks 8.25.1 scanner and repository config
through `scan-commit-secrets.py`, with a verified download checksum. It verifies the checkout
SHA and scans complete reachable history, including merge resolutions, merges against their
first parent and octopus
merges (three gitleaks passes folded into one SARIF file; cicd-optimization-005). Fresh SARIF
evidence is mandatory; unsupported events and empty webhook arrays cannot produce a false pass.

## Runner-queue findings and docs-only CodeQL skip (2026-11-25)

[Complete CodeQL comparisons](#complete-codeql-comparisons) supersede the per-language skip described below.

**Evidence.** The 60 most recent completed Meridian CI runs at the time of review were 52
cancelled, 6 successful and 2 failed. The "has job failures" percentage in the Actions usage
export counts cancellations, so its 55% figure for Meridian CI is mostly superseded pushes, not
red builds. A representative successful PR run (45612764201) took about 95 minutes wall time for
about 50 minutes of job execution: each job waited 8–32 minutes for a hosted runner, and the
one-second `quality-gate` waited 17 minutes. Latency is dominated by runner queueing caused by
per-push fan-out across workflows, not by test duration.

**Changes.**

- *CodeQL per-language skip.* Pull requests are classified per language by
  `detect-codeql-languages.py`, which builds on the Meridian CI docs-only rule. Documentation
  never requires analysis; dashboard-only changes skip C#; .NET source and project files skip
  JavaScript/TypeScript. Unknown paths, workflows, scripts, Razor/cshtml and empty diffs analyze
  both. The required `Analyze <language>` checks still run and report success; merge groups,
  schedules, manual runs and the reusable release gate always analyze (since #4051 there is no
  push trigger; `main` is analyzed by the daily schedule), so release
  SARIF evidence is unchanged. The skip is step-level on purpose: a skipped matrix job reports an
  unexpanded check name and would leave the required contexts pending.
- *Meridian CI lane jobs.* `build-workstation`, `dotnet-shard (1/1)` and `browser-shard (1/1)`
  were folded into `verify-dotnet` and `verify-browser`. Each lane job runs the lane and the same
  roster verdict (`--expected-shards 1`) over its own summary and publishes the same evidence
  names. `verify-dotnet` classifies the PR in-job instead of waiting for `changes`; on docs-only
  PRs it reports success with its .NET steps skipped, and `quality-gate` fails unless its decision
  matches `changes`. The .NET path to `quality-gate` went from five queued jobs to two; check
  identities `verify-dotnet`, `verify-browser` and `quality-gate` are unchanged.
- *Golden Path WPF.* `WPF W4 Acceptance` (Windows) now runs only on manual dispatch, and WPF-only
  paths no longer trigger Golden Path. Windows Desktop Build's `full` slice already runs every
  `Category=W4Acceptance` test. Its path filter was missing 13 projects in WPF's reference graph
  (including `Meridian.Ledger`, `Meridian.Risk`, `Meridian.Domain` and `Meridian.ProviderSdk`);
  they were added, and a test now walks the `ProjectReference` graph so the filter cannot drift.
- Roadmap Source Docs' phase-scope checkout uses a blobless full-history clone; the gate only
  compares changed path names.

- *Windows Desktop Build PR scope.* The PR path filter no longer lists every project in WPF's
  reference graph. Runs were waiting a median of about 33 minutes for a `windows-latest` runner
  because almost every PR booked the ~20-minute job. PRs now trigger on WPF-facing projects
  (`Wpf`, `Ui.Services`, `Ui.Shared`, `Workstation.Abstractions`), the Windows-only test projects
  and their own sources (`LifecycleSupervisor`, `Launcher`, `Setup`) and build inputs. The
  nightly schedule builds and tests the whole graph. Trade-off: Linux CI compiles WPF only as a
  stub, so a library change that breaks WPF compilation or a `Category=W4Acceptance` test is
  caught by the nightly run, not on its PR; dispatch the workflow manually on a risky branch.
  This supersedes the graph-complete filter described under *Golden Path WPF* above.

**Still open (owner decision).** Larger or self-hosted runners raise the concurrency ceiling
directly. Re-introduce .NET sharding only when runner capacity, not queueing, is the limit.
