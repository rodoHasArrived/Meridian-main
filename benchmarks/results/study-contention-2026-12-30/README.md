# Study replay during durable ingestion, December 30, 2026

Four concurrent studies allocated **819 MB less per process** with the same input,
load schedule and financial checks. Median offered p95 fell from 1,279 to 653 ms.
One of the three pairs got slower. The evidence supports reducing allocation. It
does not establish a general latency bound or justify a new scheduling limit.

## Results

[Combined trials](mixed.json) include the unmodified baseline (original) and both changes
(candidate). The key suffix identifies study count, with s for ingestion disabled.
All 1,200 scheduled responses were verified. The 18 ingestion runs consumed 1.8 million
events. Two baseline four-study runs missed the offered latency budget. No candidate
run in this series missed a probe budget.

| Concurrent studies with ingestion | Allocation MB | Offered p95 ms | Queue p95 ms | Service p95 ms | Slowest sweep s | Events/s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 1,500 → 1,294 | 56 → 67 | 45 → 52 | 5.1 → 7.2 | 3.57 → 4.98 | 11,928 → 10,532 |
| 2 | 2,570 → 2,162 | 94 → 130 | 86 → 61 | 5.9 → 6.9 | 4.88 → 3.94 | 9,116 → 10,831 |
| 4 | 4,716 → 3,897 | 1,279 → 653 | 1,278 → 553 | 14.0 → 4.6 | 9.53 → 8.54 | 7,286 → 7,293 |

| Studies | CPU s | CPU share of four logical CPUs | Peak working set MB | GC pause ms | Gen 0+1+2 counts | Process read/write MB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 21.17 → 23.83 | 62% → 60% | 479 → 536 | 279 → 346 | 21 → 15 | 8.05/110.78 → 9.10/111.83 |
| 2 | 26.23 → 25.14 | 58% → 66% | 613 → 579 | 593 → 461 | 32 → 28 | 9.73/110.90 → 10.26/111.43 |
| 4 | 35.72 → 34.91 | 63% → 62% | 799 → 780 | 1,332 → 1,639 | 55 → 44 | 14.41/112.11 → 14.15/111.87 |

Four-study p95 pairs in ms were 1,279 → 655, 1,376 → 442 and 290 → 653.
Queueing accounts for most of the first two baseline tails. Listing took about 96%
of started service time at baseline. No instrumentation separates scheduler stalls,
JIT, file waits and GC contributions to individual queue delays. Four studies without
ingestion (one pair) used 4,295 → 3,476 MB, 31,608 process reads each and 623 → 570 ms
offered p95. Lower allocation did not consistently reduce pauses or tail latency.

## Attribution and guardrails

The [storage-only series](storage-only.json) retains 24 preliminary trials. Both
ingestion-only controls missed the one-second offered budget, including a baseline
with 1,019 ms offered p95 but just 27 ms service p95. One four-study, no-ingestion
candidate outlier reached 7,358 ms under severe host memory pressure. This series
includes overlapping compiles. It shows why a single delayed response cannot be
attributed to the study worker count. Four studies with ingestion allocated about
4,714 → 4,070 MB after the storage change alone, short of the 15% mixed target.

* Strict daily reads formerly requested 64 KiB per small file. Four parallel
  CaptureDailyBarsAsync calls over 2,609 weekdays each used about 796 → 157 MB
  with 4 KiB refills. A combined file stayed near 33 MB. A warm read compared
  every serialized event against its source before five repetitions. The file
  name affects buffering only. Large dated partitions may need more refills.
* A separate VerifyAsync fixture over 12 × 2,609 unreceipted daily bars measured
  about 64 → 42 MB per sweep after skipping duplicate bookkeeping for a single
  selected bar. Every event retained its object identity and order. Version selection,
  exclusions, non-null receipts, streaming aggregates and ties retain their checks.
* Four simultaneous sweeps per build returned identical serialized results across
  all eight sweeps (96 grid rows, best index 6). The storage and verifier diagnostics
  are separate experiments. Their savings cannot be added to the combined result.

No new shared state, concurrency controls or persistent formats. Revert on a lost
record, version or evidence mismatch, or sustained throughput regression. Recheck
on a quiet host and on Linux before setting an admission policy.

## One-study repeat

The initial one-study median lost throughput, so we ran [three more fresh pairs](one-study-repeat.json)
with the same probe and inputs after the build. The isolated probe directory needed its
native runtime dependencies copied before starting these measurements. The baseline
ran first, second, then first. All six passed. Median throughput was 11,727 → 13,169
events/s, offered p95 was 62 → 21 ms and allocation was 1,500 → 1,297 MB. The
direction of the timing effect changed. Treat the light-load latency and throughput
results as inconclusive. Allocation fell in every mixed pair.

