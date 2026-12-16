# CI/CD architecture and optimization ledger

Three sections: timing baseline (one entry per run), recommendations (by finding ID), run log
(newest first, older entries compressed). Week of month: days 1–7 are week 1, 8–14 week 2, and so on.

## Timing baseline

### 2026-12-15 · main dcd0e9d098a67b382ec172cf57ad2509b831b6cd · week 3

- UTC [Dec 2 03:20, Dec 16 03:20), 14 daily REST partitions, 1,463 distinct Meridian CI PR runs
  (706 success, 238 failure, 514 cancelled, 5 unfinished). Exclude unfinished and retries
  (24 runs with attempt >1) from durations. 6,155 assigned jobs, 60,892.5 raw Ubuntu min,
  11,790 on cancelled runs, 10,432.6 on 454 cancellations with later SHA same branch
  by updated_at (supersession proxy). First failed step median 2,150s (230 failures).
- Five green jobs and .NET lane executed n=683. Creation to first job start median 465s,
  first finish 1,296s, quality 2,570s, both 2,645s (nearest-rank p95 13,776s, max 18,605).
  .NET last producer 408, browser 138, docs/workflows 137. Job medians respectively
  988/702/692s, integration 881s. Handoff 199s median, 5,331s p95, quality job 3s.
  Both gates median 4,619s with >=10 concurrent sampled PR jobs at creation (171)
  vs 2,255s below 10 (512). Association only. Example 49702675040. Classic checks 403.
- Metrics schedules 8 green, 5 failed, 1 cancelled. Median successful collection 639s.
  49215068942 API limits, 47751392348 server errors, 49465923585 cancelled after 3,615s.
  All 1,595 unique Dec 13 UTC listings eligible at inspection (six 4h partitions).

### 2026-12-12 · main 8bd80e521734f56b0c79232e10f1cebbbe7aae2b · week 2

- UTC [Nov 28 07:42, Dec 12 07:42), Phoenix Dec 12. 14,884 distinct Actions runs,
  17 retries (latest attempt counters >1). Split capped days into four-hour ranges.
  Job details for 2,566 runs including all 1,319 Meridian CI and 506 PostgreSQL Schema Control.
  Classic protection 403, rules endpoint shows no check list. Both gates below are observed,
  not a claim about every required check. Raw durations exclude skipped and unassigned jobs.
- Meridian CI PR 497 success / 206 failed / 296 cancelled, push 142 / 37 / 139, dispatch
  2 success. First failed step median 19.8 min (198 PR failures with evidence). Attempt-one
  cancellations cost 6,299 PR runner-min (295 runs, 265 started, 14.6% of corresponding total).
  266 had another SHA on same branch by completion (5,578 min, proxy only). All 139 main
  cancellations had zero measured execution. After #4051 push workflows per Meridian CI
  push fell from 1,575/217 to 346/101. Final day 629 runs, 610 assigned jobs, 20 peak,
  3,882 Ubuntu / 398 Windows / 33 Codespaces raw min (latest jobs only, one retry).
