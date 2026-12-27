#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Creates, restores, or drills an encrypted Meridian production backup.

.DESCRIPTION
    The supported local-workstation topology has two durable roots: its dedicated
    PostgreSQL database and the configured Meridian data root. This script treats
    them as one recovery unit, encrypts both before publishing a backup, verifies
    plaintext and ciphertext integrity, and emits a machine-readable receipt.

    Restore is fail-closed. A non-empty data root is never overwritten unless
    -AllowDataOverwrite is supplied, in which case it is moved to a timestamped
    sibling quarantine directory. A database is never restored unless
    -AllowDatabaseOverwrite is supplied.

    Restore and Drill need explicit targets: -RestoreConnectionString and
    -RestoreDataRoot. A target that names the source database (same host, port and
    database) or overlaps the source data root is refused. Restoring over the source
    recovery unit is possible only in Restore mode with -RestoreInPlace, which takes
    the place of both targets and is recorded in the receipt. These checks run before
    any backup, archive, PostgreSQL or file-system work.

    Every backup also records an encrypted fingerprint of the database: a row count and
    content hash per table, sequence positions, and the definition of each constraint,
    index, trigger, rule, function, view, enum, domain and row policy. Restore and Drill recompute it on the
    target and fail when anything is missing or different. Supply -MeridianPath to also
    check the ledger's audit chain on the restored database.
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet("Backup", "Restore", "Drill")]
    [string]$Mode,

    [Parameter(Mandatory)]
    [string]$ConnectionString,

    [Parameter(Mandatory)]
    [string]$DataRoot,

    [Parameter(Mandatory)]
    [string]$BackupRoot,

    [string]$BackupPath,

    [string]$LastVerifiedRecoverablePointAtUtc,

    [string]$RecoverablePointEvidence,

    [string]$SourceCommit = $env:GITHUB_SHA,

    [string]$RestoreConnectionString,

    [string]$RestoreDataRoot,

    [string]$EncryptionKeyBase64 = $env:MDC_RECOVERY_ENCRYPTION_KEY_BASE64,

    [ValidateRange(1, 3650)]
    [int]$RetentionDays = 35,

    [ValidateRange(1, 86400)]
    [int]$MaximumRpoSeconds = 3600,

    [ValidateRange(1, 86400)]
    [int]$MaximumRtoSeconds = 7200,

    [switch]$AllowDatabaseOverwrite,

    [switch]$AllowDataOverwrite,

    # Restore mode only: restore over the source database and data root on purpose.
    [switch]$RestoreInPlace,

    [string]$PgDumpPath = "pg_dump",

    [string]$PgRestorePath = "pg_restore",

    [string]$PsqlPath = "psql",

    # The Meridian executable or Meridian.dll. When supplied, Restore and Drill also verify the
    # ledger audit chain on the restored database.
    [string]$MeridianPath,

    # Take a backup without a database fingerprint, for example through a connection pooler that
    # cannot hold a snapshot. Restores of that backup cannot prove that the database is complete.
    [switch]$SkipDatabaseFingerprint,

    # Back up the data root while the host still has files open. Each file is copied as it is at
    # that moment, so the files may not agree with each other or with the database dump.
    [switch]$AllowLiveDataRoot,

    # Stop waiting for the ledger audit check after this long and fail the run.
    [ValidateRange(1, 1440)]
    [int]$LedgerAuditTimeoutMinutes = 120,

    [string]$ReceiptPath,

    # After the operation, also write a short copy of the receipt, without paths or error text,
    # to _recovery-receipts under DataRoot so the workstation can show when it last ran.
    [switch]$PublishReceiptSummary
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "recovery-evidence.ps1")
. (Join-Path $PSScriptRoot "postgres-tools.ps1")
. (Join-Path $PSScriptRoot "database-verification.ps1")

function Resolve-FullPath([string]$Value) {
    return [IO.Path]::GetFullPath($Value)
}

function Resolve-RecoveryLocation([string]$Value, [int]$LinkDepth = 0, [Collections.Generic.List[string]]$Locations = $null) {
    if ($IsWindows -and $Value -match '^(\\\\[?.]\\|\\\?\?\\)') {
        throw "Recovery receipt path checks require ordinary drive or UNC paths, not device namespace paths: $Value"
    }
    $resolved = [IO.Path]::GetPathRoot($Value)
    if ($null -ne $Locations) { $Locations.Add($resolved) }
    # Resolve existing links one component at a time, retaining any not-yet-created
    # suffix. Lexical normalization alone misses receipt parents aliased into a root.
    $parts = $Value.Substring($resolved.Length).Split(
        [char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar),
        [StringSplitOptions]::RemoveEmptyEntries)
    foreach ($part in $parts) {
        if ($part -eq '.') { continue }
        if ($part -eq '..') {
            $parent = [IO.Directory]::GetParent($resolved)
            if ($null -ne $parent) { $resolved = $parent.FullName }
            if ($null -ne $Locations) { $Locations.Add($resolved) }
            continue
        }
        $parentPath = $resolved
        $resolved = Join-Path $resolved $part
        if ($null -ne $Locations) { $Locations.Add($resolved) }
        $directory = [IO.DirectoryInfo]::new($resolved)
        if ($null -ne $directory.LinkTarget) {
            if ($LinkDepth -ge 40) { throw "Recovery path contains too many symbolic links: $Value" }
            # Walk the raw target: normalizing '..' before following its preceding
            # link would resolve a different location from the filesystem.
            $target = $directory.LinkTarget
            if (-not [IO.Path]::IsPathFullyQualified($target)) {
                if ([IO.Path]::IsPathRooted($target)) { throw "Recovery path contains an unsupported link target: $target" }
                $target = Join-Path $parentPath $target
            }
            $resolved = Resolve-RecoveryLocation $target ($LinkDepth + 1) $Locations
        }
    }
    return [IO.Path]::TrimEndingDirectorySeparator($resolved)
}

function Test-RecoveryPathWithin([string]$Path, [string]$Root) {
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    $prefix = $Root
    if (-not [IO.Path]::EndsInDirectorySeparator($prefix)) { $prefix += [IO.Path]::DirectorySeparatorChar }
    return $Path.Equals($Root, $comparison) -or $Path.StartsWith($prefix, $comparison)
}

