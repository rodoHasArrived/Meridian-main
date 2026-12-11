# Runtime review: finite archive-audit verification

Date: 2026-12-10 (America/Phoenix). Risk: **Level 2**. Status: implemented and locally measured; normal-project and Windows proof remain open. Separate AI review and the owner's merge decision remain distinct.

## Reviewed baseline and scope

The review fetched `origin/main` and started from `c9cad46c210f6d324387c26e2ce2b04bb81ffbb9` in an isolated checkout. It inspected current open PRs, repository instructions, storage/financial contracts, and the existing benchmark suites before selecting work. PR #4122 already addresses native backtest result-finalization overhead. Ongoing provider, Security Master, lot-basis and bond-scenario work is excluded from this batch. Document ingestion is excluded.

A later fetch observed `64896a6baeb43703394cfab61ba13e23850e05f2`, including #4122 and documentation consolidation #4126. Publication-time main advanced to `56225036574dff2cc9522ec7ccd7361342f56f70`, adding #4148. That main was incorporated through a normal merge; only generated documentation-health summaries conflicted and were queued for regeneration from the combined tree. The selected audit, checksum, catalog, desktop consumer and baseline generator sources are unchanged across these main revisions. Application measurements remain pinned to the original inspected commit.

The final filename check covered **39 open PRs**. No selected audit/catalog/desktop implementation file overlaps. Newly published #4151 and #4153 do share the supporting generator files. After inspecting their exact patches, this branch reuses **the exact production generator file from #4153 at `4ef77e7f987b9af40a36d2cc721a07b89bd9ba0e`**, rather than retaining a third keyword variant. Its source SHA-256 is `3d025b609372371e43252dd46c3648bf0d84c98e60f0538a8db4cb4b6535da28`. Complementary fresh-read/error regressions remain, with two orchestration/late-rollback tests reused from that PR. Neither financial feature is imported. This shared prerequisite needs one reconciled implementation after whichever overlapping PR lands first.

The selected workload is `StorageChecksumService.VerifyAuditChainAsync` calling `AuditChainService.VerifyChainAsync`. At the baseline, verification eagerly materializes every chain-log line before validating the first entry. This retains the complete textual population even for an immediately invalid chain. The concrete service is registered by the storage feature; the WPF archive-health action also intends to use it but omits the audit dependency. That missing-dependency correction is tracked separately below and is not a before/after performance claim about the existing desktop action.

The broader [opportunity portfolio](runtime-performance-opportunities-2026-12-10.md) records the independent passes and deferred hypotheses. In particular, `CatalogSyncSink` has an expensive multi-publication pattern but no confirmed production construction in this baseline; it was not selected as an active-host optimization.

## Implementation contract, established before changing verification

