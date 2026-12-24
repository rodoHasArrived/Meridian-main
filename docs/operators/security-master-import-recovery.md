---
title: Security Master import recovery
status: active
owner: core-team
reviewed: 2026-12-24
audience: operators
---

# Security Master import recovery

Keep the source file unchanged. A CSV line number includes the header. A JSON item is numbered
in source order. In the desktop result, use the security ID and version to inspect the canonical
history before submitting any more rows. Only a created row confirms the stream version.
AlreadyMastered and AmendmentRequired name the security that owns the row. Other IDs are the
requested IDs. A cancelled call can have committed successfully.

The import classifies each row by the import plan's rules just before it could be written, so a plan
and an import of the same file agree. Only a row the plan calls `Create` is created. Importing a file
again is safe: rows that were loaded are reported as known and count as skipped, not failed.

| Import result | Operator action |
| --- | --- |
| File refused before submission | Correct the file or restore access to the conflict service. No rows were submitted. |
| Created | Retain the returned ID and stream version. Exclude this row from any retry. |
| AlreadyMastered | Nothing to do: the ID is the owner, and no field the row states differs from it. If the host composes no import planner, the status means only that the requested ID already exists, so compare the terms. |
| AmendmentRequired | The ID is the owner and `changedFields` lists what differs. Nothing was written. Stage a governed amendment of that security, or correct the file. Counted as skipped. |
| DuplicateRow | An earlier row of the file has the same primary identifier. Nothing to do. Counted as skipped. |
| Ambiguous | `candidateSecurityIds` all claim the row. Resolve the duplicate securities before importing. |
| InvalidRow or Refused | `message` gives the reason. Resolve it and submit only the reviewed corrections. |
| Unconfirmed | Look up the requested ID and provider identifier, inspect history and compare the intended terms. Resolve ambiguous ownership with a steward. Retry only after establishing that no write committed. |
| First unattempted source row | Start the remainder here after reconciling earlier outcomes. Preserve original IDs and source line references. |

An increased open-conflict count measures the net change between two refreshes. Other writers can
change that count. When the final comparison fails, refresh the conflict queue without resubmitting
confirmed rows. An unavailable list leaves the last known list visible with resolution disabled.

## Common refusals

| Code | Meaning | Correction |
| --- | --- | --- |
| `SM_TERM_UNDECLARED` | The class does not store a field the row carries, for example `cpn` on a bond. The message names each field. | Use the name the class declares, in the same case, or remove the field. |
| `SM_BOND_COUPON_REQUIRED` | A Fixed or InflationLinked bond has no `couponRate`. | State the rate. State `0` for a real 0% coupon, or set `couponType` to ZeroCoupon, Floating or Step. |

A CSV file cannot carry bond terms, so a bond row in one is an `InvalidRow`. Use a JSON import.

The data quality rule `VC004` lists Fixed and InflationLinked bonds stored with a 0% coupon. A stored 0
cannot be told apart from a rate that was missing when the record was written. Check each against its
source document and amend the ones that are wrong. `MA002` lists bonds whose rate is visibly missing.

## Scope of the evidence

The desktop receives the receipt from the local call. A status query on a different process may
describe a different import. On the process that handled the import,
`GET /api/security-master/ingest/status` reports active progress, the last completed summary and
the latest interruption separately. An interruption includes a SHA-256 digest of the decoded file
text encoded as UTF-8, its import ID and row outcomes. Missing `openConflicts` means the live count
is unavailable. Treat a missing comparison flag as unknown.

The receipt and pending rebuild checks are held in process memory. Save evidence before exiting.
After a restart, reconcile the file against durable security history and refresh open conflicts.
There is no automatic file resubmission.

## Projection recovery

A checkpoint can be current while conflict detection is pending. On a process reporting
`pendingRebuildConflictChecks`, rerun the normal Security Master rebuild and inspect the count
again. The retry reloads current projections and does not rewrite the event stream. A competing
edit can invalidate a scan. Repeated deferrals require checking database connectivity, the
projection versions and the service logs. A successful full conflict refresh can also reconcile
the durable list. The local pending count clears when the rebuild verifies its outstanding rows.
