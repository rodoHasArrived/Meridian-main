# Partners’ capital evidence in retained reports

**Reviewed 2026-12-13** against `origin/main` at `492b68a9b35c24946c608a63824d9ec15e2eb26a`. This is a synthetic engineering study. It excludes document ingestion.

## Implementation contract recorded before changing the reader

The existing LedgerReportAmountBenchmarks covers revenue. Extend it to cover 10, 250 and 1,000 investors with four cash contributions each. At 250 investors the pilot spent about 59 ms binding alone. The 1,000-investor pilot exceeded one second under build load. Six movement measures per investor each rebuild a journal set and filter all mappings in ReportAmountBindingBuilder.RelatedCapitalInputs. That is 48 million membership checks at 1,000 investors. LedgerReportingAuthoritativeSource uses Build during capture. ReportLedgerAmountProvenanceService calls TryReplayRetained before exposing proof.

Use one local journal-to-position index per statement population and reuse the last movement selection across adjacent measures. Restore original mapping order even for interleaved journals. Bound extra storage by input lines plus one selection. Avoid retaining a cross-product of investors and shared journal lines. No global state, DI, durable writes, background work, new cancellation points or changed exception handling. Current and comparison periods build separately. Preserve opening-only and closing-account selection, all counterpart lines for every non-opening journal, repeated lines, first-seen distinct journal order, exact ordinal keys, empty support omission, zero amounts with support, independent output arrays, all identities, currency, decimal scale and scope. Leave access, verification, replay, rounding and recovery untouched.

Accept only with identical ordered binding digests, explicit adversarial support checks and at least 20% lower median verification time at 1,000 investors, without a material allocation or small-report penalty. Revert the reader change on drift, new shared state, unbounded growth or failure of this gate. No data rollback is needed.

## Investigation and priorities

