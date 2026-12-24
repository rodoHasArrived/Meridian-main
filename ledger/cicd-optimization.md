# CI/CD architecture and optimization ledger

Three sections: timing baseline (one entry per run), recommendations (by finding ID), run log
(newest first, older entries compressed). Week of month: days 1–7 are week 1, 8–14 week 2, and so on.

## Timing baseline

### 2026-12-24 (13:40Z) · main ba8e244aa3ee2b969318a77e806ec8cd06fe0303 · week 4, security override

- UTC [Dec 10 13:40, Dec 24 13:40), 84 four-hour partitions (largest 956), 21,115 runs listed. Jobs read
  for all completed Meridian CI runs since Dec 22, all IB smoke runs, 60 CI runs per event, 15 per other
  workflow/event. Window overlaps the entry below; treat as a refresh, not a new comparison.
- Attempt-one full green Meridian CI since Dec 22. PR n=244: both gates median 1,788s, p90 6,616, max
  12,359; .NET 1,135 (max 1,489), browser 878 (1,277), docs/workflows 750 (1,004), integration 1,000
  (1,330), quality 3. .NET last 133/244, integration 57. Job created to started, which includes no
  dependency wait for lanes: 252 to 305s. Runner 3,772s per run. Push n=49: both gates 2,073s (max 5,940).
- Runner-min since Dec 22: PR 19,625 (1,087 on cancelled runs, 5.5%), push 3,828. Not billed minutes.
- .NET lane step by day Dec 22/23/24: 1,024/999/1,020s; browser 815/862/876; integration 910/942/963.
- Secret Scan (n=60 each): PR job 83s, checkout 75, gitleaks 3; push 79/72/3.
- Since #4701: .NET artifact 33.5 to 18.4 MB (n=40/35), browser 5.2 to 4.6; integrations 72.2 to 88.1.

### 2026-12-23 · main 198c2c43c95aa28df959f31244243d96c0426ea3 · week 4

- UTC [Dec 10 04:40, Dec 24 04:40), 84 four-hour partitions (largest 858), 20,294 runs. Jobs read for
  1,568 completed Meridian CI PR runs (827 success / 276 failure / 465 cancelled), 214 non-cancelled
  push runs, and up to 40 random runs of each other workflow and event.
- Attempt-one full green PRs, whole window n=786: both gates median 2,497s, p90 9,506, max 18,454.
  Since Dec 16 n=378: first start 62s (p90 2,144), first lane 901s, both 1,512s (p90 6,327,
  max 12,359), runner 3,647s. .NET median 1,104s (max 1,489), browser 832 (1,277), docs/workflows
  732 (1,004), integration 964 (1,330), quality 3. .NET last 215/378, integration 86.
  Push since Dec 16 n=100 both 1,708s. First failed step median 1,927s (266 PR failures).
- Last lane to quality-gate start since Dec 16: median 17s, p90 1,606s, max 6,482s.
- Runner-min: Meridian CI PR 72,036, of which 10,335 on cancelled runs (14.3%); push 12,190
  (non-cancelled). Sample-scaled: CodeQL PR ~24,000, Windows build PR ~11,000, pipeline benchmark PR
  ~8,100, golden path ~5,100, demo smoke ~4,300. Raw execution, not billed minutes.
- Artifacts Dec 13–24: 13,900 of 31,006 listed. .NET 1,262 x 28.9 MB (36.5 GB), integrations 80.4 GB,
  docs 7.5 GB, PR screenshots 7.5 GB, browser 5.3 GB.
- Versus Dec 15 (both gates 2,645s, n=683): the window median is lower mainly because contention fell
  after Dec 15. .NET lane median rose 988 to 1,104s. No causal claim.

### 2026-12-23 run 2 (Dec 24 05:36Z) · main babd9b521b46d4ef5a722d1312769f7fc3799ce8 · week 4

