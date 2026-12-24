# Build Observability and Diagnostics

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-10-05

Use the repository's build controller for local build/test diagnostics and the workflow artifacts
for hosted evidence. For runtime OTLP setup, see [OTLP trace visualization](otlp-trace-visualization.md).

## Prerequisites and working directory

Run from the repository root with Python 3.11 or newer, Git, and the .NET SDK selected by
`global.json`. Platform-specific WPF validation requires Windows; see the
[desktop testing guide](desktop-testing-guide.md). GNU Make is optional.

## Check and run the relevant operation

```bash
# Inspect validation ownership before starting another local test run
python build/python/cli/buildctl.py validation-status --summary

# Inspect environment requirements
python build/python/cli/buildctl.py doctor --quick
# Reuse compatible outputs during a local edit/test loop
python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --profile worktree --queue

# Obtain fresh isolated test evidence before handoff
python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --fresh --queue

# Restore and build with isolated output
python build/python/cli/buildctl.py build --project Meridian.sln --configuration Release --isolation-key automation-run --queue

# Run a focused test slice through the serialized local runner
python build/python/cli/buildctl.py test --project tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj --filter "FullyQualifiedName~FixtureDataServiceTests" --queue

# Capture local tool/checkout metadata for diagnosis
python build/python/cli/buildctl.py collect-debug --project Meridian.sln --configuration Release
```

A successful build/test command exits zero. The test runner prints its run-receipt path and result
location; preserve those with the command and commit when reporting a failure. If another validation
owns the checkout, wait for it or inspect [process lifecycle diagnostics](process-lifecycle-diagnostics.md)
before retrying. A missing SDK/package restore or Windows runtime is a validation limitation, not a
passing test.

Evaluated project-reference architecture tests invoke MSBuild against source projects, which need
the normal restore assets even when the test runner uses isolated outputs. Run
`dotnet restore Meridian.sln /p:EnableWindowsTargeting=true` before those checks on a fresh checkout;
an isolated build's assets alone do not satisfy that source-graph prerequisite.

## What `build` and `test` print

A first focused run compiles about two dozen projects. Streamed, one test printed 6,151 lines, most of
them file copies and warnings that were already there. `buildctl build` and `buildctl test` print
what needs action and keep everything else in a log:

```text
$ python build/python/cli/buildctl.py test --project tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj --profile session:dx --filter ...
restore: running (full output: .ai/build-logs/<run>.restore.log)
restore: ok in 2.4 s
build: running (full output: .ai/build-logs/<run>.build.log)
  src/Meridian.Backtesting/CorporateActionAdjustmentService.cs(545): error CS0103: The name 'Undefined' does not exist in the current context
build: FAILED (exit 1) in 13.9 s - 22 project(s), 1 error(s)
```

- **Shown:** each distinct compiler, analyzer, restore or MSBuild error once, as it appears; warnings in files
  you changed (working tree, or since the merge base with `origin/main`), with a count of the rest;
  each failed test with its message and location; pass/fail/skip totals; and a progress line every
  20 seconds of silence. If a step fails and no error is recognised, the last lines of its log are shown.
  A crashed test host is reported wherever it is in the log.
- **Kept:** the full output of every step, under the git-ignored `.ai/build-logs/<run>.<step>.log`,
  named in the output and in the run receipt. The newest 60 logs stay. Excerpts on screen have
  credential-shaped text removed; the log is dotnet's raw output, so review it before sharing it.
- **Raw output:** `--verbosity <level>` or `BUILD_VERBOSITY` streams dotnet's own output as before and
  writes no log. A `--logger console...` you pass is streamed too. With Make, use `make build V=0|2|3`.
- **Pipes:** `buildctl ... | head` ends without a traceback, and a run whose reader stops early still
  finishes and records its real result. A character the console encoding lacks is printed as an escape.

Projects compile one at a time, and no compiler server or build node outlives the command. On a 4-core
Linux container, compiling 4 at once took 183 s instead of 215 s for a first `Meridian.Backtesting.Tests`
build and 498 s instead of 539 s for `Meridian.Tests` (one run each), and saved nothing after a one-file edit.

## Focused recommendation coverage

