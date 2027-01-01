# Market-Data Retention: Holds, Previews and Receipts

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-14

Use this guide before Meridian deletes stored market data, and after it has. It covers the
host's **guarded** retention: what can trigger a deletion, how to see in advance what would be
deleted, how to protect data with a preservation hold, and how to read the receipts afterwards.
The design and its remaining risks are in
[Storage Design §2a](../architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented)
and the [market-data retention review](../engineering/market-data-retention-review.md).

> Deleting market data cannot be undone by Meridian. Receipts prove what was deleted; they do not
> make it recoverable. Keep independent backups ([Failover and Recovery](failover-and-recovery.md))
> of anything a report, backtest or reconciliation may need again.

## What retention covers

Guarded retention deletes only recognized market-data partitions (`.jsonl` and `.jsonl.gz`) under
the storage root. It excludes known financial directories (fills, ledgers, audit trails), system
folders and links. A file is deleted only when the disposition assessor rates it `Eligible`:

| Outcome | Why a file is kept |
| --- | --- |
| `BlockedByPreservationHold` | An active hold covers its symbol, dates or event type. |
| `BlockedByUnreadableHoldRegister` | The hold register failed its content hash or has an unknown schema. Nothing is deleted on a guess. |
| `BlockedByIncompleteCoverage` | A dependency source (retained backtests, Strategy Builder research) could not report completely. |
| `BlockedByUnidentifiedScope` | The symbol or observation period cannot be read from the path. |
| `BlockedByRetainedDependency` | A working set or retained research reference covers this partition. |

A `retained-working-set:ws-…` reference means a retained run or Strategy Builder study
names that seal. Its protection survives retirement. A file named for the previous session
can contain prices from the study window. The host conservatively keeps every event type
for the seal's symbols from its earliest partition through the end of the seal. This can
include prices the run never read. A separate run reference describes its own date range.

If coverage is incomplete, inspect the source detail. Check the original manifest and
continuity checkpoint together, the host layout and the dataset identity recorded with
the result. Restore matching evidence from a verified backup if necessary, then preview
again. Resealing today's files creates a different ID. A complete scan covers these
registered sources only. Use holds for additional known requirements such as external
reports. See the [financial lifecycle review](../engineering/retained-research-preservation.md).

## What can delete data

| Trigger | When it runs | Period it uses |
| --- | --- | --- |
| Host JSONL writer | Every 15 seconds while writing, **only** when `Storage:RetentionDays` or `Storage:MaxTotalMegabytes` is set | The configured age, then capacity |
| `RetentionEnforcement` maintenance task | On its maintenance schedule, or when an operator applies retention (below) | Schedule override, else `Storage:RetentionDays`, else **365 days** |

With the default `Research` storage profile, leaving `Storage:RetentionDays` empty stops the writer
from deleting by age. The `Archival` profile (`Storage:Profile`) fills in 3,650 days and a 2 TiB
capacity limit when they are empty, so the writer does delete under it. An empty period does
**not** stop a `RetentionEnforcement` run: with no configured period that run uses its built-in 365-day fallback,
labelled `ImplicitDefault` on previews and receipts. That fallback is an engineering default, not a
regulatory or contractual retention period. Set the period explicitly when your retention
obligations differ.

Capacity is measured as file lengths plus checksum sidecars. Held and depended-on files still
count, so storage can remain over `MaxTotalMegabytes`. Add headroom; never release a hold only to
meet a capacity target.

Standalone sinks (for example temporary backfill writers) have no assessor and cannot delete.
The WPF desktop's local cleanup has no proof of retained dependents; use the guarded host for
retention decisions.

## Before a retention run

1. **Preview.** Open **Data → Storage assurance** in the browser workstation and use the
   **Market-data retention safety** panel. It lists each expired file with its decision and the
   holds, retained runs and coverage behind it. A file kept for a retained backtest links to that
   run. Enter a what-if period to see the effect of a different policy; the preview labels it
   `OperatorWhatIf` and does not change the host's policy.
2. **Check coverage.** If any file shows `BlockedByIncompleteCoverage` or
   `BlockedByUnreadableHoldRegister`, fix the cause first. Retention keeps those files, but the same
   cause can hide what other files depend on.
