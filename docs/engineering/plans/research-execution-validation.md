# Research and execution validation

- **Status** — Phase 1 merged. Phase 2 browser verification is recorded below. Use the PR head for hosted gate results.
- **Owner** — Strategy Analytics
- **Reviewed** — 2027-01-01

This log accompanies the [plan](research-execution-modernization.md) and
[implementation handoff](research-execution-progress.md). The Phase 1 starting revision was
`bfbfa048ed640335c9fbdf8c46f39c33f5974863`. All cases use synthetic inputs under isolated
temporary data roots. There are no provider credentials, market requests, broker connections
or submitted orders in this scenario. The authoritative integration result belongs to the
GitHub checks on the pull request's exact head.

## Phase 2 browser workspace

Started from `774d9152be34244dfeb1d1e41bea5332f87a3ba7` on main after
[Phase 1](https://github.com/rodoHasArrived/Meridian-main/pull/5128). Scoped research
projects, experiments, attempt receipts, results and lineage were available in the host
and typed browser client. No additional service, persistence or execution route was required.
The full local gate used base `5e0aac67a3`, including the dashboard dependency updates
at `c9704a692a` and the historical data routing changes. The branch later incorporated
`ecb0945c27` at `e6865bd48a`. The upstream changes included retained market data
protection and a Data screen message. They did not modify the workspace.

### Reproduce the browser journey

In `src/Meridian.Ui/dashboard`, run `npm ci`, start `npm run dev` on port 5173, and
run `npm run verify:strategy-workspace` in a second terminal. An optional argument after
`--` sets the screenshot directory. Use Playwright Chromium or set
`PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH` to the installed browser. The
[script](../../../src/Meridian.Ui/dashboard/scripts/verify-strategy-workspace.mjs) opens
the real React routes against [synthetic HTTP responses](../../../src/Meridian.Ui/dashboard/scripts/strategy-workspace-fixture.mjs).
It intercepts research writes. A browser pass covers the UI and request contracts.
The separate .NET tests cover the host. Neither check exercises a trading account.

| Scenario | What the check establishes |
| --- | --- |
| Library and investigation | Search across fields, combine a revision filter with terms, sort, switch summary view and reopen a saved cost study without putting its notes in the address |
| Revision and context | Select an older definition, use Back and Forward, select a frozen project hypothesis and restore the same attempt, dataset, dates, benchmark, instrument and timestamp after reload |
| Research | Check zero P&L against missing Sharpe, keep unrelated definition results off an empty experiment, submit edited assumptions, inspect results and switch to retained cost sensitivity |
| Authoring | Keep in-progress rule edits when changing sections, reject a stale project revision, preserve the baseline on update, copy saved rules without history and select the newly saved revision |
| Safety | Deny the requested experiment without falling back to the live editor, keep deleted definitions read-only, handle missing records and ignore evidence responses arriving out of order |
| Execution | Compare scoped runs, inspect a blocked draft, surface its finding and review a paused engine. Keep research publications ineligible |
| Keyboard and sizing | Enter activates a strategy and chart time, Escape closes the inspector, focus returns to the trigger, the palette discovers history, chart labels fit and neither page nor workbench overflows horizontally |

The feature tests in [workspace.test.tsx](../../../src/Meridian.Ui/dashboard/src/features/strategy-workspace/workspace.test.tsx)
and [identity.test.tsx](../../../src/Meridian.Ui/dashboard/src/features/strategy-workspace/identity.test.tsx)
exercise all 18 fields, portable selectors, scope separation, detached responses,
missing identities and receipt handling.

### Connected synthetic check

A separate local Chromium check forwarded the Builder requests from the workstation
into the in-process ASP.NET server from
[ResearchProjectEndpointsTests](../../../tests/Meridian.Tests/Ui/ResearchProjectEndpointsTests.cs).
The shell and unrelated sources used browser fixtures. The check used the isolated
[Weekly dips scenario](../../../tests/Meridian.Tests/TestSupport/ResearchExecutionFixture.cs)
for 1–19 March 2021. It created the project and experiment from the forms, ran the native
engine, checked three trades and six fills, reloaded the result and reopened it from
the library. The replay reported **Reproduced**. A separate **Run and record evidence**
request wrote a Builder record that reopened by evidence ID after reload.
The adapter replaced the first accepted recording response with a typed HTTP 503
`StorageUnavailable`. The browser retried the identical submission. The host returned
the same attempt ID and the reloaded history showed exactly one new evidence record.

This manual check used a temporary local test adapter. The checked-in Playwright command
uses a deterministic HTTP fixture and has no .NET dependency. The in-process test server
omits the publisher. Its publication lookup returned the expected HTTP 501. The UI
kept the recorded metrics visible and reported publication status as unavailable.
Synthetic prices, a mutable data root and the test host's missing Security Master leave
corporate actions and live data coverage unverified.

### Phase 2 verification notes

- The focused browser suite passed 68 cases across the workspace, deployment drafts,
  monitoring, run context and documented CSS breakpoints. TypeScript caught missing
  fields in two test records. They now supply the full saved definition and dates.
- Chromium 151.0.7922.173 exercised the strategy journey at 1366 × 768, 1440 × 900 and
  1920 × 1080, plus dark mode at 1280 × 720. The script saves a scoped axe report
  beside each of its 14 screenshots. It fails for any violation. Keyboard checks covered
  the command palette, chart cursor, focus return from the drawer and the desktop
  inspector. Screen reader behavior and live accounts were outside this check.
- A second local run loaded the production assets in Playwright with the same synthetic
  strategy routes and the strict screenshot resolver. No API request escaped the harness.
  The first expanded audit found a skipped heading level in Deployment drafts. Its heading
  now follows the run heading at level four in the workspace and retains level five in
  the original panel. Switching from a scrolled chart to Robustness now reveals the study
  controls below the sticky header. Selecting a date in the chart keeps the scroll position.
- All 14 screens passed on development and production assets. Axe left manual contrast
  checks on the sort and warning glyphs, chart axes and content scrolled behind the header.
  Both glyphs are hidden from assistive technology, with state also given by the sortable
  heading or warning text. Their foregrounds measured at least 4.30:1 against the nearest
  opaque background. Chart ticks measured 5.28:1 on their panel.
  A separate Tab and Shift+Tab traversal of Robustness checked 49 focus steps per
  width at 1366, 1440 and 1920 px. No focus target was obscured. The checkbox's
  visible sibling drew the focus ring for its native input.
- A rapid History → Experiments return exposed a race. The host returned HTTP 201,
  but the router still exposed the key from the previous visit to the same form.
  The workspace now checks the displayed selection before submitting and captures
  the browser entry at the gesture. It accepts a response in that entry and detaches
  it on navigation. A new regression test failed before the fix and passed afterward.
  A local Chromium run failed four times before the fix and passed five consecutive
  attempts after it, with one submission per attempt. The browser suite also checks
  the active dataset, initial cash and parameter override in the submitted request.
- `npm run verify:shell`, `npm run verify:financial-ui`, `npm run verify:strategy-comparison`
  and `npm run verify:investigations` passed. `npm run check:design-system` passed its
  governance checks, 149 component tests, 16 release tests and the curated asset check.
- `npm run check:design-system:browser` passed 27 core and 42 expanded cases with
  fixture-only, backend-connected and production URLs. The latter two check exclusion
  of the development preview. This check used synthetic API responses. The report listed
  11 fixture limitations, no application exceptions, no unexpected asset failures
  and zero axe violations across 15 scans. The wider design-system scans left some
  contrast and ARIA checks incomplete on Portfolio, Trading, Accounting, Settings and
  the preview.
- The focused Release build of `tests/Meridian.Tests/Meridian.Tests.csproj` with
  `EnableWindowsTargeting=true` succeeded with analyzer warnings. `dotnet test` on
  that build passed 501 cases with no skips. The filter used
  `FullyQualifiedName~ResearchProject|FullyQualifiedName~StrategyBuilder|FullyQualifiedName~ResearchWorkingSet|FullyQualifiedName~PromotionServiceTests|FullyQualifiedName~LiveTradingEngineTests|FullyQualifiedName~StrategyArtifactAndLiveAuthorizationTests|FullyQualifiedName~StrategyDeploymentDraftService`.
- The screenshot catalog now includes `W05L` for the new route alongside the existing
  `W05` overview. Its synthetic history contains both original preview runs in the
  run-summary format. Empty history would hide those rows on the overview.
  All 61 screenshot workflow tests and 126 Node capture, scenario and smoke tests passed.
- An earlier workstation suite stopped on the route inventory. The navigation test now
  includes the library and still checks the complete ordered set of Strategy destinations.
- The CSS tier test caught two off-tier workspace breakpoints. The split layout now
  uses the 1280 px tier and the inspector switches at 1600 px.
- A fast edit during project creation could detach the pending save. The experiment
  form waits for a saved project and blocks configuration during project edits.
- The financial UI smoke chart lacked its required accessible data table. The sample
  now provides both series and asserts the zero and unavailable cells. The existing
  chart, focus, density and theme checks remain in place.
- At 1366 × 768, the equity axis clipped the first digit of a six-digit balance. The
  Builder chart now reserves space for the full label. The browser measures SVG bounds.
  A light theme callout measured 4.33:1 for normal text. The workspace now uses the
  foreground token on tinted guidance. A narrow assumptions panel keeps each date
  intact when a window spans two lines.
- Strict browser captures of `W05` and `W05L` passed using
  `npm run screenshots -- --capture W05,W05L --strict` with a temporary output directory.
  The read-only library exposed a wrap inside the Live status. Both runtime columns
  now have room for “Unknown” at 1440 px.
- The design-system browser check now verifies the link from the Strategy overview.
  Its synthetic reads cover the exact history query and the reconciliation sample
  book. The interaction check supplies both classifications required by the current
  Resolve case form, verifies the rationale guard and button contrast, then cancels.
  No accounting component, ledger data or decision endpoint changed.
  The development preview now uses UTC for its sample timestamps. The isolated
  workbench test fails on any read of the operator's persisted preferences.
- A separate AI review identified risks in project and evidence selection, stale writes,
  snapshot ordering, read-only states, run identity and inspector focus. Regression checks
  exercise those paths. The review does not constitute human approval.

### Production regression checks

The 16 scenarios in `scripts/dev/phase0/run.mjs` passed against the dashboard production
bundle at each of the four settings below. Use `npm run build:bundle` from the dashboard,
then `node scripts/dev/phase0/run.mjs --viewport 1366x768 --zoom 100` from the root.
The harness verifies the browser zoom and physical screenshot dimensions and blocks
outbound traffic.

| Chromium viewport | Zoom | Scenarios passed | Axe scans | Violations | Incomplete contrast checks |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1366 × 768 | 100% | 16 | 23 | 0 | 2 |
| 1440 × 900 | 125% | 16 | 23 | 0 | 3 |
| 1920 × 1080 | 150% | 16 | 23 | 0 | 3 |
| 1280 × 720 | 200% | 16 | 22 | 0 | 8 |

The Strategy Lab scenario waits for its separate retained history read. It checks
exact P&L beyond JavaScript integer precision, missing P&L, return and Sharpe methodology.
The synthetic scope and trading routes check the account on order timeline requests
before returning a journal outage. Other updates align the Today cash selection with its
accessible name and supply explicit unavailable responses for two provider reads.
Unexpected requests still fail the scenario.

A diagnostic repeat retained the affected nodes and computed styles. Across the 16
incomplete rule results, the lowest contrast between the text and its nearest opaque
background was 5.28:1. The affected screens used sticky order columns, a disclosure
glyph, the accounting detail heading and overlays in order recovery and data quality.
At 200% a dismissible backfill toast covered part of the Activity text. The underlying
colors meet the normal text threshold. This measurement cannot certify visibility
through an overlay. None of these incomplete checks came from the strategy workspace.

### Local gate results

The full local run used `bash scripts/ci.sh --jobs 1` at `5ae9191791` in the isolated
Linux process namespace below. It ran Node 24.19.0, npm 11.9.0, Python 3.12.14 and
.NET 10.0.100. The local run excludes integration and performance categories from .NET.
`buildctl gated-tests --base origin/main` found no environment-gated cases referencing
the 82 changed paths. The GitHub integration gate remains authoritative.

| Check | Result |
| --- | --- |
| Browser build | `npm ci`, `npm run build`, `npm run typecheck:strict` and the production asset validator passed. Vite reported large chunks. |
| Browser lint | `npm run lint` passed with zero errors. All 76 warnings were in unchanged files. The typography check passed. |
| Dashboard tests | `npm test` ran 1,053 files in 132 batches. 11,893 tests passed and the opt-in coupon benchmark was skipped. The benchmark passed separately with `MERIDIAN_COUPON_BENCH=1`. |
| .NET checks | Restore, whitespace formatting, repository checks and both Release builds passed. The web workstation build reported 1,988 warnings and the test build reported 153. Neither had errors. |
| .NET tests | All 29 groups passed. The report counted 58,665 passed, zero failed and zero skipped. |
| Documentation | Passed both generation passes, documentation checks and provider coverage checks. The AI inventory covered 319 items and the skills check covered 28 skills. |
| Workflow tests | Passed. The primary suite reported 3,486 tests including 29 skips, zero failures, zero errors and no quarantined modules. The additional groups of 18, 266 and 19 tests also passed. |

After integrating `ecb0945c27`, the browser strict type check, lint, design-system check
and all 14 production views passed again. All 80 focused dashboard tests passed, including
the opt-in benchmark and upstream Data screen coverage. The combined Release build
passed with 2,134 warnings and no errors. The focused .NET filter above passed all
502 tests with no skips.

The [Phase 3 handoff](research-execution-progress.md#phase-3-handoff) can use the
verified navigation and evidence identities. Full historical chart and trade replay
still requires a storage decision. No live execution path was added or exercised.

### Verification environment

The initial local gate caught two incomplete TypeScript test records and the missing
screenshot entry. A benchmark fixture also saw a commit change during its run and the
provider test's stubbed `dotnet` intercepted the PowerShell tool launcher. The individual
modules passed on a stable commit with the native PowerShell executable. Keep the
checkout at one revision for the entire gate. Use the Linux command below if the host
lacks the per-process children file.

The standalone `python build/scripts/docs/validate-doc-hashes.py --summary` remains
nonzero. Clean archives of `5e0aac67a3` and `ecb0945c27` reported the same 81 findings.
The same check reported 76 on the branch after reviewing and refreshing only `SRC-UI`
and `SRC-UI-DASHBOARD` and generating the two local manifests. All remaining findings
appeared in the base report. Unrelated module fingerprints were left intact.

## Test map

| What to verify | Executable evidence |
| --- | --- |
| Reopen a project after editing the definition, preserve the baseline and branch, reject stale concurrent writes and archive safely | [ResearchProjectTests](../../../tests/Meridian.Tests/Strategies/ResearchProjectTests.cs) |
| Seal a fixture, verify the benchmark, change only the source or volume, freeze dividends, alter the outcome, detect missing and incomplete partitions and preserve earlier bytes on failure | [Attempt tests](../../../tests/Meridian.Tests/Strategies/ResearchProjectTests.Attempts.cs) |
| Recover a queued, interrupted or committed attempt, distinguish a retained check from a full comparison, isolate damage, keep one budget for both job kinds | [Recovery tests](../../../tests/Meridian.Tests/Strategies/ResearchProjectTests.Recovery.cs) |
| Exercise the real group, permissions, tenant and company isolation, actor ownership, strict input, polling, paging and typed conflicts | [HTTP tests](../../../tests/Meridian.Tests/Ui/ResearchProjectEndpointsTests.cs) |
| Check generated routes, request bodies, signal propagation, CSRF, conflict parsing and rejection of partial or simulated reads | [Client tests](../../../src/Meridian.Ui/dashboard/src/lib/api/research-projects.api.test.ts) |
| Confirm existing study, evidence, history, promotion and authorization restrictions | [Study endpoints](../../../tests/Meridian.Tests/Ui/StrategyBuilderStudyRunEndpointsTests.cs), [history endpoints](../../../tests/Meridian.Tests/Ui/StrategyBuilderHistoryEndpointsTests.cs), [artifact and authorization tests](../../../tests/Meridian.Tests/Strategies/StrategyArtifactAndLiveAuthorizationTests.cs) |

The [fixture](../../../tests/Meridian.Tests/TestSupport/ResearchExecutionFixture.cs) buys
synthetic Monday dips with a saved parameter and a changed child. A second company has an
identically named strategy. The fixture builds daily sealed partitions, an optional outside
benchmark and a second source with the same prices. Independent execution examples use the
supported code artifact, a rejected promotion with absent evidence, deferred activation,
a four-of-ten fill and an expired synthetic grant. They never create an executable link from
a project.

## Reproduce the focused checks

Run from the repository root with the pinned toolchain and restored dependencies. Enable
Windows targeting for the shared solution on Linux. The dashboard test script regenerates
its route inputs before Vitest.

```bash
dotnet restore Meridian.sln /p:EnableWindowsTargeting=true
dotnet build tests/Meridian.Tests/Meridian.Tests.csproj -c Release --no-restore /p:EnableWindowsTargeting=true -m:3
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --no-build --no-restore /p:EnableWindowsTargeting=true --filter 'FullyQualifiedName~ResearchProject|FullyQualifiedName~StrategyBuilder|FullyQualifiedName~ResearchWorkingSet|FullyQualifiedName~PromotionServiceTests|FullyQualifiedName~LiveTradingEngineTests|FullyQualifiedName~StrategyArtifactAndLiveAuthorizationTests|FullyQualifiedName~StrategyDeploymentDraftService'
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release --no-build --no-restore /p:EnableWindowsTargeting=true --filter 'FullyQualifiedName~Contract&Category!=Integration&Category!=Performance'
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj -c Release --no-restore /p:EnableWindowsTargeting=true
npm --prefix src/Meridian.Ui/dashboard run generate:contracts
npm --prefix src/Meridian.Ui/dashboard run test -- src/lib/api/research-projects.api.test.ts src/lib/api/strategy-builder.api.test.ts src/screens/strategy-builder-study-runs.test.tsx
npm --prefix src/Meridian.Ui/dashboard run typecheck:strict
npm --prefix src/Meridian.Ui/dashboard run lint
npm --prefix src/Meridian.Ui/dashboard run build
```

For the database rehearsal, use the isolated loopback server after building the Release
test assembly. The four classes found by `gated-tests` all run in the same partition. Include
the tax-lot journal class so both required partitions return test evidence.

```bash
python build/python/cli/buildctl.py gated-tests --base origin/main
python build/python/cli/buildctl.py integration-env up
python build/python/cli/buildctl.py integration-env run --suite meridian-integrations --no-build --filter 'FullyQualifiedName~Meridian.Tests.SecurityMaster.SecurityTermsAppliedThenPostgresTests|FullyQualifiedName~Meridian.Tests.Storage.FundAccounts.PostgresFinancialSyncStoreTests|FullyQualifiedName~Meridian.Tests.Storage.RecurringJournalPeriodAuthorityPostgresTests|FullyQualifiedName~Meridian.Tests.Ui.StatementHoldingPromotionPostgresTests|FullyQualifiedName~Meridian.Tests.Storage.AtomicTaxLotJournalStoreTests'
python build/python/cli/buildctl.py integration-env down
```

## Results and review

These runs overlap. Keep their counts separate when comparing future results. The table
records checks of the working tree committed as `f2bca0df8b` before integrating upstream
changes from `0c3d162ec9`.

| Local check | Phase 1 result |
| --- | --- |
| Solution restore and Release application test build | Passed on Linux with .NET 10 and Windows targeting. The build reported 618 warnings and zero errors. |
| Projects, Builder, working sets, promotion, deployment and authorization | 500 passed, zero skipped. The report includes 19 new project tests and three new HTTP tests. |
| Non-integration, non-performance contract filter | 1,795 passed, zero skipped. |
| Full Backtesting test project after the correction below | 2,527 passed, zero skipped. |
| PostgreSQL 17 rehearsal with both required partitions | 265 passed, zero skipped. The four affected classes contributed 53 cases and the journal class contributed 212. The temporary container and volume were removed. |
| Focused dashboard API and study tests | 57 passed across three files, including five new browser tests. |
| Full dashboard suite | 11,812 passed across 1,048 files with zero failures. The default run skipped the opt-in coupon performance test. It passed separately with `MERIDIAN_COUPON_BENCH=1`. |
| Browser contracts, strict type check, lint and production bundle | Passed. Lint reported 76 warnings and zero errors. |
| Contract review | Both impact checks passed. An additional local comparison of the C# records with the TypeScript compiler's resolved types found no discrepancies across 14 records, 134 members and six enums. |
| Maintained generation | `python build/python/cli/buildctl.py regen --fix` converged with the locked tools. Generated diagrams match the original files. |

### Local gate and recovery

Run `bash scripts/ci.sh --jobs 1` on a clean feature commit. The first local run on
December 30–31 covered 17 cross-platform .NET test projects. Solution formatting, static
checks and the Release workstation build passed. The initial aggregate run failed.

- The .NET reports showed 57,810 passes and 21 failures in 29 groups. Seventeen process
  cleanup checks found exited processes that the container's PID 1 had never collected.
  The other failures were in the Designer template and QuantScript worker tests. A
  single-CPU attempt alone did not fix them.
- All 887 cases in the affected remainder group passed under Tini. This runner lacked
  the Linux per-task `children` file and had accumulated over 1,600 exited processes.
  The worker's fallback process-tree scan must inspect every process. In a fresh PID
  namespace, all 410 QuantScript and 11,212 execution and strategy cases passed. The
  three reports had identical case names and counts to the failed groups, with zero skips.
  The timeouts, assertions and worker protections stayed unchanged.
- The provider validation fixture shadows `dotnet`. This also intercepted the local
  PowerShell tool launcher. All ten module tests passed when the native PowerShell host
  was first on `PATH`.
- The documentation check compares the full tree to `HEAD`. Its initial patch contained
  exactly the 48 uncommitted feature files and zero tracked CI outputs. Commit reviewed
  changes before using this check to detect generator drift.

On a similar Linux runner with unprivileged namespaces available, use a native `pwsh`
executable and the runner's available CPUs. The example uses this host's four CPUs.
The normal hosted workflow supplies its own clean runner. Native WPF tests require Windows.

```bash
DOTNET_PROCESSOR_COUNT=4 CreateHardLinksForCopyLocalIfPossible=true \
  unshare --user --map-current-user --pid --fork --mount-proc --kill-child -- \
  docker-init -- bash scripts/ci.sh --jobs 1
```

### Integrated checks on December 31

The following checks used `77cc54bd90927ec7a9a11342473c25c73f82e911`, including upstream
`0c3d162ec9`. Counts overlap. The full local command did not pass in one invocation.

| Check | Integrated result |
| --- | --- |
| Release test assembly | Zero errors. None of the 2,118 warnings named a C# file changed by Phase 1. |
| Selected .NET cases | All 500 focused cases and 1,797 contract cases passed with no skips. The two additional contract cases covered the upstream account profile. |
| Dashboard | All 57 selected cases passed. The full suite passed 11,832 tests in 1,049 files with two files per batch. Its one opt-in coupon benchmark passed separately. All earlier cases and 20 upstream additions were present. |
| Contract comparison | All 14 records, 134 members and six enums still matched the TypeScript types. |
| PostgreSQL 17 | Both partitions passed again, 265 cases with no skips. Coverage collection restored the assemblies. The disposable database and volume were removed. |
| .NET and workstation | Formatting, static checks and workstation build passed. Of 57,951 non-integration tests in 29 groups, 57,950 passed. The last group passed separately as described below. |
| Documentation and workflows | The documentation lane passed. The workflow lane passed with default browser settings and native PowerShell. Its main script suite reported 29 skips. Both AI checks passed with 319 inventory items and 28 skills. |

The first integrated dashboard run timed out waiting for a fund ID in the second tab's
URL in `src/app.test.tsx`. The runner stopped before .NET. All 65 tests in the file passed
in isolation and in both subsequent browser runs.

On the next run, the option `DASHBOARD_VITEST_BATCH_SIZE=2` also reached a workflow
benchmark test that requires default settings. All seven tests in `test_benchmark_ci.py`
passed after removing the override. Keep browser batch options local to browser runs.
With the .NET processor count limited to two, the process runner's startup cancellation
test observed a ready helper before cancellation took effect. It also failed on a separate
run of that group. All 887 cases passed with the runner's four available CPUs. The case
names and counts matched. The application, tests, timeouts and assertions were unchanged.

A final local run with default browser settings and four CPUs was interrupted after
784 complete dashboard file reports. It reported 8,318 passes and the one opt-in skip
up to that point. Use the hosted PR checks for the complete integration result.

### Regression checks

The initial PostgreSQL selection passed all 53 discovered cases. The local evidence validator
rejected the run because the separate tax-lot partition had no selected tests. The command
above includes both groups and passed the same validator. Local results cannot replace
the hosted integration gate.

The promotion store refused an early rejection fixture without operator identity. The fixture
now supplies its synthetic actor, rationale and audit reference while leaving promotion
evidence absent. The first backtesting suite run passed 2,526 of 2,527 tests. The retained
coverage round trip exposed an in-memory price-basis field that could not be restored. Price
basis now stays in the optional project replay observer. The SDK and the existing round-trip
test are unchanged.

A separate AI review identified missing receipt recovery, inaccessible queue directories,
unverified benchmark partitions, incomplete historical checks and ambiguity between original
and reproduced evidence. Regression tests cover those paths. The review also prompted
per-experiment attempt indexing, strict attempt kinds and fingerprints based on the original
stored configuration bytes. A follow-up review found that a damaged active receipt could
block another experiment's history, and an interruption after a Builder check could incorrectly
claim complete agreement. The chronological index now covers every job state. Restart preserves
the exact check ID and leaves the comparison unavailable without a committed project result.
These reviews do not replace developer approval.

### Documentation baseline

`python build/scripts/docs/validate-doc-hashes.py --summary` reported 83 findings on a clean
`git archive` of the starting commit. A separate archive of `0c3d162ec9` had the same
83 findings. Reviewing the four changed module READMEs and refreshing
their source fingerprints resolved eight findings. Generating the local roadmap and source
manifests resolved two more. The standalone command still exits with an error. All 73
remaining findings match the starting set. The unrelated missing entries and stale fingerprints
need a review of their respective modules before anyone updates them. Full generation after
integrating upstream also updated the two documentation health reports. Linking all three
new plans gave 370 unlinked pages out of 1,451, rounding to 25%. The score stayed at 86.