`recommend-validation` reads changed repository paths and emits commands; it does not run them.
Logical paths, command arguments and source-hash identities use `/` on Windows and Unix hosts.
Filesystem access still uses the host's native paths. A source edit selects its nearest project
and transitive test-project consumers; exact existing browser, Node and Python test files keep
focused selection across hosts. Missing browser siblings select the existing general browser suite.
A Python or shell script `name.py`/`name.sh` selects `test_name.py`; when none exists it selects the
`test_name_*.py` family (for example `buildctl.py` selects `test_buildctl_*.py`), labelled as a
prefix match. Edits under `.githooks/` select `tests/scripts/test_git_hooks.py`.

The graph reads literal `ProjectReference` declarations, not evaluated MSBuild. In particular,
files under `tests/Shared/` can be linked through `Compile Include` and imported `.props` files
without a project in their ancestor directories. An unresolved .NET owner produces a coverage
warning: inspect those links and select the consuming test projects manually. A recommendation
packet with no .NET command is not proof that a shared fixture needs no .NET validation.
Dynamic and missing references retain their existing warnings; conditional references are included
conservatively without evaluating their conditions. Final hosted gates,
WPF's Windows requirement, source fingerprints and build-profile compatibility still apply.

For deterministic tooling regression coverage, without restoring .NET packages:

```bash
python3 -m unittest tests.scripts.test_validation_plan tests.scripts.test_task_context tests.scripts.test_task_brief
```

## Current outputs

These paths/behaviors follow `build/python/cli/buildctl.py` and the current workflow scripts:

| Operation | Evidence produced |
| --- | --- |
| `build --isolation-key <key>` | `.ai/build-logs/<run>.<step>.log` and isolated `artifacts/bin/<key>/`, `artifacts/obj/<key>/` outputs |
| `test` | `.ai/validation-runs/` JSON receipts plus the result paths printed for that run and `.ai/build-logs/<run>.<step>.log` |
| `environment` | Profile-specific prerequisite checks, dependency/fixture input fingerprint, and optional JSON report; `--restore` explicitly installs dependencies |
| `validation-metrics` | Read-only feedback/queue/execution and observed task-attempt summaries from local test receipts, with optional JSON output |
| `collect-debug` | `debug-bundle/debug-info.json`, containing tool/platform/checkout metadata |
| `fingerprint` | Tool/checkout fingerprint printed to stdout |
| `build-profile` | A new timed build; it does not analyze a previous build |
| `build-graph` | The underlying .NET graph-build command's output and exit status |
| `metrics` | A stdout summary of source/test file and recent-commit counts |
| `history` | Recent Git commits printed to stdout |

The CLI does not write `build-events.jsonl` or `build-events.log`, and does not promise a
`.build-system/` telemetry directory, Prometheus metrics, or a historical build database for any
command. Consult the invoked command's output before looking for artifacts.

Use `python build/python/cli/buildctl.py --help` and subcommand `--help` for current options.
Review captured diagnostics before sharing them outside the repository's normal review process.

## Local feedback latency and observed retries

Give related validation attempts an explicit task ID, using a different ID for each development
task. Project, filter, configuration, framework, and runtime also separate comparable attempts:

```sh
python build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ExampleTests" --task-id provider-fix-123 --profile worktree --queue
python build/python/cli/buildctl.py validation-metrics --summary
python build/python/cli/buildctl.py validation-metrics --task-id provider-fix-123 --json-output .ai/validation-metrics.json
```

The report includes sample/missing counts, median and nearest-rank p95 feedback latency,
measured queue and execution durations, per-step durations, outcomes, and failure phases.
Feedback latency spans invocation to terminal receipt, measured monotonically in new receipts
and from timestamps in legacy receipts. Queue time includes lock and active-process
waiting; execution covers preparation and executed steps after that wait. New test receipts
record these durations with a monotonic clock, schema version 2, optional `taskId`, and the failure
phase. Interrupted queue waits are retained. Legacy receipts can supply timestamp-based feedback
and step durations, but their queue/execution measurements remain unavailable rather than being
inferred from unexplained overhead.

