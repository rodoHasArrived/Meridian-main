# CI/CD architecture and optimization ledger

Three sections: timing baseline (one entry per run), recommendations (by finding ID), run log
(newest first, older entries compressed). Week of month: days 1–7 are week 1, 8–14 week 2, and so on.

## Timing baseline

### 2027-01-01 · #5135 hosted follow-up · n=1 each, UTC, seconds, attempt 1
PR fc853699f4 on 5e0aac67a3, 53127337766 10:44:13–11:08:35. Both gates 1,461 vs 1,519 baseline median.
.NET/browser/docs/integration/quality 1453/1205/646/1357/3, job creation to start median 1, 77.73 raw runner-min.
Main a4a112350bef9ae0bb7c0767342d048ecc3624f4, 53130001177 11:09:31–11:56:43. Both gates 2,831.
1663/1058/879/946/5, job wait median 2, 75.85 runner-min. First job started 1,148s after workflow creation
behind a prior push. No speed claim. Failed 53119470361 excluded from successful durations.

### 2027-01-01 · main c9704a692ae25d0f38dfcc165cdb61cf396a5239 · week 1
UTC Dec 18 09 to Jan 1 09, 18,437 runs, 85 partitions max 972. 864 runs / 2,327 jobs sampled.
Dec 28 07 onward Meridian CI completed PR n=264 latest attempts 16,425 raw runner-min, 975 cancelled.
Full green first attempts n=166 median/max seconds both 1,519/8,023 vs Dec 27 1,450/21,217 (different queues),
quality elapsed 1,516.5/8,023. .NET 1,355/1,904, browser 937/1,266, docs 652/855, integration 1,032.5/1,430,
quality 3/11. Job creation to start medians 7–17, quality tail p95 643. Classic protection 403.

### 2026-12-28 · main 39e1327dca1bd4ca14543db49efd0405b5e23a4a · PR follow-up only
UTC 07:16:31–08:59:09, 52246378365 n=1. Both gates 6,158s vs 1,951s on #4962, different scheduling.
.NET 1,078s, docs/workflows 716, browser 1,178, integration 1,136, quality 3. Job creation to start
4,002–4,920s (four parallel jobs, median 4,298.5s), quality wait 56s. 68.52 raw runner-min. No speed claim.

### 2026-12-27 · main bb3e0b48af3079e156bf5febc229180e8e8eb69b · week 4

UTC Dec 14 05 to Dec 28 05, 23,054 runs, 85 partitions max 972. Sampled 692 runs / 2,396 jobs.
Dec 25 06 onward Meridian CI PR n=280, 14,802 raw runner-min (1,354 cancelled, 9.1%). Full green
attempt-one n=179 both gates median/max 1,450/21,217s, p90 14,152. .NET 1,182/1,646, browser
898/1,214, docs 657/1,060, integration 969/1,359, quality 3/6. Job creation to start 17–21s,
quality tail 9s p90 2,367. Prior Dec 24 run 3 median 2,525s, very different queue mix.
Golden Path latest 100 completed, 64 first-attempt green PRs, gate 576.5/1,774s, pilot 397.5/537,
browser 29/35. Classic protection 403. No manual WPF sample.

PR follow-up only, Dec 28 06:14:45–06:47:16 UTC, n=1, 52237811013. Both gates 1,951s.
.NET 1,457s, docs/workflows 688, browser 781, integration 998, quality 3 after 483s scheduling delay.
65.45 raw runner-min. No Golden Path measurement on a draft.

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

### 2026-12-23–24 (compressed)
Since Dec 22 full green PRs to Dec 24 13:40 n=244 both checks median 1,788s, p90 6,616.
To Dec 25 01:20 n=289 both 2,303s p90 11,561. .NET 1,153, browser 884, docs 745, integration 1,010, quality 3.
PR cancelled share 14%. #4701 .NET artifact 33.5 to 18.4 MB.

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

#### 2027-01-01
- **cicd-optimization-032** Stream integration_evidence.py hashes and Cobertura parsing through EOF.
  30 green logs incl 53017340185 receipt 18.182s median, 24.547 max. Synthetic 46 MB three pairs
  452,948 to 21,188 KiB median peak RSS, 5.945 to 2.692s, same receipt. Expect seconds on integration only.
