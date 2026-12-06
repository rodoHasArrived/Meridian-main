# CI/CD architecture and optimization ledger

Three sections: timing baseline (one entry per run), recommendations (by finding ID), run log
(newest first, older entries compressed). Week of month: days 1–7 are week 1, 8–14 week 2, and so on.

## Timing baseline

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
  2026-12-06. Status: implemented on main (#3947, e340704d, merged 2026-12-06 05:37Z), awaiting
  measurement. Approvals: CI governance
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
