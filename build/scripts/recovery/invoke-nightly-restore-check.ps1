#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Takes a backup, restores it into a throwaway database, proves the copy matches, and cleans up.

.DESCRIPTION
    Meant for an unattended nightly schedule (Windows Task Scheduler or cron). Each run:

    1. creates a database named meridian_restore_check_<UTC stamp> and an empty data directory,
    2. runs invoke-production-recovery.ps1 in Drill mode, which takes a new backup, restores it
       into those targets and compares every table and schema object with the source,
    3. checks the ledger audit chain on the restored copy when -MeridianPath is supplied,
    4. drops the throwaway database and directory, whether or not the check passed, and
    5. writes restore-check-status.json and exits non-zero on any failure, and
    6. leaves a short result in <DataRoot>/_restore-check/status.json, without paths or error text,
       so that Meridian warns in the operator inbox when a check fails or stops running.

    The live data root is read while the host runs (-AllowLiveDataRoot), so run it in a quiet hour.
    The live database is only read, except that -RequireContinuousArchiving asks PostgreSQL to finish
    its current write-ahead log segment. The backup is kept under BackupRoot and follows
    the normal retention rule. Only databases and directories carrying this script's own generated
    name are ever dropped.

    -RequireContinuousArchiving also fails the run unless archive_timeout is at most
    -MaximumArchiveTimeoutSeconds and PostgreSQL really archives the segment finished during this run
    within that time. The login needs permission to run pg_switch_wal(). Switch it on before going live.
#>
[CmdletBinding()]
param(
    [string]$ConnectionString = $env:MERIDIAN_LEDGER_CONNECTION_STRING,

    [string]$DataRoot = $env:MDC_DATA_ROOT,

    [Parameter(Mandatory)]
    [string]$BackupRoot,

    # Holds the restored data files while the check runs; needs room for a full copy.
    [Parameter(Mandatory)]
    [string]$WorkRoot,

    # Server for the throwaway database. Defaults to the source server. The login needs CREATEDB.
    [string]$RestoreServerConnectionString,

    [string]$MaintenanceDatabase = "postgres",

    [string]$MeridianPath,

    [switch]$RequireContinuousArchiving,

    [ValidateRange(1, 86400)]
    [int]$MaximumArchiveTimeoutSeconds = 300,

    [ValidateRange(1, 3650)]
    [int]$RetentionDays = 35,

    [string]$SourceCommit,

    [string]$StatusPath,

    # Meridian warns when no later check has reported by then. Allows a nightly run to start late.
    [ValidateRange(1, 8760)]
    [int]$OverdueAfterHours = 36,

    [string]$PgDumpPath = "pg_dump",

    [string]$PgRestorePath = "pg_restore",

    [string]$PsqlPath = "psql"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "recovery-evidence.ps1")
. (Join-Path $PSScriptRoot "postgres-tools.ps1")

$namePrefix = "meridian_restore_check_"
$started = [DateTimeOffset]::UtcNow
$stamp = $started.ToString("yyyyMMdd't'HHmmss'z'")
$checkName = "$namePrefix$stamp"

function Invoke-Sql([System.Collections.IDictionary]$Parts, [string]$Sql) {
    return (Invoke-PostgresTool $PsqlPath ((Get-PgArguments $Parts) + @("--no-psqlrc", "--no-password", "--quiet",
                "--tuples-only", "--no-align", "--set", "ON_ERROR_STOP=1", "--command", $Sql)) $Parts.Password).Trim()
}

# True only for a name this script generated at least a day ago: a copy left by a run that was
# cut off (power loss, forced stop) before it could clean up.
function Test-AbandonedCheckName([string]$Name) {
    if ($Name -cnotmatch "^$namePrefix(\d{8}t\d{6}z)$") { return $false }
    $created = [DateTimeOffset]::MinValue
    return [DateTimeOffset]::TryParseExact($Matches[1], "yyyyMMdd't'HHmmss'z'", [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$created) -and $created -lt $started.AddDays(-1)
}

function Assert-ContinuousArchiving([System.Collections.IDictionary]$Parts) {
    $row = ConvertFrom-Json (Invoke-Sql $Parts @"
select json_build_object('mode', current_setting('archive_mode'),
    'timeoutSeconds', (select setting::int from pg_catalog.pg_settings where name = 'archive_timeout'))
"@)
    if ($row.mode -notin @("on", "always")) { throw "Continuous archiving is off (archive_mode is '$($row.mode)')." }
    if ($row.timeoutSeconds -lt 1 -or $row.timeoutSeconds -gt $MaximumArchiveTimeoutSeconds) {
        throw "Continuous archiving may fall behind: archive_timeout is $($row.timeoutSeconds) seconds and must be between 1 and $MaximumArchiveTimeoutSeconds."
    }
    # Past success proves nothing about today: a hung or emptied archive_command records no failure.
    # Finish the current segment, then wait for that very segment to be archived. On an idle server
    # the switch returns the start of the current, unused segment; stepping back one byte names the
    # finished one on every version (PostgreSQL 17 changed what pg_walfile_name returns there).
    $segment = Invoke-Sql $Parts "select pg_catalog.pg_walfile_name(pg_catalog.pg_switch_wal() - 1)"
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($MaximumArchiveTimeoutSeconds)
    while ((Invoke-Sql $Parts "select coalesce(left(last_archived_wal, 24) collate ""C"" >= '$segment', false) from pg_catalog.pg_stat_archiver") -ne "t") {
        if ([DateTimeOffset]::UtcNow -ge $deadline) {
            throw "Continuous archiving is not keeping up: segment $segment was not archived within $MaximumArchiveTimeoutSeconds seconds."
        }
        Start-Sleep -Seconds 1
    }
}

function Write-JsonFile([string]$Path, [System.Collections.IDictionary]$Value) {
    $temporary = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json))
    [IO.File]::Move($temporary, $Path, $true)
}