- Gate baseline not repeated: the entry above is under an hour older. This run measured advisory and
  release workflows, created Dec 10–24 UTC. Job medians use 25 random first-attempt successes each.
- Job median s (successful PR runs): Windows Desktop Build 879 (634), pipeline benchmark 678 (718),
  golden path harness 358 (728), demo smoke 354 (697), PR screenshots 238 (624), schema control 83
  (617), roadmap docs 21 (698). Scheduled: documentation evidence 366 (n=2), installer skipped 2/2.
- Secret Scan checkout: PR median 69.5s (n=60, p90 102), push 71s (n=40), job 77s. CodeQL's blobless
  history checkout: 15s (n=120, p90 19). Raw execution, not billed minutes.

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

### 2026-12-05 · main 34cd3074 (compressed)

Window 11-21..12-05; 1,025 runs; 7 full PR successes: first lane 9.45, quality-gate 16.22, latest
gate 17.37 min; 56.47 runner-min; integration last 4/7. CodeQL C# median 29.05 min (5 heads).
NuGet cache exact hits 7/7 (~1.24 GB, 21 s).

## Recommendations

#### 2026-12-24 status updates (newest)

- **cicd-optimization-020** New, security validation defect. Secret Scan passed without reading every
  commit. The gitleaks action takes one 30-commit API page and scans first^..last with --no-merges
  --first-parent. #4215 was green with "0 commits scanned" (run 49136476740) for 43 new commits.
  Recomputed for 594 PRs merged Dec 10-24: 44 had unread commits, 578 of 2,230 (28 of the 44 had <=30
  commits). 15 of 24 sampled green main push scans read 0. Fix: scan-commit-secrets.py --base/--head over
  every non-merge commit, with --text. Replay over all 594: 0 findings, 0 errors.
  Draft [#4742](https://github.com/rodoHasArrived/Meridian-main/pull/4742), 484a5e5815. Security owner review.
  Gitleaks ignores git's exit code; the range scan now requires git log exit 0 and an exact commit count.
  Measure 30 PR and 30 push scans: summary commit count above 0 for merge pushes, no git stderr failures.
- **cicd-optimization-017** Implemented in the same draft (blob:none on range scans only). Expected ~55s
  per scan, ~22 runner-hours per 14 days (1,459 successful runs, estimate). Not on the Meridian CI path.
- **cicd-optimization-019** Implemented in the same draft. Fresh evidence: 44 of 77 measured PR runs saved,
  79 runner-min in 14 days.
- **cicd-optimization-021** New, open. The complete (nightly, release) scan ignores a truncated git log
  and lacks --text, so a
  .gitattributes -diff entry or NUL byte hides content from it (reproduced with gitleaks 8.25.1). Measure
  time and false positives over all history first. Security owner review.
- **cicd-optimization-022** New, open. "Repeat and reproduce offline provider certification" adds 58s
  (n=244) to verify-dotnet, the usual last job. It is independent evidence; owner decides whether it must
  run on every PR. Not a removal proposal.
- **cicd-optimization-011** Verified: .NET artifact 33.5 to 18.4 MB. **013** Early evidence: repair checkout
  71.5s (n=40) to 13s (n=4), job 79.5 to 20s; no generating run seen since the merge. **012** Merged Dec 24,
  awaiting the Dec 28 and Jan 4 Monday runs.
- **cicd-optimization-014** Still open; nightly 51489720076 red. More urgent while 021 is open.
- **003, 004, 008, 015, 016, 018, ci-health-031** Still open, not re-measured except above. #4596 open;
  its case is stronger now that the integration artifact is 88 MB.

#### 2026-12-23 status updates (take precedence over earlier entries)

IDs 006 to 010 are also used, with other meanings, in docs/engineering/ci-cd-optimization.md by the
daily workflows routine (008 named .NET failures, 009 sparse detection, 010 named browser failures).
New findings therefore start at 011. Search both places before numbering.

- **cicd-optimization-011** New. verify-dotnet and verify-browser uploaded each result twice
  (15.5 of 33.7 MB and 0.6 of 5.1 MB, run 51503806742). Merge steps now stage only the lane summary.
  Expected ~16 MB less per full run, no critical-path change. Draft [#4701](https://github.com/rodoHasArrived/Meridian-main/pull/4701). Measure 30 artifacts.
- **cicd-optimization-012** New, root cause of ci-health-007. Provider Validation failed every weekly
  run (49226787515, 50741862358). Parquet suites moved to Meridian.Storage.Tests (0 tests matched);
  two TradeStation scenarios belong to PaperSessionReplayTests. Owning projects now run, and a static
  ownership test fails on the PR that moves a suite. Draft [#4701](https://github.com/rodoHasArrived/Meridian-main/pull/4701). Measure the next two Monday runs.
- **cicd-optimization-013** New. Generated Repair and its publisher downloaded 2.2 GB of history
  before an API-only decision: checkout median 68s and 70s (n=40 each), 4 of 40 repairs generated.
  Expected ~8 runner-hours per 14 days (estimate). A generating run may be slightly slower (135s
  against 113s off-Actions). Draft [#4701](https://github.com/rodoHasArrived/Meridian-main/pull/4701). Measure 30 runs and every generating run.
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
- **cicd-optimization-008** (gate accepts empty docs/workflow outputs) Still open on main, same shell
  fallback in quality-gate. No hosted false green seen. Owner review.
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

- **cicd-optimization-017** New, ready to implement after #4701 closes. ci.yml Secret Scan downloads
  2.2 GB of history to scan one event's commits. Add below its `fetch-depth: 0`:
  `filter: ${{ (github.event_name == 'pull_request' || (github.event_name == 'push' && github.ref == 'refs/heads/main')) && !inputs.release-evidence && 'blob:none' || '' }}`
  Expected ~54s per run, about 20 runner-hours per 14 days (1,430 completed runs, estimate); no gate
  critical-path change. Local proof: `git log -p -U0` in the action's shape was byte-identical to a
  full clone with empty stderr for 5 real PRs and a 20-merge range. The 20-merge range took 14s.
  Constraints: (a) never filter schedule, merge_group, tag or release-evidence scans. The remerge pass
  differed and wrote "not our ref" errors. (b) Keep workflow_dispatch full: the action scans all
  history there. (c) gitleaks fails on any stderr and auto-gc writes there, so it relies on
  actions/checkout setting gc.auto=0. Pin (a) to (c) in a test. 50 existing contract tests and hygiene
  passed with the patch; gitleaks itself was not run. Security owner review.
- **cicd-optimization-018** New, owner decision. 16 PRs merged Dec 11–23 with verify-desktop failed on
  the merged head: #4083 #4131 #4132 #4134 #4139 #4141 #4143 #4146 #4158 #4159 #4414 #4437 #4456 #4461
  #4518 #4610. In 13 the run finished after the merge; in 3 (#4456 #4518 #4610) it was already red.
  Whether each PR caused its failure was not checked. #4437 introduced the ObligationAgenda page, and
  the Dec 19 and 20 main nightlies (50437035314, 50575215890) failed on it. The check is path-filtered
  and skips drafts, so requiring it as is would leave other PRs pending. Options: an always-reporting
  aggregator made required, or a rule to wait for it before merging WPF PRs.
- **cicd-optimization-019** New, small. ibapi-smoke.yml saves a ~1 GB PR-scoped NuGet cache no other
  branch can read: 43 of 64 successful PR runs, 78.5 min in 14 days. Use the
  `save-cache: ${{ github.event_name != 'pull_request' }}` input as windows-desktop-build.yml does.
  Bundle with 017.
- **cicd-optimization-011** First hosted evidence: .NET artifact 18.3 MB on #4701 (51516540907)
  against 33.7 MB. One run. **012, 013** unchanged, draft #4701 open. Second read of the 013 diff
  found no revision read ahead of complete_history; a blobless checkout would not replace it, because
  the sandbox clones the local repository and needs every blob.
- **For flaky-fix / ci-health** (not edited): nightly verify-full failed one test each on Dec 20
  (StrategyDesignServiceTests.Scenario_MultiSymbolRebalance_DesignerTemplateValidatesAndRunsGeneratedQuantScript,
  50569184153) and Dec 22 (WorkerSandboxTests.LinuxSandbox_DeniesHostFilesAndNetworkEvenWithCompilerGuardOff,
  "Script worker exited before returning a result", 50952132018); other nights passed. Cause unknown.
- **cicd-optimization-014, 015, 016, 003, 004, 008, ci-health-031** Still open, unchanged.

#### 2026-12-15 status updates (compressed)

- **cicd-optimization-008** New. quality-gate treats an empty docs or workflow output as the combined job
  result. Extracted shell returned 0 with either absent and otherwise green env. No hosted false green.
  Owner review before requiring explicit success for both outputs.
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

### 2026-12-24 · week 4 · secret-scan completeness (manual firing, security override)

Draft [#4742](https://github.com/rodoHasArrived/Meridian-main/pull/4742) at 484a5e5815: 020, 017, 019. Examined ci.yml, ibapi-smoke, meridian-ci,
windows-desktop-build, generated-repair. Compared Dec 23 entries. ci-health, slow-tests, flaky-fix and
generated-repair read; dev-pace.md absent. Validation: replay over 594 PRs, blobless end-to-end runs with real gitleaks, 27 unit tests and four
mutants, verify-docs passed. verify-workflows exit 1: 252 modules passed; the two known container failures
(38 assertions) are identical on unmodified main. Hosted Secret Scan skips drafts, so its first run is when
#4742 is marked ready. .NET, browser and integration lanes not run locally.
Independent automated review found the binary-marked-file gap, fixed before publication; 021 is its
remainder. Gotcha: the post-merge git hook starts its own regen, so a local ff merge takes minutes.
PR review found the truncated-log fail-open; fixed in 484a5e5815. IB smoke cache save step on #4742: 0s.
Next run: week 1 focus, then measure 012, 013, 017, 020.

### 2026-12-23 run 2 · week 4 · advisory and release workflows (manual firing)

No new PR: draft #4701 from the previous run is open, and only one is allowed. Did an independent read
of #4701 and raised 017, 018 and 019. Examined in depth: ci.yml, windows-desktop-build, ibapi-smoke,
generated-repair and publisher, demo smoke, golden path, installer packaging. The Actions cache API
returns 403, so eviction is unmeasured. Hosted #4701 at 8d05a28ae2: verify-dotnet,
integration-gate and verify-docs-workflows passed; verify-browser was still running (05:50Z).
Next run: if #4701 is merged or closed, implement 017 with 019.

### 2026-12-23 · week 4 · artifacts, generated outputs, local-to-hosted and release

Draft [#4701](https://github.com/rodoHasArrived/Meridian-main/pull/4701) at 8d05a28ae2. Selected 011, 012 and 013. Examined in depth: meridian-ci, generated-repair and
publisher, provider-validation, nightly ci, release-readiness, ibapi-runtime, pipeline-benchmark.
Compared Dec 5, 6, 12 and 15 entries; ci-health, slow-tests, flaky-fix, generated-repair read;
dev-pace.md absent. Validation: real Release builds, the two failing Wave 1 filters now pass 97/97 and
47/47 with complete receipts; repair history path run against the real remote; script suite (before merging main) passed
except test_agent_toolchain_install and test_git_hooks, which fail the same 38 assertions on
unmodified main in this container; actionlint and hygiene clean. A first version of 013 downloaded
history twice, found only against the real remote and now covered by a test. Hosted: queued when this was written.
Not run: verify-dotnet and verify-browser lanes, Provider Validation itself (no dispatch allowed).
Deferred: 003, 004, 008, 014, 015, 016, ci-health-031.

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
