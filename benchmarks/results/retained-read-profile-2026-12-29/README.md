# Retained stress history read-path diagnostic — December 29, 2026

Baseline: `9cdaf29fe0a25b480a112dbed6d2c05f1ee4121a`. The isolated Release diagnostic compiled
the production `MarginStressRunStore`, referenced the repository storage and contract projects,
and ran the same fixture and profile method as the workflow probe candidate. Debian 13, AMD
EPYC 9V74, 9 available logical processors, about 9.7 GiB visible RAM, ext4-backed workspace,
.NET 10.0.100 SDK and 10.0.0 runtime. Another repository build was compiling during these
trials. Not an idle-machine baseline, not a hardware certification and not a cold-SSD test.

Each cell contains the median of three passes at a fixed file population. Fixture creation
and warm-up are excluded from the timed region. Allocated MB are decimal megabytes and
represent total process allocations during the measurement. Raw JSONL includes per-pass
times, allocations, sampled memory, collection counts and pause time. Dictionary and
authorization projections are not timed here; this is the record-read diagnostic only.

| Files | Read mode | Elapsed ms | Allocated MB | Buffered read ms | Buffered parse ms |
|---:|---|---:|---:|---:|---:|
| 100 | sync-handle-async-json | 42.6 | 4.87 | — | — |
| 100 | async-handle-async-json | 31.9 | 4.85 | — | — |
| 100 | sync-json | 45.3 | 4.76 | — | — |
| 100 | buffered-sync-read | 27.6 | 7.30 | 1.8 | 24.4 |
| 100 | buffered-async-read | 34.8 | 7.36 | 4.5 | 29.3 |
| 1000 | sync-handle-async-json | 173.0 | 47.82 | — | — |
| 1000 | async-handle-async-json | 378.8 | 48.21 | — | — |
| 1000 | sync-json | 426.1 | 47.17 | — | — |
| 1000 | buffered-sync-read | 355.4 | 72.77 | 27.6 | 285.0 |
| 1000 | buffered-async-read | 363.8 | 73.29 | 34.0 | 325.3 |
| 5000 | sync-handle-async-json | 875.4 | 238.89 | — | — |
| 5000 | async-handle-async-json | 1158.8 | 239.41 | — | — |
| 5000 | sync-json | 704.3 | 233.06 | — | — |
| 5000 | buffered-sync-read | 900.9 | 361.94 | 154.7 | 725.2 |
| 5000 | buffered-async-read | 892.4 | 364.12 | 189.0 | 696.0 |

## Interpretation

At 5,000 records, buffered reads allocate about 123–125 MB more than the current streaming path.
Buffered parsing consumes most of the elapsed time in those modes. Synchronous streaming was
faster at this population in these trials but slower at 1,000 files and occupies the requesting
thread. Asynchronous handles did not deliver a consistent improvement. Individual pass times vary
substantially, especially during concurrent compilation. Do not select a production reader based
on these numbers. Repeat on idle matched hardware and under the fixed-arrival load before changing
cancellation, limits, authorization boundaries or the shared write-once reader.

Raw data: [100](profile-100.jsonl), [1,000](profile-1000.jsonl), [5,000](profile-5000.jsonl).

## Follow-up full-project executable trials

After compilation stopped, the full benchmark executable ran the original five read modes
and then the additional asynchronous pooled-buffer candidate on the same three sizes. The
second set compares six modes including the pool, with the same source revision, SDK and
`DOTNET_PROCESSOR_COUNT=4`. Shared infrastructure remains a limitation. The pool clears
its rented memory on return; the diagnostic bounds each synthetic file to 4 MiB, not a
production file-size cap. Median results in the six-mode comparison:

| Files | Mode | Elapsed ms | Allocated MB |
|---:|---|---:|---:|
| 100 | sync-handle-async-json | 57.4 | 4.90 |
| 100 | async-handle-async-json | 55.4 | 4.90 |
| 100 | sync-json | 37.3 | 4.75 |
| 100 | buffered-sync-read | 39.8 | 7.32 |
| 100 | buffered-async-read | 44.3 | 7.38 |
| 100 | pooled-async-read | 45.6 | 4.79 |
| 1000 | sync-handle-async-json | 171.8 | 47.83 |
| 1000 | async-handle-async-json | 454.1 | 48.33 |
| 1000 | sync-json | 277.7 | 46.90 |
| 1000 | buffered-sync-read | 363.7 | 72.79 |
| 1000 | buffered-async-read | 330.7 | 73.12 |
| 1000 | pooled-async-read | 165.7 | 46.97 |
| 5000 | sync-handle-async-json | 909.9 | 239.30 |
| 5000 | async-handle-async-json | 754.9 | 239.04 |
| 5000 | sync-json | 490.8 | 232.90 |
| 5000 | buffered-sync-read | 516.0 | 361.62 |
| 5000 | buffered-async-read | 683.1 | 364.10 |
| 5000 | pooled-async-read | 687.2 | 234.75 |

The 5,000-record pooled median was 687 ms and 234.75 MB compared with the current
synchronous-handle/async JSON 910 ms and 239.30 MB. Whole-file allocations were 362–364 MB.
The first follow-up five-mode runs and the six-mode runs show substantial timing variability,
so these establish a reasonable narrow candidate, not a guarantee. The production listing
candidate opts in only for <=64 KiB retained stress files, validates the entire payload
(including trailing content and UTF-8 BOM behavior), clears buffered bytes on return, and
streams larger or changed-length files. Direct file reopening remains the original stream
path. The actual listing and mixed-workload comparison must determine acceptance.

Raw idle [100](idle-profile-100.jsonl), [1,000](idle-profile-1000.jsonl), [5,000](idle-profile-5000.jsonl)
and pooled [100](pooled-profile-100.jsonl), [1,000](pooled-profile-1000.jsonl), [5,000](pooled-profile-5000.jsonl).

## Matched compiled production candidate

A clean incremental Release benchmark build (zero warnings/errors) used the newly compiled
production assemblies. The preserved baseline executable uses identical benchmark diagnostics,
but the pre-optimization production assemblies. Three fresh processes per variant and record
population were run in alternating order, with the same runtime configuration and
DOTNET_PROCESSOR_COUNT=4. The store is cold but the OS page cache is warmed by fixture
creation and JIT warm-up. Results are medians of independent runs.

| Records | Baseline first-open ms | Candidate first-open ms | Baseline allocated MB | Candidate allocated MB | Baseline repeated median ms | Candidate repeated median ms |
|---:|---:|---:|---:|---:|---:|---:|
| 100 | 52.88 | 40.01 | 4.87 | 5.20 | 0.17 | 0.15 |
| 1000 | 468.19 | 391.38 | 48.57 | 51.90 | 1.22 | 2.57 |
| 5000 | 773.49 | 697.56 | 242.95 | 259.62 | 6.15 | 7.59 |

The actual first-open allocation increased roughly 7%, despite the diagnostic pooled mode
allocating less. Latency improved 10–24% on cold-store opens; repeated cached listings
were slower at 1,000 and 5,000. These are limited, shared-cloud observations.

The fixed-arrival mixed-load comparison (100 retained stress runs, two concurrent research
studies, durable ingestion, force every listing to reopen, 60 offered interactions at
50 ms) ran three alternating trials each. The unchanged matrix runner verified every
arrival receipt and recalculated p95 independently.

| Variant | Offered p95s (ms) | Median p95 (ms) | Budget misses |
|---|---|---:|---:|
| Baseline | 2061.4, 1546.1, 1773.9 | 1773.9 | 3/3 |
| Candidate | 1186.6, 1499.3, 1471.0 | 1471.0 | 3/3 |

The candidate reduced median offered p95 by 17.1% but did not meet the response budget.
All 360 interactions were accounted for. The production optimization is a candidate,
not accepted as meeting the performance envelope. Preserve the original path for
comparison; further profiling and physical validation are required before merging.

Raw records and matrix receipts: [candidate-comparison](candidate-comparison/).
Reproduce cold runs with `--workflow --listing-only --reopen --records N`; use the matrix
runner with `--runs 3 --cases representative --unread-listing --arrivals 60 --arrival-interval-ms 50`
on each build (alternate order). Host runtime settings must match.
