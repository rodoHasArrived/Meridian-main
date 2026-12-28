# Coupon close and Waves 1–5 refresh

**Partial Level 2 evidence, December 28. Keep draft.** The input tree matches GitHub PR #4984 at 575d0ccffb7cf2bdbcfd120b489a82a2be52dc75. The base is 39e1327dca1bd4ca14543db49efd0405b5e23a4a. The implementation tree at a07da45b8b4d4babaac63c3110c465c682a16ab1 includes only whitespace formatting changes in two files after the Release measurements. Local comparison confirmed identical non-whitespace content. See [the observation manifest](coupon-observations.json) for method names, TRX digest and raw performance samples summarized by configuration.

## Read and capture boundaries

See [the operator guide](../../operators/book-receipt-queue.md). Exact book scope, a 64-hex run identifier, the retained envelope digest and the filename are verified before returning an observation. The direct file reader no longer deserializes every other observation in the book. A corrupt sibling still fails a full list. New captures extend provider coverage back to the earliest due date in the preceding observation and expose missing inclusive intervals. A gap in any required source prevents complete coverage. No legacy observation was rewritten.

One queue obligation can have several receipts and one receipt can have several allocations. The UI separates shortfalls and excesses by currency and keeps signed posting differences distinct. A queue position and obligation alone do not establish a tax-lot assignment. The authenticated recognition service separately checks the monitoring entity, payment date, reviewed deductions, source conservation and remaining lot-share capacity. Amounts must be consistent at the original source, prior consumption and requested share. Reopening a stored receipt preserves the earlier instruction through a reversal and replacement.

## Verification

Synthetic fixtures on Linux x86_64 with .NET 10.0.405, PostgreSQL 17.12 on isolated loopback, Node 24 and Vitest 5.1.2. Restore used cached packages. The initial full build exceeded available memory. Release compilation succeeded using single-node project builds, no shared compiler and reduced concurrency, with analyzers disabled on the memory-constrained final projects. Hosted analyzers remain authoritative. The benchmark project reported offline transitive dependency resolution warnings. No application dependency versions changed.

| Executed boundary | Result |
|---|---|
| Core unit project | 209 passed, including two watcher tests repeated five additional times |
| Contracts unit project | 1,138 passed |
| Meridian.Tests Release filter below | 1,120 passed, zero skipped, including 228 BookReceipt, four BondCouponSink and 18 CrossAsset tests |
| Dashboard source suites | 67 passed across seven files including AC-P1 |
| Independent Python references | Seven passed, including the inventory check |

The PostgreSQL tests exercised two physical lots sharing a receipt, independent consumption after a reversal, rebooking, reopen through a new store, wrong-lot rejection, negative coupon fees and rollback on journal failure. A new store is a logical restart. No machine crash was simulated. The X01 test uses a synthetic declaration and reviewed loan quantity, the preferred dimensions, borrower-side payment-in-lieu calculation and actual native cash ladder. Only the verified 100 enters cash before settlement of the 300 substitute claim. Duplicate and mismatched allocations raise blockers. No live loan administration, issuer action or booking authority was exercised.

Reproduce with the repository SDK, test-only local PostgreSQL connection variables, matching Release outputs and installed locked dashboard dependencies. Use the project test runners after building.

```bash
dotnet test tests/Meridian.Core.UnitTests -c Release
dotnet test tests/Meridian.Contracts.UnitTests -c Release
dotnet test tests/Meridian.Tests -c Release --filter 'FullyQualifiedName~AssetLiability|FullyQualifiedName~SyntheticFinance.Treasury|FullyQualifiedName~BondWorkspaceSnapshotStore|FullyQualifiedName~BondWorkflow|FullyQualifiedName~BookReceipt|FullyQualifiedName~BondCoupon|FullyQualifiedName~BondIncome|FullyQualifiedName~CouponHistory|FullyQualifiedName~TerminalPrincipal|FullyQualifiedName~BondMonitoring|FullyQualifiedName~AccountCashForecast|FullyQualifiedName~ShortCarry|FullyQualifiedName~PreferredDividend|FullyQualifiedName~CouponRecognition|FullyQualifiedName~CouponSink|FullyQualifiedName~PaymentInLieu' --logger trx
(cd src/Meridian.Ui/dashboard && MERIDIAN_COUPON_BENCH=1 npx --no-install vitest run --maxWorkers=2 coupon-review income-receipt-queue account-alternatives-panel account-asset-liability bond-coupon-recognition-panel)
python3 docs/engineering/cross-asset-validation/refresh_reference.py -v
python3 docs/engineering/cross-asset-validation/refresh_reference.py --inventory
bash benchmarks/CrossAsset/run.sh
bash benchmarks/CrossAsset/run-receipts.sh
```

## Measurements and limits

One first invocation and 20 measured warm repetitions per configuration. Median is the mean of the middle pair and p95 is nearest rank. Setup is outside timing. These are shared-host diagnostics. Other builds ran concurrently. Do not infer production throughput or a service-level guarantee.

| Workload | Median ms | p95 ms | Comparison |
|---|---:|---:|---|
| AC-P1, 1k / 10k | 1.61 / 10.66 | 4.93 / 13.72 | In-memory scan and sort only, exact key and first/deep slice parity |
| AC-P2, list then select / direct | 99.36 / 36.96 | 227.05 / 76.91 | Four reopens per sample, two books and two revisions each. 100 obligations sharing 50 receipts per observation. Mean allocations 14,780,830 / 7,382,566 bytes |
| AC-P3 | 255.69 | 633.53 | Four readers, 25 detail reads each. Of 2,100 requests including warmup, 417 cancelled and 1,683 completed. Three cancellation requests raced completion. Every returned scope and amount checked |
| IT1 | 2,408.63 | 3,588.72 | 24,000 scenario evaluations |
| IT2 / N / M | 32.38 / 213.86 / 113.84 | 52.39 / 222.42 / 138.34 | Synthetic competing exits and principal waterfalls |
| IT3 / B1 | 55.21 / 15.48 | 259.26 / 23.91 | Reference and incremental enumeration agreed, including rejected count |
| IT5, 100 rows × 8 readers | 39.31 / 31.25 | 52.35 / 77.03 | Worse p95 despite better median. Recheck under isolated load before any performance claim |

The inherited harness compares the earlier snapshot listing implementation at cd95281157acd4c0156d8938a407f48f24b29b8b with the current listing. It does not measure a new optimization in this PR. AC-P2 measures the actual previous list-and-select algorithm against the new direct path. AC-P3 measures file reads and cancellation, without browser scheduling, list requests, SQL or network traffic.

## Outstanding review

Inventory output preserves the unchanged historical 245 cases and 28 workloads plus 14 Batch A cases and three workloads. A matching test name demonstrates only the named boundary. No full X01–X24 signoff. Keep remaining unlinked cases and workloads open. In particular, the retained queue still lacks a durable authorized position-to-lot and reviewed bank allocation bridge, a gross/net basis field, purchased-accrued decomposition, and full end-to-end grant revocation and export tests. Do not infer lot ownership from coincident amounts or dates. IT4 invalidation, full workload coverage, desktop verification and independent human review remain open.

Separate AI review identified the timer registration race, missing date and currency validation, authority scope checks and invalid monitoring evidence. The implementation addresses these with regression tests. The reviewer also examined direct lookup ownership and hash validation. This review conveys no human approval.