Explicit task groups show time to the first observed pass and repeated-attempt effort. These
are local validation observations: failed attempts do not establish a code defect, and retry
duration is not human implementation or review time. Attempts without a task ID do not contribute
to task metrics. Missing, unfinished, and malformed records are surfaced; an empty report has no
baseline. The report reads receipts without modifying them and sends no telemetry externally.
It covers `buildctl test` and aggregate local-gate receipts, not raw `dotnet`/npm commands, the
standalone `build` command, review revisions, or escaped defects. Keep hosted CI measurements separate.

### Warm edit-to-result and cold full-gate measurements

.NET recommendations now select a deterministic session profile per test project:

```powershell
python build/python/cli/buildctl.py recommend-validation --base origin/main
python build/python/cli/buildctl.py recommend-validation --base origin/main --fresh
```

Profile names include the project and conservative build-definition fingerprints: ordinary source
edits keep the same session, while changes to projects, solutions, props, or `global.json` select a
new session automatically. SDK changes outside those definitions can still require a new session
or the documented profile reset. The first invocation seeds a profile. Later compatible invocations with a previously successful
build and existing output directories are recorded as `cacheState=profile-warm`; they still restore
and compile incrementally. Explicit `--no-build` reuse is a separate state and never counts as a
warm edit/build/test loop. A profile alone does not establish that the invocation was warm.

Capture an edit-start observation immediately before the source edit, then pass it to the focused
command. In PowerShell, for example:

```powershell
$editStartedAt = [DateTimeOffset]::UtcNow.ToString("o")
# Make the source edit, then run the same already-seeded project/profile:
python build/python/cli/buildctl.py test --project tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj --profile session:core-loop --filter "FullyQualifiedName~ConfigValidatorTests" --edit-started-at $editStartedAt --task-id core-loop --queue
python build/python/cli/buildctl.py validation-metrics --summary
```

`warmFeedbackSeconds` measures a warm invocation through its terminal result, including waiting.
`warmEditToResultSeconds` additionally includes the explicitly observed interval before invocation;
without a timezone-aware edit-start timestamp it remains unavailable. Do not substitute file mtimes
or report feedback duration as editing time. First profile builds, unknown legacy cache state,
blocked profile preparation, and explicit output-only reuse do not contribute warm samples.
Failed terminal warm attempts remain observable alongside successful attempts.

The complete local gate overlaps only .NET and browser verification, using at most two lanes when
the CPU/memory budget permits. Automatic memory budgeting uses Linux available memory and
reclaimable inactive file cache within container limits, or Windows available physical memory;
unknown capacity falls back to serial execution. Docs generation and workflow tests run afterward
in order. Select
`--jobs 1` for serial execution or `--jobs 2` to request bounded overlap. All required lane results
are joined; a failed lane fails the aggregate. Unique evidence roots are under
`artifacts/local-gates/<run-id>/`, with separate lane logs, results, and summaries, plus the
aggregate `summary.json` and `summary.md`. Hosted leaf lanes retain their established artifact paths.

```powershell
bash scripts/ci.sh --cold
python build/python/cli/buildctl.py validation-metrics --summary --json-output .ai/validation-metrics.json
```

`--cold` selects a new .NET output root for restore, compilation, and test execution. NuGet/npm
and SDK download caches remain available; this measures cold compiled outputs rather than an
empty machine or cold network downloads. `coldFullGateSeconds` records monotonic aggregate
latency only for fresh-output `quality-gate` attempts that finish all four required lanes.
Failed complete gates remain in the observations; blocked prerequisites, interrupted/partial gates,
and `verify-fast` runs do not establish a cold full-gate measurement. Their statuses and available
feedback remain visible in `.ai/validation-runs/<run-id>.json`.

Compare repeated warm runs of the same project, filter, SDK, configuration, runtime, and machine;
keep full-gate samples separate. Report sample counts, outcomes, median/p95, and missing data.
These tools track observations and do not establish a speedup without comparable baseline runs.

## Hosted CI evidence

The canonical local gate is `bash scripts/ci.sh`; [CI/CD ownership](../engineering/ci-cd-optimization.md)
identifies the hosted gate owners. `Meridian CI` uploads lane-specific logs/results from locations
such as `artifacts/build-logs/`, `artifacts/test-results/`, and `artifacts/ci-summary/`. There is no
separate build-observability workflow that automatically runs every diagnostic command above.
Use the [workflow guide](../../.github/workflows/README.md) for exact artifact names and retention.

