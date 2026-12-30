# Separate AI review receipt

Baseline: `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`.

Review date: December 29, 2026, America/Phoenix.

## Disposition

No P0/P1 production correctness defect and no remaining substantive finding were identified
in the final adapted optimization. This is separate AI source critique, not human approval.
The reviewer performed read-only inspection and hashing, without building or timing during the
other workers' validation windows. Test execution results belong to the validation receipt.

| Reviewed file | SHA-256 |
| --- | --- |
| `src/Meridian.Strategies/Services/ReconciliationRunService.cs` | `aa3ac2d3e3e9dd9dc777623383b972a34861c49f36397c038977ccc9a896e1cf` |
| `tests/Meridian.Tests/Strategies/ReconciliationSecurityPopulationTests.cs` | `e4497d11a6087488253f8cd66939d03356f283ee42ec26576efd5c3dae02cc9a` |

## Findings resolved before acceptance

- **Sparse-population cost:** unconditional full indexes could regress early small matches.
  Paired measurements confirmed this; the implementation now retains single-row scans and
  bounds sparse portfolio membership by requested symbols with early termination. Final dense
  and sparse performance acceptance is recorded separately.
- **Proof-frequency wording:** the contract originally claimed complete digests after every
  timed operation. It now accurately states complete ordered proofs before/after each process
  batch and independent population/count checks after each timed operation.
- **Fixture-label consistency:** custom matched populations could name a different accounting
  count than the fixture actually constructed. Unequal matched counts are now rejected.
- **Indexed-branch regression coverage:** after the single-row fallback, several tests covered
  only the original scan. Corrected eligibility, revision and interleaving cases now cover both
  branches. Interleaving uses two actual trial lines per request, including a lookup after an
  awaited validation; call capture is locked and assertions order calls within each workflow.

## Correctness and ownership checks

The adapted branches preserve raw ordinal-ignore-case matching, null versus empty accounts,
display order and duplicates, first-reference precedence, either-native-field eligibility,
retained missing/empty/ambiguous identity authority, validation order and validation multiplicity.
Conflicting IDs cannot be repaired by a later matching ID. No shared result cache is introduced.

Default portfolio and ledger readers and the accounting projector materialize request-owned
rows before this stage. The validator receives IDs/symbols rather than the collections. No
registered writer that mutates those populations during validation was found. An externally
supplied adapter mutating the backing collection of an `IReadOnlyList` remains outside that
verified ownership assumption; the interface alone is not an immutability guarantee.

The reviewer also inspected the workload, BenchmarkDotNet classes, diagnostic probe, comparison
runner, dispatcher integration, contract and opportunity report. Their stated scope does not
establish complete reconciliation, database, HTTP, startup or UI performance.