| Concern | Contract |
|---|---|
| Baseline input | Deterministic 1,000- and 100,000-entry JSONL chains, valid or corrupted at the first entry; fixed timestamps and a 144-byte synthetic retained source. Every entry references that source and the verifier must hash it again for every checked entry. |
| Baseline evidence | The initial 100,000-entry valid probe allocated approximately 390.4 MB per operation. The first-entry-corrupt probe still allocated approximately 87.2 MB because the entire 36.3 MB chain was loaded. Exploratory elapsed times were noisy; final comparisons use an explicitly recorded, consistent runtime configuration. |
| Input/output behavior | Preserve the verification result's validity, checked-entry count, first failing retained path and retained timestamp for stable files. Preserve physical line numbering, blank-line treatment, BOM/CRLF support, complete unterminated final lines, and malformed-tail rejection. |
| Intended optimization | Read and verify one line at a time from one open file handle, bounded to its captured byte length. Reuse the existing catalog's finite-read mechanism as an internal shared stream. Avoid following concurrent appends; permit atomic replacement without switching to a successor midway. |
| Financial invariants | No changes to source-file hashing, entry-hash calculation, predecessor comparison, ordering, retained bytes, timestamps, source identity, authorization, decimal values, financial rounding, or persisted formats. No hash cache and no validation elision. |
| Cancellation | Requested cancellation remains an interruption, not a tamper verdict. Propagate the token through line reads and source hashing. |
| Resource ownership | Catalog callers keep ownership of their existing streams. The audit reader owns and disposes its source. All success, first-failure and exception paths release the handle. |
| Concurrency/recovery | Verify the captured generation while a copy-on-write append publishes its successor. Premature EOF is an I/O failure, never valid completion. A late read failure may report the prefix already checked instead of zero; both implementations report invalid. There is no whole-chain/source multi-file transaction or stronger authenticity claim. |
| Memory/storage | Retained chain text becomes proportional to the longest line plus buffers, instead of the entire log. A single unusually large line remains large. No new cache, background task, persisted index, retention policy or storage format. |
| Acceptance | Stable verification tuples and retained bytes; exact first-failure evidence; finite captured reads under growth/replacement; truncated reads fail; cancellation propagates; measured early-failure allocation reduction and no unexplained valid-chain regression. Wall-clock CI assertions are excluded. |
| Regression scenarios | Independently generated SHA-256 chain/source fixtures, first/middle/last corruption, broken predecessor with a recomputed valid entry hash, missing source, malformed final line, complete no-newline tail, blanks/BOM/CRLF, source ownership, deterministic pending-read cancellation and concurrent atomic publication. Existing catalog snapshot, audit and atomic-file tests remain relevant. |
| Rollback | Revert verification/helper extraction if evidence checks change, append/replacement loses data or blocks unexpectedly, cancellation becomes a verdict, resource ownership changes, or measured benefit does not justify complexity. The related desktop correction can be reviewed/reverted independently. |

Existing verification accepts an empty or whitespace-only existing chain as valid with zero checked entries, whereas append refuses to extend an empty retained chain. This batch deliberately preserves that existing verification policy; changing it requires a separate semantic decision.

## Supporting generation-memory contract

Before changing the generation runner, repeated required documentation-generation attempts terminated with exit 247 while retaining snapshots of about 300.6 MB across 16,837 visible files. A resource-wrapped attempt recorded 906,896 KiB maximum child RSS; using a different allocator did not resolve termination. The exit and resource observations establish a reproducible local failure, not a kernel-confirmed OOM diagnosis. Inspection found that every snapshot rereads and retains a new `bytes` object for every file while invocation-start, pass-start and intermediate snapshots remain alive.

The supporting optimization will continue discovering the current file population and rereading every file. Only after a fresh read compares byte-for-byte equal at the same path may the current map reuse the prior immutable `bytes` object. Each snapshot remains a new dictionary; invocation-start bytes remain the rollback authority. Read failures, additions, deletions, same-length edits with unchanged timestamps, symlink checks, executable-mode checks, protected-content comparisons, fixed-point convergence, producer selection and stamp creation must retain their existing behavior. No metadata shortcut, skipped read, global cache, policy expansion or hook bypass is permitted.

The controlled workload is 96 distinct synthetic files of 512 KiB each, four simultaneously retained snapshots, five serial repetitions, using the actual snapshot and Git path discovery. Setup and complete byte verification occur outside measurement. Measure Python traced retained/peak bytes, elapsed time, actual read count/bytes and unique payload objects. Accept a substantial retained-memory reduction with identical read counts and content, passing write-protection/rollback/convergence tests, and successful normal generation. Revert if guard behavior changes or the retained-memory benefit does not justify the added comparison. This supporting developer-workload change is measured separately from application verification and its effects are never added to the application results.

## Measurement methodology

The committed BenchmarkDotNet fixture constructs its hashes independently using BCL SHA-256. Setup writes sequentially; timed execution follows the real checksum service into the real verifier. Result checks and source/chain byte-digest checks occur outside timing. Unique fixture paths have the same length but different identifiers, so separate runs have equivalent structures and sizes, not identical chain digests.

Measurements run locally on Debian 13, Linux x64, .NET SDK 10.0.100/runtime 10.0.0, Release. The host exposes Intel Xeon Platinum 8573C CPUs; the probe is pinned to CPU 2 and `DOTNET_PROCESSOR_COUNT=1`. The filesystem is temporary memory-backed storage with warm file data. These measurements do not establish production-disk throughput, Windows UI responsiveness, cold startup, database performance or whole-application working-set savings.

