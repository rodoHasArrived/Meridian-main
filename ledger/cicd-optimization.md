# CI/CD architecture and optimization ledger

Three sections: timing baseline (one entry per run), recommendations (by finding ID), run log
(newest first, older entries compressed). Week of month: days 1–7 are week 1, 8–14 week 2, and so on.

## Timing baseline

### 2026-12-24 run 3 (Dec 25 05:40Z) · main 9f501e3da25f4f4d4d665ffff365c6221c44af4a · week 4

- UTC [Dec 11 05:41, Dec 25 05:32], 84 four-hour partitions, 23,002 runs. Jobs read for completed Meridian
  CI runs since Dec 22 and every workflow since Dec 24 05:40Z (4,561 runs, 9,081 jobs). Runs still open are
  missing, so the last hours read low. The window overlaps the entry below; not a new comparison.
- Attempt-one full green PRs. Since Dec 22 n=305: both gates median 2,525s, p90 12,549, max 18,701.
  Last 24 h n=106: 6,171s, p90 15,525. Lanes (24 h, median/max): .NET 1,180/1,452, browser 898/1,192,
  docs/workflows 732/995, integration 1,036/1,463, quality 3/5. Runner 3,910s per run.
  Waits for a runner: lanes 2,238 to 2,401s median; quality-gate 1,840 median, 5,749 p90.
  Push n=10: both 2,814s. .NET last 45/106, integration 26, browser 19.
- 24 h total 23,556 runner-min (not billed): Meridian CI 54%, CodeQL 17, Windows build 10, pipeline
  benchmark 5.4, demo smoke 3.6, golden path 3.2. About 20 jobs running all day from 14Z.
- **35% of Meridian CI time (4,499 of 12,697 min) was on cancelled runs**, up from 14%. 170 PR runs were
  superseded, median 87 to 103 min after creation: 99 by a commit, 66 by a merge.
- 97 failed lane jobs in 71 failed runs: 24 one flaky test (CompositeSinkOutageTests.ParquetOutage..., fixed by
  e9abbc721), 16 stale generated files, 29 two dashboard governance findings that were on main 14:34Z (14
  browser, 15 .NET). 23 of 71 runs failed more than one lane.

### 2026-12-24 run 2 (Dec 25 01:20Z) · main a6823f5406b925bd2868a5072007fba32c7df6e6 · week 4

- UTC [Dec 11 01:20, Dec 25 01:20), 84 four-hour partitions (one reached the cap at 1,144, re-read hourly),
  22,391 runs listed. Jobs read for all completed Meridian CI runs since Dec 22 and every workflow on Dec 24.
- Attempt-one full green Meridian CI since Dec 22. PR n=289: both gates median 2,303s, p90 11,561, max
  17,302; .NET 1,153 (max 1,489), browser 884 (1,277), docs/workflows 745 (1,004), integration 1,010
  (1,330), quality 3. .NET last 144/289, integration 73, browser 43. Job created to started: 443 to 505s
  median, p90 ~4,700. Runner 3,793s per run. Push n=52: both gates 2,078s, .NET 1,128, integration 948.
- **Hosted concurrency is capped at 20 jobs.** Dec 24 01:20Z to Dec 25 01:20Z used ~23,800 runner-min
  (3,225 jobs) and averaged 19 to 20 running in 05-10Z and from 14Z on. Share: Meridian CI 59%, CodeQL 15,
  Windows build 8.5, pipeline benchmark 5, golden path 3, demo smoke 3. Raw execution, not billed.
- PR Meridian CI since Dec 22: 27,300 runner-min, 3,800 on cancelled runs (14%). Count only jobs with a
  runner and steps: a job cancelled while queued reports its wait as execution.
- Versus the entry below (both gates 1,788s): same window start and lane times within 2%. The rise is
  queueing from the Dec 24 afternoon, not slower lanes.
- Lane steps, six runs of Dec 24 (artifact steps.tsv): .NET tests 698s incl. ~145 build, web build 218,
  assets 78, format 49; browser tests 672, bundle 63, strict typecheck 58; docs generation 233 (faster since
  4115a2058); script tests 354 (test_production_recovery alone 365 to 413s).