function Assert-RecoveryReceiptLocation([string]$Path) {
    $fullPath = [IO.Path]::TrimEndingDirectorySeparator((Resolve-FullPath $Path))
    $locations = [Collections.Generic.List[string]]::new()
    $location = Resolve-RecoveryLocation $fullPath 0 $locations
    foreach ($root in @($DataRoot, $RestoreDataRoot)) {
        if ([string]::IsNullOrWhiteSpace($root)) { continue }
        $fullRoot = [IO.Path]::TrimEndingDirectorySeparator((Resolve-FullPath $root))
        $rootLocation = Resolve-RecoveryLocation $fullRoot
        foreach ($visited in $locations) {
            if (Test-RecoveryPathWithin $visited $rootLocation) {
                throw "ReceiptPath must not traverse DataRoot or RestoreDataRoot: $Path"
            }
        }
        # A receipt cannot be captured/quarantined with a recovery root, nor can
        # creating it as a file prevent a missing root from becoming a directory.
        # Check both names and resolved locations: an outward-pointing link inside
        # a root is still captured by backup or moved away during quarantine.
        if ((Test-RecoveryPathWithin $fullPath $fullRoot) -or (Test-RecoveryPathWithin $fullRoot $fullPath) -or
            (Test-RecoveryPathWithin $location $rootLocation) -or (Test-RecoveryPathWithin $rootLocation $location)) {
            throw "ReceiptPath must not overlap DataRoot or RestoreDataRoot: $Path"
        }
    }
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-RecoveryKey {
    if ([string]::IsNullOrWhiteSpace($EncryptionKeyBase64)) {
        throw "MDC_RECOVERY_ENCRYPTION_KEY_BASE64 (or -EncryptionKeyBase64) is required."
    }

    try {
        $key = [Convert]::FromBase64String($EncryptionKeyBase64)
    }
    catch {
        throw "The recovery encryption key is not valid Base64."
    }

    if ($key.Length -ne 32) {
        throw "The recovery encryption key must decode to exactly 32 bytes."
    }

    return ,$key
}

function Derive-Key([byte[]]$RootKey, [byte[]]$Salt, [string]$Purpose) {
    $hmac = [Security.Cryptography.HMACSHA256]::new($RootKey)
    try {
        $purposeBytes = [Text.Encoding]::UTF8.GetBytes("meridian-recovery-v1:$Purpose")
        $input = [byte[]]::new($Salt.Length + $purposeBytes.Length)
        [Array]::Copy($Salt, 0, $input, 0, $Salt.Length)
        [Array]::Copy($purposeBytes, 0, $input, $Salt.Length, $purposeBytes.Length)
        return ,$hmac.ComputeHash($input)
    }
    finally {
        $hmac.Dispose()
    }
}

function Add-HmacInput([Security.Cryptography.HMAC]$Hmac, [byte[]]$Buffer, [int]$Count) {
    [void]$Hmac.TransformBlock($Buffer, 0, $Count, $Buffer, 0)
}

function Test-FixedTimeEqual([byte[]]$Left, [byte[]]$Right) {
    if ($Left.Length -ne $Right.Length) { return $false }
    $difference = 0
    for ($index = 0; $index -lt $Left.Length; $index++) {
        $difference = $difference -bor ($Left[$index] -bxor $Right[$index])
    }
    return $difference -eq 0
}

function Write-AuthenticatedManifest([System.Collections.IDictionary]$Manifest, [string]$Directory, [byte[]]$RootKey) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Manifest | ConvertTo-Json -Depth 8))
    $salt = [byte[]]::new(16)
    [Security.Cryptography.RandomNumberGenerator]::Fill($salt)
    $authenticationKey = Derive-Key $RootKey $salt "manifest-authentication"
    $hmac = [Security.Cryptography.HMACSHA256]::new($authenticationKey)
    try {
        $tag = $hmac.ComputeHash($bytes)
        [IO.File]::WriteAllBytes((Join-Path $Directory "manifest.json"), $bytes)
        [IO.File]::WriteAllBytes((Join-Path $Directory "manifest.hmac"), [byte[]]($salt + $tag))
    }
    finally {
        $hmac.Dispose()
        [Array]::Clear($authenticationKey, 0, $authenticationKey.Length)
    }
}

function Read-AuthenticatedManifest([string]$Directory, [byte[]]$RootKey) {
    $manifestPath = Join-Path $Directory "manifest.json"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw "Backup manifest is missing: $manifestPath" }
    # Parse the same bytes that are authenticated, never a second filesystem read.
    $bytes = [IO.File]::ReadAllBytes($manifestPath)
    $document = [System.Text.Json.JsonDocument]::Parse([Text.Encoding]::UTF8.GetString($bytes))
    try {
        if ($document.RootElement.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) {
            throw "Backup manifest must be a JSON object."
        }
        $manifest = ConvertFrom-RecoveryJsonElement $document.RootElement
    }
    finally { $document.Dispose() }
    if (-not $manifest.Contains("schemaVersion") -or -not (Test-RecoveryNumber $manifest.schemaVersion) -or
        $manifest.schemaVersion -notin @(1, 2)) {
        throw "Backup manifest requires a supported schemaVersion."
    }
    $authenticated = $false
    $manifestHash = $null
    if ($manifest.schemaVersion -eq 2) {
        $tagPath = Join-Path $Directory "manifest.hmac"
        if (-not (Test-Path -LiteralPath $tagPath -PathType Leaf)) { throw "Backup manifest authentication is missing." }
        $authentication = [IO.File]::ReadAllBytes($tagPath)
        if ($authentication.Length -ne 48) { throw "Backup manifest authentication is invalid." }
        $salt = [byte[]]$authentication[0..15]
        $expectedTag = [byte[]]$authentication[16..47]
        $authenticationKey = Derive-Key $RootKey $salt "manifest-authentication"
        $hmac = [Security.Cryptography.HMACSHA256]::new($authenticationKey)
        try {
            if (-not (Test-FixedTimeEqual ($hmac.ComputeHash($bytes)) $expectedTag)) {
                throw "Backup manifest authentication failed."
            }
        }
        finally {
            $hmac.Dispose()
            [Array]::Clear($authenticationKey, 0, $authenticationKey.Length)
        }
        if (-not (Test-RecoveryCommit $manifest['sourceCommit'])) {
            throw "Authenticated backup manifest requires its original sourceCommit."
        }
        $authenticated = $true
        $manifestHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    }
    return [ordered]@{ manifest = $manifest; authenticated = $authenticated; sha256 = $manifestHash }
}

function Protect-RecoveryFile([string]$InputPath, [string]$OutputPath, [byte[]]$RootKey) {
    $salt = [byte[]]::new(16)
    $iv = [byte[]]::new(16)
    [Security.Cryptography.RandomNumberGenerator]::Fill($salt)
    [Security.Cryptography.RandomNumberGenerator]::Fill($iv)
    $encryptionKey = Derive-Key $RootKey $salt "encryption"
    $authenticationKey = Derive-Key $RootKey $salt "authentication"

    $input = [IO.File]::OpenRead($InputPath)
    $output = [IO.File]::Create($OutputPath)
    $aes = [Security.Cryptography.Aes]::Create()
    $aes.Key = $encryptionKey
    $aes.IV = $iv
    $aes.Mode = [Security.Cryptography.CipherMode]::CBC
    $aes.Padding = [Security.Cryptography.PaddingMode]::PKCS7
    try {
        $output.Write($salt, 0, $salt.Length)
        $output.Write($iv, 0, $iv.Length)
        $crypto = [Security.Cryptography.CryptoStream]::new(
            $output,
            $aes.CreateEncryptor(),
            [Security.Cryptography.CryptoStreamMode]::Write,
            $true)
        try {
            $input.CopyTo($crypto)
            $crypto.FlushFinalBlock()
        }
        finally {
            $crypto.Dispose()
        }
    }
    finally {
        $input.Dispose()
        $output.Dispose()
        $aes.Dispose()
        [Array]::Clear($encryptionKey, 0, $encryptionKey.Length)
    }

    $hmac = [Security.Cryptography.HMACSHA256]::new($authenticationKey)
    $ciphertext = [IO.File]::OpenRead($OutputPath)
    try {
        $buffer = [byte[]]::new(1MB)
        while (($read = $ciphertext.Read($buffer, 0, $buffer.Length)) -gt 0) {
            Add-HmacInput $hmac $buffer $read
        }
        [void]$hmac.TransformFinalBlock([byte[]]::new(0), 0, 0)
        $tag = $hmac.Hash
    }
    finally {
        $ciphertext.Dispose()
        $hmac.Dispose()
        [Array]::Clear($authenticationKey, 0, $authenticationKey.Length)
    }
    $append = [IO.File]::Open($OutputPath, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $append.Write($tag, 0, $tag.Length) } finally { $append.Dispose() }
}

