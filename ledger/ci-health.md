# CI health ledger

Scheduled task: CI health and test-suite review. Written by the scheduled run; read by the Flaky-test fixer.
Status values: open, resolved (no recurrence 7 days or fix merged), changed.

## Scorecard history

Pass rate = success / (success + failure), cancelled and in-progress runs excluded. Median durations are from successful runs (run level) or sampled jobs, as noted.

| Run date | main SHA | Window | Meridian CI main pass | Meridian CI PR pass | quality-gate fail share | verify-dotnet median | PostgreSQL integration median | verify-browser median | verify-docs median | verify-workflows median |
|---|---|---|---|---|---|---|---|---|---|---|
| 2026-11-25 (run 1) | 63a615c73 | 2026-11-18 to 2026-11-25 | 28/35 = 80% (30 cancelled, 2 running) | 88/165 = 53% | 82/202 = 41% | 21.0 min | 16.4 min | 11.4 min | 6.4 min | 6.2 min |
| 2026-11-25 (run 2) | 464f53d7 | 2026-11-18 to 2026-11-25 19:16Z | 28/35 = 80% (42 cancelled, 2 pending/queued) | 41/102 = 40% (sample: PR runs created from 2026-11-20 21:26Z; 250 of 400 cancelled) | not recomputed | not recomputed | not recomputed | not recomputed | not recomputed | not recomputed |
| 2026-11-25 (run 3) | 464f53d7 | 2026-11-18T19:17Z to 2026-11-25T19:17Z (532 runs) | 22/27 = 81% (34 cancelled, 2 queued) | 63/132 = 48% (286 cancelled, 48 queued) | not recomputed | 17.8-18.3 min (n=2) | 15.0-22.0 min (n=2) | 14.2-14.5 min (n=2) | 5.2-6.3 min (n=3) | 5.3-7.7 min (n=3) |
| 2026-11-25 MST (run 4) | 2b136db1 | 2026-11-19T05:13Z to 2026-11-26T05:13Z (656 runs) | 23/26 = 88% (41 cancelled, 1 queued); failures all 11-20/21 | 96/179 = 54% (395 cancelled, 11 queued/running) | not recomputed | 20.7-23.4 min (n=2, one shard now) | 13.9-17.9 min (n=2) | 8.9-10.3 min (n=2) | 5.6-8.1 min (n=2) | 5.7-6.0 min (n=2) |
| 2026-11-28 MST (run 5) | f5c0028f | 2026-11-22T05:14Z to 2026-11-29T05:14Z (58 main + 542 PR runs) | 24/26 = 92% (31 cancelled; failures 1c2fe097 QuantScript flake, 8f5b559a build break -022); after 11-26T05:13Z 13/15 | 153/217 = 71% full window (317 cancelled); 75/98 = 77% after 11-26T05:13Z | not recomputed | 13.7 min (n=3) | 20.6 min (n=3) | 9.3 min (n=3) | 8.1 min (n=3) | 7.7 min (n=3) |

Run 2 notes: main success run-level median 33.8 min (n=28, p90 42.6 min); PR success run-level median 55.6 min (n=41, p90 160.5 min). Sampled run 45614097645 (PR, 2026-11-25): dotnet shards about 14 min each, browser shard about 10 min, integration about 12 min, docs and workflows about 6 min each.

Run 3 notes: successful-run wall-clock median by day 11-18..11-24 = 36, 33, 29, 43, 18, 42, 31 min; 11-25 = 160 min (n=12). Job queue wait on 11-25: 60-76 min per job.

Run 4 notes: main success wall median 33.3 min (n=23) but the two post-#3781 main runs took 429 min (45693478206, 321b5cf7) and 155 min (45742891814, 983a2058). Per-hop runner wait: lane jobs 2h57m (321b5cf7) and 23-49 min (983a2058); PostgreSQL job 2h12m; 1-second quality-gate job waited 2h15m and 30 min. PR success wall median 93.6 min (p90 430). 11-25: 341 PR runs, 271 cancelled. Lane medians from main runs 45693478206 and 45742891814.

Run 5 notes: main success wall median 35 min (n=13 after 11-26T05:13Z); 11-29 runs 30-35 min, but d529d340 (45800648182) took 235 min on 11-26 (64 min concurrency wait + 45-107 min runner queue). Lane medians from main runs 46223789198, 46220313684, 46211571835; median job queue wait 5.3 min (verify-docs/workflows 13.5 min). PR success wall median 43.1 min (p90 187.8); 11-29 only: 30.4 min (p90 41.2). No PR or main activity 11-26T15:56Z to 11-29T01:02Z. 0 merge_group runs.

## Open findings