### 2026-12-23 and 24 (13:40Z) · main 198c2c43 and ba8e244a · week 4 (compressed)

- Attempt-one full green PRs since Dec 22 to Dec 24 13:40Z, n=244: both gates median 1,788s, p90 6,616;
  .NET 1,135, browser 878, docs/workflows 750, integration 1,000; runner 3,772s per run. Since Dec 16
  n=378: both 1,512s, .NET 1,104, browser 832, docs/workflows 732, integration 964, runner 3,647s.
  Quality-gate wait p90 1,606s. Cancelled share 14.3% (14 days), 5.5% (Dec 22 to 24 13:40Z).
- Since #4701: .NET artifact 33.5 to 18.4 MB. Secret Scan PR job 83s, checkout 75 of it.

### 2026-12-15 · main dcd0e9d0 · week 3 (compressed)

- UTC Dec 2-16, 1,463 PR runs. Full green n=683: both gates median 2,645s (p95 13,776), .NET 988,
  browser 702, docs/workflows 692, integration 881. 60,892 runner-min, 11,790 on cancelled runs.
  Gates 4,619s median with >=10 concurrent PR jobs against 2,255s below (association only).

### 2026-12-12 · main 8bd80e52 · week 2 (compressed)

- Nov 28–Dec 12, 14,884 runs. Meridian CI PR 497 success / 206 failed / 296 cancelled. First failed
  step median 19.8 min. PR cancellations 6,299 runner-min (14.6%). Since #4053 (n=119): both gates
  median 1,145s, max 13,973; .NET 942s, browser 693, docs/workflows 630, integration 877; runner
  3,165s. Main pushes n=39 both gates 1,063s. Example 48942226624.
- PostgreSQL Schema Control 401 PR successes: checkout median 73s, job 141s.

### 2026-12-06 · main 9bf98fce and e340704d · week 1 (compressed)

- Nov 22–Dec 6, 1,065 Meridian CI runs. Current job shape PR n=192: .NET median 16.2 min, browser
  9.8, docs/workflows 13.0, integration 19.2; quality-gate 25.2, all checks 27.7 (max 99.2).
  Integration last in 48%. Runner 59.1 min per full run. Cancelled 2,131 runner-min (12.7%).
  Creation to first job p90 19.7 min. Classic required-check settings unreadable (403).
- Nightly Secret Scan red 14/14 (10-min timeout from 11-27). Local full scan: `-m` 37m24s,
  two-pass replacement 10m16s.

## Recommendations

#### 2026-12-24 run 3 status updates (newest)