## Measurement contract

The baseline is `69bbe5932976a468ec6591b5adb382932313e9f0`. Each fresh process prepares
100 synthetic stress records, lists the 75 visible to the local owner, computes NAV
and curve PV, and serializes the response. Each sweep runs 12 combinations on ten
years of SPY weekday bars with TLT alongside, one file per session. Ingestion publishes
100,000 events across 50 symbols through the durable pipeline. No external account,
market, PostgreSQL, browser or desktop is involved. Database waits are out of scope.

The experiment uses only the two workflow probe files from [#5040](https://github.com/rodoHasArrived/Meridian-main/pull/5040)
at `17cacd0604ae8cf4bbb2b90a080257f11ed9c3c7`. None of its production changes or its
other probes are included. There is no new arrival scheduler here. The comparison
uses the same probe binary and swaps only the Release production assemblies in a
disposable benchmark output directory between fresh processes.

The workload offers 60 responses at 100 ms intervals, including the first request
at the release barrier. Fixture creation is excluded. Runtime startup effects such
as first-use JIT and GC remain. Files are newly written with no cache eviction.
The reader is sequential. A late response can queue subsequent requests. Offered
latency includes that wait and keeps all 60, even beyond the first worker completion.
Started latency includes only reads begun before that boundary. Each p95 uses the
nearest rank. Table entries are medians across three fresh processes per build for
each mixed case. Percentiles of queue and service time cannot be added.

Windows 11 Pro, i5-13500, 20 logical processors, about 16 GiB RAM, .NET SDK 10.0.100,
runtime 10.0.0, Release, host runtime configuration (server GC, thread pool 8–100).
DOTNET_PROCESSOR_COUNT=4 and process affinity to logical CPUs 0,2,4,6 immediately
after launch. This is a shared development PC with concurrent unrelated builds and
variable memory pressure. It does not reproduce the December 28 Linux CPU quota.
Process I/O deltas are psutil counters sampled from the workflow-started signal
until the result line, including runtime traffic. They cannot establish disk latency.
The probe samples memory every 10 ms. Managed allocations are cumulative across the
whole process during measurement, not peak retained memory.

## Reproduction

Use an isolated checkout at the baseline and a second one at this change. From the
root of each checkout in PowerShell, with the SDK and Git installed, build the same
offered-arrival probe using a temporary MSBuild import outside the tree.

~~~powershell
git fetch origin refs/pull/5040/head
$probe = '17cacd0604ae8cf4bbb2b90a080257f11ed9c3c7'
$dir = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
foreach ($file in 'WorkflowInteractions.cs','WorkflowProbe.cs') {
    git show "${probe}:benchmarks/Meridian.Benchmarks/$file" | Set-Content "$dir/$file" -Encoding utf8
}
@"
<Project>
  <ItemGroup Condition="'`$(MSBuildProjectName)' == 'Meridian.Benchmarks'">
    <Compile Remove="WorkflowProbe.cs;WorkflowInteractions.cs" />
    <Compile Include="`$(MSBuildThisFileDirectory)Workflow*.cs" />
  </ItemGroup>
</Project>
"@ | Set-Content "$dir/import.targets"
dotnet build benchmarks/Meridian.Benchmarks -c Release -p:ShouldUnsetParentConfigurationAndPlatform=false -p:RunAnalyzers=false -p:CustomAfterMicrosoftCommonTargets="$dir/import.targets"
$env:DOTNET_PROCESSOR_COUNT = 4
$hostConfig = 'src/Meridian/bin/Release/net10.0/Meridian.runtimeconfig.json'
$dll = 'benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll'
dotnet exec --runtimeconfig $hostConfig $dll --workflow --studies 4 --arrivals 60 --arrival-interval-ms 100 --signal
~~~

Pin each child to the same CPUs on comparable hardware. Repeat with studies 1 and 2.
Use --no-ingestion for the study-only control and --studies 0 with and without
ingestion for the no-study controls. Preserve the JSON even on exit 1, which reports
missed budgets. For the mixed comparison the study counts in successive passes are
1/2/4, 4/2/1 and 2/1/4. Baseline runs first when pass number plus study count is odd.
Validate sequences 0 through 59, each due time and queue plus service identity, then
recalculate offered p95 from the 57th smallest response. Require exactly 100,000
consumed events in every ingestion run. The probe also checks WAL observation count,
owner-visible population, NAV of 39,290 and curve PV against its unloaded control.
A sweep must produce a ranked result. These checks do not compare every fill.
