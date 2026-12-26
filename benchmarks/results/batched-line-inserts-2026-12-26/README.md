# Journal lines sent in batches, December 26, 2026

Baseline: `origin/main` at `c92e3c427`. PostgreSQL 16 with default settings, .NET 10, Release, 4-vCPU Linux VM,
15 GB.

## Change

Posting a journal sent one insert per line and waited for each answer. The same inserts now travel together, up to
500 at a time. Projected cash flows and lending journal lines work the same way. No statement, value, trigger,
transaction or error changed.

## Results

`LedgerPostingAuditBenchmarks.PostLongJournal`: one journal with 400 lines, 1,000 journals retained, and the short
audit check of a deployment with scheduled full checks. Same program for both, with only the storage assembly
swapped. Two rounds in turn, each with two warm-up and six measured iterations of four posts. Means per round:

| Database | Before | After |
| --- | ---: | ---: |
| Same host | 191 and 187 ms | 123 and 134 ms |
| 2 ms away (round trip, through a delaying proxy) | 1,534 and 1,535 ms | 260 and 261 ms |

Allocation rises from 9.7 to 10.7 MB per journal, because the statements of a batch are held together.

**Limits.** One shared VM, synthetic data, warm cache, one session. A journal with four lines did not get measurably
faster on the same host. With the full audit check before each post, which is the default, that check takes most of
the time. The lending inserts were not measured.