# Adds to $failures when the status cannot be saved, so Meridian is still told about the failure.
function Write-Status {
    $published = if ([string]::IsNullOrWhiteSpace($DataRoot)) { $null } else { Join-Path ([IO.Path]::GetFullPath($DataRoot)) "_restore-check/status.json" }
    $previous = @{}
    # An unreadable old status must not stop this run from reporting its own result.
    foreach ($source in @($StatusPath, $published)) {
        if ($null -eq $source -or -not (Test-Path -LiteralPath $source -PathType Leaf)) { continue }
        try { $previous = Read-RecoveryJson $source; break } catch { $previous = @{} }
    }
    $checks = @{ database = "not-run"; ledger = "not-run" }
    if (Test-Path -LiteralPath $receiptPath -PathType Leaf) {
        try {
            $evidence = Read-RecoveryJson $receiptPath
            $checks = @{ database = $evidence.databaseVerification.status; ledger = $evidence.ledgerAudit.status }
        }
        catch { $checks = @{ database = "unknown"; ledger = "unknown" } }
    }
    $completed = [DateTimeOffset]::UtcNow.ToString("o")
    $passed = $failures.Count -eq 0
    $failureCount = 1 + [int]($previous["consecutiveFailures"] ?? 0)
    $failingSince = if ($failureCount -gt 1 -and $previous["failingSinceUtc"]) { $previous["failingSinceUtc"] } else { $completed }
    $status = [ordered]@{
        schemaVersion = 1
        status = if ($passed) { "passed" } else { "failed" }
        startedAtUtc = $started.ToString("o")
        completedAtUtc = $completed
        lastPassedAtUtc = if ($passed) { $completed } else { $previous["lastPassedAtUtc"] }
        consecutiveFailures = if ($passed) { 0 } else { $failureCount }
        failingSinceUtc = if ($passed) { $null } else { $failingSince }
        # The database is compared with its source. Data files are covered only by archive checksums.
        comparedWithSource = @("database")
        databaseVerification = $checks.database
        ledgerAudit = $checks.ledger
        continuousArchiving = $archivingStatus
        receiptPath = if (Test-Path -LiteralPath $receiptPath) { $receiptPath } else { $null }
        error = if ($passed) { $null } else { $failures -join " | " }
    }
    try { Write-JsonFile $StatusPath $status }
    catch {
        # Typically a full or missing backup disk, which Meridian must hear about.
        $failures.Add("The status file could not be saved: $($_.Exception.Message)")
        $status.status = "failed"
        $status.lastPassedAtUtc = $previous["lastPassedAtUtc"]
        $status.consecutiveFailures = $failureCount
        $status.failingSinceUtc = $failingSince
    }

    # Meridian reads this copy. It holds no path and no error text, because every operator who may
    # view diagnostics can see it.
    if ($null -eq $published -or -not (Test-Path -LiteralPath $DataRoot -PathType Container)) { return }
    try {
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($published)) | Out-Null
        Write-JsonFile $published ([ordered]@{
                schemaVersion = 1
                status = $status.status
                completedAtUtc = $status.completedAtUtc
                lastPassedAtUtc = $status.lastPassedAtUtc
                consecutiveFailures = $status.consecutiveFailures
                failingSinceUtc = $status.failingSinceUtc
                overdueAtUtc = $started.AddHours($OverdueAfterHours).ToString("o")
            })
    }
    catch { Write-Warning "Meridian could not be told the result of this check: $($_.Exception.Message)" }
}

