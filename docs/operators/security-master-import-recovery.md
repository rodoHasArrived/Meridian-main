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
| AlreadyMastered | Nothing to do: the ID is the owner, and no field the row states differs from it. A field spelled with an accepted alias (`notionalAmount`, `dayCountConvention`) or an equivalent convention label is not a difference. If the host composes no import planner, the status means only that the requested ID already exists, so compare the terms. |
| AmendmentRequired | The ID is the owner and `changedFields` lists what differs. Nothing was written. Stage a governed amendment of that security, or correct the file. Counted as skipped. |
| DraftStaged | A creation draft was staged and `pendingRevisionId` names it. The security does not exist yet, so do not use the ID. Submit the draft; a second person approves it, and publishing creates the security. |
| DraftPending | `pendingRevisionId` is a draft an earlier run left open. Nothing was written. If `changedFields` is present, the file now states other terms: discard the draft, then import again. Counted as skipped. |
| DraftRejected | A reviewer rejected, or an operator discarded, a draft that proposed exactly this row. Nothing was written. Correct the row and import again, or propose the security yourself. Any corrected term or identifier counts, including a CIK, an LEI or the primary flag; the date an identifier starts does not. Counted as skipped. |
| ApprovalRequired | New securities need independent approval and this host cannot stage drafts. Nothing was written. See [Under the Institutional profile](#under-the-institutional-profile). Counted as failed. |
| DuplicateRow | An earlier row of the file has the same primary identifier. Nothing to do. Counted as skipped. |
| Ambiguous | Two securities claim the row, or one shares its ticker but holds a different ISIN, CUSIP, SEDOL or FIGI. `candidateSecurityIds` names them. Resolve the duplicate, or decide which security the row is, before importing. Counted as failed. |
| InvalidRow or Refused | `message` gives the reason. Resolve it and submit only the reviewed corrections. |
| Unconfirmed | Look up the requested ID and provider identifier, inspect history and compare the intended terms. Resolve ambiguous ownership with a steward. Retry only after establishing that no write committed. |
| First unattempted source row | Start the remainder here after reconciling earlier outcomes. Preserve original IDs and source line references. |

A ticker or provider symbol belongs to the active security that holds it now. One that an old security
released, or whose security is inactive, is free for a new row. The exception is an old security that still
records the ticker as its primary identifier: the row is Refused and the message names that security. Give
the row another primary, such as its ISIN. An ISIN, CUSIP, SEDOL or FIGI keeps naming its security.

An increased open-conflict count measures the net change between two refreshes. Other writers can
change that count. When the final comparison fails, refresh the conflict queue without resubmitting
confirmed rows. An unavailable list leaves the last known list visible with resolution disabled.

## Under the Institutional profile

No import creates a security, whether it runs from the desktop, the command line or a provider feed. Each
new row is staged as a creation draft in the name of the person who ran the import. That person cannot
approve it.

The desktop does not stage drafts. Its import and its **Create** form refuse new securities with
`GovernedCreationRequired`. To proceed, plan the same file in the browser workstation
(`POST /api/security-master/import/plan?stageDrafts=true`), or propose the single security there. Then
submit, approve and publish the drafts. Rows that are already mastered still import as before.

Running an import again is safe: an open draft is found by its identifiers and reported as `DraftPending`.
A draft counts as awaiting review until it is published or discarded. A plan with `stageDrafts=true` finds
the same drafts: the row keeps `Create`, and `pendingRevisionId` names the draft that is already open.

A rejection stands. A later import, plan or provider feed does not stage the same proposal again until the
row states something else; it reports `DraftRejected` (a plan reports `Refused`). To propose the unchanged
security again, use the single **Create** form.

## Common refusals

| Code | Meaning | Correction |
| --- | --- | --- |
| `GovernedCreationRequired` | The Institutional governance profile requires a second person for a new security. | Stage a draft as described above. |
| `SM_TERM_UNDECLARED` | The class does not store a field the row carries, for example `cpn` on a bond. The message names each field. | Use the name the class declares, in the same case, or remove the field. |
| `SM_BOND_COUPON_REQUIRED` | A Fixed or InflationLinked bond has no `couponRate`. | State the rate. State `0` for a real 0% coupon, or set `couponType` to ZeroCoupon, Floating or Step. |
| `SM_CURRENCY_MINOR_UNIT` | The row states a minor currency unit without an accepted code, for example `ZAc` or `ILA`. Only pence is accepted: `GBp` is stored as `GBX`. | State the major currency, and record the prices in it. |

A CSV file cannot carry bond terms, so a bond row in one is an `InvalidRow`. Use a JSON import.

The data quality rule `VC004` lists Fixed and InflationLinked bonds stored with a 0% coupon. A stored 0
cannot be told apart from a rate that was missing when the record was written. Check each against its
source document and amend the ones that are wrong. The finding is Info, so it has no due date and opens no
exception case. `MA002` lists bonds whose fixed or real rate is visibly missing.

To correct a coupon type, stage `assetSpecificTerms.couponStructure` in the passport editor's field path,
for example `{"couponType":"Fixed","couponRate":4.25}`. The type and the rate are one revision.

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