function Unprotect-RecoveryFile([string]$InputPath, [string]$OutputPath, [byte[]]$RootKey) {
    $length = (Get-Item -LiteralPath $InputPath).Length
    if ($length -lt 65) { throw "Encrypted recovery file is truncated: $InputPath" }
    $stream = [IO.File]::OpenRead($InputPath)
    try {
        $salt = [byte[]]::new(16)
        $iv = [byte[]]::new(16)
        $stream.ReadExactly($salt, 0, $salt.Length)
        $stream.ReadExactly($iv, 0, $iv.Length)
        $authenticatedLength = $length - 32
        $authenticationKey = Derive-Key $RootKey $salt "authentication"
        $hmac = [Security.Cryptography.HMACSHA256]::new($authenticationKey)
        try {
            $stream.Position = 0
            $remaining = $authenticatedLength
            $buffer = [byte[]]::new(1MB)
            while ($remaining -gt 0) {
                $read = $stream.Read($buffer, 0, [Math]::Min($buffer.Length, $remaining))
                if ($read -le 0) { throw "Encrypted recovery file ended before its authentication tag." }
                Add-HmacInput $hmac $buffer $read
                $remaining -= $read
            }
            [void]$hmac.TransformFinalBlock([byte[]]::new(0), 0, 0)
            $actualTag = $hmac.Hash
            $expectedTag = [byte[]]::new(32)
            $stream.ReadExactly($expectedTag, 0, $expectedTag.Length)
            if (-not (Test-FixedTimeEqual $actualTag $expectedTag)) {
                throw "Encrypted recovery file authentication failed: $InputPath"
            }
        }
        finally {
            $hmac.Dispose()
            [Array]::Clear($authenticationKey, 0, $authenticationKey.Length)
        }

        $encryptionKey = Derive-Key $RootKey $salt "encryption"
        $aes = [Security.Cryptography.Aes]::Create()
        $aes.Key = $encryptionKey
        $aes.IV = $iv
        $aes.Mode = [Security.Cryptography.CipherMode]::CBC
        $aes.Padding = [Security.Cryptography.PaddingMode]::PKCS7
        $stream.Position = 32
        $bounded = [MeridianRecoveryBoundedStream]::new($stream, $authenticatedLength - 32)
        $crypto = [Security.Cryptography.CryptoStream]::new($bounded, $aes.CreateDecryptor(), [Security.Cryptography.CryptoStreamMode]::Read)
        $output = [IO.File]::Create($OutputPath)
        try { $crypto.CopyTo($output) }
        finally {
            $output.Dispose()
            $crypto.Dispose()
            $bounded.Dispose()
            $aes.Dispose()
            [Array]::Clear($encryptionKey, 0, $encryptionKey.Length)
        }
    }
    finally {
        $stream.Dispose()
    }
}

function Get-NormalizedDatabaseHost([string]$Value) {
    $normalized = $Value.Trim().TrimEnd('.').ToLowerInvariant()
    if ($normalized -in @("localhost", "127.0.0.1", "::1", "[::1]")) { return "localhost" }
    return $normalized
}

function Test-SameDatabaseTarget([string]$Source, [string]$Target) {
    # A lexical check: it catches the same host, port and database name, including the
    # common loopback aliases. Other aliases of one server (DNS names, other addresses,
    # Unix sockets) are not detected, so operators must still confirm isolation.
    $sourceParts = Get-ConnectionParts $Source
    $targetParts = Get-ConnectionParts $Target
    return (Get-NormalizedDatabaseHost $sourceParts.Host) -eq (Get-NormalizedDatabaseHost $targetParts.Host) -and
        $sourceParts.Port.Trim() -eq $targetParts.Port.Trim() -and
        [StringComparer]::Ordinal.Equals($sourceParts.Database, $targetParts.Database)
}

function Test-DataRootOverlap([string]$Source, [string]$Target) {
    $sourceFull = [IO.Path]::TrimEndingDirectorySeparator((Resolve-FullPath $Source))
    $targetFull = [IO.Path]::TrimEndingDirectorySeparator((Resolve-FullPath $Target))
    $sourceLocation = Resolve-RecoveryLocation $sourceFull
    $targetLocation = Resolve-RecoveryLocation $targetFull
    return (Test-RecoveryPathWithin $sourceFull $targetFull) -or (Test-RecoveryPathWithin $targetFull $sourceFull) -or
        (Test-RecoveryPathWithin $sourceLocation $targetLocation) -or (Test-RecoveryPathWithin $targetLocation $sourceLocation)
}

function Assert-RestoreTargets {
    if ($RestoreInPlace -and $Mode -ne "Restore") { throw "-RestoreInPlace is accepted only in Restore mode." }
    if ($Mode -eq "Backup") { return }
    if (-not $AllowDatabaseOverwrite) {
        throw "$Mode mode requires -AllowDatabaseOverwrite and a dedicated recovery target database."
    }
    $hasTargetDatabase = -not [string]::IsNullOrWhiteSpace($RestoreConnectionString)
    $hasTargetDataRoot = -not [string]::IsNullOrWhiteSpace($RestoreDataRoot)
    if ($RestoreInPlace) {
        if ($hasTargetDatabase -or $hasTargetDataRoot) {
            throw "-RestoreInPlace restores over -ConnectionString and -DataRoot; do not also pass -RestoreConnectionString or -RestoreDataRoot."
        }
        return
    }
    if (-not $hasTargetDatabase -or -not $hasTargetDataRoot) {
        throw "$Mode mode requires -RestoreConnectionString and -RestoreDataRoot. To restore over the source database and data root on purpose, use Restore mode with -RestoreInPlace."
    }
    if (Test-SameDatabaseTarget $ConnectionString $RestoreConnectionString) {
        throw "-RestoreConnectionString names the source database (same host, port and database). Use a dedicated recovery database, or Restore mode with -RestoreInPlace."
    }
    if (Test-DataRootOverlap $DataRoot $RestoreDataRoot) {
        throw "-RestoreDataRoot overlaps -DataRoot. Use a separate recovery data root, or Restore mode with -RestoreInPlace."
    }
}

