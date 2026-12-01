# PR hygiene ledger

## Latest snapshot (2026-12-01 10:56 MST, main e98aa5aa)

Bucket key: R=ready to merge, D=ready but draft, F=needs fix, M=needs main merged, I=blocked by infra/flake, W=waiting, S=stale/superseded. "Reports" = consecutive runs in the current bucket (escalate at 3).

R/D here means: quality-gate and integration-gate success and mergeable_state clean or unstable.

| PR | Head | Bucket | Diagnosis | Reports |
|---|---|---|---|---|
| 3898 | 41642b3 | W | draft; flaky-fix (worker memory readings); 4 checks pending | 1 |
| 3897 | d4a5fe1 | M | draft; flaky-fix (streamed placement report); dirty; 4 checks pending | 1 |
| 3896 | ecf9d2d | W | draft; 3 checks pending | 1 |
| 3894 | f419a2e | W | integration-gate success; 5 checks pending | 1 |
| 3893 | ec1ac2d | W | draft; 6 checks pending | 1 |
| 3892 | 5ccd655 | D | draft; docs; clean; both gates success | 1 |
| 3891 | 313f31d | W | draft; integration-gate success; quality-gate queued | 1 |
| 3889 | e32e3aa | W | draft; new head; 4 checks pending | 1 |
| 3887 | 9dc436a | W | new head; 8 checks pending; gates not started | 1 |
| 3885 | 8db9f54 | W | marked ready; new head; 10 checks pending | 1 |
| 3884 | 5e836b6 | W | draft; new head; 5 checks pending | 1 |
| 3882 | 62c0c43 | W | draft; new head, no longer dirty; 6 checks pending | 1 (was M) |
| 3881 | f4ca209 | W | new head, no longer dirty; quality-gate success; integration-gate running | 1 (was M) |
| 3870 | e719234 | W | new head, no longer dirty; integration-gate success; quality-gate queued | 1 (was M) |
| 3865 | 6af0538 | W | marked ready; new head, no longer dirty; integration-gate success; quality-gate queued | 1 (was M) |
| 3862 | a64624e | W | owner session merged main 16:44Z; integration-gate success; quality-gate queued since before 17:41Z; owner asked to merge when green | 1 (was M) |

Closed since last snapshot (merged): 3835, 3849, 3855, 3857, 3858, 3859, 3860, 3861 (all eight from the 2026-11-30 15:40 snapshot); opened and merged between runs: 3863, 3864, 3866, 3868, 3869, 3871, 3872, 3879. Merged in session 2026-12-01 at owner request: 3877 (902973bc), 3876 (d40f75f3). Marked ready and merged in session at owner request: 3880 (18398334), 3878 (8601d9fd), 3873 (98c0af39). Merged by owner or other sessions: 3867, 3883. Merged by owner or other sessions since 09:20: 3886, 3888, 3890, 3895.
Closed unmerged: 3874 (reason not checked); 3875 (closed by Dependabot after 3877 and 3876 merged). Closed by owner request in session on 2026-11-30: 3820, 3814, 3614, 3613, 3523, 3491, 3821, 3816, 3822, 3418, 3586, 3749, 3528, 3847, 3818.
Note: 3733 was merged with integration-gate red on one test (ReportingDistributionStoreTests probe.IsReachable false; suspected shared-PostgreSQL race, not re-run).
Note: 3855 was merged by owner with one open CodeQL high alert (path expression, HealthEndpoints.cs storage health). Traced in session: DataRoot is settable via the UpdateStorage endpoint (ModifyConfig), sanitised to a relative path without traversal and anchored under the config directory; owner decision pending (dismiss or add a rooted-path guard).

## Run log

- 2026-11-25 04:28 MST | main cb5d7320 | R1 D0 F6 M4 I1 W24 S2 (38 open)
- 2026-11-25 05:51 MST | main adc8f97c | R0 D0 F7 M4 I1 W26 S2 (40 open)
- 2026-11-26 05:52 MST | main d529d340 | R0 D0 F8 M14 I10 W22 S1 (55 open)
- 2026-11-28 18:04 MST | main 2b457f26 | R10 D2 F11 M26 I1 W1 S1 (52 open)
- 2026-11-30 15:40 MST | main 0a8dcbe4 | R0 D0 F0 M1 I0 W7 S0 (8 open; same-day refresh, report counters not advanced)
- 2026-12-01 10:56 MST | main e98aa5aa | R0 D1 F0 M1 I0 W14 S0 (16 open)
