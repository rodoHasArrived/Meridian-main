# Meridian weekly digest

Written by the weekly digest run. It reads every `ledger/*.md` on this branch and spot-checks the
top candidates against `main`. Each week's digest replaces the previous one; the previous top 10 is
kept under "Previous top 10" for comparison.

## 2026-12-07 (main `d1e15e16`, ledger head `82639593`)

The digest run could not write this file itself (no GitHub write access in that session); it was
committed afterwards from the run's report. `main` has since moved to `ca3d065e` (#3966), which
these findings were not re-checked against.

### 1. Coverage (window 2026-11-30 to 2026-12-07)

| Task | Last run | Runs this week | Gaps |
|---|---|---|---|
| ci-health | 11-30 (run 7), plus manual fix notes 12-01 | 1 + notes | No scheduled run 12-01 to 12-06 (it was running daily) |
| agent-effectiveness | 11-29 | 0 | Missed |
| data-pipeline | 11-30 (fix follow-up only; last audit 11-28) | 0 audits | Weekday rotation didn't run |
| reconciliation | 11-26 | 0 | Missed (11 days) |
| backtesting | 11-25 | 0 | Missed (12 days) |
| performance | 12-01 (status updates only) | 1 | No new review |
| ai-tooling | 12-05 | 1 | — |
| cicd-optimization (new) | 12-06 | 3 | — |
| deps | 12-01 | 1 | — |
| flaky-fix | 12-06 | 4 + follow-ups | — |
| slow-tests | 12-01 | 1 | — |
| test-gap (new) | 12-06 | 2 | — |
| test-strength | 12-03 | 1 | Empty run, no input |
| pr-hygiene | 12-01 | 1 day of refreshes | Nothing after 12-01 |
| branch-refresher | 11-30 | ~1 | Nothing after 11-30 |
| generated-repair | 11-29 | 0 | Missed |
| phase-fixer | 11-26 | 0 | Effectively retired |
| **Missing ledgers** | — | — | test-quality, dev-pace, security (never written) |
| **Older non-ledger tasks** (Accounting, Codebase quality, Holistic, Contract mgmt, Security Master, UI, Project reporting, Repo org, Strategy brainstorm, configure) | unknown | unknown | Not readable: session-listing tools were unavailable to the digest run |

### 2. Top 10

1. **Retention sweeps delete financial `.jsonl` records anywhere under the data root, and record
   nothing** (data-pipeline-011, -012, -014).
   - Status: confirmed open. `JsonlStorageSink.cs:1150` still lists every file under the root and
     keeps those ending in `.jsonl`. `DataLineageService` has no callers. Unchanged since 11-28.
   - First step: limit `RetentionManager` and `ScheduledArchiveMaintenanceService` to the
     market-data subtrees, and count or log each delete.
   - Movement: unchanged at #1.
2. **Reconciliation break controls can be bypassed** (test-gap-D001, reconciliation-001, -002,
   test-gap-F001).
   - Status: confirmed open. New this week: the live `POST …/break-queue/{id}/resolve` route skips
     the hold for unposted adjusting journals. #3884 put that check only in the retired mapper
     (`WorkstationEndpoints.Reconciliation.cs:559`, turned off at :23). test-gap reproduced it: a
     break is Resolved and period close is unblocked while its correcting journal is still a draft.
     The WPF legacy path still has the `"LegacyResolved"` fallback at
     `FileReconciliationBreakQueueRepository.cs:1041`.
   - First step: add `FindAdjustmentResolutionBlockerAsync` to the resolve route in
     `ReconciliationRegistration.cs`, using the reproduction as the regression test.
   - Movement: still #2, now raised independently by two tasks.
