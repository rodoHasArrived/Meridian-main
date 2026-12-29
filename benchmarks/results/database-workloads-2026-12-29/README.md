# Disposable PostgreSQL workload diagnostics — December 29, 2026

Base `9cdaf29fe0a25b480a112dbed6d2c05f1ee4121a` with the read/posting benchmark additions.
PostgreSQL 17.12 extracted from the Debian package and initialized in a private scratch directory,
listening only on loopback. The Release driver linked the actual benchmark source to the
repository's built assemblies; it used synthetic schemas, checked fixture oracles, dropped
the schemas and stopped the server. No production data or database. AMD EPYC 9V74 shared
cloud workspace, ext4, DOTNET_PROCESSOR_COUNT=4. Three warmed measurements per shape,
rotating Security Master order. Commands counted by resetting `pg_stat_statements` before
each observation and summing calls for the disposable database (excluding the statistics
queries). The count includes transaction control and other tracked statements, not just
SELECTs. Timings are end-to-end on this environment, not a physical workstation envelope.

## Security Master

| Universe | Workload | Median ms | Tracked SQL calls | Allocated MB |
|---:|---|---:|---:|---:|
| 1000 | load-all | 42.47 | 12 | 5.84 |
| 1000 | full-conflicts | 51.84 | 20 | 10.97 |
| 1000 | stored-conflict | 0.55 | 2 | 0.01 |
| 1000 | recheck-1 | 5.94 | 16 | 0.09 |
| 1000 | recheck-10 | 10.13 | 16 | 0.42 |
| 1000 | recheck-100 | 100.22 | 18 | 2.75 |
| 1000 | details-individual-100 | 119.58 | 500 | 2.04 |
| 1000 | details-batch-100 | 6.54 | 7 | 0.67 |
| 5000 | load-all | 151.84 | 44 | 27.08 |
| 5000 | full-conflicts | 187.65 | 52 | 52.09 |
| 5000 | stored-conflict | 0.72 | 2 | 0.01 |
| 5000 | recheck-1 | 5.08 | 16 | 0.09 |
| 5000 | recheck-10 | 12.66 | 16 | 0.32 |
| 5000 | recheck-100 | 102.69 | 18 | 2.61 |
| 5000 | details-individual-100 | 97.39 | 500 | 1.86 |
| 5000 | details-batch-100 | 3.57 | 7 | 0.63 |

The 100-ID batch returned identical details in fixture setup. Its 7 tracked SQL calls
versus 500 individual calls justify reusing the existing bounded batch contract for a
read-only scoped caller. The conflict setup also checked exact duplicate claimant
pairs (one in 1,000, nine in 5,000) and rejection of a stale projected revision.
The 1/10/100 rechecks use unchanged current projections (including a known claimant):
they characterize scope overhead without simulating economic changes. They are not
a measurement of revision-invalidation under concurrent writers.

Separate monitoring trials sampled the PostgreSQL advisory lock about every 1 ms
plus SQL/scheduling overhead. The first-to-last observed granted samples are a lower
bound on the lock hold, not the exact hold time; polling perturbs elapsed time. No
waiters were observed in these single-operation trials.

| Universe | Workload | Observed lock span ms | Held samples | Wait samples |
|---:|---|---:|---:|---:|
| 1000 | full-conflicts | 63.95 | 14 | 0 |
| 1000 | recheck-1 | 3.79 | 2 | 0 |
| 1000 | recheck-10 | 15.30 | 5 | 0 |
| 1000 | recheck-100 | 79.55 | 21 | 0 |
| 5000 | full-conflicts | 197.50 | 40 | 0 |
| 5000 | recheck-1 | 2.57 | 2 | 0 |
| 5000 | recheck-10 | 7.61 | 3 | 0 |
| 5000 | recheck-100 | 87.59 | 23 | 0 |

## Transaction-scoped ledger verification

| Historical journals | Policy / 10 new appends | Median ms | Tracked SQL calls | Allocated MB |
|---:|---|---:|---:|---:|
| 1000 | full-batch-10 | 2216.86 | 407 | 32.55 |
| 1000 | newest-batch-10 | 114.18 | 377 | 3.10 |
| 10000 | full-batch-10 | 12030.86 | 407 | 294.91 |
| 10000 | newest-batch-10 | 161.19 | 377 | 3.08 |

The direct-lending-shaped ledger workload acquired one posting-authority lease and
performed ten guarded appends in one serializable transaction, then rolled back.
Setup independently checked historical chain counts and used a fresh verifier after
the rollback. The fixture is synthetic fill journals, not the complete direct-lending
command. The newest-link policy has a different verification guarantee; its timings
are context, not a justification to weaken full-history verification. Historical
audit reads and hashing are expensive at 10,000 retained journals, but the measured
calls do not grow with history. A transaction-owned verification cursor is a credible
next optimization only after concurrent commits, rollback, retry and process restart
tests prove independent historical integrity; no production audit policy was changed.

Raw [trial receipts](trials.jsonl) and [manual driver](driver.cs). The driver links the
benchmark sources against the repository's built assemblies and uses the same
`MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` and `MERIDIAN_LEDGER_CONNECTION_STRING`
disposable database. Enable `pg_stat_statements` in shared preload libraries before
running the driver. The warehouse-like diagnostic requires PostgreSQL; never point it
at a live or shared production database.