$backupRootFull = [IO.Path]::GetFullPath($BackupRoot)
$StatusPath = if ([string]::IsNullOrWhiteSpace($StatusPath)) { Join-Path $backupRootFull "restore-check-status.json" } else { [IO.Path]::GetFullPath($StatusPath) }
$receiptPath = Join-Path $backupRootFull "restore-check-$stamp-receipt.json"
$archivingStatus = if ($RequireContinuousArchiving) { "failed" } else { "not-required" }
$restoreData = Join-Path ([IO.Path]::GetFullPath($WorkRoot)) $checkName
$maintenance = $null
$databaseCreated = $false
$failures = [Collections.Generic.List[string]]::new()
$lock = $null
$anotherRun = $false
try {
    [IO.Directory]::CreateDirectory($backupRootFull) | Out-Null
    try { $lock = [IO.File]::Open("$StatusPath.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch [IO.IOException] {
        # Only a lock file that exists can be held; anything else is a disk problem this run must report.
        if (-not (Test-Path -LiteralPath "$StatusPath.lock" -PathType Leaf)) { throw }
        $anotherRun = $true
        throw "Another restore check is still running for this status file."
    }
    if ([string]::IsNullOrWhiteSpace($ConnectionString)) { throw "ConnectionString (or MERIDIAN_LEDGER_CONNECTION_STRING) is required." }
    if ([string]::IsNullOrWhiteSpace($DataRoot)) { throw "DataRoot (or MDC_DATA_ROOT) is required." }

    $server = if ([string]::IsNullOrWhiteSpace($RestoreServerConnectionString)) { $ConnectionString } else { $RestoreServerConnectionString }
    $maintenance = Get-ConnectionParts $server
    $maintenance.Database = $MaintenanceDatabase
    $target = [Data.Common.DbConnectionStringBuilder]::new()
    $target.set_ConnectionString($server)
    [void]$target.Remove("Initial Catalog")
    $target["Database"] = $checkName

    foreach ($name in (Invoke-Sql $maintenance "select datname from pg_catalog.pg_database where datname like 'meridian\_restore\_check\_%'") -split "`r?`n") {
        if (Test-AbandonedCheckName $name) { [void](Invoke-Sql $maintenance "drop database if exists ""$name""") }
    }
    if (Test-Path -LiteralPath $WorkRoot -PathType Container) {
        Get-ChildItem -LiteralPath $WorkRoot -Directory -Filter "$namePrefix*" |
            Where-Object { Test-AbandonedCheckName $_.Name } | Remove-Item -Recurse -Force
    }

    # A run that was cut off can also leave an unencrypted staging or decryption directory behind.
    $cutoff = $started.UtcDateTime.AddDays(-1)
    foreach ($place in @(@($backupRootFull, '^\.backup-\d{8}T\d{6}Z-[0-9a-f]{32}$'), @([IO.Path]::GetTempPath(), '^meridian-recovery-[0-9a-f]{32}$'))) {
        Get-ChildItem -LiteralPath $place[0] -Directory -Force |
            Where-Object { $_.Name -cmatch $place[1] -and $_.LastWriteTimeUtc -lt $cutoff } | Remove-Item -Recurse -Force
    }

    [void](Invoke-Sql $maintenance "create database ""$checkName"" template template0")
    $databaseCreated = $true
    $arguments = @{
        Mode = "Drill"
        ConnectionString = $ConnectionString
        DataRoot = $DataRoot
        BackupRoot = $backupRootFull
        RestoreConnectionString = $target.get_ConnectionString()
        RestoreDataRoot = $restoreData
        AllowDatabaseOverwrite = $true
        AllowLiveDataRoot = $true
        RetentionDays = $RetentionDays
        ReceiptPath = $receiptPath
        PgDumpPath = $PgDumpPath
        PgRestorePath = $PgRestorePath
        PsqlPath = $PsqlPath
    }
    if (-not [string]::IsNullOrWhiteSpace($MeridianPath)) { $arguments.MeridianPath = $MeridianPath }
    if (-not [string]::IsNullOrWhiteSpace($SourceCommit)) { $arguments.SourceCommit = $SourceCommit }
    & (Join-Path $PSScriptRoot "invoke-production-recovery.ps1") @arguments
}
catch { $failures.Add($_.Exception.Message) }

# A backup problem and an archiving problem are independent; report both.
if ($RequireContinuousArchiving -and $null -ne $lock -and -not [string]::IsNullOrWhiteSpace($ConnectionString)) {
    try {
        Assert-ContinuousArchiving (Get-ConnectionParts $ConnectionString)
        $archivingStatus = "verified"
    }
    catch { $failures.Add($_.Exception.Message) }
}

# Remove this run's copy of the data. Left behind, it would be an unencrypted second copy.
if ($databaseCreated) {
    try {
        # Plain first: with (force) also has to end an autovacuum worker, which a CREATEDB login may not do.
        try { [void](Invoke-Sql $maintenance "drop database if exists ""$checkName""") }
        catch { [void](Invoke-Sql $maintenance "drop database if exists ""$checkName"" with (force)") }
    }
    catch { $failures.Add("The throwaway database $checkName could not be dropped: $($_.Exception.Message)") }
}
if (Test-Path -LiteralPath $restoreData) {
    try { Remove-Item -LiteralPath $restoreData -Recurse -Force }
    catch { $failures.Add("The restored files at $restoreData could not be removed: $($_.Exception.Message)") }
}

# The other run reports its own result.
if ($anotherRun) { throw $failures[0] }
try { Write-Status }
finally { if ($null -ne $lock) { $lock.Dispose() } }
if ($failures.Count -gt 0) { throw "Nightly restore check failed: $($failures -join ' | ')" }
Write-Host "[restore-check] The backup was restored and matches its source. Status: $StatusPath"