## Output retention

When `buildctl.py build` runs with `--isolation-key`, it writes generated MSBuild output under
`artifacts/bin/<key>/` and `artifacts/obj/<key>/` and prunes stale isolated output directories older
than 14 days before starting the build. It also trims excess same-day output beyond the latest 10
runs per artifact root, and prunes oldest generated runs when either root exceeds 4096 MB, so
repeated local automation does not fill the disk before age-based cleanup can run. Override the age
window with `--isolation-retention-days <days>`, the count guard with
`--isolation-retain-latest <count>`, and the size guard with
`--isolation-max-root-size-mb <mb>`, or set all three to `0` for a run that must skip cleanup.
Retention skips symlink, junction, and other reparse-point artifact roots or child directories before
recursive deletion. It also verifies resolved Python build roots remain inside the repository so a
count-based or size-based cleanup cannot follow a linked artifact route to an external target.
The reserved `profile-*` directories described below are excluded from automatic age, count, and
size retention in both `buildctl.py` and `scripts/dev/SharedBuild.ps1`; retention budgets cover
temporary isolated runs. Persistent profiles therefore need explicit cleanup when no longer used.

## Persistent Build Profiles

Use one profile for repeated builds and tests of the same project and build settings:

```bash
# Stable outputs for this checkout/worktree
python3 build/python/cli/buildctl.py build --project tests/Meridian.Tests/Meridian.Tests.csproj --profile worktree --queue
python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --profile worktree --filter "FullyQualifiedName~<TestClassOrMethod>" --queue

# A separate named development session within this worktree
python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --profile session:accounting --queue

# Fresh validation uses a new isolation key and never reuses a profile
python3 build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --fresh --queue
```

`--profile worktree` uses a stable key scoped to the checkout path. `--profile session:<name>` adds
a stable session name within that worktree; use different names for separate projects or build
settings. Both keep outputs in `artifacts/bin/profile-<hash>/` and
`artifacts/obj/profile-<hash>/`, backed by `.ai/build-profiles/profile-<hash>.json`. These files are
local generated state. The `profile-` isolation-key prefix is reserved for the profile runner.

Before reuse, the runner compares the selected .NET SDK, project and build definitions (including
framework declarations), configuration, target framework, runtime, and effective build properties
with the saved manifest. A mismatch fails with a diagnostic before restore/build/test; choose a
new session profile or explicitly reset the old one. Ordinary source edits do not invalidate the
profile: MSBuild decides what needs recompilation. Changing a test filter does not require another
profile. Build and test can share a profile when they use the same project and compatible settings.
Normal profile runs still execute restore and build incrementally. `--skip-restore` and
`--no-build` require a previously successful profile build and existing output roots. For tests,
`--no-build` also skips restore and runs the existing assemblies; use the normal profile command
after source edits. Use the dedicated configuration/framework/runtime options and
`--full-wpf-build` for those settings; `--property Name=Value` arguments cannot override managed
output paths or combine multiple assignments in one value, in any build/test mode (including
fresh validation).

Profiles are opt-in. `test` continues to allocate fresh isolated outputs by default; `--fresh`
explicitly requests that behavior for `build` or `test`. Do not combine `--fresh` with `--profile`.
Reused output makes the development loop incremental; retain a fresh isolated validation run for
final evidence. Fresh output roots still use the machine's installed SDK and package cache.

Build and test serialize through `.ai/locks/validation.lock` before retention, restore, build, or
test work. Diagnostic `doctor` restores, `build-profile`, and `build-graph` also acquire this lock.
`--queue` waits for the lock on build/test; without it a busy runner fails. The test command's
`--allow-concurrent` option only skips the additional external build-process guard and never
bypasses this lock. The lock protects shared observability outputs as well as generated build
files. Direct `dotnet` commands and other tools must coordinate with this runner; they do not
automatically acquire its lock.

Test evidence is per invocation even when compiled outputs are reused:

- Run metadata: `.ai/validation-runs/<run-id>.json`.
- Test reports: `.ai/test-results/<run-id>/`, or `<custom-root>/<run-id>/` when passing
  `--results-directory <custom-root>`.
