# Open reconciliation breaks by account

The PostgreSQL service now returns the account ID from the joined run. It
groups those results in the service's account order. This removes the loop
that fetched all run histories just to rebuild ownership. The store checks
the entire requested account set and reads results in the same repeatable-read
transaction under strict tenant enforcement. The separately selected list of
visible accounts still precedes that transaction.

## Local comparison

Disposable PostgreSQL 17 on loopback, .NET 10 Debug, synthetic data only.
Use an isolated test process with a strict tenant and a unique tenant ID. Add
accounts up to the cumulative counts below. Each has a matched cash check
on October 15 and one open cash check on October 16, 2026. Use different
positive variances, then assert the full ordered result of
`PostgresFundAccountService.ListOpenBreaksAsync()` on every read.

Count stopped Npgsql client activities with an `ActivityListener` around the
call, excluding fixture setup. Warm each path once per size. Measure five
reads on the previous build, then alternate the compatibility and batch
paths for five pairs on the changed build. The compatibility path uses
`AppContext.SetSwitch("Meridian.PortfolioRecords.UseLegacyOpenBreakLookup", true)`.
Set it to false to select the batch path. Leave it unset in normal service.

| Accounts | Previous client activities | Compatibility | Batch | Previous median ms | Compatibility median ms | Batch median ms |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 5 | 5 | 3 | 57.925 | 291.149 | 142.006 |
| 8 | 19 | 19 | 3 | 236.042 | 362.613 | 107.698 |
| 32 | 67 | 67 | 3 | 1,060.395 | 1,212.295 | 61.996 |
| 64 | 131 | 131 | 3 | 1,436.497 | 927.214 | 33.230 |

Client activity counts were constant across repetitions for each cell. They
measure instrumented Npgsql calls and omit protocol details, including
transaction management. Concurrent builds affected elapsed time, especially
the single-account samples. Repeat with a representative workload before
setting any latency target. The result list still scales with open breaks.

The integration tests in `PostgresFundAccountStoreTests.OpenBreaks.cs`
exercise status, ownership, cancellation and ordering. To recover from a
read-path issue, enable the compatibility switch and repeat those checks.
Both paths retain the same tenant guard. No data migration is required.