The full benchmark dependency build failed in the unchanged `Meridian.Contracts` compiler under this environment's available memory. A small source-linked harness compiles the actual selected production files, their actual logging/hash/atomic-writer dependencies, and the committed benchmark fixture. It does not substitute fake services, remove verification, or use stale compiled product assemblies. It is a focused local measurement, not proof that the normal project graph builds.

Final controlled probe runs use two warmups and 15 measured operations per case with tiered compilation disabled consistently. Wall time, process CPU time, total managed allocation, GC counts and sampled/process-peak working set are recorded. Working-set peaks include setup and warmups and cannot be attributed solely to verification. The host is shared; variability and the original exploratory runs are retained. No p95/p99 production claim is made from these small sample populations.

## Measured results

The final comparison rebuilds both implementations with the same committed [source-linked runner](../../benchmarks/run-audit-verification-probe.py), fixture, package pins and loop. The original baseline was measured before editing production; the baseline was then rebuilt and remeasured after the final optimized run to remove differences between the scratch harness and committed runner. Run order is not randomized. [All raw observations, source hashes, environment, summaries and reproduction commands](../../benchmarks/results/runtime-audit-2026-12-10/README.md) are retained, including the earlier exploratory measurements.

Each row below contains 15 measured operations after two warmups. Durations are medians; ranges are observed minimum–maximum. MB means 1,000,000 bytes.

| Workload | Baseline median ms [range] | Optimized median ms [range] | Baseline allocation / operation | Optimized allocation / operation | Allocation change |
|---|---:|---:|---:|---:|---:|
| 1,000 entries, valid | 26.292 [20.729–52.063] | 24.512 [18.902–32.981] | 3.908 MB | 3.896 MB | −0.31% |
| 1,000 entries, first entry corrupt | 0.896 [0.431–1.088] | 0.055 [0.024–0.247] | 878,848 bytes | 12,320 bytes | −98.60% |
| 100,000 entries, valid | 3,075.719 [2,700.355–6,035.863] | 2,969.346 [2,553.760–4,147.746] | 390.430 MB | 388.811 MB | −0.41% |
| 100,000 entries, first entry corrupt | 332.153 [229.255–541.456] | 0.044 [0.022–0.214] | 87.166 MB | 12,320 bytes | −99.986% |

For the 100,000-entry valid chain, the observed process peak was **213,532,672 → 55,640,064 bytes**, a reduction of 157,892,608 bytes, or **73.94%**. This is the peak observed during each process, including setup/warmup; it is not an isolated per-operation or full-workstation measurement. Median sampled working set and every process-peak observation remain in the raw files.

For the 100,000-entry early-failure case, median duration fell by **332.109 ms**, or **99.9866%**, and allocation fell by **87,153,296 bytes**. This result reflects avoiding an unread 36.3 MB suffix; it is not a gain in cryptographic throughput. Valid chains still rehash every source reference, and their total allocation falls by only about **1.62 MB per operation**. The valid-chain median duration changed by −3.46%, but the ranges overlap and the shared host was variable. **This review does not claim a reliable valid-chain speedup.**

| Additional measure | Baseline | Optimized | Interpretation |
|---|---:|---:|---|
| 100k valid median process CPU time | 1,551.551 ms | 1,345.965 ms | Sampled local CPU time; wall-time scheduling varies |
| 100k early failure median process CPU time | 171.181 ms | 0.046 ms | Very short samples are limited by timer resolution |
| 100k valid GC totals, generation 0 / 1 / 2, across 15 samples | 2,355 / 141 / 24 | 2,788 / 4 / 0 | More short-lived collections, far fewer promotions; not an additive performance gain |
| 100k early-failure GC totals, across 15 samples | 230 / 129 / 29 | 0 / 0 / 0 | Unread suffix allocations disappear |
| 100k valid entries/second derived from median wall time | about 32,513 | about 33,677 | Observed local throughput, subject to the same timing limitation |
| Retained chain/source storage | 36,299,936 / 144 bytes | 36,299,936 / 144 bytes | No storage-format, retention or source-byte change |
| Database commands | 0 | 0 | File-backed workload; no database performance claim |