| ID | Flaky test or failure cause | Files or job | First seen | Last seen | Occurrences | Status | Run IDs |
|---|---|---|---|---|---|---|---|
| ci-health-001 | Design-system ratchet rejects hand-styled status chips, raw Intl/money formatters, raw tables | src/design-system/design-system-ratchets.test.ts; verify-browser | 2026-11-18 | 2026-11-25 | 41; 0 in run-5 PR failures after 11-26 | open (resolves 2026-12-02 if no recurrence) | 44824443959, 45693388723, 45713295819 |
| ci-health-002 | WHITESPACE format errors and file-size ratchet | verify-dotnet "Verify .NET formatting"/ratchet | 2026-11-18 | 2026-11-26 | 31 (run 5: 1, new god file workstation-endpoints.ts 2030 lines) | open (PR-level, branch-specific) | 45692711223, 45795388818 |
| ci-health-003 | Docs check "No hardcoded API keys in docs" | verify-docs | 2026-11-18 | 2026-11-23 | 36 | open (resolves 2026-11-30 if no recurrence) | 44216615718, 45241342537 |
| ci-health-004 | Script-ratchet baseline drift | verify-workflows "Repo script test suite" | 2026-11-19 | 2026-11-25 | 16; 0 in run 5 | open (resolves 2026-12-02 if no recurrence) | 45693388723, 45713295819 |
| ci-health-005 | PostgreSQL integration evidence gate compile errors | service-backed-integrations | 2026-11-20 | 2026-11-21 | 27 | resolved | 44834275985 |
| ci-health-006 | Production Certification: "Run deterministic documentation automation" fails | production-certification.yml | 2026-10-31 | 2026-11-22 | 3 | resolved (11-29 scheduled run 46220225433 succeeded) | 44980438289, 46220225433 |
| ci-health-007 | Provider Validation: "Prepare provider validation review packet" fails | provider-validation.yml | 2026-11-16 | 2026-11-23 | 2 | open (no run since; next 11-30) | 45123485451 |
| ci-health-008 | Release Readiness: signing prerequisite unavailable | release-readiness.yml; env desktop-release-signing | 2026-11-02 | 2026-11-23 | every run | open (environment; #3808 changed reporting, unexercised; next 11-30) | 45139261913 |
| ci-health-009 | Web Screenshot Capture failures on codex/* branches | web-screenshot-capture.yml | 2026-11-20 | 2026-11-21 | 20 | resolved (0 codex/* failures in 32 runs; 3 new claude/* intercompany-queue failures are branch regressions) | 45681365921, 45822541476 |
| ci-health-010 | PR run churn: runs cancelled by concurrency | meridian-ci.yml concurrency | 2026-11-18 | 2026-11-29 | 317/542 PR runs in run-5 window; 33/139 after 11-26T05:13Z | changed: improving after #3810 | n/a |
| ci-health-011 | Browser shard merge "did not run in any shard" | verify-browser | 2026-11-25 | 2026-11-25 | 2 | resolved | 45614097645 |
| ci-health-012 | BacktestTrustworthinessTests count assertion | tests/Meridian.Backtesting.Tests/BacktestTrustworthinessTests.cs:327 | 2026-11-20 | 2026-11-20 | 1 | resolved (deterministic branch failure, fixed on main; flaky-fix-003) | 44822889913 |
| ci-health-013 | Runner queue saturation | meridian-ci.yml fan-out/fan-in | 2026-11-25 | 2026-11-26 | 11-26 d529d340 run 235 min; 11-29 runs 30-35 min, median job wait 5.3 min | changed: improving after #3810; target (newest main commit gets quality-gate, jobs start within 5 min) met on 11-29 except docs/workflows lanes (13.5 min wait). PR #3811 (5 jobs) still open | 45800648182, 46223789198 |
| ci-health-014 | Nightly Secret Scan | ci.yml Secret Scan; build/scripts/ci/scan-commit-secrets.py | 2026-11-19 | 2026-11-29 | 11/11 nights | changed: since #3810 the main-only scan uses `--log-opts=--full-history -m <sha>` (all history) and is cancelled by the job's 10-min timeout every night; SARIF missing. #3807 allowlist still open | 45927446188, 46097219672, 46215090689 |
| ci-health-015 | Symlink loop node_modules/meridian-tools | tests/Meridian.Tests/Architecture | 2026-11-25 | 2026-11-25 | 6 | resolved | 45741377934 |
| ci-health-016 | CI Operational Metrics failures | ci-metrics.yml | 2026-11-19 | 2026-11-27 | 9 | changed: 11-27 failed on API rate limit 403 + step summary 1240k > 1024k (45941700053); passed 11-28 (46108936379) and 11-29 (46226090964). Resolves 2026-12-04 if no recurrence | 45757120700, 45941700053 |
| ci-health-017 | Dependabot jsdom 31.0.1 browser lane | verify-browser | 2026-11-23 | 2026-11-25 | 3 | resolved | 45742891814 |
| ci-health-018 | AI Navigation Refresh weekly failure | ai-navigation-refresh.yml | 2026-10-05 | 2026-11-23 | weekly since 10-05 | open (undiagnosed; next 11-30) | 45123300843 |
| ci-health-019 | Generated Repair review_required exit 1; PR verify-docs "Reviewed generated files are stale" | generated-repair.yml; verify-docs | 2026-11-25 | 2026-11-29 | Generated Repair 0 failures after #3810 (116+82 skipped); PR verify-docs stale 6 runs after 11-26 | changed: Generated Repair part resolved by #3810; verify-docs drift on stale branches persists (expected signal) | 45800415190, 46223590241, 46209254298 |
| ci-health-020 | Dependabot majors pulling Microsoft.Extensions 11 (NU1109 / pin guard) | .github/dependabot.yml; Directory.Packages.props | 2026-11-25 | 2026-11-26 | 8 | changed: #3810 ignores semver-major Microsoft.Extensions.*/AspNetCore.*, but Serilog.* 11 and Npgsql 11 bumps pull ME 11 transitively | 45815305672, 45815132600, 45813264044 |
| ci-health-021 | Dependabot testing group: Castle.DynamicProxy / Moq incompatibility | tests; Directory.Packages.props | 2026-11-25 | 2026-11-26 | 4 | resolved by fix merged (#3825, Moq removed), but see -022 | 45721116894, 45824152322, 45820604659, 45768975622 |
| ci-health-022 | MAIN RED: Moq package removed (#3825) while 5 test files still use Moq (merge skew with integration stack 2 #3812) | tests/Meridian.Tests/SecurityMaster/Workbench/HistoricalIdentifierWindowGovernanceTests.cs, Strategies/LiveRunBookTests.cs, Strategies/LiveStrategyExecutionContextAccountTests.cs, Application/Pipeline/EventPipelineLoggingTests.cs; tests/Meridian.Wpf.Tests/ViewModels/SecurityPassportEditorViewModelTests.cs:375/420/446 | 2026-11-29 | 2026-11-29 | main Meridian CI 1 (verify-dotnet build, verify-workflows mocking guard, PostgreSQL build); Windows Desktop Build 2; PR 1 | open (new) | 46225494616, 46225494504, 46227579855, 46225680072 |
| ci-health-023 | QuantScript worker-process tests fail without a result (empty CompilationErrors / Success false); likely worker run-timeout includes worker cold start + Roslyn compile + replay | tests/Meridian.QuantScript.Tests/ScriptRunnerTests.cs (ContinueWithAsync_SafeModeBlocksUnsafeContinuationSource_AndPreservesCheckpoint x2, RunAsync_DataGetPrices_ReturnsNonEmptySeries); src/Meridian.QuantScript/Runtime/QuantScriptWorkerClient.cs:148 | 2026-11-25 | 2026-11-26 | 3 in run 5 (1 main, 2 PR unrelated branches) + flaky-fix-002 | open (new; flaky, hypothesis medium confidence) | 45839256226, 45799143599, 45819530996, 45560589930 |
| ci-health-024 | Dependabot NuGet majors with breaking API or NU1109: Parquet.Net 6.1 (DataColumn removed, ParquetStorageSink.cs:576), multi group Pkcs downgrade via Sharpino | Dependabot PRs #3816, #3822 | 2026-11-26 | 2026-11-26 | 2 | open (new; low priority, PR-only) | 45813509894, 45815421310 |
| ci-health-025 | pwsh SIGSEGV (-11) in verify-workflows desktop fixture tests | verify-workflows test_desktop_workflow_fixture, test_generate_dk1_pilot_parity_packet | 2026-11-26 | 2026-11-26 | 1 | open (new; infra, watch) | 45794997906 |

flaky-fix ledger: no open [flaky-fix] PR. flaky-fix-001 (Alpaca OmsAmendment) and flaky-fix-002 (QuantScript MemoryLimitExceeded) did not recur in run 5; flaky-fix-002 shares the mechanism hypothesised in -023. flaky-fix-003 closed -012.

## Run log

- 2026-11-25 run 1 | main 63a615c73 | window 2026-11-18 to 2026-11-25 | First recorded run. Failures dominated by PR-branch guard tests (-001, -002, -004); scheduled -006 to -008; Web Screenshot -009.
- 2026-11-25 run 2 | main 464f53d7 | to 19:16Z | New -011, -012, -013. Changed -002, -003.
- 2026-11-25 run 3 | main 464f53d7 | to 19:17Z | -013 critical; new -014 to -018.
- 2026-11-25 fix update (manual) | main be2baba0 | #3781 fixes for -013 to -016 merged; -017 fixed by #3783.
- 2026-11-25 MST run 4 | main 2b136db1 | 2026-11-19T05:13Z to 2026-11-26T05:13Z | -015 confirmed; -014, -013 reopened; new -019 to -021.
- 2026-11-26 manual entries | main 96e015a7 | -017 confirmed; -013 newest-only main verification accepted; #3807 (-014 allowlist) and #3811 (5 jobs) opened.
- 2026-11-28 MST run 5 | main f5c0028f | 2026-11-22T05:14Z to 2026-11-29T05:14Z | MAIN RED at 8f5b559a: new -022 (Moq removal merge skew; Windows Desktop Build also red). New -023 QuantScript worker flake (3 occurrences incl. main 1c2fe097), -024 Dependabot breaking majors, -025 pwsh segfault. -014 changed (full-history scan hits 10-min timeout nightly). Resolved -006, -009, -012, -021 (fix merged). Improving: -010, -013 (11-29 walls ~30-35 min), -016, -019. PR pass 54% -> 77% after 11-26.
