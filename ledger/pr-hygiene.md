# PR hygiene ledger

## Latest snapshot (2026-11-30 15:18 MST, main 59e5b5b7)

Bucket key: R=ready to merge, D=ready but draft, F=needs fix, M=needs main merged, I=blocked by infra/flake, W=waiting, S=stale/superseded. "Reports" = consecutive runs in the current bucket (escalate at 3).

R/D here means: quality-gate and integration-gate success and mergeable_state clean or unstable.

| PR | Head | Bucket | Diagnosis | Reports |
|---|---|---|---|---|
| 3857 | 4e0667e | W | new head (conflict resolved by its owner session); 8 checks pending | 1 (was M) |
| 3856 | 95ffcf3 | D | draft; clean; both gates success | 1 (was W) |
| 3855 | 8e20f3d | W | marked ready in session 22:02Z; another session then pushed a new head and CI restarted; 9 checks pending; owner asked to merge | 1 |
| 3854 | 2003bf2 | W | both gates success; 1 check still running; owner asked to merge when green | 1 |
| 3849 | 94cbef5 | W | marked ready; new head, no longer dirty; 6 checks pending | 1 (was M) |
| 3847 | 3b23e53 | F | draft; quality-gate failed via verify-dotnet and verify-docs-workflows; logs not read | 1 |
| 3837 | e4ccbc1 | W | main merged and generated files regenerated in session for the third time (after 3840, 3839, 3765 each re-conflicted it); previous two heads passed both gates; integration-gate success, quality-gate queued (2 pending); owner asked to merge when green | 1 (was M) |
| 3835 | 0613dbf | M | draft; new head; dirty; no Meridian CI gates on head | 1 |
| 3818 | 1e99b16 | F | not PR-caused: same stale base 8f5b559a (leftover Moq usages, CS0246); needs Dependabot rebase and a fresh run (NSubstitute 6 major, untested on current main) | 1 (was R) |
| 3528 | 0d079bd | F | verify-desktop CS1660 at AccountingFeatureModule.cs(273,46); verify-docs stale generated files; also dirty | 2 |

Closed since last snapshot (merged): 3823, 3819, 3817, 3815, 3812, 3811, 3809, 3807, 3804, 3791, 3789, 3782, 3775, 3774, 3771, 3770, 3769, 3763, 3757, 3756, 3751, 3748, 3733, 3679; opened and merged between runs: 3825, 3826, 3831, 3832, 3834, 3836, 3838, 3841, 3846. Merged in session after the 12:37 snapshot: 3848, 3843, 3830, 3827, 3790. 3833 (weekly digest) merged into claude/scheduled-task-ledger. 3840 merged 20:01Z. 3829 and 3828 merged in session 20:3xZ. 3839 and 3851 merged by owner 20:52Z. 3845 and 3844 merged 20:53Z; 3852 merged 21:31Z; 3765 merged in session 21:50Z (d57b6ccd); 3853 (opened and merged between refreshes) 21:52Z.
Closed unmerged: 3820, 3814, 3614, 3613, 3523, 3491, 3821, 3816, 3822, 3418, 3586, 3749 (closed by owner request in session); 3802, 3795 (closed by Dependabot: "no longer updatable"); 3787, 3776, 3768, 3762, 3758, 3755, 3739, 3738, 3736, 3678, 3842 (reason not checked); 3850 (ledger branch into main; closed 2026-11-30, reason not checked).
Note: 3733 was merged with integration-gate red on one test (ReportingDistributionStoreTests probe.IsReachable false; suspected shared-PostgreSQL race, not re-run).

## Run log

- 2026-11-25 04:28 MST | main cb5d7320 | R1 D0 F6 M4 I1 W24 S2 (38 open)
- 2026-11-25 05:51 MST | main adc8f97c | R0 D0 F7 M4 I1 W26 S2 (40 open)
- 2026-11-26 05:52 MST | main d529d340 | R0 D0 F8 M14 I10 W22 S1 (55 open)
- 2026-11-28 18:04 MST | main 2b457f26 | R10 D2 F11 M26 I1 W1 S1 (52 open)
- 2026-11-30 15:18 MST | main 59e5b5b7 | R0 D1 F3 M1 I0 W5 S0 (10 open; same-day refresh, report counters not advanced)