- Attempt-one full successful PRs, five current job names and .NET lane executed. Window
  n=455, median quality 29.35 min from creation, both gates 29.95. Since #4053 (Dec 7
  21:11:56Z, n=119) first start 15s, first lane 778s, quality 1,144s, both 1,145s
  (nearest-rank p90 9,973, max 13,973), runner 3,165s. Median .NET 942s, browser 693,
  docs/workflows 630 (before #4053 774.5, n=336), integration 877, quality 3. Quality last
  92/119. Main pushes post #4053 n=39 both gates median 1,063s. Timing cohorts use creation
  cutoffs, not proof every PR used the change. Example 48942226624 quality 811s, both 856s,
  .NET + integration NuGet exact hits ~1,362 MB. Other checks skipped/failed on that head.
- PostgreSQL Schema Control: 401 successful first-attempt PRs, checkout median 73s, p90 96,
  max 220, sum 30,700 of 56,939 job seconds. Median job 141s, first start delay 178s.
  Separate PRs: 39 verification failures, 65 cancelled. Manual failure excluded.
  Example 48942226632 checkout 52 of 110s. No billing or causal queue savings inferred.

### 2026-12-06 (run 2) · main e340704d (#3947 merged 05:37Z) · focus: nightly secret-scan integrity

- Window: nightly `CI` (ci.yml, schedule) 2026-11-23..2026-12-06, 14 runs. Secret Scan red 14/14:
  cancelled at the 10-min timeout 10/10 nights since 11-27 (jobs 10.2–10.3 min; runs 45927446188 ..
  47597412292), failed with findings 4 nights before (3.6–4.7 min, action all-refs mode).
  verify-full green 14/14, median ~25 min (22.6–35.2). No SARIF evidence produced since 11-27.
- Local full-history scan, full clone of main d3e32339 (15,993 commits, 5,415 merges, 4 octopus),
  4 vCPU, gitleaks 8.25.1, repo config: `-m` 37m24s / 16.5 GB / 1,604 findings; first-parent
  22m46s / 10.4 GB / 1,392; remerge 10m12s / 3.1 GB / 79; octopus `-m` 8 s / 63 MB / 0; new
  script end to end 10m16s / 79. Local, not hosted; hosted speed unmeasured.
- Merge-gate baseline unchanged from run 1 below (no new sample; #3947 effect not yet measurable).

### 2026-12-06 · main 9bf98fce1847f3a8dc713b8e278fd40eb70415c4

- Window 2026-11-22 00:00 to 2026-12-06 ~03:30 UTC (14 days). Meridian CI paged by UTC day because
  the API caps a query at 1,000 runs: 1,065 runs (PR 365 success / 118 failure / 407 cancelled / 2
  open; push 90 / 14 / 68 / 1). Jobs read for all 1,065 runs.
- Current job shape (single job per lane, from 2026-11-26 10:20 UTC): 395 runs. Population for
  timing = attempt-one, successful, full (.NET not skipped): 192 PR, 61 push.
  - PR: verify-dotnet med 16.2 min (p90 20.0, max 21.7); verify-browser 9.8; verify-docs-workflows
    13.0; integration-gate 19.2 (p90 24.3, max 27.1). quality-gate end med 25.2 min from creation;
    all required checks done med 27.7 (max 99.2). Integration-gate finished last in 48%.
  - Push: integration-gate 18.4; all done med 24.8 (max 164.2); integration last 57%.
  - December only (PR n=129): integration-gate med 20.0 vs verify-dotnet 16.5; all done 24.8;
    integration last 56%. Push n=45: all done 24.4.
  - Runner minutes per full run med 59.1 (sum of job execution, raw, not billed).
- Queueing (creation to first job start, includes no dependency waits): PR med 0.9 min, p90 19.7,
  max 53.2; push med 0.05, p90 20.0. quality-gate runner wait after its last lane: PR med 0.05
  min, p90 13.8, max 37.3 (runner acquisition, not dependency).
- Cancelled work: whole window 407 cancelled PR runs consumed ~6,250 real runner-min (jobs with a
  runner and executed steps); a further ~15,600 job-min on cancelled runs were queue-only phantom
  durations (jobs never got a runner). Burst on 2026-11-25 (365 runs in one day). Current shape:
  78 cancelled PR runs, 2,131 runner-min = 12.7% of PR Meridian CI runner time. 0 push runs
  cancelled in current shape (16 earlier push cancellations started no jobs).
- integration-gate step profile, main run 47600833993 (14.7 min): setup+restores 31 s, Meridian.Tests
  build 3:58, two Meridian processes 5:11, then DirectLending 0:49, Demo 1:29, Rehearsal 1:38
  serially (test time 3 s, 12 s, 22 s; rest is incremental build + coverage instrumentation).
  verify-dotnet run 47600833993: workstation assets 47 s, restore 7 s, format 43 s, ratchets 11 s,
  build 2:40, tests 7:32.
- Comparable prior baseline: 2026-12-05 (7 PR runs, quality-gate med 16.22 from creation, latest
  gate 17.37). Not directly comparable: different population size and definition (latest gate vs
  all checks). No regression claimed.
- Limitations: classic required-check configuration unreadable (403); no billing data; Nov 25
  burst dominates cancellation totals.

### 2026-12-05 · main 34cd3074 (compressed)

Window 11-21..12-05; 1,025 runs; 7 full PR successes: first lane 9.45, quality-gate 16.22, latest
gate 17.37 min; 56.47 runner-min; integration last 4/7. CodeQL C# median 29.05 min (5 heads).
NuGet cache exact hits 7/7 (~1.24 GB, 21 s).

## Recommendations

#### 2026-12-15 status updates

- **ci-health-016** Changed. Draft #4405 reuses complete terminal listings while retaining
  all attempt details, jobs and final bounded recheck. Reject null or mismatched metadata.
  Seven subsequent complete UTC windows after merge should compare requests per run,
  errors, retries and durations. Revert if matched exports lose attempts or change attribution.
- **cicd-optimization-008** New. Baseline meridian-ci.yml lines 445–446 use combined success
  when docs or workflow output is empty. Extracted shell returned 0 with either/both absent
  and otherwise green env, 1 for explicit failure, skip or combined cancellation.
  No hosted false green established. Owner review before requiring explicit success for
  both outputs, preserving combined checks and testing failure, skip and cancellation.
- **cicd-optimization-006** Verified improvement in checkout after #4167. PR checkout
  median 73s (401 prior) to 11.5s (34 recent first-attempt successes, max 15s).
  Latest 55 completed before sampling, from Dec 15 21:43Z, example 49702842834.
  Seven failures in artifact verification, none at revision resolution, six cancelled,
  eight skipped. No causal queue or billing claim.
- **cicd-optimization-007** Implemented, awaiting measurement. #4315 removed target
  triggers (called 006 in some comments). Latest 100 each Dec 15 00:00–Dec 16 03:20 UTC
  repair 21 successes/79 skipped, publisher 31 successes/67 skipped/2 cancelled.
  Verify coverage against eligible stale PRs. **003, 004, ci-health-031** still open.
  Latest 55 completed main pushes 25 success/2 failure/28 cancelled, no assigned
  cancellation time. Nightly CI 9 failures/4 cancelled/1 green, #4387 open.
  Two readiness certificate failures, two installer rehearsals skipped and two
  certification successes. Keep separate signing and release review.

#### 2026-12-12 status updates (take precedence over earlier entries)

- **cicd-optimization-006** New. schema-control.yml PR depth 2, manual depth 0. Keep exact
  base and merge candidate and fail closed. Comparable docs depth 2 checkout median 11s
  (119 runs). Potential ~62s/PR, ~414 raw min at 401 runs if comparable, off gate path.
  Human workflow review required. Draft only. Measure 30+ post-merge first-attempt successes
  and all failed resolutions, revert if valid event bases unavailable.
- **cicd-optimization-003** Changed. Last dependency to gate start median 3s, p90 4,134s,
  max 6,313s (48721522805) since #4053. Preserve aggregator. Capacity needs owner decision.
  **cicd-optimization-004** Changed. PR waste 14.6% vs prior 12.7%, batch pushes locally.
  **ci-health-031** Changed. Pending main cancellations returned. Do not cancel active main.
- **cicd-optimization-002** Verified improvement. Integration median 1,134s (206 PRs before
  #3947) to 855s (249 after Dec 6 05:37:14Z). Nine post-cutoff integration failure logs
  showed six compiler and three NU1109 errors, no observed isolation regression.
- **cicd-optimization-005** / **ci-health-014** Verified timeout recovery. Eight nights
  cancelled at 615–616s then six completed 1,103–1,476s with commit-secret-scan artifacts
  (47734702596 through 48918444062). Only first green. Five scan failures need security
  triage, last two verify-full also failed. **cicd-optimization-001** Superseded by #4051
  no-build C# analysis, last day 23 PR successes median 1,493s.
- **ci-health-016** Changed. Metrics failed 5/14 nights. Confirmed API limits 46578609736,
  46812811600, 48932627275 (6,071 requests last). Preserve #3933 retry checks, replay-test
  reducing latest-run metadata calls before changing completeness logic.
- **cicd-optimization-007** New here. Public repo pull_request_target restriction in annotations
  48942226649 and 48937302908. Generated Repair / Publisher 1,079 / 224 startup failures.
  workflow_run paths each 183 successes. Owner decision on trusted default-branch dispatch
  for label use cases. Do not relax policy. Readiness failed signing prerequisites twice
  (47781074447 elapsed 92m03 for 67s execution), two certifications successful, two installer
  rehearsals skipped. No delivery speed claim.

- **ci-health-016** — Batch retry verification in the CI metrics collector. ci-metrics.yml. First
  raised by ci-health; implemented via PR #3933 (merged). Status: implemented on main, awaiting
  measurement (compare daily GET counts normalized for volume). Last reviewed 2026-12-06.
- **cicd-optimization-001** — Benchmark C# CodeQL instrumented build and analysis at a fixed SHA.
  codeql.yml. Evidence: run 47224208614 (19m10 build + 14m53 analysis). Expected saving unknown.
  First raised 2026-12-05; last reviewed 2026-12-06. Status: open, owner review required for any
  security-validation change. Not a required merge-gate path today.
- **cicd-optimization-002** — Run Direct Lending, Demo and rehearsal integration suites as a third
  concurrent lane on their own database. .github/actions/service-backed-integrations,
  build/scripts/ci/run-service-backed-integrations.py, integration_evidence.py. Evidence: run
  47600833993 serial companion tail 3:56 (37 s test time); integration-gate last in 56% of Dec PRs.
  Expected: −2.5 to −3.5 min integration-gate, −1.5 to −3 min all-checks median, same runner-min per
  full run (estimates from step timings). Local same-machine run: see run log. First raised
  2026-12-06. Status: verified improvement (#3947, e340704d, merged 2026-12-06 05:37Z): integration
  median 1,134s (206 PRs before) to 855s (249 after); no isolation regression. Approvals: CI governance
  human review; shared with Production Certification. Remaining measurement: ≥30 attempt-one
  full PR runs post-merge; accept if integration-gate median falls ≥1.5 min vs 19.2 baseline with
  no concurrency/isolation failures.
- **cicd-optimization-005** — Finish the nightly/full-history commit secret scan within its timeout.
  ci.yml secret-scan; build/scripts/ci/scan-commit-secrets.py. Evidence: 10/10 nightly scans
  cancelled at 10 min, no SARIF; `-m` needs 37 min locally. Change: two passes (remerge for
  commits + 2-parent merges; `--min-parents=3 -m` for octopus), both always run, folded SARIF;
  timeout 60 min for commit-scanner events only (10 kept for PR/push action). Revised after Codex
  review (owner chose option 1): third pass `--min-parents=2 --diff-merges=first-parent
  --no-renames` closes a clean-rename-merge gap across path allowlists; it costs 17m40s / 9.3 GB /
  1,400 findings locally. Expected: nightly completes in ~29–31 min (local 28m + checkout) vs -m
  37 min. First raised 2026-12-06. Status: implemented on main (#3957 merged 2026-12-06 ~18:49Z, main d8808b9673),
  awaiting measurement. Approvals: CI governance + security
  owner review. Owner decision: the complete scan reports 79 historical findings (70 BLAKE3 test
  vectors added inside merge ea846ee8; 9 allowlist misses from remerge's `b/` path prefix on
  conflicted files) → nightly will finish red with evidence until triaged (.gitleaksignore
  fingerprints or path allowlists). Measurement: 3 consecutive nightlies complete <60 min with
  uploaded commit-secret-scan artifact. Related: ci-health-014.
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

### 2026-12-15 · week 3 · reliability, security and validation correctness

Draft [#4405](https://github.com/rodoHasArrived/Meridian-main/pull/4405) eaacd378ef75e323bc4d37dd1be93aa1b6a97822.
ci-health-016 follow-up. Synthetic 100-run replay 308 → 208 GETs, identical except
collection times and request count. 103 Python tests, py_compile, hygiene, regen,
pre-push and isolated verify-docs passed (local promtool absent, conditional skips).
No local full gate, hosted validation pending at write. Human governance review required.
No workflow changes. CI health read, dev-pace.md absent in branch directory.

### 2026-12-12 · draft #4167 follow-up · final head 621e64bf1894879d270ec1e80022fb850ebfea7b

- **cicd-optimization-008** Changed, fixed in the draft at d80450cf09. The fake verifier
  flushes startup evidence before publishing readiness. The test captures the log before
  cancellation and checks it after cleanup. Both old SIGINT and SIGTERM cases failed with
  a 200 ms post-event pause. The new fixture passed five delayed and 15 ordinary signal
  pairs locally. Existing assertions, production code and signal handling are intact.
- **cicd-optimization-006** Changed. Run 49018011972 exposed a merge parent (a0e7db59)
  newer than the event base (8bd80e52). Depth two missed the pinned commit and failed
  before schema verification. Run 49018011976 was superseded. At 621e64bf18 an absent
  base triggers a depth-one fetch of the exact validated event SHA. Invalid and unavailable
  inputs fail closed. Replayed the actual 8f6e0a33 merge locally with disposable PostgreSQL
  16.14, passed. 139 schema tests, contract tests, regeneration and pre-push checks passed.
- Final attempt-one Meridian CI 49019465097 passed. Created 19:59:36Z, integration-gate
  completed 20:16:12Z and quality-gate 20:16:16Z (1,000 s through both). Workflow job
  150777511661 passed all 17 disposable tests and 13 workflow tests. Script suite 2,940
  tests, 17 skips, zero failures or errors. Schema 49019465112 passed in 81s of execution
  including 10s checkout, 1s resolution with exact-SHA fetch and 34s verification.
  Maintenance 49019465070 passed. CI 49019465169 and CodeQL 49019465320 skipped on draft.
  **cicd-optimization-007** still open, Generated Repair 49019462504 startup_failure
  from the public pull_request_target restriction. Downstream repair 49021205297 and
  publisher 49021209953 skipped. No manual dispatch, rerun, approval or status changes.
- Both fixes remain in [draft #4167](https://github.com/rodoHasArrived/Meridian-main/pull/4167),
  pending independent human governance review. After landing, measure at least 30 schema
  PR successes including fallback incidence and check failed resolutions and race recurrence.

### 2026-12-12 · earlier hosted results for draft #4167 at 124fc893eb

- **cicd-optimization-006** remains draft only, pending independent human governance review.
  Head 124fc893eb9056a08a8a732ba1dae7716ffaf0b1, base 8bd80e521734f56b0c79232e10f1cebbbe7aae2b.
  Schema 48950091228 passed in 75s (10s checkout, 30s verification, n=1). Maintenance
  48950091290 passed. CI 48950091220 and CodeQL 48950091273 skipped on draft, no assurance inferred.
- Meridian CI 48950091212 attempt 1 ended **failure** at 08:19:03Z. Browser, .NET,
  docs step and integration-gate passed. Workflow step failed in verify-docs-workflows
  (job 150554949867, 2,936 tests, one failure, 17 skips). quality-gate 150558838462
  correctly propagated it. All 12 schema workflow tests passed in that lane.
- **cicd-optimization-008** New to this ledger, open, pre-existing test race.
  tests/scripts/test_schema_control_disposable.py publishes its fake verifier event before
  flushing "synthetic verification output". Cancellation can win (SIGTERM on #4167,
  SIGINT on prior main run 48719498093 job 149762215178 on Dec 11). Same assertion at
  line 388, only "synthetic verifier terminated" captured. The test, wrapper and Meridian
  CI checkout are unchanged. On isolated baseline 8bd80e52 the ordinary test passed,
  inserting 200ms after the event reproduced both failures, and flushing the diagnostic
  before the event passed under the same delay. Recommend that ordering in separate test
  maintenance, retaining all shutdown, evidence and cleanup assertions. No PR-side fix warranted.
- **cicd-optimization-007** Still open. Generated Repair 48950091250 startup_failure with
  zero jobs, GitHub public-repository pull_request_target policy confirmed in annotations.
  Separate workflow_run 48951569354 and publisher 48951663775 succeeded as draft no-ops.
  No reruns, readiness changes, policy changes or new branch commits.

### 2026-12-12 · week 2 · runner usage, triggers and queueing

Compared Dec 5–6 notes and ci-health. dev-pace.md absent (404 confirmed by directory
listing, no recorded run there). Reviewed 35 workflows + 4 composite actions. Deep passes
on Meridian CI, legacy CI, CI metrics, CodeQL, schema, generated repair and readiness.
#4051 removed six main push triggers and traced C# build, #4053 reduced docs generation and
parallelized script tests. Checked active PRs, no file overlap. Selected -006 in draft
https://github.com/rodoHasArrived/Meridian-main/pull/4167 (work 124fc893eb, Level 2,
human CI governance review required). Schema finished before both-gates completion in 46/46
matched successes (unique successful schema PR, same SHA within 5s, since #4053). Targets
runner minutes. Local real merge 55047763f7 depth two vs full: 3 vs 15,959 reachable commits,
same full-index diff, rename list and baseline database/contract archive. Synthetic final merge
depth-two PostgreSQL 16.14 verify passed, cleanup recorded. Schema tests 138 OK. Mutation
harness caught a KeyError, fixed and retested. Clean verify-workflows 2,936 tests, 18 skips,
0 failures/errors. verify-docs passed on committed tree. actionlint, whitespace (load warnings),
regen --fix and pre-push passed. No full local aggregate or release dispatch. Draft run 48950091228 succeeded in 75s with 10s checkout and 30s verification
(n=1, not a main rollout). Meridian CI 48950091212 failed (see final results). Generated Repair 48950091250
reproduced -007 with zero jobs. CI and CodeQL skipped on draft. Rejected additional shards and cross-job binary reuse under contention.
No trigger, authority, gate membership or security changes.

### 2026-12-06 run 2 · week 1 · focus: security/validation-integrity override (Passes K, L, M, R)

Override of the week-1 rotation (merge-gate critical path was covered in run 1 today; #3947 merged
05:37Z, too soon to measure). Consequential defect: nightly Secret Scan produced no evidence for
10 nights and release evidence depends on the same scanner. Workflows examined: ci.yml (secret-scan,
verify-full), scan-commit-secrets.py, verify-release-promotion.py consumers, desktop-installer-
packaging release-evidence call. Neighbor ledgers read: ci-health (-014), slow-tests,
generated-repair. Material change since run 1: #3947 merged. Implemented cicd-optimization-005:
draft PR https://github.com/rodoHasArrived/Meridian-main/pull/3957 (head d162943a). Validation:
scanner tests 14 passed (real-git coverage fixture); CI/release contract suites 73 passed;
actionlint 0; hygiene/lane checks 0; verify-docs lane 0; script suites 181 pass, 8 fail identically
on main (no pwsh/dotnet); regen converged; real gitleaks e2e clean rc0 / seeded rc2 / full main
rc2 79 findings 10m16s. Rejected: first-parent (2.2x slower, no octopus gap but more duplicate
findings), plain timeout raise with -m (37 min, 1,604 findings). Deferred: 001, 003, 004, 031;
owner triage of the 79 historical findings.

### 2026-12-06 · week 1 · focus: merge-gate critical path and runner economics (Passes A, B, H)

Rotation text for week 1 was inferred from the 2026-12-05 entry (same week); no other mapping is
recorded. Workflows examined in depth: meridian-ci.yml (all jobs, steps, logs for 3 runs),
.github/actions/service-backed-integrations, run-meridian-integrations.py, integration_evidence.py,
production-certification/service-backed-integrations callers. Material workflow change since the
preceding review: none on main between 34cd3074 and 9bf98fce in CI files; PR #3933 merged.
Selected and implemented cicd-optimization-002: draft PR https://github.com/rodoHasArrived/Meridian-main/pull/3947 (head 0bf2b7e26d). Validation: contract tests 31 passed; workflow hygiene + actionlint 0; regen converged; verify-docs lane 0; local PostgreSQL 16 end-to-end: companion suites 30/30 passed concurrently, old flow 758 s vs new 441 s + 18 s builds (local, not hosted); remainder 1 fail + 8 skips from missing Docker in both flows. Hosted run 47608023057 all green; integration-gate 15.3 min; test step 473 s + 19 s builds vs reference 547 s (~55 s raw, ~3 min runner-speed-normalized, single sample); remainder 3:47→5:51 under contention. Not run: verify-workflows lane (no pwsh), verify-dotnet (no C# change). Deferred: 001,
003, 004, ci-health-031.

### 2026-12-05 · week 1 (compressed)

First run. Focus: measurement and gate evidence. Implemented ci-health-016 (PR #3933, merged).
Raised cicd-optimization-001. Sharding deferred pending matched benchmarks; cache-key retune rejected
(exact hits). Full local four-lane gate not run.
