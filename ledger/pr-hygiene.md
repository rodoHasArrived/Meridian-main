# PR hygiene ledger

## Latest snapshot (2026-11-30 12:55 MST, main 9b2cb6e6)

Bucket key: R=ready to merge, D=ready but draft, F=needs fix, M=needs main merged, I=blocked by infra/flake, W=waiting, S=stale/superseded. "Reports" = consecutive runs in the current bucket (escalate at 3).

R/D here means: quality-gate and integration-gate success and mergeable_state clean or unstable.

| PR | Head | Bucket | Diagnosis | Reports |
|---|---|---|---|---|
| 3847 | 3b23e53 | F | draft; quality-gate failed via verify-dotnet and verify-docs-workflows; logs not read | 1 |
| 3845 | 51446bb | W | bot screenshot catalog refresh (desktop); no Meridian CI gates on head | 1 |
| 3844 | 6cf62d1 | W | bot screenshot catalog refresh (web); no Meridian CI gates on head | 1 |
| 3840 | b01ddbc | W | both gates success; 1 check still running | 1 |
| 3839 | 5da901c | W | integration-gate success; quality-gate not yet reported; 3 checks pending | 1 |
| 3837 | 9474354 | W | integration-gate success; quality-gate not yet reported; 5 checks pending | 1 (was M) |
| 3835 | 94043c4 | M | draft; dirty; gates success | 1 |
| 3829 | 9e4729d | F | not PR-caused: based on 8f5b559a (#3825 dropped Moq) where leftover test files still used Moq -> CS0246 in every .NET lane and test_nsubstitute_is_the_only_mocking_library; main since fixed; needs Dependabot rebase; also dirty | 1 |
| 3828 | d3419cc | W | Dependabot vitest 5.1.2; rebased after 3848 merged; 7 checks pending | 1 (was M) |
| 3822 | d0cfd8d | F | rebased 2026-11-30; lock candidates, verify-dotnet, verify-desktop still fail (was NU1109 Pkcs downgrade; not re-read on new head) | 2 |
| 3821 | 913fc61 | F | lock candidates, verify-dotnet, verify-workflows failed; cause not read | 2 |
| 3818 | 1e99b16 | F | not PR-caused: same stale base 8f5b559a (leftover Moq usages, CS0246); needs Dependabot rebase and a fresh run (NSubstitute 6 major, untested on current main) | 1 (was R) |
| 3816 | 83334e3 | F | verify-dotnet shard produced no summary; pipeline-budget missing perf-budgets.json; root cause not visible | 3 (escalate) |
| 3765 | 6666cb9 | R | clean; both gates success | 1 (was W) |
| 3749 | 3d92f9e | M | draft; dirty; quality-gate failed (verify-browser shard produced no summary; other lanes cancelled) | 3 (escalate) |
| 3586 | 8b59068 | M | dirty; all Meridian CI lanes cancelled | 3 (escalate) |
| 3528 | 0d079bd | F | verify-desktop CS1660 at AccountingFeatureModule.cs(273,46); verify-docs stale generated files; also dirty | 2 |
| 3418 | 6b923f9 | I | all lanes cancelled 2026-11-25 20:49Z; integration evidence check fails on the cancellation | 3 (escalate) |

Closed since last snapshot (merged): 3823, 3819, 3817, 3815, 3812, 3811, 3809, 3807, 3804, 3791, 3789, 3782, 3775, 3774, 3771, 3770, 3769, 3763, 3757, 3756, 3751, 3748, 3733, 3679; opened and merged between runs: 3825, 3826, 3831, 3832, 3834, 3836, 3838, 3841, 3846. Merged in session after the 12:37 snapshot: 3848, 3843, 3830, 3827, 3790. 3833 (weekly digest) merged into claude/scheduled-task-ledger.
Closed unmerged: 3820, 3814, 3614, 3613, 3523, 3491 (closed by owner request in session); 3802, 3795 (closed by Dependabot: "no longer updatable"); 3787, 3776, 3768, 3762, 3758, 3755, 3739, 3738, 3736, 3678, 3842 (reason not checked).
Note: 3733 was merged with integration-gate red on one test (ReportingDistributionStoreTests probe.IsReachable false; suspected shared-PostgreSQL race, not re-run).

## Run log

- 2026-11-25 04:28 MST | main cb5d7320 | R1 D0 F6 M4 I1 W24 S2 (38 open)
- 2026-11-25 05:51 MST | main adc8f97c | R0 D0 F7 M4 I1 W26 S2 (40 open)
- 2026-11-26 05:52 MST | main d529d340 | R0 D0 F8 M14 I10 W22 S1 (55 open)
- 2026-11-28 18:04 MST | main 2b457f26 | R10 D2 F11 M26 I1 W1 S1 (52 open)
- 2026-11-30 12:55 MST | main 9b2cb6e6 | R1 D0 F7 M3 I1 W6 S0 (18 open; same-day refresh, report counters not advanced)