The wrapper adds a small fixed object/buffer cost and finite-read checks. No cache upkeep, background CPU, index maintenance, extra persisted bytes or asynchronous queue was added. Both final first-failure sizes allocate the same median 12,320 bytes; this supports the finite early-read mechanism at the measured sizes, not a universal bound on arbitrary line length.

### Supporting generation snapshot measurements

The separate [Python snapshot probe](../../benchmarks/run-generation-snapshot-probe.py) ran the real generator snapshot on Python 3.12.16 with real Git-visible synthetic files, before editing the runner and after the implementation. After review strengthened Git isolation and publication review selected the existing #4153 implementation, the final probe used its `prior` keyword and remeasured the verbatim baseline module followed by the exact adopted module. Earlier pairs remain in `exploratory/`; their hashes identify the earlier implementation. The fixture remained warm and unchanged between snapshots. Five serial repetitions retained four complete maps each; all map keys and every payload byte were independently verified after measurement. Baseline and optimized raw JSON, module/helper hashes and a derived summary are retained with the application evidence.

| Measure per four-snapshot repetition | Baseline | Optimized | Interpretation |
|---|---:|---:|---|
| Median Python traced retained bytes | 201,381,712 | 50,377,264 | 151,004,448 fewer bytes; 74.98% reduction |
| Median Python traced peak bytes | 201,388,728 | 51,432,922 | 74.46% reduction; traced allocations, not process RSS |
| Actual file reads / bytes read | 384 / 201,326,592 | 384 / 201,326,592 | Every file is reread on all four captures |
| Unique retained payload objects / independent maps | 384 / 4 | 96 / 4 | Same-path immutable payload sharing; fresh current path dictionaries |
| Median elapsed ms [range] | 229.804 [201.611–718.400] | 157.515 [155.955–379.151] | Variable and overlapping; no reliable speedup claim |

All **31 maintained-generation tests and 7 buildctl-regeneration tests passed**, including existing protected-content restoration, executable-mode restoration, symlink refusal, fixed-point convergence, failed-generation handling and hook integration. Four original cases prove same-length/timestamp-preserving edits remain visible, unchanged files still receive a real read, read failures propagate, and additions/deletions preserve exact snapshots. Two reused cases exercise actual multi-producer/multi-pass sharing and restoration of invocation-start evidence after a later protected edit. The added comparison performs a bytewise pass after each fresh read; changed payloads still need distinct retained copies. Benefits depend on the fraction of unchanged files. This is finite invocation-local reuse, with no new persisted cache or changed write authority. It improves the required developer generation workload and is not counted as application performance.

The first normal optimized `buildctl.py regen --fix --docs-only` run, before adopting the identical-purpose #4153 prerequisite, **completed and converged in two passes**, with zero protection violations. It took 413.388 seconds and recorded 417,772 KiB maximum child RSS. This completed-run observation is not a controlled end-to-end timing or RSS comparison with earlier terminated attempts. All required steps passed; optional UML rendering returned 127 because Docker is unavailable. The standard stamp was written by the normal success path. The final publication run repeats generation after reporting edits; no stamp is synthesized or hook bypassed.

## Financial, persistence and concurrency regression evidence

The final source-linked xUnit execution compiled **114 real production/test source files** and ran **159 tests: 159 passed, 0 failed, 0 framework-skipped**. It includes the unchanged real catalog implementation and source-generated serializer, both existing catalog test files, existing checksum/audit/atomic-file tests, and the new captured-stream/audit tests. The inventory and individual outcomes are retained in [the evidence directory](../../benchmarks/results/runtime-audit-2026-12-10/README.md). No fallback serializer, fake production service, extracted implementation or old compiled Meridian assembly was used.

This is focused build/test proof, not a successful build of the normal project graph. Existing Windows-specific branches in the atomic-file tests return early on Linux; a zero skipped count does not establish Windows behavior. The separate process-helper audit suite and WPF test project were not executed locally.