function Copy-BackupEvidence([System.Collections.IDictionary]$VerifiedArchive, [string]$SelectedBackup) {
    $Manifest = $VerifiedArchive.manifest
    $receipt.backupPath = Resolve-FullPath $SelectedBackup
    $receipt.backupId = $Manifest.backupId
    # The execution checkout is drillSourceCommit; it must never relabel retained data.
    $receipt.sourceCommit = if ($Manifest.Contains("sourceCommit")) { $Manifest.sourceCommit } else { $null }
    $receipt.dataRootCapturedLive = if ($Manifest.Contains("dataRootCapturedLive")) { $Manifest.dataRootCapturedLive } else { $null }
    $receipt.manifestAuthenticated = $VerifiedArchive.manifestAuthenticated
    $receipt.manifestSha256 = $VerifiedArchive.manifestSha256
    if ($VerifiedArchive.manifestAuthenticated) {
        foreach ($field in @("backupStartedAtUtc", "backupCompletedAtUtc", "backupDurationSeconds",
                "lastVerifiedRecoverablePointAtUtc", "recoverablePointVerifiedAtUtc", "recoverablePointEvidence")) {
            if ($Manifest.Contains($field)) { $receipt[$field] = $Manifest[$field] }
        }
    }
    else {
        # Legacy archive timings remain useful, but do not identify a recoverable checkpoint.
        if ($Manifest.Contains("createdAtUtc")) { $receipt.backupCompletedAtUtc = $Manifest.createdAtUtc }
        if ($Manifest.Contains("durationSeconds")) { $receipt.backupDurationSeconds = $Manifest.durationSeconds }
    }
}

function Set-VerifiedRecoverablePoint {
    if (-not [string]::IsNullOrWhiteSpace([string]$receipt.lastVerifiedRecoverablePointAtUtc) -and
        -not [string]::IsNullOrWhiteSpace([string]$receipt.recoverablePointEvidence)) {
        $receipt.recoverablePointVerifiedAtUtc = [DateTimeOffset]::UtcNow.ToString("o")
    }
}

function Get-VerifiedRecoveryArchive([string]$SelectedBackup, [byte[]]$Key) {
    $selected = Resolve-FullPath $SelectedBackup
    $verifiedManifest = Read-AuthenticatedManifest $selected $Key
    $manifest = $verifiedManifest.manifest
    if (-not $manifest.Contains("backupId") -or [string]::IsNullOrWhiteSpace([string]$manifest.backupId)) {
        throw "Backup manifest requires a backupId."
    }
    $kinds = @("database", "dataRoot")
    # Backups from before fingerprints existed, or taken without one, hold only the first two.
    $hasFingerprint = $manifest.Contains("databaseFingerprint")
    if ($hasFingerprint) { $kinds += "databaseFingerprint" }
    foreach ($kind in $kinds) {
        if (-not $manifest.Contains($kind) -or $manifest[$kind] -isnot [System.Collections.IDictionary]) {
            throw "Backup manifest is missing its $kind archive description."
        }
        $entry = $manifest[$kind]
        foreach ($field in @("archive", "encryptedSha256", "plaintextSha256")) {
            if (-not $entry.Contains($field) -or [string]::IsNullOrWhiteSpace([string]$entry[$field])) {
                throw "Backup manifest is missing $kind.$field."
            }
        }
        $archive = [string]$entry.archive
        if ([IO.Path]::IsPathRooted($archive) -or $archive -match '[\\/]' -or $archive -in @(".", "..")) {
            throw "Backup archive must be a file inside the selected backup: $archive"
        }
        if ($entry.encryptedSha256 -notmatch '^[0-9a-fA-F]{64}$' -or $entry.plaintextSha256 -notmatch '^[0-9a-fA-F]{64}$') {
            throw "Backup manifest contains an invalid $kind checksum."
        }
        $archivePath = Join-Path $selected $archive
        if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf)) { throw "Backup archive is missing: $archive" }
        if ((Get-Sha256 $archivePath) -ne $entry.encryptedSha256) { throw "Encrypted backup checksum verification failed." }
    }
    $validationStage = Join-Path ([IO.Path]::GetTempPath()) "meridian-recovery-$([Guid]::NewGuid().ToString('N'))"
    [IO.Directory]::CreateDirectory($validationStage) | Out-Null
    try {
        $databaseDump = Join-Path $validationStage "database.dump"
        $dataArchive = Join-Path $validationStage "data-root.zip"
        Unprotect-RecoveryFile (Join-Path $selected $manifest.database.archive) $databaseDump $Key
        Unprotect-RecoveryFile (Join-Path $selected $manifest.dataRoot.archive) $dataArchive $Key
        if ((Get-Sha256 $databaseDump) -ne $manifest.database.plaintextSha256 -or
            (Get-Sha256 $dataArchive) -ne $manifest.dataRoot.plaintextSha256) {
            throw "Decrypted backup checksum verification failed."
        }
        $databaseFingerprint = $null
        if ($hasFingerprint) {
            $databaseFingerprint = Join-Path $validationStage "database-fingerprint.jsonl"
            Unprotect-RecoveryFile (Join-Path $selected $manifest.databaseFingerprint.archive) $databaseFingerprint $Key
            if ((Get-Sha256 $databaseFingerprint) -ne $manifest.databaseFingerprint.plaintextSha256) {
                throw "Decrypted backup checksum verification failed."
            }
        }
        return [ordered]@{
            manifest = $manifest
            manifestAuthenticated = $verifiedManifest.authenticated
            manifestSha256 = $verifiedManifest.sha256
            databaseDump = $databaseDump
            dataArchive = $dataArchive
            databaseFingerprint = $databaseFingerprint
            stagePath = $validationStage
        }
    }
    catch {
        if (Test-Path -LiteralPath $validationStage) { Remove-Item -LiteralPath $validationStage -Recurse -Force }
        throw
    }
}

function Remove-VerifiedRecoveryArchive([System.Collections.IDictionary]$VerifiedArchive) {
    if ($null -ne $VerifiedArchive -and (Test-Path -LiteralPath $VerifiedArchive.stagePath)) {
        Remove-Item -LiteralPath $VerifiedArchive.stagePath -Recurse -Force
    }
}

# A link whose target is gone (an unmounted drive, a renamed folder) fails like a file that was just
# deleted. Treating it as deleted would leave its data out of a backup that then passes every check.
function Assert-LinkTargetPresent([IO.FileSystemInfo]$Item, [string]$Name) {
    if ($null -eq $Item.LinkTarget) { return }
    $target = $null
    try { $target = $Item.ResolveLinkTarget($true) } catch { $target = $null }
    if ($null -eq $target -or -not $target.Exists) { throw "The data root link $Name points to a location that is not available." }
}