Draft [#4849](https://github.com/rodoHasArrived/Meridian-main/pull/4849), 157e1720b4, holds 026. Governance review required. (The docs file uses 021 for another item.)

- **cicd-optimization-026** New, implemented in the draft. verify-browser reported governance, build tsc and
  Vite after the tests: 14 of its 17 failures in 24 h, median 848s into the lane, for a 5s scan. #4818 had
  removed the .NET lane's earlier copy. Now before the tests and overlapped with lint and strict typecheck
  (local 229s serial, 105s together, peak 6.8 GB). Expected (estimate): failure ~12 min sooner, green job ~70s
  shorter. First hosted run (51736852436): 90s against a 163s median (n=29). Measure 30: median under 110s.
- **cicd-optimization-027** Rejected after trial. Splitting test_production_recovery into two processes saved 26s and 0s
  in two paired local suite runs, not the estimated 45s: CPU-bound. Baseline step median is 340s (n=44); the
  373s first sampled was a slow run. Next lever: each recovery-script start compiles C# (Add-Type).
- **cicd-optimization-028** New, owner decision. 77 lanes (968 min in 24 h) started after another lane of the
  same run had failed; 19 of them failed too. Stopping them saves runners but hides a second failure from
  25% of those lanes until the next push. Not recommended while queues are long.
- **cicd-optimization-029** New, owner decision, paid. The queue is a plan limit: 20 jobs is the documented Free
  cap, Pro is 40. ubuntu-slim shares the same model, so moving small jobs there is not shown to help.
- **cicd-optimization-016** Evidence now complete, owner decision. 14 days of PR benchmark runs: 789 passed, 16
  failed, all restore or build failures; no budget breach. 1,277 runner-min in 24 h. Nightly on main also
  runs. Recommend dropping the PR trigger, or limiting it to the pipeline code. #4741 edits the same file.
- **008, 023, 024, 025** #4818 merged Dec 25 03:02Z. No completed run after it yet, so 023 and 024 are unmeasured.
  025 still needs the owner's benchmark dispatch.
- **014** #4796 (merged Dec 25 05:10Z) adds the exact exception. Nightly Dec 25 02:15Z was red before it.
  Check the Dec 26 nightly.
- **003** Worse: quality-gate waits 1,840s median. **004** Worse: 35%. **015, 018, 021, 022, ci-health-031** open.
  #4596 still open.

#### 2026-12-24 run 2 status updates (newest)

[#4818](https://github.com/rodoHasArrived/Meridian-main/pull/4818) (fb90c49a7f, merged Dec 25 03:02Z as 7d7d2374db before any hosted check ran) holds 008, 023, 024, 025.
"In the draft" below means implemented on main, awaiting measurement.

- **cicd-optimization-023** New, implemented in the draft. ensure-workstation-assets.py ran governance and tsc
  only to embed the bundle: 46 to 81 of 51 to 91s in six hosted runs, repeated in verify-browser. Now
  `build:bundle`; 224 files byte-identical. Expected ~65s per .NET lane and Demo Smoke run (estimate).
  Measure 30: "Prepare workstation assets" under 15s. First hosted run: 9s (51704487590).
- **cicd-optimization-024** New, implemented in the draft. Storage integration process (a6eb1b0085, merged Dec 24
  07:21Z) misses its own acceptance rule: test step median 517s (n=69, before) to 567s (n=70, with it),
  slower at every decile, 6.5% slower relative to the same runs' .NET lane. Reverted. slow-tests: do not re-add.
  First hosted run after: passed, remainder 588s, tax-lot 429s. One run, not faster; measure 30.
- **cicd-optimization-008** Implemented in the draft. Empty docs/workflow output is `missing` and fails. Executable
  gate test added.
- **cicd-optimization-025** New, measured, needs the owner. Browser batches run serially with two workers; ~40% CPU
  idle. Two batches at once: 30 to 32s against 47 to 51s on 1/16 of the roster,
  same 645 tests (local, 4 vCPU).
  Full roster, one local pair: 549s against 822s (-33%), 10,730 passed in both, same identity digest.
  The draft adds the option (default 1) and benchmark subject `vitest-overlap`. Docs require five hosted
  pairs, and this task may not dispatch. Owner: dispatch CI Concurrency Benchmark, then set
  DASHBOARD_VITEST_PARALLEL_BATCHES=2. Worth ~3 to 4 min per browser job, ~230 jobs a day at Dec 24 volume.
- **cicd-optimization-020, -017** Merged in #4742 (Dec 24 15:27Z). Early evidence to Dec 25 01:20Z: PR scan job 83
  to 28s (n=111), push 79 to 23s (n=9), 0 failures. Verified for time; the summary commit counts were not read.
- **cicd-optimization-019** Verified: IB smoke PR cache-save step 1s median, max 8 (n=8).
- **cicd-optimization-013** Verified: repair job 69 to 21s (n=11), publisher 72 to 20s (n=10). One run generated (170s).
- **cicd-optimization-012** Merged; the next weekly run is Dec 28.
- **Next candidates:** split or speed up test_production_recovery (365s floor under a 323s four-way
  average); a non-strict tsc remains in the browser bundle step beside the strict one (~50s, prove it
  redundant first); .NET web build and test build are two MSBuild passes but overlap little.
- **003** (tail median 124s, p90 3,304), **004** (14%), **014** (secret findings red Dec 23 and 24; Dec 22 was a test failure), **015, 016, 018, 021,
  022, ci-health-031** still open. #4596 still open.

#### 2026-12-24 status updates (compressed)

- **020** Secret Scan skipped commits (30-commit API page, first parents only); fixed in #4742 with an exact commit
  count check. 44 of 594 merged PRs had unread commits; replay found nothing. Verified for time, see above.
- **021** Open, security owner: the complete scan ignores a truncated git log and lacks --text, so a
  .gitattributes -diff entry or NUL byte hides content. Measure time and false positives first.
- **022** Open, owner: the offline provider certification repeat adds 58s to verify-dotnet. Independent evidence.

#### 2026-12-23 status updates (take precedence over earlier entries)

IDs 006 to 010 are also used, with other meanings, in docs/engineering/ci-cd-optimization.md by the
daily workflows routine (008 named .NET failures, 009 sparse detection, 010 named browser failures).
New findings therefore start at 011. Search both places before numbering.

- **011** (single-copy lane artifacts), **012** (Provider Validation test ownership, root cause of
  ci-health-007) and **013** (repair history on demand) merged in #4701, Dec 24.
- **cicd-optimization-014** New, owner decision. Nightly Secret Scan red Dec 23 and 24 (51226147730,
  51489720076): 14 then 18 findings, all generic-api-key on line 48 of
  docs/engineering/open-source-acquisition-2026-12-20/acquisition-register.csv. The matched text is
  prose ("credential logs.,LGPL-3.0-or-later"), a false positive. Each merge touching the file adds
  one. Needs exact .gitleaksignore fingerprints or rewording. Not changed here: scanner exceptions
  are the owner's. Until then a real leak would be hidden in a red run.
- **cicd-optimization-015** New, owner decision. IB API Official Runtime (weekly) waits 24 h for a
  self-hosted Windows runner that never picks it up, then is cancelled (49221197758, 50736194212).
  Register the runner or drop the schedule.
- **cicd-optimization-016** New, open. Pipeline benchmark runs on most ready PRs (~640s each) because
  its paths include all of src/Meridian.Contracts and src/Meridian.Domain. Narrowing drops coverage,
  so measure which of those changes ever moved a budget first. Owner review.
- **cicd-optimization-007** Verified. Last startup_failure Dec 14 21:31Z, minutes after #4315.
- **ci-health-016** Verified improvement in reliability. #4405 merged Dec 16 14:42Z; the next seven
  nightly collections all passed (61 to 1,835 runs collected). Not yet tested above 2,000 runs a day.
- **cicd-optimization-003** Still open (p90 1,606s). **004** Still open (14.3%). **ci-health-031**
  Still open, 284 pending main runs superseded.
- Owner-held credentials still fail their schedules: release signing (50760560759), generated-repair
  App (50741682285), screenshot PR token (49254636166, 49268178926).
- #4596 (integration coverage stored twice, 70.7 to 36 MB) is open from the workflows routine.
  It and -011 do not touch the same files except docs.

#### 2026-12-23 run 2 status updates

- **cicd-optimization-018** New, owner decision. 16 PRs merged Dec 11–23 with verify-desktop failed on
  the merged head: #4083 #4131 #4132 #4134 #4139 #4141 #4143 #4146 #4158 #4159 #4414 #4437 #4456 #4461
  #4518 #4610. In 13 the run finished after the merge; in 3 (#4456 #4518 #4610) it was already red.
  Whether each PR caused its failure was not checked. #4437 introduced the ObligationAgenda page, and
  the Dec 19 and 20 main nightlies (50437035314, 50575215890) failed on it. The check is path-filtered
  and skips drafts, so requiring it as is would leave other PRs pending. Options: an always-reporting
  aggregator made required, or a rule to wait for it before merging WPF PRs.
- **For flaky-fix / ci-health** (not edited): nightly verify-full failed one test each on Dec 20
  (StrategyDesignServiceTests.Scenario_MultiSymbolRebalance_DesignerTemplateValidatesAndRunsGeneratedQuantScript,
  50569184153) and Dec 22 (WorkerSandboxTests.LinuxSandbox_DeniesHostFilesAndNetworkEvenWithCompilerGuardOff,
  "Script worker exited before returning a result", 50952132018); other nights passed. Cause unknown.
- **cicd-optimization-014, 015, 016, 003, 004, 008, ci-health-031** Still open, unchanged.

#### 2026-12-15 status updates (compressed)

- **cicd-optimization-006** Verified: PR checkout 73s (401) to 11.5s (34) after #4167.
- **ci-health-016** #4405 reuses terminal listings; **007** #4315 removed blocked triggers. Both verified.

#### 2026-12-12 status updates (compressed)

- **cicd-optimization-002** Verified (#3947): integration 1,134s (206) to 855s (249).
  **005 / ci-health-014** Verified timeout recovery. **001** Superseded by #4051 no-build C# analysis.

- **ci-health-016** — Batch retry verification in the CI metrics collector. ci-metrics.yml. First
  raised by ci-health; implemented via PR #3933 (merged). Status: implemented on main, awaiting
  measurement (compare daily GET counts normalized for volume). Last reviewed 2026-12-06.
- **cicd-optimization-001** — Benchmark C# CodeQL instrumented build and analysis at a fixed SHA.
  codeql.yml. Evidence: run 47224208614 (19m10 build + 14m53 analysis). Expected saving unknown.
  First raised 2026-12-05; last reviewed 2026-12-06. Status: open, owner review required for any
  security-validation change. Not a required merge-gate path today.
- **cicd-optimization-002** — Third concurrent integration lane on its own database. First raised
  2026-12-06. Verified improvement (#3947, e340704d): integration median 1,134s (206 PRs) to 855s
  (249 PRs), no isolation regression. Shared with Production Certification.
- **cicd-optimization-005** — Nightly full-history secret scan in three passes (remerge; octopus `-m`;
  first-parent `--no-renames`), 60-min timeout. First raised 2026-12-06. Verified timeout recovery
  (#3957, d8808b9673). Findings triage is the owner's; see 014. Related: ci-health-014.
- **cicd-optimization-003** — Investigate quality-gate runner-acquisition tail. meridian-ci.yml
  quality-gate. Evidence: PR p90 13.8 min, max 37.3 min between last lane end and gate start.
  Expected: p90 all-checks tail reduction under contention only. First raised 2026-12-06. Status:
  open; no change selected (any fold-in of the aggregator into a lane changes required-check
  semantics → owner approval).
- **cicd-optimization-004** — Reduce superseded PR work from rapid agent pushes. meridian-ci.yml
  concurrency is already correct (cancel-in-progress for PRs). Evidence: 12.7% of current-shape PR
  runner time spent on cancelled runs. Remedy is push cadence (agent workflow guidance), not
  workflow change. First raised 2026-12-06. Status: open, advisory.
- **ci-health-014** — Nightly Secret Scan timeout. Addressed by cicd-optimization-005 (#3957 merged;
  awaiting nightly evidence). Last reviewed 2026-12-06.
- **ci-health-031** — Superseded main verification across merge bursts. Still open; no push runs
  cancelled in the current shape. Last reviewed 2026-12-06.
- Leave unchanged: four-lane quality-gate, integration-gate change classification, NuGet cache
  key (exact hits), docs/workflows shared job.

## Run log

### 2026-12-24 run 3 · week 4 · time to failure and script-test balance (manual firing)

Draft [#4849](https://github.com/rodoHasArrived/Meridian-main/pull/4849): 026 (027 tried and dropped). Examined meridian-ci (all lanes, failures by step), codeql, pipeline-benchmark,
maintained generation, docs automation. Compared the entries below; ci-health, slow-tests, flaky-fix,
generated-repair read; dev-pace.md absent. Validation: verify-workflows lane exit 0
(3,686 tests, script step 223s locally), browser lane 1/16 exit 0, a deliberate type error failed it in 106s with
both findings annotated and no tests started; regen converged. Not run: full browser roster, .NET, docs lane,
PostgreSQL. Hosted: all lanes and both gates passed on
d42bd35e7d; 027 was then reverted. Lesson: take a baseline from many runs, and A/B a split before publishing.
An independent automated review found two defects before publication (non-atomic contract writes under overlap;
`ci-failures` misreading overlapped failures); both fixed. Rejected: dropping the non-strict tsc (not provably
redundant), ubuntu-slim, more than two parts, changing the recovery script. PowerShell 7.6.1 from its GitHub
release runs the recovery tests here. Next run: measure 023, 024, 026, 012 (Dec 28), 014.

### 2026-12-24 run 2 · week 4 · lane step costs and hosted capacity (manual firing)

Draft [#4818](https://github.com/rodoHasArrived/Meridian-main/pull/4818): 023, 024, 008, 025. Examined meridian-ci and its four lanes, the
integration action, demo-smoke, codeql, ci-concurrency-benchmark, plus job costs of all others.
Compared Dec 5 to 24 entries; ci-health, slow-tests, flaky-fix, generated-repair read; dev-pace.md absent.
Validation: byte comparison of both bundles, 144 related script tests (140 passed; 4 need pwsh),
13 node tests, actionlint, hygiene, regen converged. Rejected: preparing assets beside the restore in
ci.sh (removing tsc gets most of it without job control). Not run: full local lanes, PostgreSQL suites.
Hosted run 51704487590: browser and integration passed. .NET failed on CompositeSinkOutageTests, a
main defect fixed by #4785. Docs/workflows failed on this task's own test: TemporaryDirectory without
ignore_cleanup_errors=True (fixed on main in 854e804044). Lesson: run the whole script suite before pushing.
Main failures since Dec 22 (17 of 69 finished pushes) are mostly merge skew and flaky tests; for flaky-fix:
CompositeSinkOutageTests.ParquetOutageAcrossCommitTruncationAndRestart (51672085551, two PRs),
MarginStressRunStoreConcurrencyTests (three pushes), EventPipelineTracePropagationTests (51646536949).
Next run: week 5 or week 1; measure 023 and 024 if merged, then 012.

### 2026-12-24 · week 4 · secret-scan completeness (compressed)

#4742: 020, 017, 019, merged. Replay over 594 PRs. Gotcha: the post-merge git hook starts its own regen.

### 2026-12-23 runs 1 and 2 · week 4 · artifacts, repair, release, advisory (compressed)

#4701: 011, 012, 013, merged. Run 2 raised 017, 018, 019. Actions cache API returns 403, eviction unmeasured.
Without pwsh, test_agent_toolchain_install and test_git_hooks fail 38 assertions in this container.

### 2026-12-15 · week 3 (compressed)

ci-health-016 follow-up #4405, merged Dec 16. Synthetic replay 308 to 208 GETs with identical output.

### 2026-12-12 · draft #4167 follow-up (compressed)

006: depth two missed an event base older than the merge parent (49018011972); an absent base now
triggers an exact-SHA fetch and invalid input fails closed. Final Meridian CI 49019465097 and schema
49019465112 passed; merged Dec 12. A schema-control test race (fake verifier published readiness
before flushing its log) was fixed there too; it was logged as 008 before that ID was reused.

### 2026-12-12 · week 2 · runner usage, triggers and queueing (compressed)

Reviewed 35 workflows. Selected 006 (schema checkout depth), draft #4167, merged. Rejected extra
shards and cross-job binary reuse under runner contention.

### 2026-12-06 run 2 · security override (compressed)

005 implemented in #3957, merged. Rejected first-parent only (2.2x slower) and `-m` with a longer
timeout (37 min, 1,604 findings).

### 2026-12-06 · week 1 · merge-gate critical path (compressed)

002 implemented in #3947, merged and verified. Local old flow 758 s against 441 s + 18 s builds.

### 2026-12-05 · week 1 (compressed)

First run. Focus: measurement and gate evidence. Implemented ci-health-016 (PR #3933, merged).
Raised cicd-optimization-001. Sharding deferred pending matched benchmarks; cache-key retune rejected
(exact hits). Full local four-lane gate not run.