3. **Place holds** for anything that must survive: data behind an open investigation, a pending
   report restatement or a backtest you have not retained. A hold needs a reason (at most 1,000
   characters) and may narrow by symbols (case-insensitive), a `from`/`to` date range (omit either
   side to leave it open) and event types. A hold covers any partition whose period overlaps its
   range. With no symbols, dates or event types it covers all market data, and a partition whose
   symbol cannot be identified counts as covered by every active hold. Holds never expire.
4. **Dry run.** `POST /api/admin/retention/apply` with `{ "dryRun": true }` reports
   `filesWouldDelete` and `bytesWouldFree` and deletes nothing.

A past preview is not authority to delete. Each run re-reads holds and dependencies and re-hashes
each file under its writer lock immediately before deleting it.

## Applying retention

`POST /api/admin/retention/apply` requires `ManageStorage`. **An empty body runs for real.**
The WPF **Admin Maintenance → Apply Retention Policies** button calls the same route.

| Response | Meaning |
| --- | --- |
| `200` | The run completed. `filesDeleted`, `bytesFreed`, `filesPreserved`, `filesFailed`, the `executionId` and the receipts route. |
| `409` | The host's sweep is not guarded by holds and dependents, so it is not started. |
| `500` | The run did not complete; the problem names the execution and its status. Read the receipts before retrying. |
| `503` | The maintenance service is not registered on this host. |

Run retention while nothing else is changing holds, research working sets or run history. Those
writers do not share an atomic commit with file deletion.

## Managing holds

Placing and releasing holds requires `ManageStorage` and is rate-limited as a mutation. Reading
them requires `ViewDiagnostics` or `ManageStorage`.

| Route | Effect |
| --- | --- |
| `GET /api/storage/lifecycle/holds` | Active and released holds and the register revision. `409` when the register cannot be read. |
| `POST /api/storage/lifecycle/holds` | Places a hold: `reason`, optional `symbols`, `from`, `to`, `eventTypes`. Returns `201` with the hold; `400` for a missing reason or `from` after `to`. |
| `POST /api/storage/lifecycle/holds/{holdId}/release` | Releases a hold with a required `reason`. The released record and its actor stay in the register. `404` for an unknown id. |

The register lives at `{storage root}/_lifecycle/market-data-preservation-holds.json`. Back it up
with the data it protects. Do not edit it by hand: a failed content hash blocks every deletion
until it is repaired.

Holds placed in older desktop builds and kept only in the WPF client's settings appear on the
**Retention Assurance** page as "this desktop only". The host never sees them. Place them again on
the host.

## After a run: receipts

`GET /api/storage/lifecycle/disposition-receipts` returns the latest 50 receipts and
`interruptedReceiptIds`. Each run writes an `Intent` receipt before deleting anything (files, their
SHA-256, the policy and its authority, the hold revision and dependency coverage) and an `Outcome`
receipt afterwards (`Deleted`, `Skipped`, `Failed`, or `NotAttempted` on cancellation). If the
intent cannot be written, nothing is deleted. The log is
`{storage root}/_lifecycle/market-data-disposition-receipts.jsonl`.

The policy authority on each receipt says where the period came from: `HostConfiguration`,
`MaintenanceScheduleOverride`, `ImplicitDefault` or, on previews only, `OperatorWhatIf`. A capacity
run records `policy.maxTotalBytes` and `retentionDays` of zero.

### An interrupted run

An `Intent` without an `Outcome` means the run stopped part-way.

1. Compare the files and digests listed in the intent with what is on disk and in your backups.
2. A failed delete can leave a file without its checksum sidecar. Check it against the recorded
   digest before repairing the sidecar.
3. Start a fresh preview. Do not replay the intent's file list and do not assume it succeeded.

## Related

- [Backtests on a Frozen Dataset](research-working-sets.md) — sealing the partitions a backtest reads.
- [Storage Design §2c–2e](../architecture/storage-design.md#2c-tier-stable-identity-and-verified-archive-transitions-implemented) —
  tier migration, archive integrity, verified archive retrieval and storage use by class.
- [Failover and Recovery](failover-and-recovery.md) — backups and restore.
