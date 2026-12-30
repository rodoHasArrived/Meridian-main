# Security Master conflict queue and scoped rebuild, December 29, 2026

Baseline: `origin/main` at `9cdaf29fe`. .NET 10.0.0, Release, PostgreSQL 16.16 on loopback (`shared_buffers=512MB`),
4-vCPU Linux VM (Xeon 2.10 GHz, 15 GB), warm database cache, synthetic securities. This takes opportunities 4 and 5
of the [stress history pass](../stress-history-reopen-2026-12-28/README.md).

## Finding

1. **Every read of the conflict queue loaded every security**, with all its terms, identifiers and aliases, to find the
   few that share an identifier. It does so while holding the lock that conflict recording needs. The queue, the
   ingest status page, each provider reconciliation and each import read it.
2. **A scoped rebuild read each security's history and its committed row back one at a time**, although grouped readers
   for both already existed.
3. **Every write of a security sent one insert per identifier.** This was the largest group of statements in the rebuild.

## Change

| Path | Before | After |
|---|---|---|
| Conflict queue | Load all securities, then detect | PostgreSQL finds the securities that may share a claim. Only those are loaded. The same detector decides |
| Scoped rebuild | Two history reads and one readback per security | Two history reads per 256 securities, one readback per 500 |
| Any projection write | One insert per identifier | One insert per security, same transaction and matching rules |

Nothing is cached, and no index, migration or setting was added.

## Results

`conflict-queue` medians of 9 reads per process, two processes per build in mirrored order. One pair of securities in
500 shares an ISIN.

| Securities | Before | After | Allocated per read | Commands |
|---|---:|---:|---:|---:|
| 200 | 18.3, 20.3 ms | 12.0, 13.1 ms | 2.0 → 0.08 MB | 10 → 10 |
| 1,000 | 56.2, 57.5 ms | 25.2, 26.8 ms | 9.8 → 0.10 MB | 14 → 10 |
| 5,000 | 232, 240 ms | 71, 72 ms | 47.8 → 0.31 MB | 46 → 10 |
| 20,000 | 879, 941 ms | 243, 246 ms | 188 → 1.0 MB | 166 → 10 |

`scoped-rebuild` of 1,000 securities with four or five identifiers each, medians of 3 per process, three processes per build:

| | Before | After |
|---|---:|---:|
| Time | 14.8, 15.9, 15.9 s | 11.1, 11.4, 11.7 s |
| Fastest to slowest run | 14.0–16.5 s | 10.5–12.2 s |
| Commands | 22,435 | 14,451 |
| Allocated | 262 MB | 211 MB |

The final query differs from the one used for the rebuild rows only in how it treats non-ASCII letters. One more run
with it took 11.0 s. In separate earlier runs of 3 the grouped reads alone took 12.0 and 13.4 s against 13.4 and 14.8 s, so most of the gain
comes from the single insert. Output hashes were identical in every pair of builds.

**Costs.** PostgreSQL now normalizes, hashes and sorts every live claim on each queue read, about 0.36–0.40 s for 300,000 claims in
a separate test of an earlier form of the query. It spilled about 10 MB to disk there with the default `work_mem`. The read still grows with the
universe, more than three times more slowly.

**Limits.** One shared VM with the database on the same host. A slower network would favour the new build, which sends
fewer commands, but that was not measured. If most securities shared a claim, the queue would load nearly all of them and also pay for
the query. Peak memory, CPU use, lock waiting and concurrent imports were not measured. These are not production predictions.

## Contract and equivalence

- **Unchanged:** the detector, conflict ids, supersession, reopening, operator decisions, lock order and the time cutoffs.
- **The SQL key is coarser than the detector's.** It ignores separators, case and provider namespace for every kind.
  An extra security costs one read. A missed one would close a real conflict, so the key also starts from the raw alias
  and primary values rather than their stored normalized columns.
- `SecurityMasterClaimantReadPostgresTests` compares both reads over 16 claim shapes, with the expected pairs also stated by hand.
- **Found in review:** PostgreSQL and .NET upper-case `ı` and `ſ` differently, so the key could have missed a claim containing
  one. The key now follows .NET, and the test covers both letters.
