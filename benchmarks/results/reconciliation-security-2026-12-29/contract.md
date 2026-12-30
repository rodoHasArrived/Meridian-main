# Reconciliation security preparation: implementation contract

## Baseline and scope

- Reviewed source: `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`.
- Production component: `Meridian.Strategies.Services.ReconciliationRunService`.
- Consumer: the existing reconciliation run path, including security-coverage issues,
  validation scope selection, and the authoritative classification map.
- Selected work: replace repeated portfolio membership scans and repeated ledger native
  identity scans with temporary indices confined to the existing preparation calls.
- No persistent cache, new setting, package, schema, posting rule, authorization rule,
  validation coalescing, or external financial activity is part of this batch.

The initial source hypothesis is that portfolio membership costs two position-by-accounting-row
scans, and ledger validation scope selection scans all accounting rows for every trial-balance
line. Baseline measurements must confirm the cost before production edits. The retained result
report records those observations and the final comparison separately.

Before production edits, the exact baseline service's preparation stage measured 14.3163 ms
median at 1,000 positions and 420.2371 ms at 5,000 (31 samples each). At 5,000, allocation was
4,792,528 bytes per operation; the observed duration range was 344.9049–787.947 ms. These
initial shared-host observations justify the controlled candidate experiment; they are not
the final paired comparison or a production service-level objective.

## Workload and measurement boundary

Use deterministic synthetic populations of 10, 100, 1,000, 5,000 and 10,000 positions and
corresponding trial-balance/accounting evidence. Measure the actual production coverage and
classification preparation methods with a counting validation gate and immutable input rows.
Include every validation invocation, issue construction, classification and local-index cost.
Fixture generation, output equivalence checks, hashing and serialization are outside the timer.
Verify complete coverage/classification output and ordered validation identity/symbol digests before and after each process's
sample batch. Check independent expected issue, classification and validation-call counts after
every measured operation. The timed gate counts calls without allocating an ordered call log;
the separate complete proof runs capture that identity/symbol order. Workflow/actor/options and
cancellation are protected by the unchanged call sites and focused tests, not included in this
benchmark sequence digest. Do not claim per-sample digest verification.

This stage excludes retained-run acquisition, database I/O, reconciliation arithmetic outside
the stage, result persistence, HTTP transport and browser/WPF rendering. Report it as a
preparation-stage measurement, never as full-endpoint latency. Preserve before/after executable
snapshots and compare identical fixture populations, runtime options and CPU affinity. Use warmups,
at least 31 measured samples, raw samples, medians, nearest-rank p95 and observed variability.
Recheck representative sizes in alternating before/after process order. Record allocations, GC
collections, process CPU and process memory with the limitations of each measurement.

Include sparse workloads with 1, 5 and 100 displayed symbols over 10,000 retained rows, early,
late and absent matches, plus one trial-balance line over 10,000 native ledger rows. The first
full-index candidate regressed early single-symbol preparation from 0.64385 to 1.96265 ms and
single-ledger-line preparation from 0.0993 to 1.4701 ms in the paired exploratory comparison.
That candidate is rejected. The final design retains single-row scans and, for smaller display
populations, indexes only requested symbols and stops when all are found. The final comparison
must include these shapes; large-population gains cannot conceal sparse-population regressions.

## Financial and identity invariants

1. Portfolio membership compares original symbol strings with `OrdinalIgnoreCase`; it does
   not trim them. Retained-empty population and absent legacy population stay distinct.
2. Ledger identity matches the original symbol and financial-account strings independently,
   case-insensitively. Null and empty account identifiers remain distinct.
3. Native evidence qualifies when quantity unit **or** multiplier is present. Zero quantities,
   unknown basis, closed positions and missing identities are not silently discarded.
4. One native row establishes retained identity authority even when its security identity is
   null or empty. Multiple different retained IDs remain ambiguous. Neither case falls back
   to a current ticker identity.
5. The exact number, order, arguments and cancellation tokens of Security Master validation
   calls remain unchanged. An absent validation gate does not prepare a ledger identity index.
6. Issue order, issue deduplication, classification insertion order and first-match precedence
   remain unchanged. Missing information remains distinct from zero and from an empty population.
7. Financial decimal values, quantity units, rounding, as-of cutoffs, full validation, journal
   ordering, authorization and retained reconciliation evidence are unchanged.
8. Indices are recreated for each call. Concurrent and later calls cannot borrow another run's,
   account's, revision's or tenant's prepared state. No state survives a restart.

The existing registered readers materialize request-owned portfolio and ledger rows before
these methods run. Portfolio retained evidence is copied into a read-only array; ledger trial
rows and accounting projections are newly materialized. The validation gate receives identity
arguments, not these populations. This ownership contract permits per-call indexing across
validation awaits. `IReadOnlyList` by itself is not an immutability guarantee; an adapter that
mutates a previously returned population would violate the snapshot assumption and needs its
own correction. The change does not introduce a cross-request snapshot or stale-result cache.

## Acceptance and rollback

- Require exact ordered output and validation-call equivalence on representative populations
  and independently specified boundary fixtures.
- Require at least 30% lower median preparation time at 5,000 positions under controlled
  comparison; otherwise narrow or remove the optimization.
- Require structural linear accounting-population enumeration rather than a timing assertion
  in CI. Cover retained-empty/legacy, mixed case and whitespace, null/empty accounts, ambiguous
  IDs, duplicate rows, revisions, concurrent calls, cancellation and gate absence.
- Account for all temporary index allocations. Accept additional allocation only with a
  documented consequential latency benefit, a bounded linear space cost and no retained cache.
- Compile the changed production project, run the focused Level 2 regression population,
  inspect relevant persistence/scoped-read tests, and obtain a separate AI critique.
- Revert the two lookup changes for any output, validation, authorization or identity drift,
  non-linear growth, retained state, or failure to meet the measured improvement criterion.
  Reversion requires no migration and leaves retained records intact.

## Publication

One draft PR targets `main`; no merge, approval or ready-for-review transition is authorized.
Disclose project overlap with #4800 and any benchmark-dispatcher overlap with #5040. Keep all
fixtures synthetic and record exact passed, failed, skipped, blocked and unexecuted checks.
