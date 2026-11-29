# PR hygiene ledger

## Latest snapshot (2026-11-28 18:04 MST, main 2b457f26)

Bucket key: R=ready to merge, D=ready but draft, F=needs fix, M=needs main merged, I=blocked by infra/flake, W=waiting, S=stale/superseded. "Reports" = consecutive runs in the current bucket (escalate at 3).

R/D here means: quality-gate and integration-gate success and mergeable_state clean or unstable. "R (bot job)" = unstable only because the non-gating "Prepare generated repair patch" job failed.

| PR | Head | Bucket | Diagnosis | Reports |
|---|---|---|---|---|
| 3823 | 6bcf3d6 | R | clean; both gates success | 1 (was W) |
| 3822 | 4f734b3 | F | NU1109: System.Security.Cryptography.Pkcs downgrade vs central pin 8.0.1 (via Sharpino, Meridian.FSharp.Tests) | 1 (was W) |
| 3821 | 913fc61 | F | lock candidates, verify-dotnet, verify-workflows (2 script tests) failed; cause not read | 1 (was W) |
| 3820 | fe6d92b | F | NU1109: Serilog.Extensions.Logging 11 needs Microsoft.Extensions.Logging 11; central pin 10.0.15 | 2 |
| 3819 | 587c8e6 | R | clean; both gates success | 1 (was W) |
| 3818 | 4cef4a0 | R | clean; both gates success | 1 (was W) |
| 3817 | 1d786b8 | R | clean; both gates success | 1 (was W) |
| 3816 | 83334e3 | F | verify-dotnet shard produced no summary; pipeline-budget missing perf-budgets.json; root cause not visible | 2 |
| 3815 | 12d9f6a | R | clean; both gates success | 1 (was W) |
| 3814 | 4cba2de | F | NU1109: Npgsql 11 needs Microsoft.Extensions.*.Abstractions 11; central pin 10.0.15 | 2 |
| 3812 | 3e67b00 | M | dirty; gates success; verify-desktop artifact upload ETIMEDOUT | 1 (was W) |
| 3811 | 2c2c726 | M | dirty; no Meridian CI run on head | 2 |
| 3809 | 38ccba6 | M | dirty; gates success | 1 (was W) |
| 3807 | 2d441f2 | D | draft; gates success; only repair-patch bot job failed | 1 (was W) |
| 3804 | bef2651 | M | dirty; gates success | 1 (was W) |
| 3802 | 683c135 | F | verify-dotnet: 13 roster entries failed; Moq 4.21; duplicate of 3795 (inferred) | 1 (was W) |
| 3795 | fcec9e1 | F | verify-dotnet: same 13 roster entries failed; Moq 4.21 | 2 |
| 3791 | ec67860 | R | R (bot job); System.CommandLine 3.0 major | 1 (was I) |
| 3790 | 59e0f78 | F | verify-dotnet: QuantScript ScriptRunnerTests.RunAsync_DataGetPrices_ReturnsNonEmptySeries failed; flake vs PR not determined | 1 (was W) |
| 3789 | 7239f75 | R | R (bot job) | 1 (was I) |
| 3787 | 457f86d | M | dirty; gates success | 2 |
| 3782 | f96e0d7 | M | dirty; gates success; scope-gate now passing | 1 (was F) |
| 3776 | 48d33b3 | M | dirty; gates success; repair-patch failed | 2 |
| 3775 | 32abb17 | M | draft; dirty; no Meridian CI run on head | 1 (was I) |
| 3774 | a1ddcb3 | R | R (bot job); scope-gate now passing | 1 (was M) |
| 3771 | 70de5cb | M | dirty; gates success; scope-gate "No phase declaration" on last run (body now has marker) | 2 |
| 3770 | d136c0f | M | dirty; gates success; scope-gate "No phase declaration" (no marker in body) | 1 (was W) |
| 3769 | 8451860 | R | R (bot job) | 1 (was I) |
| 3768 | 4ea3bce | M | dirty; gates success | 1 (was W) |
| 3765 | 9ad2c5e | M | dirty; gates success; repair-patch failed | 1 (was I) |
| 3763 | 0fad023 | M | dirty; all checks green | 2 |
| 3762 | b422e34 | W | new head pushed 2026-11-29 01:02Z; 15 checks pending | 1 (was I) |
| 3758 | f83523b | M | dirty; base is 3739's branch; gates success | 2 |
| 3757 | 9f3dd08 | M | dirty; base is 3736's branch; gates success | 1 (was F) |
| 3756 | ef60908 | R | R (bot job); latest run green | 1 (was I) |
| 3755 | d4df6cf | M | dirty; gates success | 1 (was W) |
| 3751 | bef7a37 | M | dirty; gates success; repair-patch failed | 2 |
| 3749 | 3d92f9e | M | draft; dirty; quality-gate failed (verify-browser shard produced no summary; other lanes cancelled) | 2 |
| 3748 | ecbbf92 | M | dirty; gates success | 1 (was W) |
| 3739 | 5903d3e | M | dirty; gates success | 1 (was W) |
| 3738 | f4d51a6 | M | dirty; gates success | 1 (was W) |
| 3736 | 9263f07 | M | dirty; no Meridian CI run on head | 1 (was I) |
| 3733 | fd8b060 | D | draft; gates success; only repair-patch bot job failed | 1 (was I) |
| 3679 | b90d6f1 | M | dirty; gates success; repair-patch failed | 2 |
| 3678 | fd4fb7a | M | dirty; no Meridian CI run on head | 2 |
| 3614 | b5e5302 | F | verify-workflows: test_production_dockerfile_uses_current_sdk_and_runtime expects dotnet/sdk:10.0-alpine | 4 (escalate) |
| 3613 | b3cb59f | F | same test expects dotnet/aspnet:10.0-alpine | 4 (escalate) |
| 3586 | 8b59068 | M | dirty; all Meridian CI lanes cancelled | 2 |
| 3528 | 0d079bd | F | verify-desktop CS1660 at AccountingFeatureModule.cs(273,46); verify-docs stale generated files; also dirty | 1 (was M) |
| 3523 | 16a1a2c | M | dirty; gates success; archive-only | 4 (escalate) |
| 3491 | 2f233c2 | S | last push 2026-11-11 (18 days); dirty; no Meridian CI run | 4 (escalate) |
| 3418 | 6b923f9 | I | all lanes cancelled 2026-11-25 20:49Z; integration evidence check fails on the cancellation | 2 |

Closed since last snapshot (merged): 3813, 3806, 3784, 3824 (opened and merged between runs).

## Run log

- 2026-11-25 04:28 MST | main cb5d7320 | R1 D0 F6 M4 I1 W24 S2 (38 open)
- 2026-11-25 05:51 MST | main adc8f97c | R0 D0 F7 M4 I1 W26 S2 (40 open)
- 2026-11-26 05:52 MST | main d529d340 | R0 D0 F8 M14 I10 W22 S1 (55 open)
- 2026-11-28 18:04 MST | main 2b457f26 | R10 D2 F11 M26 I1 W1 S1 (52 open)
