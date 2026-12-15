# Security Master cash reconciliation probe

Run from the repository root with .NET 10. Use the same probe on both revisions without competing builds.

```sh
dotnet build benchmarks/Meridian.CashActivity.Probe -c Release
DOTNET_TieredCompilation=0 dotnet benchmarks/Meridian.CashActivity.Probe/bin/Release/net10.0/Meridian.CashActivity.Probe.dll
```

Each line reports positions / securities / accounts, median microseconds and median managed bytes allocated on the calling thread per complete synchronous `Generate` call. The fixture uses synthetic semiannual coupons. Setup and a check for two events per position and zero issues precede four warmup batches and eleven measured batches. Allocated bytes include the output and do not measure peak live memory.

## Matching behavior

Small requests scan directly. With at least eight expected payments and sixteen actual rows, the matcher partitions actual row positions by account and date and indexes both security ID and case-insensitive symbol. Each row contributes at most two index entries. The ordered merge visits shared positions once and retains equal rows at different positions. A direct scan replaces the merge when the two bucket lengths together reach the population size. Both paths apply the existing account, date and security predicate.

The index, flags and reusable candidate list require linear temporary space in actual rows. Expected events can reuse a row. Dense populations can still require quadratic work when many payments share the same account, date and identity.

## Separate identity finding

`BrokerageSyncActualCashActivitySource` groups held positions by account and symbol and takes the first security ID per symbol. `SecurityMasterAccountingEventSourceAdapter` forwards the source rows. The service can accept a row by symbol even if its non-null ID disagrees with the expected ID. Multiple held securities with a shared symbol can therefore receive credit from the same row. A separate financial change should define how to handle ambiguous symbols and dated aliases at admission and how to surface contradictory IDs during reconciliation. These measurements preserve the existing rule.

## Local results before integration with #4362

These measurements cover the original implementation in `4c11fcaea6`. The integrated matcher retains #4362’s index and caches consecutive identical lookups.

Linux x64, .NET SDK 10.0.100, Release, tiered compilation off, one CPU affinity. These are synthetic observations on a shared machine. The table gives the range of two process medians in microseconds, collected in forward and reverse order. The baseline is `f41808ea27`. The scan control uses the new matched flags and aggregation with index construction disabled. The last column compares baseline and indexed allocations in bytes per call.

| Positions / securities / accounts | Baseline µs | Scan control µs | Indexed µs | Bytes before → after |
| --- | ---: | ---: | ---: | ---: |
| 1 / 1 / 1 | 11.45–12.22 | 10.59–11.24 | 10.49–11.19 | 10,096 → 9,696 |
| 8 / 8 / 1 | 83.55–83.85 | 79.98–115.21 | 76.11–77.30 | 73,421 → 69,381 |
| 100 / 100 / 1 | 1,170–1,256 | 1,114–1,148 | 964–1,005 | 907,466 → 893,538 |
| 1,000 / 1,000 / 1 | 25,645–25,762 | 25,748–26,066 | 9,931–10,213 | 9,049,436 → 8,908,300 |
| 1,000 / 1 / 1 | 60,575–65,821 | 43,463–47,458 | 44,298–44,334 | 24,773,724 → 8,303,604 |
| 1,000 / 1 / 1,000 | 24,561–29,670 | 24,475–24,644 | 10,013–10,390 | 8,818,644 → 9,063,020 |

Account partitioning costs about 244 KB more than baseline in the last case. It avoids scanning unrelated accounts when every payment has the same security ID and date. Concentrated single-account gains come primarily from avoiding candidate arrays and repeated classification.