3. **Backtest corporate-action and identity correctness** (backtesting-001 to -004, -006, -007).
   - Status: confirmed open. `ApplyScheduledAssetEvents` passes `pendingOrders` only to
     `ApplyCanonicalActions`, so a split leaves resting orders at the old price and quantity in the
     default mode. `DelistingMonitor` still uses a calendar-day grace period, so a market closure
     can liquidate every position.
   - First step: add a legacy-mode test for a split with a resting order.
   - Movement: up 1.
4. **Dedup identity and live provenance** (data-pipeline-006 to -009).
   - Status: confirmed open. `PersistentDedupLedger.cs:706` still keys unsequenced events on
     `seq:`. `DualPathEventPipeline.cs:892/911` still tags live events `Unknown`.
   - First step: add a per-type dedup suppression metric.
   - Movement: up 1.
5. **Nightly secret scan has produced no evidence for 10+ nights** (ci-health-014,
   cicd-optimization-005).
   - Status: in progress via #3957 (merged 12-06 as `f48fea16`). Needs 3 nightly runs that finish
     under 60 minutes. It will report 79 old findings, so the nightly stays red until triaged.
   - First step (owner): triage the 79 findings into `.gitleaksignore` or path allowlists.
   - Movement: up 3.
6. **Merge skew and unverified `main` commits** (ci-health-019, -031, agent-effectiveness-005,
   -006, -008, cicd-optimization-004).
   - Status: confirmed open. Stale generated files reached `main` twice on 11-30. 22 of 44 `main`
     runs were cancelled while waiting, so those commits were never tested on their own. 0
     merge-queue runs.
   - First step (owner): turn on a GitHub merge queue.
   - Movement: up 1.
7. **QuantScript worker tests fail fast for no clear reason** (ci-health-023, flaky-fix-002, -004,
   -005).
   - Status: open. #3898 added hardening and diagnostics but is not a confirmed fix; recurred twice
     on 12-02.
   - First step: make the safe-mode `ContinueWithAsync` assertion print `RuntimeError`.
   - Movement: up 3.
8. **Reconciliation casework gaps** (reconciliation-003 to -006, test-gap-F002, -Q001).
   - Status: unverified (no reconciliation run since 11-26). SLA and ageing fields are frozen,
     recurring differences open parallel cases, the root-cause list is fixed at 7 codes, the WPF
     workbench lacks casework actions, and some blocker statuses are untested.
   - Movement: new.
9. **Long-running CI failures that need owner configuration** (ci-health-008, -018, -007).
   - Status: open, last confirmed 11-30. Release signing prerequisite missing, AI Navigation
     Refresh credentials missing, provider validation review packet fails weekly.
   - First step: provision the `GENERATED_REPAIR_APP_ID` credentials and the signing environment.
   - Movement: new to the top 10.
10. **Packaging and normalization integrity** (data-pipeline-010, -013, -015).
    - Status: confirmed open for -010 (`EtlNormalizationService.cs:101` still assumes naive
      timestamps are UTC); -013 from code reading only. Package import doesn't check that every
      listed file is present or that checksums match, and Parquet copies can go stale.
    - Movement: new.