# ZipFile.CreateFromDirectory refuses files another process is writing on Windows. This copy shares
# them for reading, writing and deletion, so the running host can carry on.
function Compress-LiveDataRoot([string]$Root, [string]$ArchivePath) {
    $zip = [IO.Compression.ZipFile]::Open($ArchivePath, [IO.Compression.ZipArchiveMode]::Create)
    $links = [Collections.Generic.List[IO.FileSystemInfo]]::new()
    try {
        # The enumeration ZipFile.CreateFromDirectory uses: it includes hidden files and follows linked folders.
        foreach ($item in [IO.DirectoryInfo]::new($Root).EnumerateFileSystemInfos("*", [IO.SearchOption]::AllDirectories)) {
            $name = [IO.Path]::GetRelativePath($Root, $item.FullName).Replace('\', '/')
            if ($null -ne $item.LinkTarget) {
                Assert-LinkTargetPresent $item $name
                $links.Add($item)
            }
            if ($item -is [IO.DirectoryInfo]) { [void]$zip.CreateEntry("$name/"); continue }
            # Empty *.lock files only mark a running writer; they hold no state and are often held open.
            if ($item.Extension -eq ".lock" -and $item.Length -eq 0) { continue }
            $source = $null
            for ($attempt = 1; $null -eq $source; $attempt++) {
                try {
                    $source = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read,
                        [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
                }
                catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { break }
                catch [IO.IOException] {
                    if ($attempt -ge 25) { throw "The data root file $name stayed locked by another process." }
                    Start-Sleep -Milliseconds 200
                }
            }
            # Deleted since it was listed: the host removed it, for example a finished temporary file.
            if ($null -eq $source) { continue }
            try {
                $entry = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
                $modified = [DateTimeOffset]$item.LastWriteTime
                if ($modified.Year -ge 1980 -and $modified.Year -le 2107) { $entry.LastWriteTime = $modified }
                $target = $entry.Open()
                try { $source.CopyTo($target) } finally { $target.Dispose() }
            }
            finally { $source.Dispose() }
        }
        # A target lost part-way makes its files look deleted, so check again now that all are read.
        foreach ($link in $links) { Assert-LinkTargetPresent $link ([IO.Path]::GetRelativePath($Root, $link.FullName)) }
    }
    finally { $zip.Dispose() }
}

$restoreProofName = "restore-verified.json"

# Marks a backup whose restored database matched its source, so that retention keeps the latest one.
function Write-RestoreProof([string]$BackupDirectory) {
    $temporary = Join-Path $BackupDirectory ".$restoreProofName.$([Guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($temporary, ([ordered]@{
                schemaVersion = 1
                backupId = $receipt.backupId
                verifiedAtUtc = [DateTimeOffset]::UtcNow.ToString("o")
            } | ConvertTo-Json))
    [IO.File]::Move($temporary, (Join-Path $BackupDirectory $restoreProofName), $true)
}

function Get-RestoreProofTime([string]$ProofPath) {
    $verifiedAt = [DateTimeOffset]::MinValue
    try {
        if ([DateTimeOffset]::TryParse([string](Read-RecoveryJson $ProofPath)["verifiedAtUtc"], [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$verifiedAt)) { return $verifiedAt }
    }
    catch { Write-Warning "The restore proof $ProofPath cannot be read; its file time is used instead." }
    return [DateTimeOffset](Get-Item -LiteralPath $ProofPath -Force).LastWriteTimeUtc
}

# The newest backup may never have been restored, so the last one proven restorable is kept however old it is.
function Remove-ExpiredBackups([string]$Newest) {
    $cutoff = [DateTimeOffset]::UtcNow.AddDays(-$RetentionDays)
    $backups = @(Get-ChildItem -LiteralPath (Resolve-FullPath $BackupRoot) -Directory -Filter "backup-*")
    $lastProven = $backups | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName $restoreProofName) -PathType Leaf } |
        Sort-Object -Property { Get-RestoreProofTime (Join-Path $_.FullName $restoreProofName) } | Select-Object -Last 1
    $keep = @($Newest)
    if ($null -ne $lastProven) { $keep += $lastProven.FullName }
    $backups | Where-Object { $_.LastWriteTimeUtc -lt $cutoff.UtcDateTime -and $_.FullName -notin $keep } |
        Remove-Item -Recurse -Force
}