| Invariant | Evidence and result |
|---|---|
| Financial and source bytes preserved | Independent BCL SHA-256 fixture with five distinct synthetic retained sources; exact verification tuple; chain/source bytes unchanged. Decimal price/quantity/currency payloads are retained verbatim. No valuation or rounding algorithm is changed. |
| First-failure identity and ordering | First/middle/last source and entry-hash corruption, plus a wrong predecessor with an independently recomputed valid entry hash. Exact path, timestamp and checked count pass. |
| Parsing and missing evidence | BOM/CRLF, blanks and physical line numbering, complete final JSON without newline, partial/malformed tail, missing source, and the existing empty-chain policy pass. Missing evidence is never manufactured as zero. |
| Finite retained generation | A 128-entry chain exceeding 32 KB is replaced after its first line is read. The old reader returns exactly the original remaining entries; a fresh verification sees the 129-entry successor. Linux execution passes; Windows sharing remains unverified. |
| Growth and premature EOF | Both async stream overloads stop at captured length after file growth. Truncation throws rather than accepting a prefix. Zero-length reads do not consume data. |
| Cancellation and ownership | Deterministically blocked inner-read cancellation, cancellation at EOF, an already-cancelled request against an exclusively locked existing chain, leave-open ownership and owned sync/async disposal all pass. |
| Catalog recovery semantics | Existing catalog snapshot tests pass with the extracted helper, including stale-writer, failure/cancellation, restart and retained-generation scenarios. |
| Desktop integration | Added real file-backed valid/tampered consumer tests and public pre-cancellation test; implemented but not executed because the local host is Linux. |

There is no new financial arithmetic, cache, account aggregation, backtest parallelism or journal-writing path. Those unrelated invariants are not claimed as newly exercised. Existing missing-chain handling still returns invalid before entering the verifier's read/cancellation block; the pre-cancellation regression covers an existing chain, preserving that boundary.

## Exact local validation and open checks

The environment prefix for .NET build/test commands was:

```bash
env DOTNET_ROOT=/tmp/meridian-dotnet PATH=/tmp/meridian-dotnet:$PATH \
  DOTNET_CLI_HOME=/tmp/meridian-runtime-cli \
  NUGET_HTTP_CACHE_PATH=/tmp/meridian-runtime-nuget-http \
  NUGET_PACKAGES=/home/agent/.nuget/packages DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  DOTNET_PROCESSOR_COUNT=1
```

