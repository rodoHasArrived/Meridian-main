---
title: Security Master import recovery
status: active
owner: core-team
reviewed: 2026-12-21
audience: operators
---

# Security Master import recovery

Keep the source file unchanged. A CSV line number includes the header. A JSON item is numbered
in source order. In the desktop result, use the security ID and version to inspect the canonical
history before submitting any more rows. Only a created row confirms the stream version.
Other IDs are the requested IDs. A cancelled call can have committed successfully.

| Import result | Operator action |
| --- | --- |
| File refused before submission | Correct the file or restore access to the conflict service. No rows were submitted. |
| Created | Retain the returned ID and stream version. Exclude this row from any retry. |
| AlreadyMastered | Compare the existing owner and dated identifiers. This status alone does not establish that its economics match. |
| InvalidRow or Refused | Resolve the validation or governance error. Submit only the reviewed corrections. |
| Unconfirmed | Look up the requested ID and provider identifier, inspect history and compare the intended terms. Resolve ambiguous ownership with a steward. Retry only after establishing that no write committed. |
| First unattempted source row | Start the remainder here after reconciling earlier outcomes. Preserve original IDs and source line references. |

An increased open-conflict count measures the net change between two refreshes. Other writers can
change that count. When the final comparison fails, refresh the conflict queue without resubmitting
confirmed rows. An unavailable list leaves the last known list visible with resolution disabled.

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