- A supplied `--run-id` names that invocation exactly and must be unused; existing run IDs are
  rejected to preserve earlier evidence.
- Logger `LogFileName` and `LogFilePrefix` values must be filenames within that run directory;
  absolute paths and traversal are rejected. Build properties cannot redirect VSTest reports.

To reset a profile, first wait for all repo-owned build/test work to stop and inspect
`python3 build/python/cli/buildctl.py validation-status --summary`. Remove that profile's manifest
and both corresponding `artifacts/bin/profile-<hash>/` and `artifacts/obj/profile-<hash>/`
directories together. Removing only the manifest leaves incompatible output behind. Automatic
retention never removes a persistent profile, even if it is old or exceeds the temporary-run size
budget.

To measure the development loop, warm a profile once, then record two unchanged invocations and a
third after a reversible single-source-file edit using identical command options. Report restore,
build, test, and total duration from each run's evidence alongside the selected SDK and project.
Restore the source edit, then run `--fresh` separately and keep that evidence as the final isolated
check; it is a different measurement from profile reuse.

### Measured incremental loop

On 2026-10-05, a Linux x64 workspace with .NET SDK 10.0.100 ran
`buildctl.py build --project src/Meridian.Contracts/Meridian.Contracts.csproj --configuration Release
--framework net10.0 --verbosity normal`, using one named session profile for the first four runs
and `--fresh` for the final run. Each measurement includes runner startup, compatibility checks,
restore, and build; the NuGet package cache remained available.

| Run | Elapsed | Assembly observation |
| --- | ---: | --- |
| Profile seed | 15.09 s | New output |
| Unchanged 1 | 1.97 s | Same assembly timestamp and hash |
| Unchanged 2 | 2.03 s | Same assembly timestamp and hash |
| One source-file edit | 15.00 s | Assembly recompiled |
| Fresh isolated build | 15.30 s | New independent output root |

The edit appended a temporary comment to `src/Meridian.Contracts/Text/TextPrimitives.cs`; the
original bytes were restored before the fresh build. This is one local sample, not a CI performance
threshold. Independent test validation used `Meridian.Setup.Tests`: 13 tests passed in each of two
persistent runs and a separate fresh run, with three distinct TRX directories. The persistent test
build step fell from 7.89 s to 0.97 s; the fresh test build took 7.43 s.

## Other Generated Output Retention

`build/scripts/publish/publish.ps1` keeps the default `./dist` publish behavior unchanged. When
automation points `-OutputDir` under `artifacts/publish/<run-name>`, the script prunes sibling
generated publish directories older than 14 days or beyond the latest 5 runs before publishing.
Tune that with `-OutputRetentionDays <days>` and `-OutputRetainLatest <count>`, or set both to `0`
to skip publish-output retention for a run.

Use `-SizeOptimized` when investigating standalone publish size or running under tight local disk
constraints. It keeps single-file publishing, disables publish-only debug/doc output, disables
ReadyToRun, and lowers MSBuild parallelism so size-focused publish runs are less likely to create
large temporary output bursts. Use `build/scripts/publish/measure-size.ps1` to compare common
repo-local output roots such as `artifacts/publish`, dashboard `node_modules`, built workstation
assets, `src`, and `tests`.

`scripts/dev/cleanup-generated.ps1` previews untracked generated `bin`, `obj`, `TestResults`, and
BenchmarkDotNet output by default. The scan skips Node dependency trees so package `bin` folders are
not treated as .NET build output. Add `-IncludeNodeModules` only when you explicitly want to include
repo-local dependency installs such as `src/Meridian.Ui/dashboard/node_modules` in the preview or
execution pass. `python build/python/cli/buildctl.py clean` is the cross-platform equivalent
(same categories; see [local development tools](local-dev-tools.md#reclaiming-build-output-on-any-platform-clean)).

## Extending diagnostics

The CLI entrypoint is `build/python/cli/buildctl.py`; reusable support lives under
`build/python/core/`. Update the owning command's tests and this guide when its output contract
changes. Keep diagnostics distinct from tracked generated documentation and from the untracked
browser bundle; follow [documentation ownership](../documentation-ownership.md) for those outputs.
