# Failover and Recovery

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

This page is the canonical operator guide for Meridian recovery posture and failover response.

> **What has actually been exercised (as of 2026-12-13).** The only recovery runs on record are the
> hosted `Production Certification` archive drills: a fresh-backup `-Mode Drill` on `ubuntu-latest`
> against disposable PostgreSQL databases and synthetic fixtures. No recovery objective has been
> recorded as `proven` (see the
> [evidence ledger](../engineering/production-certification-evidence-chain.md#prd-015-recovery-drill-operator-review)),
> and no retained-backup drill, standalone Backup or Restore on a Windows host, operator-run restore
> of real data, or [migration rollback](#migration-rollback) rehearsal is recorded. Treat those
> procedures as written from the script's behavior and its tests, not from a completed drill.

## Prerequisites and execution context

- Run the recovery scripts in PowerShell 7 from the repository root on the Windows recovery host.
  The commands below use example backup/restore paths; replace them with approved locations and
  use a new receipt path for each attempt.
- Have `pg_dump`, `pg_restore`, and `psql` available, or supply their full paths with `-PgDumpPath`,
  `-PgRestorePath`, and `-PsqlPath`. Use PostgreSQL client tools compatible with the database being
  backed up and restored.
- Load the encryption key and source/target connection strings through the deployment's secret
  process. The script parses **keyword connection strings** containing `Database` and `Username`
  (or `User ID`), such as `Host=...;Database=...;Username=...;Password=...`. It does not accept the
  application host's `postgres://...` shorthand. Installed-host environment values are not
  automatically present in a separately opened PowerShell session.
- Resolve the actual data root from lifecycle configuration, verify access to both recovery stores,
  and prepare a clean target database/root. Record the committed-work boundary and retain the
  existing evidence before changing any writer or restore target.
- Use the [lifecycle supervisor](../reference/lifecycle-control-plane.md) to stop/drain the owned
  workload. Verification reads use the [operator session](preflight-checklist.md#authenticated-evidence-collection)
  with the restored company's permissions and scope.

## Supported Recovery Unit

The supported local-workstation topology is recovered as one unit:

- the dedicated PostgreSQL database named by the production connection string; and
- the configured Meridian data root, including encrypted credentials, workflow evidence,
  execution controls, strategy state, WAL files, catalogs, and lifecycle receipts.

Do not restore only one side of this unit. A database-only or file-only restore can create an
apparently healthy host whose evidence and command state disagree.

`build/scripts/recovery/invoke-production-recovery.ps1` is the canonical automation. It creates a
custom-format PostgreSQL dump and a data-root ZIP, encrypts each with independently derived
AES-256 encryption and HMAC-SHA256 authentication keys, verifies plaintext and ciphertext SHA-256
hashes, authenticates the exact manifest bytes with a separately derived HMAC key, publishes the
backup atomically, applies retention only after success, and emits a JSON receipt. Keep the detached
`manifest.hmac` alongside `manifest.json`; metadata authentication is checked before any manifest
evidence is trusted or either store is restored. The encryption key must be a 32-byte random value, base64-encoded. The script reads it from
`MDC_RECOVERY_ENCRYPTION_KEY_BASE64` unless `-EncryptionKeyBase64` is passed; prefer the environment
variable so the key does not appear in shell history. Store it in the approved secret manager, never
in the backup location or repository. A lost key makes every backup it protected unrecoverable.

Receipts are created exclusively before backup or restore work begins. An existing `-ReceiptPath`
is rejected without changing it or starting recovery work. Omit that option for a unique per-run
receipt, or choose a new explicit path for every attempt, including failed attempts.
Both explicit and default receipt paths must be outside `DataRoot` and `RestoreDataRoot`, and
cannot be an ancestor of either root. This includes Restore's fallback to `DataRoot` when no
`RestoreDataRoot` is supplied. Conflicting paths are rejected before creating receipt directories
or files, taking a backup, quarantining a target, or invoking PostgreSQL tools; directory symlinks
and normalized path segments do not bypass this check.
Use ordinary drive or UNC paths on Windows; device namespace paths are rejected by preflight.

Without `-ReceiptPath`, the receipt is written to
`<BackupRoot>/recovery-<mode>-<UTC stamp>-<guid>-receipt.json`. Once the receipt is reserved, a
failed run still writes it with `status: failed` and an `error` field before the script exits with
an error. A failure earlier than that (a missing parameter, or a receipt path rejected by the
preflight above) writes no receipt. Every mode also needs a commit identity: without
`-SourceCommit`, `GITHUB_SHA` or a git checkout, the run fails (see
[Recovery Drill And Objectives](#recovery-drill-and-objectives)).

To show the last backup and restore drill under **Settings > Diagnostics**, add
`-PublishReceiptSummary`. After the run it writes a short copy of the receipt, without paths or error
text, to `<DataRoot>/_recovery-receipts`. The full receipt and the outcome of the run do not change.
A drill's recovery objectives stay unproven there until you also save its evaluated receipt in that
folder with the validator's `-OutputPath`. Without either, the card says "Never recorded".

Restore and drill target checks (the last four rows below) run first, before any backup, archive
verification, PostgreSQL call or file-system change; a refused run leaves only its failed receipt.
The other checks run when their step starts, so a fresh drill can still publish a backup before a
later step fails. Verify the source and both targets before starting a drill.

| Refusal | Why |
| --- | --- |
| `BackupRoot` equal to or inside `DataRoot` | The data-root ZIP would capture earlier backups. |
| `DataRoot` does not exist | Nothing to back up. |
| `-Mode Backup` with `-BackupPath` | Backup always creates a new archive. |
| `-Mode Restore` without `-BackupPath` | Restore needs a named archive. |
| `-Mode Restore` with `-LastVerifiedRecoverablePointAtUtc` or `-RecoverablePointEvidence` | Recoverable-point assertions belong to the backup that created the archive. |
| Restore or drill without `-AllowDatabaseOverwrite` | `pg_restore` runs with `--clean`. |
| Restore or drill without both `-RestoreConnectionString` and `-RestoreDataRoot` (unless Restore uses `-RestoreInPlace`) | A forgotten target must not mean "restore over the source". |
| A target database with the source's host, port and database name, or a target data root that equals, contains or sits inside the source data root (symbolic links followed) | The target would be the source. The database check is lexical: it treats `localhost`, `127.0.0.1` and `::1` as one host, but cannot see other aliases of the same server. |
| `-RestoreInPlace` outside Restore mode, or together with either restore target | In-place restore replaces both targets; a drill never restores over its source. |

## Backup

Quiesce write-producing workflows or place the lifecycle supervisor in its controlled drain state,
then identify the last committed-work boundary verified recoverable across both stores. Set
`$lastVerifiedRecoverablePointAtUtc` to its actual UTC timestamp and `$recoverablePointEvidence` to
the retained verification reference, then run:

```powershell
if (-not $env:MDC_RECOVERY_ENCRYPTION_KEY_BASE64) { throw 'Load the approved recovery key first.' }
pwsh ./build/scripts/recovery/invoke-production-recovery.ps1 `
  -Mode Backup `
  -ConnectionString $env:MERIDIAN_LEDGER_CONNECTION_STRING `
  -DataRoot $env:MDC_DATA_ROOT `
  -BackupRoot 'E:\MeridianBackups' `
  -RetentionDays 35 `
  -LastVerifiedRecoverablePointAtUtc $lastVerifiedRecoverablePointAtUtc `
  -RecoverablePointEvidence $recoverablePointEvidence
```

The script does not quiesce anything itself: it dumps the database and zips the data root as they
are when it runs. Stopping or draining writers first is the operator's step above.

In Backup mode, retention runs once the new backup is published. A fresh drill, including the nightly
check, runs it only after that backup has been restored and verified, and marks the backup with
`restore-verified.json`. In every mode, the backup most recently marked this way is kept however old it
is, so failing checks never delete the last backup known to restore. It deletes every `backup-*` directory
under `BackupRoot` whose last-write time is older than `-RetentionDays` (default 35), so do not
keep backups you need for longer in the same `BackupRoot`.

Copy the completed `backup-<UTC timestamp>` directory to the approved off-host backup target. Never
copy a staging directory whose name starts with `.backup-`. The optional recoverable-point assertion
is retained in the manifest; archive hashing does not infer the latest recoverable committed work.
Omitting the assertion or its evidence still permits an archive backup but leaves recovery objectives
unproven.

Each backup also stores an encrypted fingerprint of the database, read from the same PostgreSQL
snapshot as the dump: a row count and content hash for every table, sequence positions, and the
definition of every constraint, index, trigger, rule, function, view, enum, domain and row policy. The script opens one
`psql` session for this and holds the snapshot until the dump and fingerprint are complete. It needs
a direct connection: a transaction-pooling proxy cannot hold a snapshot. `-SkipDatabaseFingerprint`
takes a backup without one, but restores of that backup cannot prove the database is complete.

## Clean Restore

Restore into a clean, dedicated database and an empty data root first. The database overwrite switch
is deliberately mandatory.

Restore needs both `-RestoreConnectionString` and `-RestoreDataRoot`, and refuses targets that name
the source database or overlap the source data root (see the refusal table above). The script
checks names, not servers: a DNS alias, another address or a socket path for the source server is
not detected, so confirm that the target database and data directory are isolated from the source
before every restore or drill.

> **Restoring over the live unit.** When replacing the source database and data root is the
> intended, approved action (for example, rebuilding the same workstation after loss), pass
> `-RestoreInPlace` instead of the two targets, with `-AllowDatabaseOverwrite` and, for a non-empty
> data root, `-AllowDataOverwrite`. `pg_restore` then runs with `--clean --if-exists` against the
> database named by `-ConnectionString`, the current data root moves to a
> `<DataRoot>.pre-restore-<UTC stamp>` quarantine, and the receipt records `restoreInPlace: true`.
> Before 2026-12-14 an omitted target silently fell back to the source in this way.

The target database must already exist; the script does not create it. After `pg_restore`, the
script recomputes the backup's database fingerprint on the target and compares the two. A missing or
changed item of any kind listed under [Backup](#backup) fails the restore, and the error names the
first 20, with row counts where they differ. The receipt's `databaseVerification` records the outcome:

| `status` | Meaning |
| --- | --- |
| `verified` | Every item in the fingerprint is present and matches. |
| `failed` | Something is missing or different; see `error`. Do not start a host on this database. |
| `not-recorded` | The backup has no fingerprint (taken before 2026-12-24, or with `-SkipDatabaseFingerprint`), so nothing was compared. |
| `not-run` | The run was a backup, or stopped before this check. |

Objects that exist only in the target fail a drill, because a drill target must be clean. A real
restore only warns and counts them in `unexpectedObjects`. When the target runs another PostgreSQL
major version, schema definitions are checked for presence only (`definitionsCompared: false`).
Roles, ownership, grants and server settings are not part of the backup, so nothing compares them.
Materialized view contents and extended statistics are not compared either. PostgreSQL rewrites brackets
and casts in some definitions when it restores them, so a change to only those is not detected.

**Check journal reads on the isolated restore.** Ledger migration 036 records the identities
of earlier journals without certifying their contents. The audit command can return
`not-started` when there are no chained events. Even a balanced, sealed journal can have a leg
with a different description or instant. Meridian refuses to load such an entry.

After restoring the database and checking the audit receipt, run the
[journal metadata preflight](../../database/operations/check_journal_line_metadata.sql)
as a maintenance role allowed to read the whole ledger. Use a fresh session, the isolated
target and the deployed ledger schema. For example, from the repository root in PowerShell, run

```powershell
psql -X -d 'service=isolated_restore' -v schema=ledger -f database/operations/check_journal_line_metadata.sql
if ($LASTEXITCODE -ne 0) { throw 'Journal metadata check failed. Keep the target isolated.' }
```

This read-only check scans both tables at one snapshot and reports counts only. It refuses a
policy-filtered scan, missing headers or legs, blank header descriptions, mismatched instants
and unequal description text. It holds read locks and can use temporary disk. The two-second
cap applies to each lock wait. Allow time for full scans. On failure, preserve the source and
backup, compare the retained evidence and investigate before release. Never rewrite immutable
postings to satisfy the check. Verify balances, currencies, seals, metadata decoding and actual
application replay separately.

Supply `-MeridianPath` (the installed `Meridian` executable or `Meridian.dll`) to also verify the
[ledger audit chain](../reference/cli-reference.md#reference-data-statements-ledger-and-runbooks) on
the restored database; the receipt records it as `ledgerAudit`. The business checks after the example
below remain the operator's job. The data root is extracted (and any non-empty prior root quarantined) before
`pg_restore` runs, and there is no automatic rollback: if `pg_restore` fails, the target data root
holds the restored files while the database may be partly restored. Retry into a fresh target
rather than reusing it. Verifying an archive decrypts the dump and the data-root ZIP into a
per-run directory under the system temp path, which the script deletes afterwards; make sure that
temp location is on a protected disk. A non-empty data root is rejected unless `-AllowDataOverwrite` is
explicit; when allowed, the prior root is moved to a timestamped quarantine sibling rather than
deleted.

```powershell
pwsh ./build/scripts/recovery/invoke-production-recovery.ps1 `
  -Mode Restore `
  -ConnectionString $env:MERIDIAN_LEDGER_CONNECTION_STRING `
  -DataRoot $env:MDC_DATA_ROOT `
  -BackupRoot 'E:\MeridianBackups' `
  -BackupPath 'E:\MeridianBackups\backup-20260719T031700Z' `
  -RestoreConnectionString $env:MERIDIAN_RECOVERY_CONNECTION_STRING `
  -RestoreDataRoot 'D:\MeridianRecovery\data' `
  -AllowDatabaseOverwrite
```

`MERIDIAN_RECOVERY_CONNECTION_STRING` is a placeholder for the operator's recovery-target
connection string; Meridian itself does not read that variable. `MERIDIAN_LEDGER_CONNECTION_STRING`
must be set explicitly in the recovery shell even when the host gets its database from
`MERIDIAN_DATABASE_URL`, because the script needs the keyword form described above. The recovery
unit is one database: a deployment that splits domains across several `MERIDIAN_*_CONNECTION_STRING`
databases needs one backup per database, and this script does not coordinate them.

### Verify function privileges before reconnecting services

Keep application logins and background jobs out of the target. The recovery command omits
ownership and privileges. A verified data fingerprint can therefore coexist with PostgreSQL's
default `PUBLIC EXECUTE` on functions whose migrations revoked it. Schema usage, the function's
security mode and table permissions still matter. This finding alone does not establish access
to tenant data.

Have the backup administrator verify coverage of tables with forced row security. A table owner
can be refused a full dump. Never disable row security to make a backup succeed. On the isolated
target, compare owners, default privileges, role memberships and explicit grants with the
independently retained access inventory. Restore only trusted owners and verify function bodies
before allowing any schema usage by application roles.

Run the [function check](../../database/operations/restore_routine_privileges.sql) in a fresh
`psql -X` session for **each installed module below**, using its actual PostgreSQL schema. The
example service name denotes the isolated recovery target. Confirm the destination and signed-in
role before running it. Stop on any nonzero exit code.

| Module | Installed migrations | Functions expected to deny PUBLIC execution |
| --- | --- | --- |
| `identity-access` | 002 onward | `require_assignment_service()`, `activate_assignment_service_isolation()` |
| `reporting` | 017 onward | `activate_reporting_login_isolation()` |
| `fund-accounts-023` | 023 only | `backfill_balance_snapshot_amounts(uuid, integer)` |
| `fund-accounts` | 024 onward | `activate_exact_balance_writes()`, `backfill_balance_snapshot_amounts(uuid, integer)` |

```powershell
$ErrorActionPreference = 'Stop'
$check = 'database/operations/restore_routine_privileges.sql'
psql -X -d 'service=isolated_restore' -v module=identity-access -v schema=identity_access -f $check
if ($LASTEXITCODE -ne 0) { throw 'identity-access privilege check failed' }
psql -X -d 'service=isolated_restore' -v module=reporting -v schema=reporting -f $check
if ($LASTEXITCODE -ne 0) { throw 'reporting privilege check failed' }
psql -X -d 'service=isolated_restore' -v module=fund-accounts -v schema=fund_accounts -f $check
if ($LASTEXITCODE -ne 0) { throw 'fund-accounts privilege check failed' }
```

For a restore paused after Fund Accounts 023, replace `module=fund-accounts` in the last command
with `module=fund-accounts-023` for both checking and repair. Verify that version against the
retained migration history. Never select it to work around a failed 024 check.

The default is read-only. For a confirmed missing revocation, repeat that module's command as
its function owner with `-v repair=1` before `-f`. This revokes only the listed PUBLIC rights.
Run the read-only check again. The transaction updates privilege metadata and can wait on DDL.
The lock timeout is capped at two seconds per acquisition. A failure rolls back that module.
Keep the target isolated and investigate missing, unexpected or overloaded functions against
the installed release. For an earlier or customized release, check its own revocations.
If a committed change was inappropriate, reconcile with the trusted access inventory before
restoring specific grants. Keep existing backups and the original database intact.

The check does not recreate named grants, owner defaults, login mappings or activation state.
A deployment that revoked additional rights needs its own review. Confirm login names and role
OIDs against the target cluster. Rehearse both allowed and denied reads, privileged reporting and
replay separately. Use `bash database/tests/restore_routine_privileges.sh` to exercise these five
revocations on a disposable PostgreSQL instance.

After restore, start the host against the recovery database/root and verify `/startupz`, audit-chain
integrity, ledger totals, open reconciliation cases, report-pack hashes, strategy/promotion lineage,
and the operator inbox before approving traffic.

## Nightly Restore Check

`build/scripts/recovery/invoke-nightly-restore-check.ps1` proves every night that the newest backup can
actually be restored. Each run takes a backup, restores it into a throwaway database and directory,
compares the copy with its source as described above, checks the ledger audit chain when
`-MeridianPath` is given, and then removes the copy.

The host can stay running. The database dump is consistent, but the data root is copied while files
are open (`-AllowLiveDataRoot`), so its files may not agree with each other or with the database; the
receipt records `dataRootCapturedLive: true`. Linked folders are followed, and a link
whose target is unavailable fails the backup. An empty mount point cannot be told from an empty folder. Schedule it for a quiet hour: on Windows, a host
operation that needs a file exclusively can fail while that file is being copied. For a backup you
intend to recover from as one consistent unit, still use the quiesced [Backup](#backup) procedure.

```powershell
pwsh ./build/scripts/recovery/invoke-nightly-restore-check.ps1 `
  -BackupRoot 'E:\MeridianBackups' `
  -WorkRoot 'D:\MeridianRecovery\nightly' `
  -MeridianPath 'C:\path\to\Meridian.exe'
```

The connection string, data root and encryption key come from `MERIDIAN_LEDGER_CONNECTION_STRING`,
`MDC_DATA_ROOT` and `MDC_RECOVERY_ENCRYPTION_KEY_BASE64` unless passed. The PostgreSQL login needs
`CREATEDB`. `WorkRoot` needs room for a full copy of the data root and the database server needs room
for a second copy of the database. While the check runs, that copy is not encrypted, so keep both on
protected disks. To keep the load off the live server, pass `-RestoreServerConnectionString`. The
throwaway database is named `meridian_restore_check_<UTC stamp>`; the script only ever drops names of
that form. The next run also removes copies, staging and decryption directories more than a day old that an
interrupted run left behind.

Schedule it on Windows with an account that can read those three values:

```powershell
$script = 'C:\path\to\Meridian\build\scripts\recovery\invoke-nightly-restore-check.ps1'
$action = New-ScheduledTaskAction -Execute 'pwsh.exe' -Argument "-NoProfile -File `"$script`" -BackupRoot E:\MeridianBackups -WorkRoot D:\MeridianRecovery\nightly -SourceCommit <installed commit>"
$trigger = New-ScheduledTaskTrigger -Daily -At 2am
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 6)
Register-ScheduledTask -TaskName 'Meridian nightly restore check' -Action $action -Trigger $trigger -Settings $settings
```

On Linux, run the same `pwsh` command from cron. `-SourceCommit` is needed only when the script does
not run from a git checkout.

Every run rewrites `<BackupRoot>/restore-check-status.json` and exits non-zero on failure:

| Field | Meaning |
| --- | --- |
| `status`, `error` | `passed`, or `failed` with every reason. |
| `lastPassedAtUtc` | The last time a backup was proven restorable. Older than about a day means the check is failing or not running. |
| `consecutiveFailures` | Failed runs since the last pass. |
| `databaseVerification`, `ledgerAudit` | Results from the run's receipt. `ledgerAudit` is `not-run` without `-MeridianPath`, so a pass then says nothing about ledger tampering. |
| `comparedWithSource` | Always `database`. Restored data files are covered by the archive's checksums, not compared with the live folder. |
| `continuousArchiving` | `verified`, `failed`, or `not-required` without `-RequireContinuousArchiving`. |
| `receiptPath` | The run's full recovery receipt. |

Meridian warns in the operator inbox, for operators who can open the inbox and may view diagnostics:

| Inbox item | Shown when |
| --- | --- |
| The nightly restore check failed | The latest check failed, including when the backup disk is full or missing. It clears when a later one passes. |
| The nightly restore check has stopped running | No check has reported for 36 hours. Change this with `-OverdueAfterHours`. |
| The last restore check result could not be read | The result file is damaged or unreadable. |

It reads a short result, without paths or error text, that each run leaves in
`<DataRoot>/_restore-check/status.json`. Meridian looks in the data root of its configuration and in
`MDC_DATA_ROOT`. Those can differ, so pass `-DataRoot` with the folder that holds your data. If the check has never run against this data root, or it was
last run by a script from before this file existed, nothing is shown, so confirm the first scheduled
run yourself. Meridian must be running for anyone to see the warning; it sends no email or push message.

A passing check proves the backup is complete and restorable. It does not prove a
recovery objective, which still needs the reconciliation and operator acceptance described next.

## Continuous Archiving Before Go-Live

A nightly backup alone can lose a day of work. Before Meridian handles live money, PostgreSQL must
also archive its write-ahead log (WAL) continuously to storage on another machine. Losing the server
then loses at most about five minutes of committed database work. This is release blocker `PRD-021`
and is **not yet set up**. It is met when all of these hold on the production host:

1. `archive_mode` is `on`, `archive_timeout` is between 1 and 300 seconds, and `archive_command` (or
   `archive_library`) copies each segment off-host, never overwrites an existing segment, and returns
   success only after the copy is durable.
2. Regular physical base backups (`pg_basebackup` or an equivalent tool) are kept with the WAL that
   follows them. The logical dumps made by the recovery script cannot be rolled forward with WAL.
   Both contain readable financial data, so encrypt them like the other backups.
3. The nightly check runs with `-RequireContinuousArchiving` and passes. It fails when archiving is
   off, when `archive_timeout` is too long, or when PostgreSQL does not archive a segment finished
   during the check within `-MaximumArchiveTimeoutSeconds` (default 300). The login needs permission
   to run `pg_switch_wal()`. It reads PostgreSQL's own report; it cannot tell whether the destination
   is really off-host.
4. One point-in-time recovery into a clean server, to a chosen minute between two base backups, has
   been drilled and its evidence retained.

Point-in-time recovery covers only the database. The data root is still restored from the most recent
recovery-unit backup, so after a point-in-time recovery reconcile the two before approving traffic: the
database can be newer than the files. A managed PostgreSQL service with point-in-time recovery meets
items 1 and 2 when its documented recovery point is five minutes or less; ADR-019's supported
topology uses a local server. See PostgreSQL's
[Continuous Archiving and Point-in-Time Recovery](https://www.postgresql.org/docs/current/continuous-archiving.html).

### Verify the recovery point before opening traffic

Keep the recovered server isolated from application connections, workers and replication destinations.
Record the source cluster, timeline, verified base backup, target time with offset and expected
transactions on each side of the target in a protected record outside the database.

1. Check that the required WAL is available through the target. Restore to a clean location with
   archiving to the original destination disabled. Confirm the recovery signal and target settings.
2. Check the server log for the requested recovery stop. `pg_ctl -w` can report success while
   recovery is still running. A server restored from the base backup alone can also accept connections.
   Verify the intended data directory, recovery state, replay position and last replayed transaction
   against the source record. Require the expected earlier write and the absence of the later one.
   If the target was missed or the result is ambiguous, keep the copy isolated. Resolve missing WAL
   or configuration errors and retry from a clean copy. Never promote a partial copy to bypass a gap.
3. Physical recovery can restore retired passwords and revoked access while preserving role OIDs.
   Compare login status, credential rotations, grants and tenant mappings against the **current**
   owner inventory. Disable unverified logins, drain sessions and issue fresh credentials as needed.
   Recheck tenant visibility and denial through new sessions and verify privileged jobs separately.
4. Reconcile the database with the files and any external writes since the target. Check journal
   seals, migration receipts and backfill progress on this copy before resuming a migration. Rebuild
   standby, archive and backup coverage for the new timeline before releasing traffic.

Run `bash database/tests/point_in_time_recovery.sh 17` from the repository root with local Docker.
Use `16` for PostgreSQL 16. The [rehearsal](../../database/tests/point_in_time_recovery.sh) uses a
disposable, network-isolated container. It takes two physical backups, checks a missing archive,
recovers to a UTC minute between two commits and verifies the effect on a rotated test login.
Only this fixture holds both test passwords. Do not collect retired deployment secrets for a drill.
The fixture cannot certify off-host durability, recovery objectives or production access.

## Recovery Drill And Objectives

`Production Certification` runs a fresh-backup `-Mode Drill` (the same encrypted backup and clean
restore code) on a Linux runner against disposable PostgreSQL source and target databases. It does
not run a retained-backup drill (`-BackupPath`), a standalone Backup or Restore, or a Windows host. It validates a retained
database business row and an encrypted-vault file after restore. Before backup, it records a
committed checkpoint for that isolated fixture, verifies both stores, and retains checkpoint JSON
inside the data root with a SHA-256-bound evidence reference. The restored checkpoint and state
probes must agree. It uses RPO 3600s/RTO 7200s and uploads the dated backup, authenticated manifest,
checkpoint, and receipt for 90 days. This proves archive operations and those fixture probes; it
does not perform business reconciliation or operator acceptance.

Drill a retained backup to expose its age at simulated loss. The backup's manifest carries its
recoverable-point assertion and supporting reference; the drill verifies the archive before
recording `simulatedLossAtUtc` and `lossDeclaredAtUtc` and beginning the clean restore. The drill
records a simulated boundary without destroying source data. `sourceCommit` identifies the
authenticated backup-creation commit; `drillSourceCommit` separately identifies the code executing
the drill. Drilling a backup from commit A on commit B does not relabel that backup as B. An
unauthenticated schema-2 manifest is rejected; schema-1 backups remain archive-only and cannot
supply trusted checkpoint metadata.

All producer modes validate the execution `SourceCommit`, including drills of retained backups.
When `-SourceCommit` is omitted, `GITHUB_SHA` supplies the value or the script falls back to the
checkout's `HEAD`; an explicitly supplied blank value is rejected. Commit identifiers must be
exactly 40 or 64 hexadecimal characters, without whitespace or a trailing newline. The authenticated
manifest and standalone receipt validator use the same rule for backup provenance; the validator
also checks `drillSourceCommit`. Matching
completion evidence cannot make a malformed commit identifier valid.

```powershell
pwsh ./build/scripts/recovery/invoke-production-recovery.ps1 `
  -Mode Drill `
  -ConnectionString $env:MERIDIAN_LEDGER_CONNECTION_STRING `
  -DataRoot $env:MDC_DATA_ROOT `
  -BackupRoot 'E:\MeridianBackups\drills' `
  -BackupPath $retainedBackupPath `
  -RestoreConnectionString $env:MERIDIAN_RECOVERY_CONNECTION_STRING `
  -RestoreDataRoot 'D:\MeridianRecovery\drill-data' `
  -AllowDatabaseOverwrite `
  -MaximumRpoSeconds 3600 `
  -MaximumRtoSeconds 7200 `
  -ReceiptPath 'E:\MeridianBackups\drills\recovery-drill-receipt.json'
```

For a fresh-backup archive regression drill, omit `-BackupPath`. Supply
`-LastVerifiedRecoverablePointAtUtc` and `-RecoverablePointEvidence` if a verified committed-work
boundary is available. Neither the new archive nor a short backup duration demonstrates the age
of a retained recovery point. A retained backup's assertion cannot be replaced using these flags.

Schema-version-2 receipts preserve archive durations as `backupDurationSeconds` and
`restoreDurationSeconds`. `status: passed` means the archive operation succeeded. Recovery
`objectiveStatus` remains `unproven` until all required evidence exists, even when the archive
operation passes. RPO measures simulated loss minus the last verified recoverable point; RTO
measures operator acceptance minus declared loss. See
[Recovery Objectives](./service-level-objectives.md#recovery-objectives) for the required fields
and the one-hour/two-hour policy.

### Complete and validate the recovery evidence

1. Preserve the original drill receipt, manifest, and detached manifest authentication. Confirm
   `manifestAuthenticated: true`, its `manifestSha256`, `backupId`, `sourceCommit`, and
   `drillSourceCommit` identify the authenticated backup and drill code. Both commits must match
   the frozen release commit for same-release certification; a different retained-backup commit
   remains visible and requires its own explicit provenance review. Confirm the recoverable
   point, pre-loss verification, and loss milestones. A restore-only receipt lacks loss milestones and proves no
   drill objective.
2. Start the restored host, perform replay/reconciliation, verify the business state described
   under [Clean Restore](#clean-restore), and retain the outcome evidence. Record the actual
   reconciliation completion timestamp and reference.
3. The operations owner records actual acceptance after reconciliation, with their name, UTC
   acceptance timestamp, and retained acceptance reference. Do not substitute the archive return
   time or the time a reviewer later fills in this file.
4. Write the completion-evidence JSON using the drill's exact bindings and the recorded operator
   values. In the example below, populate the five completion variables from the completed
   reconciliation and acceptance records before writing the file. `Read-RecoveryJson` preserves
   the exact timestamp strings required by the evidence bindings. Write the five completion
   timestamps as UTC strings ending in `Z` or `+00:00`; a PowerShell `DateTime` serialized in local
   time is rejected, as is any field not shown below other than an optional `schemaVersion: 2`.
   `-OutputPath` must name a new file:

```powershell
. ./build/scripts/recovery/recovery-evidence.ps1
$drillReceipt = Read-RecoveryJson 'E:\MeridianBackups\drills\recovery-drill-receipt.json'
[ordered]@{
  backupId = $drillReceipt.backupId
  sourceCommit = $drillReceipt.sourceCommit
  drillSourceCommit = $drillReceipt.drillSourceCommit
  manifestSha256 = $drillReceipt.manifestSha256
  simulatedLossAtUtc = $drillReceipt.simulatedLossAtUtc
  lossDeclaredAtUtc = $drillReceipt.lossDeclaredAtUtc
  reconciliationCompletedAtUtc = $reconciliationCompletedAtUtc
  reconciliationEvidence = $reconciliationEvidence
  operatorAcceptedAtUtc = $operatorAcceptedAtUtc
  operatorAcceptedBy = $operatorAcceptedBy
  operatorAcceptanceEvidence = $operatorAcceptanceEvidence
} | ConvertTo-Json | Set-Content 'E:\MeridianBackups\drills\recovery-completion-evidence.json' -Encoding utf8NoBOM

pwsh ./build/scripts/recovery/validate-recovery-receipt.ps1 `
  -ReceiptPath 'E:\MeridianBackups\drills\recovery-drill-receipt.json' `
  -RecoveryEvidencePath 'E:\MeridianBackups\drills\recovery-completion-evidence.json' `
  -OutputPath 'E:\MeridianBackups\drills\recovery-drill-evaluated-receipt.json'
```

The standalone validator binds the completion evidence to the same backup, backup and drill
commits, authenticated manifest digest, and loss milestones and writes a separate evaluated receipt. It independently enforces RPO 3600s and
RTO 7200s by default; explicit `-MaximumRpoSeconds`/`-MaximumRtoSeconds` overrides may tighten those
budgets. It recomputes both measurements and fails for absent, malformed, future, or out-of-order
milestones, missing evidence references or operator attribution, or a budget breach. Incomplete
or invalid evidence produces `objectiveStatus: unproven`; complete valid evidence over a budget
produces `breached`. Only complete valid evidence within both budgets produces `proven` and exit 0.
Automation does not supply operator acceptance or reconciliation on the operator's behalf. The
validator consumes the preserved producer receipt; it does not independently re-authenticate
archives without their key. Protect the original receipt and its retained artifact provenance.
Earlier schema-2 receipts without authenticated-manifest evidence cannot be upgraded by adding
those fields in completion JSON; run a new authenticated drill.

For the one-commit `Desktop Installer Release` train, the recovery-acceptance job waits behind
the protected `desktop-release-signing` environment after the archive drill. Configure and verify
a required-reviewer protection rule on that environment before dispatching the train, so fresh
completion evidence can be entered after the drill and before approval. Download the exact
`production-recovery-drill-<run id>-<attempt>` artifact and complete the reconciliation and
acceptance procedure above. Set the GitHub Actions **configuration variable** (repository or environment variable, not a
secret) `MDC_RECOVERY_COMPLETION_JSON` to the resulting completion JSON before approving that waiting
job. The job reads `vars.MDC_RECOVERY_COMPLETION_JSON`; a value stored as a secret reaches it as
empty and the job fails. Its bytes are retained in the
release audit artifact in this public repository. Use only non-secret evidence references,
without credentials or private operator data. The automated source drill uses synthetic fixtures;
the owner's reconciliation and acceptance must identify that scope and cannot claim production
account or business-dataset validation. Environment
approval authorizes the evaluator to run; it cannot replace the named operator's acceptance or
its evidence. The job independently validates the immutable source receipt and completion JSON,
then retains `production-recovery-objectives-<run id>-<attempt>` with a separate evaluated receipt.

The completion JSON must match this run's exact backup, manifest, source and loss milestones.
Remove stale completion input after use. A rerun with a new drill requires new completion
evidence. The two-hour RTO remains measured from actual declared loss to actual acceptance,
including reconciliation time; do not substitute job-approval time, backdate acceptance or extend
the budget to accommodate the workflow. Missing, mismatched, invalid or breached evidence keeps
`PRD-015` blocked and prevents release promotion.

A workflow definition or green archive job is not accepted recovery-objective evidence. Retain
the release-commit run URL, its `production-recovery-drill-*` artifact, original receipt,
completion-evidence JSON, evaluated receipt with `objectiveStatus: proven`, referenced verification/
reconciliation/acceptance records, and the operations-owner review with the release packet. Record
the verdict in the [production-certification evidence ledger](../engineering/production-certification-evidence-chain.md#prd-015-recovery-drill-operator-review).
Historical receipts that call archive timings RPO/RTO prove archive round trips only; they cannot
close `PRD-015` or the recovery portion of `PRD-111`.

## Migration Rollback

Before applying a migration classified as destructive, create and verify a recovery-unit backup.
Apply the migration only after the backup receipt is `passed`. If validation fails, stop the host,
restore the pre-migration recovery unit into a clean target, replay only commands whose immutable
idempotency keys are later than the backup boundary, reconcile ledger/evidence totals, and switch the
lifecycle configuration to the restored target. Do not attempt an ad-hoc reverse migration when it
would discard data.

### Return to a version that gzips live market data

Current versions write an open day as plain `x.jsonl` and, when compression is on, gzip it after it closes.
Older versions write `x.jsonl.gz` from the first event, even with `"Compress": false`. If an older version starts while a plain
file is present, it creates the archive beside it, and every strict reader then refuses that day with
"Conflicting JSONL archive representations". Convert the plain files first. No data is lost if this was
missed: the same steps join the two files.

1. Stop every Meridian process on the data root with a normal shutdown, so nothing is left to replay. The
   older version cannot tell which events of an interrupted checkpoint window are already stored and would
   store them twice.
2. Back up the data root.
3. Skip this step if the older version runs with a profile or setting that stores plain files (for example
   `LowLatency`). Otherwise run the script below. It finds every plain file of stored market events by its
   content, turns it into an archive, keeps the original under `ASIDE`, and can be run again after an
   interruption. That includes historical bars from an on-demand backfill, which current versions leave plain.
   Bars from a scheduled backfill (`HistoricalBar/bar_daily_2026-01-02.jsonl`) or a CSV import
   (`HistoricalBar/bars_csv_2026-01-02.jsonl`) are left alone, because every version keeps those plain. So are
   folders starting with `_` or `.`.
4. Start the older version and replay the current day once. Delete `ASIDE` only after that succeeds.

```bash
#!/usr/bin/env bash
# Linux, needs jq. DATA_ROOT: absolute path of the data root. ASIDE: a new folder outside it.
set -euo pipefail
: "${DATA_ROOT:?}" "${ASIDE:?}"
stored='has("symbol") and has("payload") and has("schemaVersion") and .type != null'
# Bars from a scheduled backfill or a CSV import: older versions also keep these plain.
always_plain='/HistoricalBar/(bar_[0-9a-z]+|bars_csv)_[0-9]{4}-[0-9]{2}-[0-9]{2}\.jsonl$'
find "$DATA_ROOT" -mindepth 1 \( -name '_*' -o -name '.*' \) -prune -o -type f -name '*.jsonl' -print0 |
while IFS= read -r -d '' f; do
  [[ ! "$f" =~ $always_plain ]] || continue
  head -n 1 "$f" | jq -e "$stored" > /dev/null 2>&1 || continue
  new="$f.gz.rollback"
  if [ ! -e "$f.gz" ]; then
    gzip -c "$f" > "$new"
  elif ! cmp -s "$f" <(gzip -dc "$f.gz" | head -c "$(stat -c %s "$f")"); then
    { gzip -c "$f"; cat "$f.gz"; } > "$new"   # the older version already started its own archive
  else
    cp "$f.gz" "$new"                          # the archive already holds this file
  fi
  gzip -t "$new"
  sync "$new"
  mv "$new" "$f.gz"
  mkdir -p "$ASIDE$(dirname "$f")"
  mv "$f" "$ASIDE$f"
  for sum in "$f.sha256" "$f.gz.sha256"; do
    [ ! -e "$sum" ] || mv "$sum" "$ASIDE$sum"
  done
done
```

On Windows, gzip each plain `.jsonl` file of stored market events, except the scheduled and imported bars
named in step 3, to the same name plus `.gz`, check that the archive opens, and move the original out of the
data root. If an archive already exists beside such a file, join the two on a Linux copy with the script.

## Recovery Posture

- Escalate only when evidence confirms impact on operator-facing production workflows.
- Keep evidence-first actions first; preserve immutable event stream and command trace for every intervention.
- Prefer source-owned recovery controls in runtime/services over local ad-hoc toggles.

## Ingest WAL Replay Semantics

Market-data ingest recovery is at-least-once: prefer a detectable, idempotent replay over silent
loss.

- On startup the pipeline replays uncommitted WAL records to the primary sink. A crash that
  happened after the sink flush but before the dedup commit can produce duplicate rows in the
  sink; that is expected and safe. The no-loss guarantee begins at the WAL flush durability
  boundary: once an event's WAL record is flushed, a missing event is not expected — treat any
  gap in WAL-flushed data as an incident. Events a crash catches in the in-memory queue,
  accepted but not yet WAL-flushed, are lost by design (see the producer-acceptance bullet
  below) and are not a replay defect.
- A checkpoint window that a crash left open is checked against the JSONL files, so events already there
  are not stored again. This also holds when another sink was added to the configuration before the
  restart: that sink receives the whole window, JSONL only what it lacks.
- Deduplication entries are versioned. Version-2 entries mean "sink durability confirmed" and
  suppress replay; legacy version-1 entries (written before this versioning existed) only
  suppress live ingress and are deliberately replayed during recovery, then upgraded. After
  upgrading a legacy install, one recovery pass may therefore write duplicates for events that
  were already persisted — reconcile downstream rather than deleting WAL files.
- Recovery fails closed. If the sink or the dedup ledger is unavailable, startup recovery
  surfaces the failure instead of acknowledging records it could not replay; fix the store and
  restart rather than truncating the WAL. Checksum-valid records whose payload cannot be
  deserialized follow `WalOptions.CorruptionMode` (`Halt` blocks startup for operator review).
- Producer acceptance (`TryPublish`/`PublishAsync`) is admission into the in-memory queue only —
  never treat it as a durable acknowledgement when reasoning about loss windows.
- Each workload owns its own WAL and dedup ledger (`_wal/collector`, `_wal/backfill`, and the
  same under `_dedup`), so a collector and a backfill can share a data root. A second process of
  the same workload fails at startup with `WalDirectoryInUseException`, and `--wal-repair`
  refuses a directory a running process owns; stop that process first rather than deleting the
  `.owner.lock` file. On upgrade, the collector adopts segments and the ledger left in the old
  shared `_wal/` and `_dedup/` locations; stop older-version processes before upgrading.
- If an older version ran again after the upgrade, its segments can reuse sequence numbers the
  collector already holds. Startup then stops with `WalLegacySegmentConflictException` and moves
  nothing, because merging them would lose records. Run the older version once more and shut it
  down cleanly so it commits its own records, or move its `.wal` files out of `_wal/` to start
  without them. Segments that were fully committed do not block startup.
- With more than one storage sink, events a failing sink missed are recorded in
  `_wal/{workload}/undelivered/{sink}` and delivered when that sink recovers, including after a
  restart. Back this directory up with the WAL and do not delete it while
  `mdc_sink_undelivered_events` is above zero. Removing the sink from the configuration leaves its
  record in place. Gaps from before this record existed are not detected or repaired.
- A segment that a crash created but never finished opening holds no records. Startup moves it to
  `_wal/{workload}/quarantine/` and continues.
- Compressed copies of committed segments in `_wal/{workload}/archive/` are kept by
  default. Set `Storage.WalArchiveRetentionDays` to delete them by age, or
  `Storage.WalArchiveMaxMegabytes` to cap their size per workload, oldest deleted first. Copies holding damaged records are renamed `*.wal.damaged.gz` and
  kept for you to inspect.

## Executed Fill Delivery Semantics

Executed fills reach double-entry accounting through a separate durable handoff. Unlike ingest
admission, fill acceptance *is* a durability boundary.

- Accepting a fill is durable before it is queued. `LedgerPostingConsumer.PublishAsync` returns
  only after the posting store retained the fill on at least one of its two independent paths
  (atomic snapshot, WAL). If both fail the publisher raises and the order path fails closed.
  A returned acceptance therefore means the fill replays after a restart even if it was never
  posted.
- The ledger is posted before the fill is acknowledged. A crash between the authoritative
  journal write and the acknowledgement leaves the fill pending, and replay detects the existing
  journals — expect a re-examined fill, never a lost one.
- A stopped posting consumer refuses new fills rather than blocking. If its loop stops outside
  shutdown, publishers fail fast with a `ChannelClosedException` naming the posting scope instead
  of waiting on a channel with no reader. Fills already accepted stay durable and replay on
  restart; the process needs restarting to resume posting. Treat the critical log line naming the
  scope as the signal — a silently blocked publisher would otherwise look like a quiet desk.
- Fills the accounting publisher rejected are retained separately and replayed at startup. If
  that retained-failure store cannot be loaded, the load retries with backoff (1s to 30s) rather
  than giving up: those fills exist nowhere else, so replay is delayed, never cancelled. Repeated
  critical log lines about loading retained handoffs mean the backlog is still undelivered.

## Accounting Posting Replay Semantics

A generated posting candidate is posted against a `(ledger book, source event)` pair that is
uniquely indexed in the journal store, so that pair can hold exactly one journal.

- Re-posting the same candidate is a replay and returns the retained journal unchanged. This is
  the normal, safe response to a timeout or a retried operator action.
- A replay is verified, not assumed. The request is rebuilt into its complete posting command,
  normalized the same way the durable store normalizes an append, and compared against the
  retained journal on period, policy, rule, lineage, timing, idempotency, the full accounting
  scope and provenance carried in journal metadata (fund event, capital account, investor,
  payment intent, settlement reference, project, strategy, institution, symbol, and the rest),
  the correlation and governance approval attached to the posting, and the ordered lines with
  their accounts, amounts, dimensions, and transaction-currency detail (currency pair, both
  transaction-side amounts, and FX rate). Booking the same amounts against a different investor, capital
  account, or approval is a different posting, not a replay. Accounts are matched on ledger
  identity, so a line whose account name differs only in casing targets a different balance and
  is a conflict. Policy, policy version, rule, and rule version are retained verbatim and are
  matched the same ordinal way the governed posting target resolves its own collisions.
- Values are compared at the precision the store keeps, not the precision .NET carries.
  Timestamps resolve to microseconds and amounts, transaction amounts, and FX rates to ten
  decimal places, so a submitted value comes back rounded; comparing raw values would reject a
  retry that resubmitted the identical figure.
- The replay path applies the same ledger-book scope validation the append path applies. A
  request that could never have been posted — a line carrying no book dimension, for instance —
  is refused rather than acknowledged as posted because some other path already retains a
  journal under that identity.
- Normalization before comparison is deliberate. A posting with no treasury context drafts no
  idempotency key and is retained carrying the posting command's key, so an un-normalized
  comparison would reject an ordinary retry over a field the rebuild had not been given yet.
- Generated journal and line identities are excluded because a rebuild legitimately mints new
  ones. Journal tags and evidence references are also excluded: both carry approval-time state —
  approval id, approval state, a fingerprint over the approved command, and evidence merged with
  a clock stamp at append — that no rebuild can reproduce. Their durable content is largely
  mirrored by the metadata fields that are compared.
- A posting that disagrees with the retained journal is refused with a conflict naming the
  retained journal and the field that differed. It is *not* reported as a replay. Because the
  identity is already held, such a posting can never be appended, so acknowledging it would
  confirm accounting content that the books will never contain. Post a correction against the
  retained journal, or resubmit under the posting's own source event.
- A request that cannot be rebuilt into a posting — a blocked candidate, or a policy that no
  longer resolves — is also refused rather than replayed. The retained journal may well be that
  posting, but nothing at that point can establish it, and an unverifiable replay must not be
  reported as a completed one. Resolve the candidate, then retry.

Treat a conflict here as a reconciliation signal, not a transient error: two different postings
have been approved against one source event, and an operator has to decide which one the books
should carry.

The durable append seam resolves its own posting-identity collisions and now applies the same two
rules about what a retained value is:

- Timing and amounts are compared at the precision the store keeps. A retry that resubmitted the
  identical write used to be refused as a conflicting posting whenever its timestamp carried
  sub-microsecond ticks — which anything derived from the current clock does — or an amount
  carried more than ten decimal places. That failure was permanent, not transient: the retained
  journal already holds the identity, so no later attempt could have succeeded either.
- A leg's transaction-currency detail participates. Debit and credit are the functional amounts,
  so two legs can agree on every one of them while booking a different transaction currency,
  amount, or FX rate; that is now a conflict rather than an acknowledged replay.
- A *retained* leg carrying the identity translation of its functional amount — same currency on
  both sides, transaction amounts equal to the functional ones, rate 1 — is a replay of a posting
  that declares no currency detail at all. The `V_ledger_029` repair stamps exactly that shape
  onto legs written before the append path carried currency through, and most posting paths still
  build legs without it, so comparing presence rather than content would make exactly the legacy
  postings that repair exists to heal permanently unreplayable.
- This does **not** read in reverse. An identity translation names a currency, so a posting
  declaring one against a retained leg that records no denomination is asserting what the books
  say. Nothing on either replay path checks a leg's functional currency against its book's base
  currency, so that claim cannot be corroborated at the comparison and is refused rather than
  acknowledged.
- A detail that is not an identity translation is a claim either way, and remains a difference. A
  posting declaring a foreign denomination and rate against a leg that records no conversion is a
  different posting, not a missing label.
- The two instants stored as `infinity` and `-infinity` are compared exactly rather than reduced
  to a microsecond, so the largest finite timestamp the store can hold is not read as a replay of
  an infinite one.
- Timing is compared against what the store returns, which is a *signed* microsecond delta from
  2000-01-01 truncated toward that epoch. Journals dated before 2000 truncate upward, not
  downward, and the comparison mirrors that rather than flooring.

## ETL Source Retention Semantics

An ETL source's archive and error locations are single directories shared by every run of that
source, and sources are enumerated by file pattern with no cross-run name dedupe. A scheduled drop
that always lands the same well-known name resolves to the same retention path forever.

- Retention never overwrites. A free destination name is used as-is, so ordinary runs keep the
  original file name.
- A destination already holding **identical** content means the move completed on an earlier
  attempt. The source is consumed and no second copy is written, so a retried or resumed run
  converges rather than accumulating duplicates.
- A destination already holding **different** content is never replaced. The incoming source is
  retained beside it under a deterministic content-addressed name,
  `<name>.sha256-<first 16 hex of the content hash><extension>`. Both sources survive, and the
  same content always resolves to the same name, so replay stays idempotent.
- If that content-addressed path is somehow occupied by different content, post-processing fails
  closed and leaves the source in place rather than overwriting. Resolve the retained file before
  retrying.
- SFTP verifies destination contents before removing anything, and only pays for the transfer when
  a name actually collides; the ordinary path costs one existence check.

Expect `positions.sha256-….csv` style names in a retention directory to mean two genuinely
different sources arrived under one name — normally a re-sent or corrected file. Reconcile which
one the books should reflect rather than deleting either.

## Recovery Decision Matrix

1. Detect symptom and scope (single provider, module, or full workflow surface).
2. Contain blast radius (disable affected route, reroute if policy allows).
3. Confirm state snapshots and checkpoint continuity.
4. Validate fallback behavior with a controlled command sequence.
5. Resume slowly only when evidence indicates no data-loss risk.

## Immediate Containment Checklist

- Stop non-essential route activity for affected flows.
- Disable automatic promotions for unresolved workflow rows.
- Verify provider failback/fallback policy remains explicit in the active runbook.
- Capture pre/post snapshots for reconciliation and readiness signals.

## Verification Commands

Start the restored source host in terminal 1 using [preflight](preflight-checklist.md#mandatory-command-set),
or start the installed host through its supervisor, with the intended restored database and data
root. In terminal 2, complete [operator sign-in](preflight-checklist.md#authenticated-evidence-collection)
to define `$meridianBaseUrl` and `$operatorSession`, then inspect:

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/workstation/operator/inbox" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/workstation/reconciliation/queue-status" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/config/effective" -WebSession $operatorSession
```

Before declaring recovery complete, retain the actual reconciliation and operator acceptance
records and [validate their bound completion evidence](#complete-and-validate-the-recovery-evidence):

```powershell
pwsh ./build/scripts/recovery/validate-recovery-receipt.ps1 `
  -ReceiptPath 'E:\MeridianBackups\drills\recovery-drill-receipt.json' `
  -RecoveryEvidencePath 'E:\MeridianBackups\drills\recovery-completion-evidence.json'
if ($LASTEXITCODE -ne 0) { throw 'Recovery objectives remain unproven or breached.' }
```

If the host remains unstable, keep write-producing workflows stopped, retain the failing receipt
and logs, and repair the named dependency before retrying. A successful HTTP read is not completed
recovery: compare restored business totals, exact scope, and the accepted recovery boundary.

## Failure and recovery

| Failure | Diagnostic and next action |
| --- | --- |
| PostgreSQL tool missing or connection parse failure | Check the tool path and keyword connection-string fields from the prerequisites before retrying. |
| Receipt already exists or conflicts with a data root | Preserve the existing receipt and choose a unique path outside both roots and their ancestors. |
| Manifest/HMAC/hash verification fails | Stop the restore. Preserve the original archive and receipt; verify the selected key and complete archive through the backup owner. |
| Restore target is non-empty | Use the intended clean target or the documented, deliberate quarantine path; do not remove data merely to bypass the guard. |
| Archive passed but objective status is `unproven` | Complete the actual reconciliation and operator acceptance, then evaluate their bound evidence. Do not substitute archive timings for the missing milestones. |
| Objective status is `breached` or business state disagrees | Keep recovery unaccepted and escalate with the evaluated receipt, reconciliation result, and remaining gap. |


## Evidence and Handoff

Recovery handoffs should include:

- Fault window, affected assets/providers, and blast radius.
- Recovery actions and exact command sequence.
- Packeted outcome and remaining risks with owners.
- Re-open checks and next validation gate.

## Related Canonical Pages

- [Provider Credential Operations](provider-credentials.md)
- [Preflight Checklist](preflight-checklist.md)
- [Reconciliation Operations](reconciliation-operations.md)

## Migration source

- Legacy source: [archive/docs/operations/failover-and-recovery-runbook.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/operations/failover-and-recovery-runbook.md)
- Archive copy: [archive/docs/operations/failover-and-recovery-runbook.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/operations/failover-and-recovery-runbook.md)