function Invoke-Backup([string]$SourceConnection, [string]$SourceDataRoot, [byte[]]$Key) {
    $started = [DateTimeOffset]::UtcNow
    $receipt.backupStartedAtUtc = $started.ToString("o")
    $receipt.lastVerifiedRecoverablePointAtUtc = $LastVerifiedRecoverablePointAtUtc
    $receipt.recoverablePointEvidence = $RecoverablePointEvidence
    $stage = $null
    $verifiedArchive = $null
    try {
        $sourceRoot = Resolve-FullPath $SourceDataRoot
        $backupRootFull = Resolve-FullPath $BackupRoot
        if (-not (Test-Path -LiteralPath $sourceRoot -PathType Container)) { throw "Data root does not exist: $sourceRoot" }
        if ($backupRootFull -eq $sourceRoot -or
            $backupRootFull.StartsWith($sourceRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "BackupRoot must be outside DataRoot to prevent recursive backup capture."
        }
        [IO.Directory]::CreateDirectory($backupRootFull) | Out-Null
        $stamp = [DateTimeOffset]::UtcNow.ToString("yyyyMMddTHHmmssZ")
        $final = Join-Path $backupRootFull "backup-$stamp"
        $stage = Join-Path $backupRootFull ".backup-$stamp-$([Guid]::NewGuid().ToString('N'))"
        [IO.Directory]::CreateDirectory($stage) | Out-Null
        $databaseDump = Join-Path $stage "database.dump"
        $dataArchive = Join-Path $stage "data-root.zip"
        $parts = Get-ConnectionParts $SourceConnection
        $pgArgs = (Get-PgArguments $parts) + @("--format", "custom", "--no-owner", "--no-privileges", "--file", $databaseDump)
        $fingerprintFile = Join-Path $stage "database-fingerprint.jsonl"
        if ($SkipDatabaseFingerprint) { [void](Invoke-PostgresTool $PgDumpPath $pgArgs $parts.Password) }
        else {
            $fingerprint = Open-DatabaseFingerprint $parts $PsqlPath
            try {
                [void](Invoke-PostgresTool $PgDumpPath ($pgArgs + @("--snapshot", $fingerprint.SnapshotId)) $parts.Password)
                Write-DatabaseFingerprint (Complete-DatabaseFingerprint $fingerprint) $fingerprintFile
            }
            finally { Close-DatabaseFingerprint $fingerprint }
        }
        if ($AllowLiveDataRoot) { Compress-LiveDataRoot $sourceRoot $dataArchive }
        else { [IO.Compression.ZipFile]::CreateFromDirectory($sourceRoot, $dataArchive, [IO.Compression.CompressionLevel]::Optimal, $false) }
        $databaseHash = Get-Sha256 $databaseDump
        $dataHash = Get-Sha256 $dataArchive
        Protect-RecoveryFile $databaseDump "$databaseDump.enc" $Key
        Protect-RecoveryFile $dataArchive "$dataArchive.enc" $Key
        Remove-Item -LiteralPath $databaseDump, $dataArchive -Force
        $fingerprintEntry = $null
        if (-not $SkipDatabaseFingerprint) {
            # Encrypted like the dump: it describes the size and shape of the whole business.
            $fingerprintHash = Get-Sha256 $fingerprintFile
            Protect-RecoveryFile $fingerprintFile "$fingerprintFile.enc" $Key
            Remove-Item -LiteralPath $fingerprintFile -Force
            $fingerprintEntry = [ordered]@{ archive = "database-fingerprint.jsonl.enc"; plaintextSha256 = $fingerprintHash; encryptedSha256 = Get-Sha256 "$fingerprintFile.enc" }
        }
        $manifest = [ordered]@{
            schemaVersion = 2
            backupId = "backup-$stamp"
            backupStartedAtUtc = $receipt.backupStartedAtUtc
            backupCompletedAtUtc = $null
            backupDurationSeconds = $null
            lastVerifiedRecoverablePointAtUtc = $LastVerifiedRecoverablePointAtUtc
            recoverablePointVerifiedAtUtc = $null
            recoverablePointEvidence = $RecoverablePointEvidence
            sourceCommit = $SourceCommit
            dataRootCapturedLive = [bool]$AllowLiveDataRoot
            database = [ordered]@{ archive = "database.dump.enc"; plaintextSha256 = $databaseHash; encryptedSha256 = Get-Sha256 "$databaseDump.enc" }
            dataRoot = [ordered]@{ archive = "data-root.zip.enc"; plaintextSha256 = $dataHash; encryptedSha256 = Get-Sha256 "$dataArchive.enc" }
            encryption = "AES-256-CBC-HMAC-SHA256; independent per-file keys"
        }
        if ($null -ne $fingerprintEntry) { $manifest.databaseFingerprint = $fingerprintEntry }
        Write-AuthenticatedManifest $manifest $stage $Key
        $verifiedArchive = Get-VerifiedRecoveryArchive $stage $Key
        Remove-VerifiedRecoveryArchive $verifiedArchive
        $verifiedArchive = $null
        # Measure archive creation and integrity validation; publication and retention follow.
        $completed = [DateTimeOffset]::UtcNow
        $receipt.backupCompletedAtUtc = $completed.ToString("o")
        $receipt.backupDurationSeconds = [Math]::Round(($completed - $started).TotalSeconds, 3)
        Set-VerifiedRecoverablePoint
        $manifest.backupCompletedAtUtc = $receipt.backupCompletedAtUtc
        $manifest.backupDurationSeconds = $receipt.backupDurationSeconds
        $manifest.recoverablePointVerifiedAtUtc = $receipt.recoverablePointVerifiedAtUtc
        Write-AuthenticatedManifest $manifest $stage $Key
        # Recheck the final signed bytes before publishing their evidence.
        $verifiedArchive = Get-VerifiedRecoveryArchive $stage $Key
        Move-Item -LiteralPath $stage -Destination $final
        Copy-BackupEvidence $verifiedArchive $final
        # A drill proves this backup first; until then the older ones may be the only good copies.
        if ($Mode -eq "Backup") { Remove-ExpiredBackups $final }
    }
    catch {
        if ($null -ne $stage -and (Test-Path -LiteralPath $stage)) { Remove-Item -LiteralPath $stage -Recurse -Force }
        throw
    }
    finally {
        Remove-VerifiedRecoveryArchive $verifiedArchive
        if ($null -eq $receipt.backupCompletedAtUtc) {
            $completed = [DateTimeOffset]::UtcNow
            $receipt.backupCompletedAtUtc = $completed.ToString("o")
            $receipt.backupDurationSeconds = [Math]::Round(($completed - $started).TotalSeconds, 3)
        }
    }
    return $final
}

function Assert-RestoredDatabase([string]$FingerprintPath, [System.Collections.IDictionary]$Parts) {
    if ([string]::IsNullOrEmpty($FingerprintPath)) {
        $receipt.databaseVerification = [ordered]@{ status = "not-recorded" }
        Write-Warning "This backup carries no database fingerprint, so the restored database was not compared with its source."
        return
    }
    $receipt.databaseVerification = [ordered]@{ status = "failed" }
    $comparison = Compare-DatabaseFingerprint (Read-DatabaseFingerprint $FingerprintPath) (Get-DatabaseFingerprint $Parts $PsqlPath)
    $verification = $receipt.databaseVerification
    $verification.tables = $comparison.Tables
    $verification.rows = $comparison.Rows
    $verification.schemaObjects = $comparison.Objects
    $verification.definitionsCompared = $comparison.DefinitionsCompared
    $verification.differences = $comparison.Differences.Count
    $verification.unexpectedObjects = $comparison.Unexpected.Count
    # A drill target must be clean. A real restore may run over a database that already held more;
    # pg_restore --clean leaves those objects in place, so say so without rejecting the recovery.
    $failures = @($comparison.Differences)
    if ($Mode -eq "Drill") { $failures += @($comparison.Unexpected | ForEach-Object { "$_ is not in the backup" }) }
    elseif ($comparison.Unexpected.Count -gt 0) {
        Write-Warning "The target database also holds $($comparison.Unexpected.Count) object(s) that are not in the backup: $(@($comparison.Unexpected | Select-Object -First 5) -join '; ')"
    }
    if ($failures.Count -gt 0) {
        $shown = @($failures | Select-Object -First 20) -join "; "
        throw "The restored database does not match the backup ($($failures.Count) difference(s)): $shown"
    }
    if (-not $comparison.DefinitionsCompared) {
        Write-Warning "The target runs another PostgreSQL major version, so schema definitions were checked for presence only."
    }
    $verification.status = "verified"
}

function Assert-RestoredLedgerAudit([string]$TargetConnection) {
    if ([string]::IsNullOrWhiteSpace($MeridianPath)) { return }
    $receipt.ledgerAudit = [ordered]@{ status = "could-not-check" }
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $executable = Resolve-FullPath $MeridianPath
    if ([IO.Path]::GetExtension($executable) -eq ".dll") {
        $psi.FileName = "dotnet"
        [void]$psi.ArgumentList.Add($executable)
    }
    else { $psi.FileName = $executable }
    [void]$psi.ArgumentList.Add("--verify-ledger-audit")
    # The child reads only this variable (and the ledger schema name), so it sees the restored copy.
    $psi.Environment["MERIDIAN_LEDGER_CONNECTION_STRING"] = $TargetConnection
    $process = [Diagnostics.Process]::Start($psi)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        # A Meridian build from before this command existed would start normally and never exit.
        if (-not $process.WaitForExit([TimeSpan]::FromMinutes($LedgerAuditTimeoutMinutes))) {
            $process.Kill($true)
            throw "The ledger audit check did not finish within $LedgerAuditTimeoutMinutes minutes."
        }
        $line = @($stdout.GetAwaiter().GetResult() -split "`r?`n" | Where-Object { $_.StartsWith("{") }) | Select-Object -Last 1
        [void]$stderr.GetAwaiter().GetResult()
        $result = if ($line) { ConvertFrom-Json $line -AsHashtable } else { @{} }
        if ($result.ContainsKey("status")) { $receipt.ledgerAudit = [ordered]@{ status = $result.status; chainedEvents = $result.chainedEvents } }
        # Exit code 0 without a recognized answer is not a pass.
        if ($process.ExitCode -ne 0 -or $receipt.ledgerAudit.status -cnotin @("verified", "not-started")) {
            throw "The ledger audit check on the restored database failed ($($receipt.ledgerAudit.status), exit code $($process.ExitCode)): $($result['detail'])"
        }
    }
    finally { $process.Dispose() }
}

