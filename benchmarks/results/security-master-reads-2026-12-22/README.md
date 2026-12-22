# Security Master universe and validation reads on December 22, 2026

Baseline: `origin/main` at `2ff4a800`. PostgreSQL 16.16 on the same host (`shared_buffers=512MB`,
trust authentication, loopback TCP), .NET 10.0.0, Release, 4-vCPU Xeon 2.10 GHz Linux container.

## Workload

`SecurityMasterReadBenchmarks` creates a migrated schema and seeds deterministic synthetic
securities: four identifiers, two aliases and two alias revisions each, and one shared ISIN per 500
securities. Setup fails if a row does not load completely, or if the seeded duplicate is not
reported. Statistics are analyzed before measuring.

- `LoadAll`: `PostgresSecurityMasterStore.LoadAllAsync`.
- `ValidateOne`: `SecurityValidationService.ValidateSecurityAsync` for a security with no duplicate.
- `ValidateOneWithDuplicate`: the same for a security whose ISIN another security also holds.

```bash
MERIDIAN_SECURITY_MASTER_CONNECTION_STRING="<disposable database>" \
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*SecurityMasterRead*" \
  --inProcess --memory --warmupCount 1 --iterationCount 5 --invocationCount 1 --unrollFactor 1
```

## Results (mean of 5 warm iterations)

| Benchmark | Securities | Before | Batched, no index | Batched and indexed |
|---|---:|---:|---:|---:|
| `LoadAll` | 1,000 | 1,011 ms, 15.8 MB | 58.4 ms | 58.7 ms, 5.6 MB |
| `LoadAll` | 5,000 | 7,844 ms, 79.1 MB | 160.5 ms | 135.6 ms, 25.8 MB |
| `ValidateOne` | 1,000 | 815 ms, 16.5 MB | 3.6 ms | 3.8 ms, 52 KB |
| `ValidateOne` | 5,000 | 5,951 ms, 82.5 MB | 4.1 ms | 2.7 ms, 47 KB |
| `ValidateOneWithDuplicate` | 1,000 | 707 ms, 16.5 MB | 6.5 ms | 5.1 ms, 73 KB |
| `ValidateOneWithDuplicate` | 5,000 | 9,404 ms, 82.5 MB | 6.7 ms | 3.0 ms, 68 KB |

Commands sent, by construction and pinned by `SecurityMasterUniverseReadPostgresTests`:

| Read | Before | After |
|---|---:|---:|
| `LoadAll`, N securities | 1 + 4N | 1 + 4⌈N / 500⌉ |
| Validate one security | 1 + 4N | 5, or 9 when another security shares an identifier |

## The index on its own

A copy of `security_aliases` with its two existing secondary indexes and 100,000 rows (50,000
securities), measured once with `explain analyze`:

| | Without | With `(security_id)` |
|---|---:|---:|
| Aliases of one security | sequential scan, 8.3 ms | bitmap index scan, 0.06 ms |
| Insert 100,000 rows | 868 ms | 1,051 ms |
| Size | 41 MB total | plus 2.4 MB |

The index build took 38 ms. The insert figures are single runs.

## Limits

- The host is shared and short: one before run and one after run per build, five iterations each.
  Error bars reach 25–100% of the mean, and the effects are far larger than that. The
  differences between the last two columns are within noise except as the isolated index test shows.
- The database is on the same host. A network round trip makes the old per-security reads slower
  still. That was not measured.
- No throughput, concurrency or production data was measured. The validation gate's own symbol
  lookup and snapshot write are not included.