Dropped off: WAL repair (#3771), MCP `apply_repo_edit` gate (#3849), and pre-push regen
enforcement (already in #3834; see section 5).

Just below the cut: ReportingDistributionStoreTests `probe.IsReachable` (3 hits); a CodeQL alert
at `HealthEndpoints.cs:160` awaiting an owner decision; the pre-push hook has no ratchet or
paired-test checks; OpenTelemetry.Api 1.21 vs core 1.15.3; ai-tooling-016 and -017.

### 3. Completed or resolved this week

- WAL repair and sequence reuse (data-pipeline-004, -005): #3771, `be92935b`.
- Performance and observability findings (performance-001 to -009): #3855 (`af7a8c36`) and #3882
  (`d21b9985`).
- AI tooling: ai-tooling-005 (MCP gate), -004 and -009 via #3849; ai-tooling-015 via #3939
  (`c25eb96b`, merged 12-05).
- Flaky tests fixed: ci-health-028 (#3888), -029 (#3878), -030 (#3897); flaky-fix-007 (#3882),
  -008 (#3917/#3924), -009/ci-health-025 (#3951).
- CI changes: concurrent integration suites (#3947), CI metrics batching (#3933), secret-scan
  rewrite (#3957, waiting for nightly evidence).
- Other: deps batch with the critical cross-spawn advisory fix (#3880), tax-lot test speed-up
  (#3873), test-gap-001 (#3911).
- Partial: #3884 linked breaks to journals, but the resolve hold missed the live route (D001).

### 4. Long-running items (open four weeks or more)

- ci-health-018, AI Navigation Refresh: failing weekly since 10-05 (9 weeks).
- ci-health-008, release signing: failing since 11-02 (5 weeks).
- agent-effectiveness-001, stale generated files: since 11-10. The hook is in place, but merge
  skew still reached `main` on 11-30.
- agent-effectiveness-005 and -006, PR size and overlap: since 11-11 and 11-14.
- ci-health-001 and -002, ratchets: since 11-18. Guardrails working as designed.

### 5. Contradictions between tasks

- Ledgers behind `main` (they say open; `main` shows merged, so `main` is correct): performance
  #3882 "pending" (merged 12-02); slow-tests #3873 "draft" (merged 12-01); deps #3880 "draft"
  (merged 12-01); ai-tooling -015 "open" (#3939 merged 12-05).
- Digest self-correction: the 11-30 digest said the pre-push hook only checks whitespace. #3834
  (`fa09ffe8`, 11-29) had already made it check that generated files were regenerated.
- reconciliation-002 vs test-gap-002: reconciliation treats the break-to-journal link as missing;
  #3884 partly added it. test-gap's reproduction shows the hold isn't on the live route. test-gap
  is correct.
- ci-health-025 vs flaky-fix-009: ci-health calls it a runner-image pwsh crash; flaky-fix
  reproduced a torn shared JIT profile and fixed it in #3951. flaky-fix appears correct.
- ci-health-023 vs flaky-fix-005: memory-monitor false positive or a .NET startup failure on the
  runner image. Unresolved; waiting on #3898's diagnostics.

### 6. Task health

- Missed runs: ci-health, agent-effectiveness, data-pipeline, reconciliation, backtesting,
  generated-repair and branch-refresher had no scheduled run this week, and pr-hygiene stopped
  after 12-01. Check whether their schedules are still enabled or hitting usage limits. Restore
  reconciliation and backtesting first; they produce the highest-severity findings.
- test-strength: third empty run with no input. Pause it until test-quality writes its ledger, or
  point it at `test-gap.md`.
- phase-fixer: delete the schedule; the gate it served was retired.
- performance, deps, slow-tests, ai-tooling: ledgers fall behind merges. Add a first step to each
  prompt: check whether its PRs merged into `main` before carrying a finding forward.
- Ledger branch hygiene: `main` was merged into this branch three times on 12-01. Tasks must never
  merge `main` into it.
- Digest run: its environment had no GitHub write access, so this file was not written by the run.
  Attach GitHub to the scheduled task's environment.
- High value, keep as is: flaky-fix, test-gap, cicd-optimization.

## Previous top 10 (2026-11-30)


1. **Retention sweeps delete financial records** (data-pipeline-011, -012, -014). Retention cleanup
   matches every `.jsonl` file under the data root; in the probe it deleted execution fills, ledger,
   promotion history and recon-audit files, with no lineage record.
   - Status: confirmed open. `JsonlStorageSink.cs:1151` still enumerates all `.jsonl` files under
     the root; `DataLineageService` has 0 callers.
   - First step: limit `RetentionManager` (and `ScheduledArchiveMaintenanceService`) to the
     market-data subtrees, and log or count each delete.
2. **Reconciliation break controls can be bypassed** (reconciliation-001, -002). WPF resolve/dismiss
   uses the unversioned legacy path, skipping taxonomy and evidence checks. Dismiss lets one person
   write off a break with no second approver. A journal "link" is only a matching substring.
   - Status: confirmed open. The WPF service sends no `ExpectedVersion`; `"LegacyResolved"` fallback
     at `FileReconciliationBreakQueueRepository.cs:1041`.
   - First step: require `ExpectedVersion` and the casework checks on every path; give Dismiss the
     same evidence and non-self approver rule as Waive.
3. **WAL repair loses evidence; sequence numbers can be reused** (data-pipeline-004, -005; also
   pr-hygiene, branch-refresher).
   - Status: in progress but stalled. Fix is in PR #3771, unmerged, with conflicts since 11-26.
   - First step: merge `main` into #3771 and land it.
4. **Backtest corporate-action and identity correctness** (backtesting-001 to -004, -006, -007):
   a split leaves resting GTC orders at pre-split price and quantity; delisting is inferred from
   calendar-day silence, so a market closure liquidates every position; default Legacy mode replays
   non-USD securities as USD; the corporate-action content version is not retained.
   - Status: confirmed open; engine code unchanged since 11-25.
   - First step: add a legacy-path test for a split with a resting order, and make legacy mode
     refuse non-USD securities as canonical mode does.
5. **Dedup identity and live provenance** (data-pipeline-006 to -009, performance-006).
   Unsequenced events collapse to one per 24 hours; trade identity omits the provider trade id; the
   live hot path tags events with source `Unknown`.
   - Status: confirmed open (`PersistentDedupLedger.cs:706`, `DualPathEventPipeline.cs:892/911`).
   - First step: add a per-type suppression metric to measure impact.
6. **Pre-push hook doesn't enforce generated-docs regen, ratchets or paired tests**
   (agent-effectiveness-001, -003, -009; ci-health-001, -002, -004, -019). Top cause of failed
   agent CI runs (9 of 20).
   - Status: confirmed open; `.githooks/pre-push` checks whitespace only.
   - First step: add `buildctl.py regen --check` and a ratchet lane to the hook.
7. **Merge skew and PR sprawl** (agent-effectiveness-005, -006, -008; ci-health-022; also
   pr-hygiene, branch-refresher). Moq removal turned `main` red on 11-29; 16 of 33 Claude merges
   exceeded 40 files; 26 PRs need `main` merged in; 0 merge_group runs.
   - Status: main-red incident fixed by #3831; process gap confirmed open.
   - First step (owner): turn on a merge queue or "require branches up to date", and copy the
     ~40-file rule into CLAUDE.md.
8. **Nightly Secret Scan never finishes** (ci-health-014). Full-history scan hits the 10-minute
   timeout every night; no SARIF report is produced.
   - Status: confirmed open (`ci.yml` timeout 10, `scan-commit-secrets.py:27`; unchanged since #3810).
   - First step: scan only the scheduled commit's diff, or raise the timeout.
9. **MCP `apply_repo_edit` has no approval gate** (ai-tooling-005). It applies any plan file inside
   the repo with no proof the plan came from `preview_repo_edit`.
   - Status: confirmed open.
   - First step: require a token issued by `preview_repo_edit`.
10. **QuantScript worker tests fail fast with no recorded outcome** (ci-health-023, flaky-fix-002,
    -004, pr-hygiene #3790).
    - Status: confirmed open. Tests log through `NullLogger`, so CI never records the worker outcome.
    - First step: use a capturing logger, or put `RuntimeError` in the assertion message.

Just below the cut:

- `/health` data freshness is keyed off the flush timer, so it never reports a stalled feed
  (performance-004, confirmed open).
- Dependabot .NET 11 majors blocked by the 10.0.15 pin (ci-health-020, -024, deps, pr-hygiene).
- Release signing prerequisite missing since 11-02 (ci-health-008).
- AI Navigation Refresh failing weekly since 10-05 (ci-health-018).