| Command / action actually run | Result |
|---|---|
| `git fetch origin main` | Recorded the two commits above; selected source unchanged on the later main |
| `dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release --nologo -m:1 /nodeReuse:false -p:UseSharedCompilation=false --ignore-failed-sources` | Baseline restore succeeded; compiler exited 137 in unchanged `Meridian.Contracts`; 42 existing warnings and 1 error; no normal benchmark run |
| `dotnet build src/Meridian.Storage/Meridian.Storage.csproj -c Release --no-restore --nologo -m:1 /nodeReuse:false -p:UseSharedCompilation=false` with `DOTNET_GCHeapHardLimit=0x50000000` | Baseline dependency compiler again exited 137 |
| Contracts-only build with `DOTNET_GCHeapHardLimit=0x28000000`, same Release/single-node options | Baseline compiler explicitly reported `OutOfMemoryException`; broad local retries stopped |
| `python build/python/cli/buildctl.py validation-status --summary`; `dotnet build-server shutdown` | No active validation lock; owned build servers shut down before narrowing proof |
| Four cases via `taskset -c 2 python benchmarks/run-audit-verification-probe.py --dotnet /tmp/meridian-dotnet/dotnet --entries N --repetitions 15 --output PATH`, with optional `--corrupt-first-entry`; repeated with `--source-root /tmp/meridian-audit-baseline-source` | Eight final builds/runs passed, including all result/evidence assertions. Baseline source directory contains exact `git show BASE:path` output for the nine required production inputs. |
| `dotnet test /tmp/meridian-catalog-tests/CatalogTests.csproj -c Release --no-restore --nologo -m:1 /nodeReuse:false -p:UseSharedCompilation=false --logger 'trx;LogFileName=catalog-and-audit.trx' --results-directory /tmp/meridian-runtime-evidence/test-results`, with `DOTNET_GCHeapHardLimit=0x28000000` | **159 passed / 0 failed / 0 skipped**. Five warnings from unchanged enum AOT annotations and atomic-writer platform annotation. |
| Smaller audit/checksum/atomic source-linked test inventory | 123 passed before expanding to the final 159-case inventory; these are overlapping runs, not 282 distinct tests |
| `dotnet format whitespace . --folder --verify-no-changes --include <11 changed C# paths> --verbosity minimal` | Passed; push hook repeats the committed-source check |
| `python -m py_compile benchmarks/run-audit-verification-probe.py`; `git diff --check` | Passed |
| `python build/scripts/ci/check-file-size.py`; `check-inline-sha256.py`; `check-test-skip-register.py` | Passed; no raised ratchet or skip baseline |
| `python build/python/cli/buildctl.py recommend-validation --from-git --base origin/main --json` | Produced affected-project recommendations; recommendations are not test passes |
| `python build/python/cli/buildctl.py gated-tests --base origin/main --no-docker-probe --json` | No direct changed-path gated suites identified; heuristic does not prove all transitive database coverage |
| `python build/python/cli/buildctl.py pr-overlap --base origin/main --pulls-json /tmp/meridian-runtime-evidence/open-pr-files.json --json` | 36 open PR filename populations inspected; module/documentation overlaps recorded below. Snapshot contains filenames, not full patches; removed-name patch scanning is not claimed. |
| `python build/scripts/docs/validate-doc-hashes.py --write-module SRC-STORAGE --write-module SRC-WPF --summary` | Reviewed fingerprints refreshed only for the two touched source modules |
| `python3 benchmarks/run-generation-snapshot-probe.py --output /tmp/meridian-runtime-evidence/generation-snapshot-baseline.json`; same command with `generation-snapshot-optimized.json` after implementation | Five before and five after repetitions; all bytes/maps verified; actual read counts unchanged |
| `python3 -m unittest discover -s tests/scripts -p test_run_maintained_generation.py -v` | Initially 29 passed; final adopted implementation **31 passed**, including four fresh-read/reuse regressions and two reused orchestration/rollback cases. Final run used the isolated pinned docs interpreter. |
| `python3 -m unittest discover -s tests/scripts -p test_buildctl_regen.py -v` | **7 passed**, including real Git hook/merge fixtures |
| Initial `python3 -m pytest ...` attempt | Not executed: pytest unavailable; the repository's unittest-compatible suites were run directly as above |
| `python3 build/python/cli/buildctl.py regen --fix --docs-only` after snapshot reuse | Passed and converged in two passes; zero protection violations, all required producers passed; optional UML renderer failed 127 because Docker is absent. Actual summary retained in `generation-validation.json`. |
| `python build/scripts/docs/validate-doc-hashes.py --summary` | Initially **27 pre-existing findings**; after incorporating main, **26 inherited findings** remain outside the two changed modules. The respective source/README/reviewed-entry paths are unchanged from their baselines; no extra untracked source inputs. Two reviewed entries were already missing. See `baseline-documentation-drift.json` and `integrated-documentation-drift.json`. |
| `bash scripts/ci.sh --lane verify-docs` | Initial prerequisites rejected PyYAML 6.0.3 against the 6.0.4 pin. Installed the exact pin in an isolated venv; the complete lane then passed on `36eb1f80`, with 10 provider-script fixtures skipped because `pwsh` is unavailable, and the optional UML step unavailable. Final integrated-head status is recorded in the PR. |

The temporary catalog inventory initially omitted two required real sources (`MarketEventPayload` and `AtomicSnapshotTestWriter`); those scratch-project dependency lists were corrected before the successful final run. No product code was changed to conceal those compile errors.

The final PR records regeneration, documentation validation, committed-tree push readiness and hosted check status. An initial regeneration attempt correctly refused concurrent additions to protected benchmark evidence; the raw files remained retained in scratch and were restored before a sequential retry. No generation protection, hook or required check is bypassed.