- **cicd-optimization-033** Require actual passing results in merge-dotnet-shard-summaries.py and match
  Actions SHA/run/attempt. Baseline accepted all 29 dry-run entries without evidence. Reliability only.
  Both raised/reviewed Jan 1, implemented on main via [#5135](https://github.com/rodoHasArrived/Meridian-main/pull/5135)
  2e202dc95e → fc853699f4 → a4a112350b. 032 receipt 13.490s PR, 8.358s push. 033 accepted all 29 on both.
  Human governance review required, not verified. Await 30 matched successes over >=7 days before claiming savings.
- **cicd-optimization-034** Rejected Jan 1. Two-worker ordering replay on those 30 logs saves 0.33s median, map slice 516s later.
- 012 green 52238398046. 030/031 merged incl #4986. 52993761892 ten pilot passes, six files.
  22 Golden PR greens pilot 404.5s, browser 47. Wait for 30 and WPF. 025 five Vitest pairs 53009711347 green,
  decision artifact unreadable, owner review. 014 nightly red 53074498856. 015 cancelled 52232566947.
  003/004 open, cancellation 5.9%. ci-health-031 72 cancelled pushes. Keep 016/018/021/022/028/029 owner-held.

#### 2026-12-27 status updates

- **cicd-optimization-030** New. Golden Path pilot DK1 tests median 19.5s, browser finished >25s
  earlier 62/64. Move both to browser with pwsh required. Estimate 15–20s specialist gain, slight
  runner overhead. No Meridian gate savings. Measure 30 ready PRs over >=7 days, target >=10s net.
- **cicd-optimization-031** New. Synthetic push accepted with WPF skipped. Require known events,
  both filtered suites' passing TRX and four regular nonempty pilot reports. Baseline 52222308482
  ten pilot passes, five files. Verify next manual WPF. Reliability only, no hosted false pass proven.
- 030/031 raised Dec 27. [#4962](https://github.com/rodoHasArrived/Meridian-main/pull/4962) merged ecd781238d Dec 28 06:54:57Z. 030 awaits timing.
- **031 changed Dec 28**. Four nonempty reports passed even with unreadable pilot JSON (local reproduction).
  [Draft #4986](https://github.com/rodoHasArrived/Meridian-main/pull/4986), 7875591012 from 09e27f88d4, checks readiness, report pack, stage rows and matching dashboard JSON/Markdown.
  Human CI governance review required. Unresolved on main. Verify six files on next eligible run. No timing savings claimed.
- 023 verified 8.5s median, 026 #4849 merged Dec 25, contracts through test start 96s (proxy),
  024 integration script 514.5s. Latest 30 full PR logs e.g. 52220555660. No causal comparison.
  #4596, #4741 merged. 012 weekly still pending. 014 green twice then four findings 52208265100,
  owner triage required. 025 dotnet benchmark 52170086409 is not Vitest. 003/004 remain open.
  015/016/018/021/022/028/029 remain owner decisions. 027 stays rejected. Commit 6a5adc778a
  used 028 for browser annotations separately. ci-health-031 still 65 cancelled pushes since Dec 25 06.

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

#### 2026-12-12 and 15 updates (compressed)

006 verified #4167 PR checkout 73 to 11.5s. 007 #4315, ci-health-016 #3933/#4405 verified.
001 CodeQL instrumented-build benchmark superseded by #4051 no-build analysis.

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

### 2027-01-01 · week 1 · merge gate, builds and tests
37 workflows, deep Meridian CI, shared PostgreSQL, certification. Compared Dec 6/27/28. All 33 PR references merged.
.NET last 116/166. 032/033 #5135, 157 local passes 3 pwsh skips. 53119470361 quality green, integration red:
two factor-paydown tests used Jan 1 outside 2026 period. Same on base 53117808247. Synced main #5126 fixture
fix db1e285e7a into work, unchanged five-file PR diff. Hygiene and 37 focused tests passed locally.
53127337766 and main 53130001177 all five jobs green, 2,428 integration passes, zero skipped, 29 roster entries,
3,797 script tests including 18 skips each. Maintenance 53127337797, CI 53129986261, CodeQL 53129986395,
Windows 53129986217 passed after duplicate runs were superseded. No manual reruns. External ready events,
restored draft twice. External merge at 11:09:28 UTC after third ready event, work deleted. Next check TRX counters.

### 2026-12-28 · week 4 · Golden Path evidence follow-up
031 #4986 on work. Fresh Linux pilot 10/10, six files, eight ready stages, real empty filter rejected.
123 focused tests, 59 gate simulations, 22 TRX cases, actionlint and hygiene passed. Windows unexecuted.
Meridian CI 52246378365 attempt 1 all five jobs green, script suite 3,755 passed, 18 skipped. Maintenance
52246378366 green. Golden Path 52246378440, CI, Roadmap Source Docs and CodeQL skipped on draft.
No manual validation dispatch. 030 performance and hosted Golden Path proof remain outstanding.

### 2026-12-27 · week 4 · platform (compressed)
#4962 merged. 52229785803 hygiene failed on temporary directory cleanup. Fixed edad69a49f.
52237811013 green. 3,772 script tests, 18 hosted skips. Golden Path skipped on draft.

### 2026-12-05–24 (compressed)
Dec 23–24 #4701 #4742 #4818 #4849 merged. See 008, 011–013, 017, 019–020, 023–027. Use pwsh and cleanup tolerance.
Dec 15 ci-health-016 #4405 merged Dec 16, synthetic replay 308 to 208 GETs, same output.
Dec 12 006 #4167 merged. Exact-SHA fallback after 49018011972, CI 49019465097 and schema 49019465112 passed.
Dec 6 005 #3957 merged. Rejected first-parent only (2.2x slower) and longer -m (37 min, 1,604 findings).
Dec 6 002 #3947 verified. Local 758s vs 441s plus 18s builds.
Dec 5 ci-health-016 #3933 merged. 001 raised. Sharding and binary reuse deferred, cache retune rejected (exact hits).