function Invoke-Restore([string]$SelectedBackup, [string]$TargetConnection, [string]$TargetDataRoot, [byte[]]$Key) {
    $started = [DateTimeOffset]::UtcNow
    $receipt.restoreStartedAtUtc = $started.ToString("o")
    $verifiedArchive = $null
    try {
        if (-not $AllowDatabaseOverwrite) { throw "Restore requires -AllowDatabaseOverwrite and a dedicated recovery target database." }
        # Repeat full integrity validation immediately before using the archive at the target.
        $verifiedArchive = Get-VerifiedRecoveryArchive $SelectedBackup $Key
        $manifest = $verifiedArchive.manifest
        if ($Mode -eq "Drill") {
            if ($receipt.backupId -ne $manifest.backupId -or $receipt.manifestSha256 -ne $verifiedArchive.manifestSha256) {
                throw "Backup manifest changed after the drill established its recovery evidence."
            }
        }
        else { Copy-BackupEvidence $verifiedArchive $SelectedBackup }
        $targetRoot = Resolve-FullPath $TargetDataRoot
        if (Test-Path -LiteralPath $targetRoot) {
            # The array subexpression gives an empty directory a real Count under StrictMode.
            $existing = @(Get-ChildItem -LiteralPath $targetRoot -Force)
            if ($existing.Count -gt 0) {
                if (-not $AllowDataOverwrite) { throw "Restore data root is not empty: $targetRoot" }
                $quarantine = "$targetRoot.pre-restore-$([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ'))"
                Move-Item -LiteralPath $targetRoot -Destination $quarantine
            }
        }
        [IO.Directory]::CreateDirectory($targetRoot) | Out-Null
        [IO.Compression.ZipFile]::ExtractToDirectory($verifiedArchive.dataArchive, $targetRoot, $false)
        $parts = Get-ConnectionParts $TargetConnection
        $restoreArgs = (Get-PgArguments $parts) + @("--clean", "--if-exists", "--no-owner", "--no-privileges", $verifiedArchive.databaseDump)
        [void](Invoke-PostgresTool $PgRestorePath $restoreArgs $parts.Password)
        [void](Invoke-PostgresTool $PsqlPath ((Get-PgArguments $parts) + @("--tuples-only", "--command", "SELECT 1")) $parts.Password)
        Assert-RestoredDatabase $verifiedArchive.databaseFingerprint $parts
        Assert-RestoredLedgerAudit $TargetConnection
        return $manifest
    }
    finally {
        Remove-VerifiedRecoveryArchive $verifiedArchive
        $completed = [DateTimeOffset]::UtcNow
        $receipt.restoreCompletedAtUtc = $completed.ToString("o")
        $receipt.restoreDurationSeconds = [Math]::Round(($completed - $started).TotalSeconds, 3)
    }
}