- **Rejected during the pass:** the first query joined the claims to themselves. PostgreSQL underestimated the rows at 200 securities and took
  117 ms against 20 ms before. The final query counts owners in a window instead.
- **Roll back** if a queue read ever differs from `DetectAll` over `LoadAllAsync`: restore that one call. No data changes.

## Reproduce

```bash
export MERIDIAN_SM_WARM_BENCH_DB="<disposable database>"
dotnet build benchmarks/Meridian.SecurityMasterWarm.Probe -c Release
probe=benchmarks/Meridian.SecurityMasterWarm.Probe/bin/Release/net10.0/Meridian.SecurityMasterWarm.Probe.dll
dotnet $probe 20000 9 conflict-queue
dotnet $probe 1000 3 scoped-rebuild
```

For the baseline, copy the probe's `Program.cs` into a worktree at `9cdaf29fe`.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading current code, with the effect unverified.
"Earlier" means carried from an earlier dated list and not checked again. Accept each only with identical outputs
and a reproducible saving, and revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Conflict queue | Measured | Load possible claimants; or cache the result, which can go stale | Medium: missed claimant / S | Done |
| B | Scoped rebuild reads | Measured | Existing grouped readers | Low, S | Done |
| C | Identifier writes | Measured | One statement per security | Medium: identifier history / S | Done |
| 1 | Rest of a projection write | Measured: about 14 commands per security remain | Group aliases and their revisions as identifiers are now | Medium: alias history / M | Next |
| 2 | Contract notices for one account | Source: loads every active security, then keeps the held ones | `GetProjectionsAsync` for the held ids | Low, S | Next |
| 3 | Factor drift page | Source: loads the universe to take one asset class, then reads each history alone | Filter in SQL | Low, S | Next |
| 4 | Security search with profile filters | Source: loads the universe for one page | Filter by class in SQL first | Medium: same matches / M | Next |
| 5 | Incremental replay | Source: reads each changed security and its history alone | Group as in B; securities without a row need the old path | Low, S | Needs a large import |
| 6 | First stress listing after a start | Earlier: 1.4–1.6 s at 5,000 | Read whole files at once | Low, S | Next |
| 7 | Direct-lending batch | Earlier: verifies the whole ledger per journal | Verify once per transaction | Medium, M | Next |
| 8 | Servicer statement import | Source: scans every retained row for each position row | Set of row hashes | Low, S | Needs a large import |
| 9 | Rejected journal file rows | Source: scans file issues for each row | Group issues by row | Low, S | Needs a large file |
| 10 | External ledger export | Source: scans all activity for each account | Group once | Low, S | Needs a large chart |
| 11 | User audit append | Source: rereads the whole audit file for each event | Check the tail | Medium: recovery rule / S | Few events; not worth it yet |
| 12 | Promotion records | Source: each reader parses the whole file under a lock | Keep rows of an unchanged file | Medium: authority check / S | Few records; not worth it yet |
| 13 | Backtest and paper comparison | Earlier: filters all orders per symbol and side | Group once | Low, S | Needs a wide universe |
| 14 | Kept replays and scenarios | Earlier: about 6 s for the 100 largest | Keep rows of unchanged files | Medium: digest check / S | Needs an owner decision |
| 15 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events | High: later detection / M | Needs an owner decision |
| 16 | Journals with many legs | Earlier: 3.2 s for 4,000 legs in a trigger | Check once per journal | High: posting guard / S | Needs an owner decision |
| 17 | Parquet beside JSONL | Earlier: flushes every batch | Let the sink say which events it holds | High: recovery / L | After #5013 |
| 18 | Research admission | Earlier: responses up to 13.2 s beside 4 studies | Limit studies running at once | Medium: slower studies / S | Needs an owner decision |

**Ranked next:** 1, 2, 7, 4, 3, 6. Host startup, streaming, browser rendering and WPF interaction (needs Windows) were
not measured in this pass.
