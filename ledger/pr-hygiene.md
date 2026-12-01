# PR hygiene ledger

## Latest snapshot (2026-12-01 08:32 MST, main d40f75f3)

Bucket key: R=ready to merge, D=ready but draft, F=needs fix, M=needs main merged, I=blocked by infra/flake, W=waiting, S=stale/superseded. "Reports" = consecutive runs in the current bucket (escalate at 3).

R/D here means: quality-gate and integration-gate success and mergeable_state clean or unstable.

| PR | Head | Bucket | Diagnosis | Reports |
|---|---|---|---|---|
| 3882 | 7bb8239 | W | draft; 4 checks pending | 1 |
| 3881 | bf3783b | W | 13 checks pending | 1 |
| 3880 | d07acca | W | marked ready in session 15:25Z at owner request; both gates success; 4 post-draft checks pending; owner asked to merge | 1 (was D) |
| 3878 | 6fa1b90 | W | marked ready in session 15:25Z at owner request; both gates success; 3 post-draft checks pending; owner asked to merge | 1 (was D) |
| 3873 | 0d1f2c5 | W | marked ready in session 15:25Z at owner request; both gates success; 3 post-draft checks pending; owner asked to merge | 1 (was D) |
| 3870 | f05bed0 | W | marked ready; new head, no longer dirty; 9 checks pending | 1 (was M) |
| 3867 | 5157f87 | W | integration-gate success; quality-gate queued | 1 |
| 3865 | e27d76a | M | draft; dirty; both gates success | 1 |
| 3862 | 800f08c | W | new head, no longer dirty; 10 checks pending | 1 (was M) |

Closed since last snapshot (merged): 3835, 3849, 3855, 3857, 3858, 3859, 3860, 3861 (all eight from the 2026-11-30 15:40 snapshot); opened and merged between runs: 3863, 3864, 3866, 3868, 3869, 3871, 3872, 3879. Merged in session 2026-12-01 at owner request: 3877 (902973bc), 3876 (d40f75f3).
Closed unmerged: 3874 (reason not checked); 3875 (closed by Dependabot after 3877 and 3876 merged). Closed by owner request in session on 2026-11-30: 3820, 3814, 3614, 3613, 3523, 3491, 3821, 3816, 3822, 3418, 3586, 3749, 3528, 3847, 3818.
Note: 3733 was merged with integration-gate red on one test (ReportingDistributionStoreTests probe.IsReachable false; suspected shared-PostgreSQL race, not re-run).
Note: 3855 was merged by owner with one open CodeQL high alert (path expression, HealthEndpoints.cs storage health). Traced in session: DataRoot is settable via the UpdateStorage endpoint (ModifyConfig), sanitised to a relative path without traversal and anchored under the config directory; owner decision pending (dismiss or add a rooted-path guard).

## Run log

- 2026-11-25 04:28 MST | main cb5d7320 | R1 D0 F6 M4 I1 W24 S2 (38 open)
- 2026-11-25 05:51 MST | main adc8f97c | R0 D0 F7 M4 I1 W26 S2 (40 open)
- 2026-11-26 05:52 MST | main d529d340 | R0 D0 F8 M14 I10 W22 S1 (55 open)
- 2026-11-28 18:04 MST | main 2b457f26 | R10 D2 F11 M26 I1 W1 S1 (52 open)
- 2026-11-30 15:40 MST | main 0a8dcbe4 | R0 D0 F0 M1 I0 W7 S0 (8 open; same-day refresh, report counters not advanced)
- 2026-12-01 08:32 MST | main d40f75f3 | R0 D0 F0 M1 I0 W8 S0 (9 open)
