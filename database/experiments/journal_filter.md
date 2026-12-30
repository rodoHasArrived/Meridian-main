# Journal selection experiment

Run `bash database/experiments/journal_filter.sh` from the repository root. It uses an isolated PostgreSQL 16.14 container, the shipped journal and dimension migrations, a minimal period table, 24,000 synthetic headers and four legs per header. Nothing connects to a configured database.

The baseline selects distinct IDs by joining all legs, then joins headers and legs again. The candidate selects scoped headers once, asks for one matching leg only if needed, and joins all legs for hydration. Multiple line conditions must match the same leg. Matching both cash legs cannot duplicate a journal or omit its offset.

For each scenario the harness compares every projected tuple in order and checks the number of hydrated legs and the debit-credit residual. Each paired run uses EXPLAIN ANALYZE with node timing off. Ten measured pairs follow a warm-up. Run order alternates. Shared blocks count PostgreSQL buffer hits plus reads and can include repeat visits.

| Scenario | Journals | Median server ms before | After | Minimum shared blocks before | After |
| --- | ---: | ---: | ---: | ---: | ---: |
| Book | 6,000 | 354.512 | 211.988 | 46,844 | 44,291 |
| Period | 1,000 | 102.858 | 76.543 | 9,936 | 2,566 |
| Exact ID | 1 | 0.191 | 0.132 | 18 | 11 |
| Repeated account | 6,000 | 430.468 | 314.784 | 86,661 | 68,291 |
| Same leg | 858 | 185.638 | 169.390 | 50,667 | 47,723 |

These are synthetic observations on a shared build host. The experiment projects representative columns and a period tenant stamp. It excludes application deserialization, network transfer and strict ownership joins. Recheck the plans with representative data before estimating deployment performance.

The optional `Meridian.Storage.UseLegacyJournalQuery` AppContext switch selects the original matching-ID path for rollback. Both routes use the same bound parameters and authorization predicates. Neither requires a migration. The investigation path retains its 1,001-header overflow sentinel before hydration. Never interpret the sentinel as complete history.
