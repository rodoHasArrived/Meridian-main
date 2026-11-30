# PR hygiene ledger

## Latest snapshot (2026-11-30 12:37 MST, main a3a0e618)

Bucket key: R=ready to merge, D=ready but draft, F=needs fix, M=needs main merged, I=blocked by infra/flake, W=waiting, S=stale/superseded. "Reports" = consecutive runs in the current bucket (escalate at 3).

R/D here means: quality-gate and integration-gate success and mergeable_state clean or unstable.

| PR | Head | Bucket | Diagnosis | Reports |
|---|---|---|---|---|
| 3848 | 34d7ab3 | R | Dependabot dashboard build-tooling group; clean; both gates success | 1 |
| 3847 | 3b23e53 | F | draft; quality-gate failed via verify-dotnet and verify-docs-workflows; logs not read | 1 |
| 3845 | 51446bb | W | bot screenshot catalog refresh (desktop); no Meridian CI gates on head | 1 |
| 3844 | 6cf62d1 | W | bot screenshot catalog refresh (web); no Meridian CI gates on head | 1 |
| 3843 | b284ef5 | R | Dependabot Skender.Stock.Indicators 2.7.4; clean; both gates success | 1 |
| 3840 | b01ddbc | W | 7 checks pending | 1 |
| 3839 | 5da901c | W | 9 checks pending | 1 |
| 3837 | 8ab1fb5 | M | dirty; gates success | 1 |
| 3835 | 94043c4 | M | draft; dirty; gates success | 1 |
| 3833 | 805fbaf | D | draft; clean; gates success; base is claude/scheduled-task-ledger, not main | 1 |
| 3830 | a648692 | R | Dependabot Serilog 4.4.1; clean; both gates success | 1 |
| 3829 | 9e4729d | F | Dependabot @types/node; both gates failed (verify-dotnet, verify-workflows, integration, Pilot Acceptance); logs not read | 1 |
| 3828 | dfae591 | R | Dependabot vitest 5.1.2; clean; both gates success | 1 |
| 3827 | 7afe066 | R | Dependabot @types/react 19.3.3; clean; both gates success | 1 |
| 3822 | d0cfd8d | F | rebased 2026-11-30; lock candidates, verify-dotnet, verify-desktop still fail (was NU1109 Pkcs downgrade; not re-read on new head) | 2 |
| 3821 | 913fc61 | F | lock candidates, verify-dotnet, verify-workflows failed; cause not read | 2 |
| 3818 | 1e99b16 | F | rebased 2026-11-29; both gates now fail (verify-dotnet, verify-workflows, verify-desktop, integration); logs not read | 1 (was R) |
| 3816 | 83334e3 | F | verify-dotnet shard produced no summary; pipeline-budget missing perf-budgets.json; root cause not visible | 3 (escalate) |
| 3790 | 83eb15a | R | rebased 2026-11-30; clean; both gates success | 1 (was F) |
| 3765 | 6666cb9 | W | new head 2026-11-30; 6 checks pending | 1 (was M) |
| 3749 | 3d92f9e | M | draft; dirty; quality-gate failed (verify-browser shard produced no summary; other lanes cancelled) | 3 (escalate) |
| 3586 | 8b59068 | M | dirty; all Meridian CI lanes cancelled | 3 (escalate) |
| 3528 | 0d079bd | F | verify-desktop CS1660 at AccountingFeatureModule.cs(273,46); verify-docs stale generated files; also dirty | 2 |
| 3418 | 6b923f9 | I | all lanes cancelled 2026-11-25 20:49Z; integration evidence check fails on the cancellation | 3 (escalate) |

Closed since last snapshot (merged): 3823, 3819, 3817, 3815, 3812, 3811, 3809, 3807, 3804, 3791, 3789, 3782, 3775, 3774, 3771, 3770, 3769, 3763, 3757, 3756, 3751, 3748, 3733, 3679; opened and merged between runs: 3825, 3826, 3831, 3832, 3834, 3836, 3838, 3841, 3846.
Closed unmerged: 3820, 3814, 3614, 3613, 3523, 3491 (closed by owner request in session); 3802, 3795 (closed by Dependabot: "no longer updatable"); 3787, 3776, 3768, 3762, 3758, 3755, 3739, 3738, 3736, 3678, 3842 (reason not checked).
Note: 3733 was merged with integration-gate red on one test (ReportingDistributionStoreTests probe.IsReachable false; suspected shared-PostgreSQL race, not re-run).

## Run log

- 2026-11-25 04:28 MST | main cb5d7320 | R1 D0 F6 M4 I1 W24 S2 (38 open)
- 2026-11-25 05:51 MST | main adc8f97c | R0 D0 F7 M4 I1 W26 S2 (40 open)
- 2026-11-26 05:52 MST | main d529d340 | R0 D0 F8 M14 I10 W22 S1 (55 open)
- 2026-11-28 18:04 MST | main 2b457f26 | R10 D2 F11 M26 I1 W1 S1 (52 open)
- 2026-11-30 12:37 MST | main a3a0e618 | R6 D1 F7 M4 I1 W5 S0 (24 open)