function Publish-RecoveryReceiptSummary($Receipt, [string]$Root) {
    if (-not [IO.Directory]::Exists($Root)) { throw "The data root does not exist." }
    $summary = [ordered]@{}
    foreach ($field in @("schemaVersion", "mode", "status", "startedAtUtc", "completedAtUtc", "backupCompletedAtUtc",
            "restoreCompletedAtUtc", "objectiveStatus", "rpoStatus", "rtoStatus", "measuredRpoSeconds", "measuredRtoSeconds",
            "effectiveMaximumRpoSeconds", "effectiveMaximumRtoSeconds")) {
        $summary[$field] = $Receipt[$field]
    }
    $directory = Join-Path $Root "_recovery-receipts"
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    $name = "recovery-$($Receipt.mode.ToLowerInvariant())-$([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ'))-$([Guid]::NewGuid().ToString('N')).json"
    $destination = Join-Path $directory $name
    $temporary = "$destination.tmp"
    [IO.File]::WriteAllText($temporary, ($summary | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporary, $destination)
}

# Validate explicit and default receipt locations before creating any files or
# directories. DataRoot also covers Restore's default target when none is supplied.
if ([string]::IsNullOrWhiteSpace($ReceiptPath)) {
    $receiptDirectory = Resolve-FullPath $BackupRoot
    $receiptName = "recovery-$($Mode.ToLowerInvariant())-$([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ'))-$([Guid]::NewGuid().ToString('N'))-receipt.json"
    $ReceiptPath = Join-Path $receiptDirectory $receiptName
}
else { $ReceiptPath = Resolve-FullPath $ReceiptPath }
Assert-RecoveryReceiptLocation $ReceiptPath
if (Test-Path -LiteralPath $ReceiptPath) { throw "Recovery receipt already exists; choose a new -ReceiptPath: $ReceiptPath" }

# CryptoStream must not read the trailing HMAC tag as ciphertext.
Add-Type -TypeDefinition @"
using System;
using System.IO;
public sealed class MeridianRecoveryBoundedStream : Stream
{
    private readonly Stream inner; private long remaining;
    public MeridianRecoveryBoundedStream(Stream inner, long length) { this.inner = inner; remaining = length; }
    public override int Read(byte[] buffer, int offset, int count) { if (remaining <= 0) return 0; int read = inner.Read(buffer, offset, (int)Math.Min(count, remaining)); remaining -= read; return read; }
    public override int Read(Span<byte> buffer) { if (remaining <= 0) return 0; int read = inner.Read(buffer.Slice(0, (int)Math.Min(buffer.Length, remaining))); remaining -= read; return read; }
    protected override void Dispose(bool disposing) { base.Dispose(disposing); }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { } public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
"@

# Reserve the receipt before any backup or restore work. CreateNew also rejects a
# concurrent writer and existing symlinks without changing the earlier evidence.
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ReceiptPath)) | Out-Null
$receiptStream = [IO.File]::Open($ReceiptPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
$operationStarted = [DateTimeOffset]::UtcNow
$key = $null
$operationError = $null
$receipt = [ordered]@{
    schemaVersion = 2
    mode = $Mode
    sourceCommit = $null
    drillSourceCommit = $SourceCommit
    manifestAuthenticated = $false
    manifestSha256 = $null
    startedAtUtc = $operationStarted.ToString("o")
    completedAtUtc = $null
    status = "failed"
    objectiveStatus = "unproven"
    backupPath = $null
    backupId = $null
    backupStartedAtUtc = $null
    backupCompletedAtUtc = $null
    backupDurationSeconds = $null
    restoreStartedAtUtc = $null
    restoreCompletedAtUtc = $null
    restoreDurationSeconds = $null
    lastVerifiedRecoverablePointAtUtc = $null
    recoverablePointVerifiedAtUtc = $null
    recoverablePointEvidence = $null
    simulatedLossAtUtc = $null
    lossDeclaredAtUtc = $null
    reconciliationCompletedAtUtc = $null
    reconciliationEvidence = $null
    operatorAcceptedAtUtc = $null
    operatorAcceptedBy = $null
    operatorAcceptanceEvidence = $null
    maximumRpoSeconds = $MaximumRpoSeconds
    maximumRtoSeconds = $MaximumRtoSeconds
    measuredRpoSeconds = $null
    measuredRtoSeconds = $null
    objectiveErrors = @()
    restoreInPlace = [bool]$RestoreInPlace
    dataRootCapturedLive = $null
    databaseVerification = [ordered]@{ status = "not-run" }
    ledgerAudit = [ordered]@{ status = "not-run" }
}
try {
    if (-not $PSBoundParameters.ContainsKey('SourceCommit') -and
        [string]::IsNullOrWhiteSpace($SourceCommit) -and (Get-Command git -ErrorAction SilentlyContinue)) {
        $repositoryRoot = Resolve-FullPath (Join-Path $PSScriptRoot "../../..")
        $gitCommit = & git -C $repositoryRoot rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0) { $SourceCommit = [string]$gitCommit }
    }
    $receipt.drillSourceCommit = $SourceCommit
    if (-not (Test-RecoveryCommit $SourceCommit)) {
        throw "SourceCommit must be a full 40- or 64-character hexadecimal commit identifier."
    }
    # Target refusals run before any backup, archive or PostgreSQL work, and leave a failed receipt.
    Assert-RestoreTargets
    if (-not [string]::IsNullOrWhiteSpace($MeridianPath) -and -not (Test-Path -LiteralPath $MeridianPath -PathType Leaf)) {
        throw "MeridianPath does not exist: $MeridianPath"
    }
    # Key validation belongs inside the receipt lifecycle, so rejected keys leave a failure receipt.
    $key = Get-RecoveryKey
    switch ($Mode) {
        "Backup" {
            if (-not [string]::IsNullOrWhiteSpace($BackupPath)) { throw "Backup mode does not accept -BackupPath." }
            [void](Invoke-Backup $ConnectionString $DataRoot $key)
        }
        "Restore" {
            if ([string]::IsNullOrWhiteSpace($BackupPath)) { throw "Restore mode requires -BackupPath." }
            if (-not [string]::IsNullOrWhiteSpace($LastVerifiedRecoverablePointAtUtc) -or
                -not [string]::IsNullOrWhiteSpace($RecoverablePointEvidence)) {
                throw "Recoverable-point assertions must be recorded when the backup is created."
            }
            $receipt.backupPath = Resolve-FullPath $BackupPath
            # Assert-RestoreTargets allows an omitted target only with -RestoreInPlace.
            $targetConnection = if ($RestoreInPlace) { $ConnectionString } else { $RestoreConnectionString }
            $targetData = if ($RestoreInPlace) { $DataRoot } else { $RestoreDataRoot }
            [void](Invoke-Restore $BackupPath $targetConnection $targetData $key)
        }
        "Drill" {
            if ([string]::IsNullOrWhiteSpace($BackupPath)) {
                $selectedBackup = Invoke-Backup $ConnectionString $DataRoot $key
            }
            else {
                if (-not [string]::IsNullOrWhiteSpace($LastVerifiedRecoverablePointAtUtc) -or
                    -not [string]::IsNullOrWhiteSpace($RecoverablePointEvidence)) {
                    throw "A retained backup's recoverable-point assertion must come from its original manifest."
                }
                $selectedBackup = Resolve-FullPath $BackupPath
                $receipt.backupPath = $selectedBackup
            }
            $verifiedArchive = $null
            try {
                # Confirm both archives and the checkpoint assertion before establishing simulated loss.
                $verifiedArchive = Get-VerifiedRecoveryArchive $selectedBackup $key
                Copy-BackupEvidence $verifiedArchive $selectedBackup
                Set-VerifiedRecoverablePoint
            }
            finally {
                Remove-VerifiedRecoveryArchive $verifiedArchive
            }
            # A controlled drill marks the boundary without deleting the source recovery unit.
            $receipt.simulatedLossAtUtc = [DateTimeOffset]::UtcNow.ToString("o")
            $receipt.lossDeclaredAtUtc = [DateTimeOffset]::UtcNow.ToString("o")
            [void](Invoke-Restore $selectedBackup $RestoreConnectionString $RestoreDataRoot $key)
            if ($receipt.databaseVerification.status -eq "verified") {
                try { Write-RestoreProof $selectedBackup }
                catch {
                    # A retained backup may sit on read-only media. Retention must not run without the proof.
                    if ([string]::IsNullOrWhiteSpace($BackupPath)) { throw }
                    Write-Warning "The backup was proven restorable, but that could not be recorded beside it: $($_.Exception.Message)"
                }
            }
            if ([string]::IsNullOrWhiteSpace($BackupPath)) { Remove-ExpiredBackups $selectedBackup }
        }
    }
    $receipt.status = "passed"
}
catch {
    $operationError = $_.Exception
    $receipt.error = $operationError.Message
}
finally {
    if ($null -ne $key) { [Array]::Clear($key, 0, $key.Length) }
    try {
        $receipt.completedAtUtc = [DateTimeOffset]::UtcNow.ToString("o")
        $objective = Get-RecoveryObjectiveEvidence -Receipt $receipt
        foreach ($field in @("objectiveStatus", "measuredRpoSeconds", "measuredRtoSeconds", "objectiveErrors",
                "rpoStatus", "rtoStatus", "effectiveMaximumRpoSeconds", "effectiveMaximumRtoSeconds")) {
            $receipt[$field] = $objective[$field]
        }
        $receiptBytes = [Text.Encoding]::UTF8.GetBytes(($receipt | ConvertTo-Json -Depth 8))
        $receiptStream.Write($receiptBytes, 0, $receiptBytes.Length)
        $receiptStream.Flush($true)
    }
    finally { $receiptStream.Dispose() }
}

# The full receipt is already saved, so a failed copy is only a warning and never changes the outcome.
if ($PublishReceiptSummary) {
    try { Publish-RecoveryReceiptSummary -Receipt $receipt -Root (Resolve-FullPath $DataRoot) }
    catch { Write-Warning "[recovery] The receipt summary could not be written for the workstation: $($_.Exception.Message)" }
}

if ($null -ne $operationError) { throw $operationError }
if (($null -ne $receipt.measuredRpoSeconds -and $receipt.measuredRpoSeconds -gt $receipt.effectiveMaximumRpoSeconds) -or
    ($null -ne $receipt.measuredRtoSeconds -and $receipt.measuredRtoSeconds -gt $receipt.effectiveMaximumRtoSeconds)) {
    throw "Recovery objective budget breached. Recoverable-point age: $($receipt.measuredRpoSeconds) seconds; loss-to-acceptance: $($receipt.measuredRtoSeconds) seconds. Receipt: $ReceiptPath"
}
Write-Host "[recovery] $Mode archive operations passed; recovery objective $($receipt.objectiveStatus). Receipt: $ReceiptPath"