**Not executed / blocked:** normal `Meridian.Tests`, `Meridian.Storage.Tests` and benchmark dependency graphs; `AuditChainProcessTests`; Windows file-sharing/runtime tests; full WPF compilation and `ArchiveHealthServiceTests`; native interaction profiling; PostgreSQL tests/query plans; `pwsh tools/codex/resource-review.ps1` (`pwsh` unavailable). No browser implementation changed, and no browser performance gain is claimed. The normal Linux WPF stub was not counted as validation.

`gh api` reported no GitHub CLI authentication, and the connected GitHub tools expose no workflow-dispatch operation. Thus manual `Targeted Test` dispatch cannot be represented as completed. Existing draft-skipping jobs must remain distinct from successful checks. The follow-up hosted selections are:

```text
mode=dotnet-filtered; runner=windows-latest; configuration=Release
dotnet_project=tests/Meridian.Tests/Meridian.Tests.csproj
dotnet_filter=FullyQualifiedName~AuditChainStreamingTests|FullyQualifiedName~CapturedReadStreamTests|FullyQualifiedName~AuditChainServiceTests|FullyQualifiedName~AuditChainProcessTests|FullyQualifiedName~StorageCatalogServiceTests

mode=dotnet-filtered; runner=windows-latest; configuration=Release
dotnet_project=tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj
dotnet_filter=FullyQualifiedName~ArchiveHealthServiceTests
enable_windows_targeting=true; enable_full_wpf_build=true
```

## Independent review, overlap and remaining work

The independent AI review found and resolved the pre-cancelled/open-failure ordering defect and strengthened the replacement fixture beyond read-ahead buffers. It also verified that snapshot reuse preserves generation authority and found a benchmark-isolation issue: inherited Git variables could redirect a temporary index. The probe now clears Git overrides and user/system configuration within the complete fixture scope, then restores the caller's environment. An actual run with a synthetic external index and repository-location overrides verified that the index stayed unchanged and external paths were never created. Recheck found no additional must-fix source issue. This is source review, not human approval, Windows proof or merge authorization.

The earlier overlap heuristic reported shared module areas with #4144, #4125, #4119, #4131, #4106, #4111, #4129, #4134 and #4107. The publication refresh covered all 39 open filename populations and inspected the exact generator patches at #4151 `b761861ebe66c8856855a285988afa763d5b9b96` and #4153 `4ef77e7f987b9af40a36d2cc721a07b89bd9ba0e`. #4151 uses invocation-start reuse; #4153 uses latest-snapshot reuse and is the exact implementation adopted here. Both preserve full reads and rollback authority. Integrate one generator signature and the useful combined tests; do not apply competing variants mechanically. The support commit can drop out once the shared implementation is in main.

Other direct overlaps are reviewed Storage/WPF fingerprints, the engineering index, WPF README and generated documentation-health outputs. Regenerate those artifacts and reconcile prose after concurrent integration. The selected application implementation and audit tests/probes remain unique. `CatalogReadWindow` was private to the catalog partial type; its only two uses move to the shared internal helper.

The [ranked portfolio](runtime-performance-opportunities-2026-12-10.md#ranked-priorities) contains seven ranked priorities and all 25 opportunities, including the supporting generation-memory finding. After this batch, valid audit verification remains proportional to chain entries and the bytes of every referenced source. Source hashing is intentionally repeated for repeated references. Arbitrarily long individual records remain a memory risk. Copy-on-write append currently validates and copies the retained chain; this batch does not optimize append cost. Immutable generation capture does not provide a multi-file transaction or authenticity against an actor who can rewrite the entire evidence set. Full startup, SQL, reporting, backtesting and UI hypotheses require their own measurements before implementation.

## Related desktop correctness correction

The baseline `ArchiveHealthService` creates a checksum service with no audit verifier and consequently reports not configured. The small correction composes the existing real verifier for the resolved storage root and preserves requested cancellation through the public action. It adds file-backed valid/tampered consumer tests and a pre-cancelled public-call test without altering global desktop configuration. This is functional wiring, not part of the measured service-level speedup. Linux WPF stub builds cannot validate these Windows source/test paths.
