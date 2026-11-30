# Meridian weekly digest

Written by the weekly digest run. It reads every `ledger/*.md` on this branch and spot-checks the
top candidates against `main`. Each week's digest replaces the previous one; the previous top 10 is
kept under "Previous top 10" for comparison.

## 2026-11-30 (main `079f1bd0`, ledger head `145556f`)

This is the first digest, so there is no previous top 10 to compare against.

### 1. Coverage (window 2026-11-23 to 2026-11-30)

| Task | Last run | Runs this week | Gaps |
|---|---|---|---|
| ci-health | 11-28 | 5 | — |
| agent-effectiveness | 11-29 | 2 | — |
| data-pipeline | 11-28 | 3 | Focus rotates by weekday, but no run on 11-27 or 11-29 |
| reconciliation | 11-26 | 1 | Focus rotates by weekday, but only 1 run |
| backtesting | 11-25 | 1 | — |
| performance | 11-28 | 1 | Ledger was committed by a later session |
| ai-tooling | 11-29 | 2 | — |
| flaky-fix | 11-29 | 3 | — |
| pr-hygiene | 11-28 | 4 | No run 11-29 |
| branch-refresher | 11-29 | 3 | — |
| generated-repair | 11-29 | 3 | Runs daily, but no run on 11-27 or 11-28 |
| deps | 11-25 | 1 | — |
| slow-tests | 11-25 | 1 | — |
| phase-fixer | 11-26 | 2 | — |
| test-strength | 11-26 | 2 | Neither run did anything (no input) |
| **Missing ledgers** | — | — | test-quality (the "Test suite quality audit" has never written one), dev-pace, security, test-gap |
| **Older non-ledger tasks** (Accounting, Codebase quality, Holistic, Contract mgmt, Security Master, UI, Project reporting, Repo org, Strategy brainstorm, configure) | unknown | unknown | Not readable: session-listing tools were unavailable to the digest run |

### 2. Top 10

All entries are new (first digest).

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

### 3. Completed or resolved this week

- **performance-001, -002, -003, -007 fixed; -005 mostly fixed.** PR #3758 landed via integration
  stack #3812 (`6b18250c`) after the performance review's baseline; its ledger still lists them as
  open. On `main`: EventPipeline gets a logger; backfill uses `RunScopedEventMetrics`;
  `mdc_pipeline_queue_depth` and `mdc_disk_free_bytes` exist; the log template renders `{TraceId}`.
- **ai-tooling-001, -002, -003, -006, -007, -010 and the accounting half of -009:** #3775, merged
  11-29 (`079f1bd0`).
- **data-pipeline-001 to -003:** #3743.
- **Main-red Moq incident (ci-health-022):** #3831. Moq removal itself was #3825.
- **Scope-gate retired (#3809):** closes agent-effectiveness-004; makes ai-tooling-012 and the
  phase-fixer task moot.
- **generated-repair-002 and runner saturation (ci-health-010/013):** #3810 and #3811.
- **deps batch #3745:** merged 11-25 (`9c0c9de4`); the deps ledger still says draft.
- **Also resolved:** ci-health-006, -009, -012, -021; ai-tooling-011, -013; agent-effectiveness-002.

### 4. Long-running items (open four weeks or more)

- **ci-health-018:** AI Navigation Refresh failing weekly since 10-05 (8 weeks); undiagnosed.
- **ci-health-008:** Release Readiness signing prerequisite failing since 11-02 (4 weeks).
- Near the mark: PR #3491 stale since 11-11; agent-effectiveness-001 (stale generated docs) since 11-10.

### 5. Contradictions between tasks

- **ci-health-023 vs flaky-fix-004:** ci-health blames a cold-start worker timeout; flaky-fix shows
  failures in 76 ms to 0.5 s, so not timeouts. flaky-fix looks correct.
- **performance-005 ("no disk-pressure signal") vs #3752:** #3752 (merged 11-25, before that
  review's baseline) already reported a nearly full data root as Degraded; #3758 added
  `mdc_disk_free_bytes`. The finding was partly wrong when filed.
- **deps ledger (Moq held; #3745 draft) vs main:** Moq removed in #3825 and #3745 merged. Deps
  ledger is stale.
- **ai-tooling (#3775 unmerged) and branch-refresher (#3758 and #3809 have conflicts) vs main:** all
  three landed. Both ledgers are stale.
- **slow-tests (#3787 live draft) vs agent-effectiveness (#3787 superseded by #3798):** unresolved;
  owner to decide.

### 6. Task health

- **phase-fixer:** retire. The scope-gate it labelled PRs for was retired on 11-29.
- **test-strength:** pause. It has never had input because `ledger/test-quality.md` was never
  written. Check that the Wednesday "Test suite quality audit" runs and writes its ledger.
- **flaky-fix:** 4 attempts, 0 PRs. Let it open a diagnostics-only PR (capturing logger) when it
  can't reproduce a failure.
- **performance, ai-tooling, deps, branch-refresher:** ledgers fell behind merges. Add a first step:
  check commits on `main` and open PRs before filing or carrying findings forward; drop merged PRs.
- **pr-hygiene:** escalations at 4 reports (#3613, #3614, #3523, #3491) lead to no action. Make an
  escalation send a notification or recommend closing the PR.
- **generated-repair:** healthy. Move to weekly, or run only on failure.
- **reconciliation, backtesting:** high value but 1 run each. Check schedules (reconciliation's
  weekday rotation suggests daily).
- **Keep as is:** ci-health, agent-effectiveness, data-pipeline.

## Previous top 10

None (first digest).
