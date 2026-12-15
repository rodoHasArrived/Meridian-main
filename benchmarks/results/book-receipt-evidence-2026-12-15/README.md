# Book receipt evidence on December 15, 2026

`BookReceiptEvidenceSource.LoadAsync` supplies the provider receipts and posted journal cash behind
the book receipt queue (`BookReceiptSource` → `BookReceiptQueueService`). It reads every completed
statement run for the book and the book's posted journals through the daily cutoff, then links each
retained match group to its journals. Three lookups rescanned a whole population:

- **Match-group journals.** Each match group found its journals by scanning the whole ledger
  (`ledger.Where(ids.Contains)`). Cost: match groups × journals.
- **Over-allocation check.** Each allocated (journal, currency) pair summed its journal cash by
  scanning the whole ledger and formatting every journal id as a string to compare. Cost: postings ×
  journals, plus one string per comparison. Most of the allocation came from here.
- **Reversal set.** The set of reversed journals was rebuilt once per statement run, though it
  depends only on the ledger and the daily cutoff. Cost: runs × journals.

A smaller fourth: each receipt chose its obligation by scanning every expectation of the book, and
each statement row scanned every expectation even when it had no projected cash flow to resolve.

The fix keeps one journal index per load: record positions by journal id, every record kept, in
ledger order. Match groups and the over-allocation check read only their own journals. The reversal
set is computed once, on first use. Expectations are grouped once by security and due date, and a
row without a projected cash flow returns before scanning.

Baseline: `origin/main` at `30389f2a`.

## Results

One run before and one after on the same host, same build settings and same command. The before
run used the new benchmark against the unchanged `origin/main` sources.

Host: Intel Xeon 2.80 GHz, 4 cores, Ubuntu 24.04 container, .NET 10.0.100, Release, BenchmarkDotNet
0.15.8 in-process toolchain, `warmupCount 2, iterationCount 10`. This is a shared development VM;
the before runs in particular have wide error bars. Compare the ratios, not the absolute times.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*BookReceiptEvidenceBenchmarks*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

| Size | Before | Journal index only | After (with expectation index) | Change | Allocated before | Allocated after |
|---|---:|---:|---:|---:|---:|---:|
| 20 daily runs, 500 receipts, 2,500 journals | 128.8 ms ± 31.3 | 19.04 ms ± 2.73 | 15.36 ms ± 0.54 | −88% | 123.27 MB | 6.23 MB |
| 60 daily runs, 1,500 receipts, 7,500 journals | 1,563.1 ms ± 220.6 | 88.69 ms ± 14.07 | 59.82 ms ± 6.70 | −96% | 1,074.92 MB | 18.70 MB |

(± is the BenchmarkDotNet standard deviation over 10 iterations.) Before, 3× the runs cost 12.1× the
time and 8.7× the allocation. After, they cost 3.9× and 3.0×. The middle column is the same
benchmark with only the journal index and reversal-set change applied; the expectation index is
measured as the difference between the last two columns, not added to it.

**Workload.** `BookReceiptEvidenceWorkload` (seed 42) builds one fund book with one custody account
and one statement run per day. Each run holds 25 coupon receipts on 25 bonds, each matched to its
own posted cash journal, and the book also posts 100 unmatched expense journals per day, shuffled in
with the receipts. Each receipt has one accepted expectation. The setup fails unless every receipt
and posting is established and every coverage entry is complete, so the whole allocation path is
measured. Book, statement, match, recovery, Security Master, tenancy and account reads are served
from memory by `DispatchProxy` fakes.

**Not measured.** Store and database time (the reads are unchanged), the queue service around
the source, and books with more than one provider account.

**Financial equivalence.** `LegacyBookReceiptEvidenceSource` in `tests/Meridian.Tests/Ui` keeps the
previous implementation verbatim. `BookReceiptEvidenceSourceEquivalenceTests` builds 60 seeded books
and requires the same snapshot, in strict order, from both. The books include: split receipts,
multi-journal groups, cash mismatches, journals missing from the book, reused journals
(over-allocation and reimports), ambiguous two-by-two groups, malformed references, foreign-currency
and foreign-account cash lines, tag and approved-governed reversals, explicit projected flows,
obligation keys, and a repeated journal id. A guard test fails if the seeded books stop reaching
postings, reversed postings, explicit allocations, over-allocation, ambiguity, cash mismatch or the
unreadable-ledger path. A mutation that reverses the order of a group's journal records survived.
That is expected: a repeated journal id already makes the load incomplete, and postings are ordered
by id before output, so record order cannot change the result. The index keeps ledger order anyway.

Raw reports: [before](before-report-github.md), [journal index only](after-journal-index-report-github.md),
[after](after-report-github.md).
