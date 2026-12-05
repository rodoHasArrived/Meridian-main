# CI/CD architecture and optimization ledger

## 2026-12-05 · America/Phoenix · week 1

First recorded run. Reviewed origin/main at 34cd3074db14cda033e2bf054c07ec48660ab8b9. The ci-health ledger exists. The dev-pace ledger was absent from the accessible branch directory. No prior optimization-ledger cohorts. The workflow and composite trees, scripts/ci.sh and build/scripts/ci were identical to the ci-health November 30 review at 3239cd3b.

### Measurements

- Window 2026-11-21 09:20 through 2026-12-05 09:20 UTC. Two non-overlapping windows returned 556 and 469 Meridian CI runs. Outcomes: 431 success, 128 failure, 464 cancelled and two in progress.
- Eight latest attempt-one successes per event. Exclude docs-only PR 47184156697 from full-run timing. Seven full PR IDs: 47224208540, 47223035698, 47218588238, 47196692382, 47152843518, 47148379884, 47094295666. Medians from workflow creation: first completed lane 9.45 min, quality-gate 16.22, latest Meridian CI gate 17.37. Summed job execution 56.47 raw runner min. Integration last 4/7. Eight main pushes: 10.52, 16.14, 18.17, 54.69 respectively. Neither population establishes an all-checks SLA.
- All seven exact NuGet cache hits (~1.24 GB, median step 21 s). Eight recent cancelled main runs started no jobs. Eight cancelled PRs consumed median 42.62 runner min. Cancellation reason was not established. Classic required-check configuration inaccessible (403).
- Five uniquely matched PR heads with quality, integration, Secret Scan and two successful CodeQL language checks: C# analysis last 5/5; median 29.05 min, range 27.43–36.13. Verified C# build and analysis actually executed. Two heads excluded for incomplete/ambiguous matching. CodeQL run 47224208614 had 19m10s build + 14m53s analysis, 15s restore.
- Both scheduled installers skipped. Both release-readiness jobs failed protected signing readiness. No production dispatch or authority changes.

### Findings

- **ci-health-016 — Changed, still open.** Final per-run verification contributes one GET/run to API pressure. Development batch on codex/ci-metrics-attempt-verification pages the closed creation window again. Missing/duplicate IDs, retries and failed reads invalidate completeness; preserve all collected evidence. Exact bounded live before/after, Dec 4 15:14:42–49 UTC, five runs: 26 vs 22 GETs, identical workflow/attempt/job evidence. Both preserve unavailable classic protection and push change boundaries. No hosted benefit verified. Compare daily request counts normalized for volume, pagination and reruns after merge; monitor incomplete exports.
- **cicd-001 — New.** Benchmark C# CodeQL instrumented build and analysis at fixed SHA with matching extracted code, alerts and query set. Do not narrow scope or substitute an ordinary compiled artifact. Benchmark design and any security-validation changes need owner review.
- **ci-health-031 — Still open.** Follow superseded main verification across merge bursts. Preserve running main validation. No trigger or gate change selected.
- Additional sharding deferred. Require repository's matched benchmark evidence, complete assignment and failure propagation. PR #3924 owns template-race reliability. Cache-key retuning rejected for this batch because the recent full PR population has exact hits.

Draft PR [#3933](https://github.com/rodoHasArrived/Meridian-main/pull/3933), head be61eb30ab. 28 collector and 73 metrics tests passed. Final verify-workflows ran 2,641 tests, zero failures or errors and 16 skipped. Full regeneration converged and the tracked pre-push hook verified the exact tree. Solution whitespace verification exited zero with workspace-load warnings. The full local four-lane gate was not run. PR remains subject to hosted validation and owner review. Post-merge outcomes are unmeasured.
