# Host startup and the first request on December 24, 2026

Baseline: `origin/main` at `2c5d785e`. PostgreSQL 16.16 on the same host, .NET 10.0.0, Release,
4-vCPU Xeon 2.30 GHz Linux VM, 15 GB. Every number is a median with its range, from
[`run-host-startup-probe.py`](../../run-host-startup-probe.py).

## Finding

Startup had not been measured in earlier passes. A warm start against a migrated, empty database took
5.7 s until the host answered `/healthz`, and half of that was the first request itself.

1. **The first request builds all 2,026 endpoints.** ASP.NET Core does this inside the first request, and
   the generated request delegates resolve the JSON contract of every request body type as they are built.
   A sampled trace put 89% of that step in contract resolution, spread over very many types with no single hot spot.
   Whatever arrives first pays for it: a health probe, or the sign-in page.
2. **Each start asks the database about every migration script separately.** That was 233 of 451
   statements. It costs little on a local database and grows with the distance to a remote one.

## Change

| Step | Before | After |
|---|---|---|
| Endpoints | Built by the first request, one after another | Built in the background from the start of `StartAsync`, on at most half the processors, while the database checks and hosted services run |
| Applied migrations | One query per script | One query per migration set, under the same advisory lock and in the same transaction |

Routing still builds its own endpoints for the first request, but finds the JSON contracts already
resolved. Authorization, readiness checks and migration order are unchanged.

## Results

| Time from process start to a healthy answer | Before | After | Change |
|---|---:|---:|---:|
| Local database, pair 1 (5 runs each) | 5,665 ms (5,461–5,906) | 4,331 ms (4,059–4,552) | −24% |
| Local database, pair 2 (5 runs each) | 5,811 ms (5,712–6,084) | 4,484 ms (4,354–4,617) | −23% |
| Database round trip +2 ms (4 runs) | 7,044 ms (6,777–7,415) | 4,336 ms (4,233–4,475) | −38% |
| Database round trip +10 ms (4 runs) | 9,565 ms (9,443–9,948) | 4,466 ms (4,286–4,643) | −53% |
| Host limited to two processors (3 runs) | 5,533 ms (5,474–5,803) | 5,277 ms (5,217–5,441) | −5% |

| Other effects | Before | After |
|---|---:|---:|
| First request, sent 10 s after process start | 3,037 ms (2,801–3,548) | 277 ms (256–290) |
| Statements per start | 451 | 226 |
| Migration record queries per start | 233 | 10 |
| Processor time until healthy, local database | 7,070 and 7,270 ms | 8,030 and 8,100 ms |
| Peak working set just after start (scratch probe) | 394 MB | 414 MB |

**Costs.** Starting uses about 12% more processor time and 20 MB more memory, because the endpoints built
in the background are discarded. With two processors the port opens about 0.5 s later, and the gain is
small. With one processor the warm-up is skipped; repeated runs there overlapped and showed no clear change.

**Limits.** One shared VM, an empty data root, synthetic data and `desktop` mode. The remote database is a
local one behind a delay. Windows, the WPF desktop and installed packages were not measured.

## Equivalence

- Both versions migrated a fresh database: the schema dumps (20,383 lines) and all 232 migration records,
  except their timestamps, were identical after the first and the second start.
- Tests cover unchanged, changed, unrecorded, repeatable and new scripts, and the refusal of a changed
  one. The same test passes on the previous runner. A second test requires the same number of commands for
  2 and 40 scripts; the previous runner fails it with 42 against 4.
- Warm-up tests cover that request contracts are resolved before the first request and not again by it, a
  failing route group, and stopping while a group is being built.

## Reproduce

```bash
dotnet build src/Meridian/Meridian.csproj -c Release
createdb probe   # a disposable database on this machine
python3 benchmarks/run-host-startup-probe.py --database probe --user <role> src/Meridian/bin/Release/net10.0/Meridian.dll
```

The first start migrates the database and then refuses to run, because the capability floor is not set. Set
it in this disposable database only, then run the probe again:

```sql
insert into security_master.security_master_terms_capability_floor
  (singleton, minimum_declared_mapping_version, minimum_kernel_version, change_record, updated_by)
values (true, 'security-master-declared-schedule-v1', 'contractual-schedule-kernel-v1', 'disposable-probe', 'probe');
```

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading only. "Earlier" means carried
from an earlier dated list and not checked again. Accept each only with identical outputs and a
reproducible saving; revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | First request after a start | Measured: 2.8 to 3.0 s | Build endpoints in the background | Low, S | Done |
| B | Start on a remote database | Measured: 233 queries | One query per migration set | Low, S | Done |
| 1 | Start of an installed host | Measured: precompiled (ReadyToRun) code took 4.6 s against 6.5 s without A and B. Managed files grow from 223 to about 520 MB. The packaging notes say Sharpino.Lib cannot be precompiled, but version 7.1.0 now compiles for Linux and Windows with crossgen 10.0.0 | Precompile only Meridian's own assemblies | Medium: installer size, and Windows packages are untested / M | Needs an owner decision |
| 2 | First request | Measured: building contracts by reflection is most of the remaining work | Resolve each contract when its route is first used | Medium: changes how request bodies are read / M | Not needed after A |
| 3 | Database checks at start | Measured: about 0.5 s locally, one set after another | Run independent sets together | Medium: order is a stated contract / M | Next |
| 4 | Database checks at start | Measured: 33 connection resets and 226 statements remain | Share one connection for read-only checks | Low, M | Next |
| 5 | Route mapping | Measured: 0.8 s before `StartAsync` | Map routes while the database checks run | Medium: construction and failure order / M | Needs a design |
| 6 | Configuration at start | Measured: loading takes about 0.2 s of trace time, and the log shows it loaded several times | Reuse one validated snapshot | Medium: strict and tolerant readers differ / M | Next |
| 7 | Symbol data at start | Source: the log shows the Security Master cache warmed twice | Skip the second warm-up if nothing changed | Medium: closes a notification gap / S | Needs a large universe |
| 8 | Startup diagnostics | Source: `UiServer` logs its phase timings below the level the host keeps | Keep the final timing line | Low, S | Next |
| 9 | Automated fills | Earlier: loads the account's whole cash history for one balance (DL-36) | Sum in SQL | Medium: accounting read / M | Next |
| 10 | Statement import | Earlier: one insert per row (DL-37) | `COPY` | Low, M | Needs a baseline |
| 11 | Journals with many legs | Earlier: 3.2 s for 4,000 legs in a trigger (DL-38) | Check once per journal | High: a posting guard / S | Needs a decision |
| 12 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events on a post | High: later detection / M | Needs an owner decision |
| 13 | Direct-lending batch | Earlier: verifies everything per journal | Verify once per transaction | Medium, M | Next |
| 14 | Period-end open positions | Earlier: serializes both sides of each lot | Compare retained text first | Medium, S | Needs a baseline |
| 15 | Backtest studies | Measured in open PR #4749 | Read stored bars once | – | Left to that PR |
| 16 | Live ingest | Measured in open PRs #4730 and #4732 | Checkpointed flushes | – | Left to those PRs |
| 17 | Skipping migration checks when the version is unchanged | Would remove most remaining queries | Compare one digest | High: hides drift | Rejected |

**Ranked next:** 1 (once decided), 3, 6, 9, 13. Browser rendering, WPF interaction, large retained data
at start and interference between workloads were not measured in this pass.