Read alongside the [December 10 portfolio](runtime-performance-opportunities-2026-12-10.md), [tax lot investigation](runtime-performance-tax-lot-review-2026-12-10.md), [pipeline budgets](pipeline-benchmark.md), ADR-017 and [account scopes](../domain/account-and-book-scopes.md). Main already includes named lot indexing (#4157), three-way matching (#4091), replay merge (#4033), audit streaming, trial support lookup and shared verified replay (3fb8d1c545). The latter two do not eliminate per-investor movement scans. Open work reviewed via gh included investor capital #4147, reconciliation #4176, cash #4164, simulation #4108 and provider/connector changes. This change leaves those financial rules alone.

Ranks 1–6 order the next use of engineering time. Rank 1 has measured end-user-path CPU impact, modest effort and a direct equivalence oracle. Rank 2 has concrete storage evidence but needs migration review. Ranks 3–6 have growing input populations and simple experiments, with less confidence in actual operator impact. Remaining entries are unranked. Except for the binding and database observations, effects are hypotheses. Effort and ongoing maintenance are rated small, medium or large. For each candidate, accept only if the named cost falls reproducibly under the given experiment with exact outputs and safety conditions preserved. Roll back on any listed risk, cost regression or negligible gain. Changes would be measured independently.

| Rank and workflow | Current source evidence | Proposed change and smaller alternative | Experiment and expected saving | Risk to guard against | Effort / upkeep |
|---|---|---|---|---|---|
| 1 Certified capital | RelatedCapitalInputs scans once per movement | Index positions and reuse adjacent support, or only reuse one scan per investor | See controlled replay below | Lost or reordered proof, period bleed | S / S |
| 2 Artifact retention | Migration 004 duplicates the catalog primary key index | Retire redundant index after deployment checks, or first inventory deployed definitions | Replay package writes, compare WAL bytes, index size and read plans | DDL lock, losing a required named dependency | M / S |
| 3 Reconciliation handoff | ProviderIntegrationReconciliationHandoffService tests array membership per existing record | Add ordinal hash membership while keeping requested order, or prefilter by connection and count comparisons | 10k requested vs 100k staged, reduce comparisons | Tenant or idempotency drift | S / S |
| 4 Parameter sweeps | BatchBacktestService creates tasks across grid despite semaphore | Fixed workers, or bounded chunks | 20k short runs, reduce retained waiters and cancellation tail | Result slots, exceptions, independent strategy state | M / M |
| 5 Report publication | PostgresReportingArtifactCatalog inserts artifacts sequentially inside transaction | Npgsql batch, or bounded batch of 10 | 1–1,000 artifacts with injected RTT, fewer round trips and lower lock time | Atomicity, retry conflict or cancellation error | M / M |
| 6 Run history | StrategyRunReadService loads all promotions for a limited visible page | Store lookup on visible IDs, or filter before building dictionary | 50 runs against 100k promotions, fewer bytes and allocations | Wrong latest record or scope | M / M |
| Host readiness | StartupOrchestrator times mode execution to exit | Emit ready timestamp and first authorized response separately, or externally probe ready | Cold/warm runs, reduce attribution error against first useful interaction | Early readiness or high-cardinality metrics | S / S |
| Bootstrap and DI | SharedStartupBootstrapper reads minimal, logging and prepared configs. ProviderFeatureRegistration can load again | Share validated generation on identical paths, or count parses first | Trace opens across modes, fewer redundant reads | Stale secrets, self-healing, lifetime ownership | M / M |
| Security Master updates | SymbolRegistryService.SecurityMaster builds indexes before and after merge | Maintain candidate indexes during merge, or skip rebuild for proven no-op | 50k aliases plus corrections, lower peak allocation | Stale rename, failed publication, historical resolution | M / M |
| Archive reads | JsonlMarketDataStore.EnumerateCandidateFiles filters symbol paths over archive enumeration | Prune certain out-of-range partitions, or cancel during discovery | Cold and warm narrow queries over 10k partitions, fewer opens | Ambiguous legacy paths, missing observations | M / M |
| Retention checks | MarketDataDispositionAssessor reads all lines at once | Stream a finite snapshot, or cap concurrent scans | Large disposition history, lower peak heap | Incomplete evidence during append or cancellation | M / S |
| Historical normalization | CompositeHistoricalDataProvider reconstructs bars to fill source | Reuse proven immutable fully attributed series, or reuse unchanged elements | Million bars with mixed sources, fewer objects | Price basis, identity and provider rights | M / S |
| Stream pressure | EventPipeline has bounded modes, eviction accounting and sampled latency | Measure wait and durable commit separately, or add sampled stall counts | Burst with slow synthetic sink, lower diagnostic uncertainty at bounded CPU | Hidden loss, ordering, extra labels or per-event cost | S / S |
| Backtest preparation | BacktestEngine.CapturePrepareAndReplayAsync prepares per symbol per invocation | Reuse immutable prepared evidence within one sweep, or reuse only manifest validation | Repeat identical windows, fewer decodes | Look-ahead, changed actions, mutable state leakage | L / M |
| Report serialization | ReportingLedgerPopulationSnapshot.Retain serializes text then hashes UTF-8 | Incremental digest plus payload writer, or measure encoding separately | Large replay snapshots, lower transient memory | Different bytes or checkpoint hashes | M / M |
| Desktop queue | RecurringJournalQueueViewModel projects rows inside Publish after generation checks | Materialize pure rows before dispatch, or profile ReplaceWith notifications | Windows 5k occurrences, reduce dispatcher stalls | Stale scope, thread affinity, focus loss | S / S |
| Web classification | portfolio-classifications.tsx directly maps all heldSymbolMoves and unresolved notes | Virtualize moves, or paginate with explicit full counts | Browser 10k moves, lower DOM count and interaction latency | Hidden unresolved cases, stale preview or keyboard regression | M / S |
| Maintenance overlap | ParquetStorageSink.Compaction walks part files recursively alongside ingestion | Bound discovery per pass with resumable cursor, or first measure concurrent load | Compare simultaneous flush and compaction p95 and RSS | Starvation, missing parts or unsafe restart | M / M |

The API still checks access and manifest population before proof. Neither payment priority nor event drop policy changes. No new cross-request cache, mutable financial projection, index migration or shared analytical state was introduced. Production startup, browser and Windows interaction, mixed workloads, provider acquisition, cancellation latency and storage throughput were not timed. The resource-review scanner produces leads only.

## Isolated database check

PostgreSQL 17.12, disposable Unix socket only. Applied reporting migration 004 with schema public. Loaded 5,000 packages split across ten tenants, 20 artifacts per package with 256 repeated payload characters, then ANALYZE. Ran EXPLAIN (ANALYZE, BUFFERS) twice on the catalog package query from PostgresReportingArtifactCatalog with tenant1 and pkg301. Index scan on ix_reporting_artifact_catalog_package returned 20 rows (estimate 2), 23 shared hits, 0.071 then 0.017 ms execution. These two warm plan observations exclude network, decoding and hash verification. Both that index and reporting_artifact_catalog_pkey occupy 6,987,776 bytes each on identical tenant, package and artifact columns. No case here for adding an index. No before/after database claim.

## Controlled measurements

Debian 13 x64 cloud VM, AMD EPYC 9V74, five visible CPUs with four CPU quota and 16 GiB memory limit. SDK 10.0.100, runtime 10.0.0, Release, tiering disabled, processor 4 affinity. One process per revision, baseline first, same driver and dependencies with only Meridian.Reporting.ReadModels.dll exchanged. No concurrent build in this pair. No cold start or live data. The BenchmarkDotNet fixture uses seed 19, USD 5.00 cash against equity, unique IDs, one journal per minute starting January 1 2026 UTC, round-robin investor keys, monthly GAAP controls. Setup, serialization for comparison, and fixture creation are outside timing. Bind uses an already replayed pack. Verify checks retained amounts from a fresh ledger replay then describes rows. This includes binding. Do not add the savings. Neither path includes network, database, client rendering or durable writes.

Three warmups, collection, 21 synchronous calls for each size and method. Cells show median / nearest-rank p95 in ms with interquartile range. Tail estimates are coarse. CPU is process time per call including sampling and console overhead. Allocations are median managed bytes on the calling thread. GC columns are total generation 0/1/2 collections across 21 calls.

| Investors and operation | Before | After | Median saving ms | Bytes per call | CPU ms | GC counts |
|---|---|---|---|---|---|---|
| 10 bind | 1.405 / 1.702 (0.844–1.509) | 0.472 / 0.678 (0.393–0.546) | 0.933 (66.4%) | 423,888 → 394,216 | 1.65 → 0.79 | 0,0,0 → 0,0,0 |
| 10 verify | 2.136 / 5.598 (2.030–2.431) | 2.078 / 3.541 (1.817–2.429) | 0.057 (2.7%) | 1,472,680 → 1,443,008 | 2.70 → 2.29 | 1,0,0 → 1,0,0 |
| 250 bind | 57.598 / 68.972 (56.618–58.999) | 9.706 / 19.573 (8.605–10.496) | 47.892 (83.1%) | 9,685,640 → 8,930,272 | 58.91 → 10.70 | 12,5,0 → 11,6,0 |
| 250 verify | 88.848 / 105.533 (86.541–101.028) | 42.516 / 50.202 (41.285–46.568) | 46.332 (52.1%) | 32,726,744 → 31,971,376 | 92.71 → 44.09 | 37,22,6 → 39,27,9 |
| 1000 bind | 869.457 / 958.467 (843.345–919.279) | 48.925 / 95.395 (45.307–56.775) | 820.532 (94.4%) | 34,796,616 → 31,774,432 | 878.19 → 54.61 | 44,25,5 → 40,23,5 |
| 1000 verify | 1078.780 / 1156.737 (1035.943–1109.068) | 184.712 / 241.031 (180.836–192.475) | 894.067 (82.9%) | 124,468,232 → 121,445,456 | 1073.23 → 191.60 | 123,68,14 → 118,65,13 |

At 1,000 investors and 8,000 mappings, median verification implies 0.93 → 5.41 serial verifications per second. Allocation fell 3,022,776 bytes (2.4%) per verification. Whole-process peak working set including setup and prior cases was 330,125,312 → 305,246,208 bytes. Intermediate peak after the largest bind was higher (227 → 267 MB). These high-water marks do not isolate live index memory. The new index holds one position per mapping plus journal groups. Sorting k matched positions costs O(k log k) per selection. Very broad joint journals, one active investor among many unrelated postings and repeated nonadjacent rows deserve separate profiling. Full verification still allocates about 121 MB. Collection counts rose at 250 investors in verification. The small verification ranges overlap. No capacity forecast follows from one run per revision.

All three serialized binding arrays matched across revisions. The following lines give investor count, amount count and SHA-256 of ordered System.Text.Json UTF-8 output, including IDs, labels, amounts, currency, scope and line order.

```text
10 121 59E8535BCDC44163BFB2365C858359AC0E4E1DFF05BA72FCC0FA857E01E5DCCD
250 2521 114DE34C24FFDC10ABED91081502DCFFEE6C270152690F358851974F5432DBAA
1000 10021 03BFDEA073C0B6A8F7FEA3CAC5D913ABECD8F805F4FBB65E20BE0DAA77EBE232
```

## Reproduction

The standard benchmark entry point is `dotnet run -c Release --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -- --filter '*CapitalBindingBenchmarks*'`. For the exact samples above use the following temporary console driver to include CPU and ordered hashes. Put Program.cs below in /tmp/probe. Use the PR fixture for both revisions. Run from the PR checkout, with the .NET SDK on PATH. The baseline assembly was built before source edits. The commands here use a separate worktree for that step.

```bash
git worktree add --detach /tmp/reference 492b68a9b35c24946c608a63824d9ec15e2eb26a
dotnet build /tmp/reference/src/Meridian.Reporting.ReadModels -c Release
cat >/tmp/probe/probe.csproj <<PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$PWD/src/Meridian.Reporting.ReadModels/Meridian.Reporting.ReadModels.csproj"/>
    <Compile Include="$PWD/benchmarks/Meridian.Benchmarks/LedgerReportAmountBenchmarks.cs"/>
    <PackageReference Include="BenchmarkDotNet" Version="0.15.8"/>
  </ItemGroup>
</Project>
PROJECT
dotnet restore /tmp/probe
dotnet build /tmp/probe -c Release --no-restore -m:2
cp -a /tmp/probe/bin/Release/net10.0 /tmp/finalopt
cp -a /tmp/finalopt /tmp/finalbase
cp /tmp/reference/src/Meridian.Reporting.ReadModels/bin/Release/net10.0/Meridian.Reporting.ReadModels.dll /tmp/finalbase/
for version in finalbase finalopt; do
  DOTNET_TieredCompilation=0 taskset -c 4 dotnet /tmp/$version/probe.dll 10 250 1000 >/tmp/$version.out
done
```

```csharp
using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using Meridian.Benchmarks;
var p = Process.GetCurrentProcess();
foreach (var n in args.Select(int.Parse))
{
    var b = new CapitalBindingBenchmarks { Investors = n };
    b.Setup();
    var a = b.Bind();
    Console.WriteLine($"{n} {a.Length} {Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(a)))}");
    Run("bind", () => b.Bind().Length);
    Run("verify", b.Verify);
    void Run(string name, Func<int> work)
    {
        for (int i=0;i<3;i++) work();
        GC.Collect();
        var gc = Enumerable.Range(0,3).Select(GC.CollectionCount).ToArray();
        var cpu = p.TotalProcessorTime;
        for(int i=0;i<21;i++){
            long start = GC.GetAllocatedBytesForCurrentThread();
            long t = Stopwatch.GetTimestamp();
            int count = work();
            var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread()-start;
            Console.WriteLine($"{n} {name} {count} {ms:F4} {bytes}");
        }
        p.Refresh();
        Console.WriteLine($"{n} {name} CPU {(p.TotalProcessorTime-cpu).TotalMilliseconds} GC {string.Join(",",gc.Select((v,i)=>GC.CollectionCount(i)-v))} Peak {p.PeakWorkingSet64}");
    }
}
```

## Regression protection and review

CapitalBindingTests constructs independent support expectations including interleaved journals, two capital lines for the same investor in a joint journal, counterpart-first evidence, case-sensitive keys, exact decimal amounts, omitted opening-only movement, supported zero and nonadjacent repeated keys. The separate 500-investor test counts reads through both indexing and enumeration. In an isolated xUnit host against the baseline assembly the financial case passed and the structural case correctly failed with 506,000 reads against a ceiling of 20,000. Both passed against the changed reader. That ceiling allows additional fixed passes without depending on CI timing. The benchmark also requires every retained replay to reproduce and checks investor count.

A separate AI review found no blocking scope or ordering issue and flagged the cost of sparse or shared activity. The reader now avoids building the index for opening-only investors. A process refresh before working-set reads corrected the pilot instrumentation. No pilot timings are included in the controlled table. Review and validation details are in the draft PR.
