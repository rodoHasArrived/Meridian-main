using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using Meridian.Storage.Lifecycle;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Maintenance;

/// <summary>One disposal path for scheduled maintenance and the host's JSONL writer.</summary>
internal sealed partial class MarketDataRetentionSweep
{
    private const int MaxPreservedLogLines = 200;
    private readonly StorageOptions _storageOptions;
    private readonly MarketDataDispositionAssessor _assessor;
    private readonly ILogger _logger;
    private readonly MarketDataDispositionReceiptLog _receipts;
    private readonly RootedPathGuard _paths;

    internal MarketDataRetentionSweep(StorageOptions options, MarketDataDispositionAssessor assessor, ILogger logger)
    {
        if (!ReferenceEquals(options, assessor.Options))
            throw new ArgumentException("Retention must assess the same storage configuration it enforces.", nameof(assessor));
        _storageOptions = options;
        _assessor = assessor;
        _logger = logger;
        _paths = new RootedPathGuard(options.RootPath);
        _receipts = new MarketDataDispositionReceiptLog(options.RootPath);
    }

    internal async Task RunWriterAsync(CancellationToken ct)
    {
        if (_storageOptions.RetentionDays is { } days)
        {
            var result = await RunAgeAsync(days, new MaintenanceTaskOptions(), new MaintenanceExecution(), ct).ConfigureAwait(false);
            if (!result.Success)
                return;
            if (result.FilesProcessed > 0 || result.FilesSkipped > 0)
                _logger.LogInformation("Automatic market-data retention: {Summary}", result.Summary);
        }

        if (_storageOptions.MaxTotalBytes is not { } budget || budget < 0)
            return;

        if (!Directory.Exists(_paths.RootPath))
            return;

        // One batch per tick. Count held partitions and sidecars but never subtract a busy file.
        // A late skip leaves pressure for a fresh pass rather than extending a stale plan.
        using var sweep = await AcquireSweepAsync(ct).ConfigureAwait(false);
        var files = _assessor.EnumerateMarketDataFiles()
            .Select(file => (File: file, Stamp: MarketDataDispositionAssessor.FileFingerprint(file), Bytes: RetainedBytes(file)))
            .OrderBy(entry => entry.File.LastWriteTimeUtc).ToList();
        var total = files.Sum(entry => entry.Bytes);
        if (total <= budget)
            return;

        var policy = new MarketDataRetentionPolicyBasis(0, MarketDataRetentionPolicyAuthority.HostConfiguration,
            $"The host JSONL writer exceeded its {budget} byte limit. No age threshold applies.")
        { MaxTotalBytes = budget };
        var basis = await _assessor.CaptureBasisAsync(ct).ConfigureAwait(false);
        var eligible = new List<(FileInfo File, MarketDataDispositionItem Item)>();
        var preserved = 0;
        var remaining = total;
        foreach (var (file, stamp, bytes) in files)
        {
            ct.ThrowIfCancellationRequested();
            if (remaining <= budget)
                break;

            var item = _assessor.Assess(file, basis);
            if (item.FileFingerprint != stamp || !file.Exists || RetainedBytes(file) != bytes)
                return; // The footprint or the oldest-first order may have changed.

            if (item.Decision != MarketDataDispositionDecision.Eligible
                || file.FullName.Contains("critical", StringComparison.OrdinalIgnoreCase) || !CanLock(file.FullName))
            {
                preserved++;
                continue;
            }

            eligible.Add((file, item));
            remaining -= bytes;
        }

        if (eligible.Count != 0)
        {
            var result = await ExecuteAsync(eligible, preserved, basis, policy, new MaintenanceExecution(), ct).ConfigureAwait(false);
            _logger.LogInformation("Automatic market-data byte budget {Budget}: {Summary}", budget, result.Summary);
        }
        else
        {
            _logger.LogWarning("No eligible partitions to reduce {Bytes} bytes to the market-data budget of {Budget}", total, budget);
        }
    }

    // The writer timer and the maintenance scheduler may live in different processes. Serialize
    // inventory through outcome so neither can use the other's stale footprint or lose a receipt.
    private Task<FileStream> AcquireSweepAsync(CancellationToken ct) =>
        ArchiveAppendLock.AcquireLockFileAsync(_paths.ResolvePath(".market-data-retention.lock"),
            FileShare.None, TimeSpan.FromSeconds(5), ct);

    private FileStream? TryLock(string path)
    {
        _paths.EnsurePath(path);
        var archive = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        _paths.EnsurePath(archive ? ArchiveAppendLock.PathFor(path) : JsonlWriterLock.PathFor(path));
        return (archive
            ? ArchiveAppendLock.TryAcquire(path, out var lease)
            : JsonlWriterLock.TryAcquireExclusive(path, out lease)) ? lease : null;
    }

    private bool CanLock(string path)
    {
        using var lease = TryLock(path);
        return lease is not null;
    }

    private long RetainedBytes(FileInfo file)
    {
        var sidecar = new FileInfo(file.FullName + ".sha256");
        _paths.EnsurePath(sidecar.FullName);
        return (file.Exists ? file.Length : 0) + (sidecar.Exists ? sidecar.Length : 0);
    }

    internal async Task<MaintenanceResult> RunAgeAsync(
        int retentionDays,
        MaintenanceTaskOptions options,
        MaintenanceExecution execution,
        CancellationToken ct)
    {
        if (retentionDays < 1)
            throw new ArgumentOutOfRangeException(nameof(retentionDays));
        if (!Directory.Exists(_paths.RootPath))
            return new MaintenanceResult { Success = false, Summary = "The market-data root is unavailable." };
        using var sweep = options.DryRun
            ? null : await AcquireSweepAsync(ct).ConfigureAwait(false);
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        var policy = ResolveRetentionPolicyBasis(options, retentionDays);
        if (!policy.IsHostAttested)
            execution.LogMessages.Add($"Retention period: {policy.Explanation}");

        var candidates = _assessor.EnumerateExpiredMarketDataFiles(cutoff)
            .Where(file => !(options.SkipCriticalData && file.FullName.Contains("critical", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (candidates.Count == 0)
            return new MaintenanceResult { Success = true, Summary = "No expired market-data files." };

        // An obstructed lifecycle directory also makes dependency coverage incomplete.
        // Report the failed intent path before that conservative assessment hides the fault.
        if (!options.DryRun && File.Exists(Path.GetDirectoryName(_receipts.LogPath)))
            return IntentFailure(new IOException("The lifecycle directory is a file."), candidates.Count, execution);

        var basis = await _assessor.CaptureBasisAsync(ct).ConfigureAwait(false);
        var assessed = candidates.Select(file => (File: file, Item: _assessor.Assess(file, basis)))
            .Where(entry => entry.Item.LastWriteUtc < cutoff).ToList();
        // Sizes are captured now: a deleted FileInfo can no longer report its length.
        var bytesScanned = assessed.Sum(static entry => entry.Item.SizeBytes);
        var preserved = assessed.Where(static entry => entry.Item.Decision != MarketDataDispositionDecision.Eligible).ToList();
        var eligible = assessed.Where(static entry => entry.Item.Decision == MarketDataDispositionDecision.Eligible).ToList();
        var busy = options.DryRun ? 0 : eligible.RemoveAll(entry => !CanLock(entry.File.FullName));
        if (busy > 0)
            execution.LogMessages.Add($"Preserved {busy} files because the writer lock was unavailable.");
        var preservedCount = preserved.Count + busy;

        foreach (var (_, item) in preserved.Take(MaxPreservedLogLines))
        {
            var references = item.BlockingReferences.Count > 0 ? $" [{string.Join(", ", item.BlockingReferences)}]" : string.Empty;
            execution.LogMessages.Add($"Preserved {item.RelativePath}: {item.Decision}{references}. {item.Explanation}");
        }

        if (preserved.Count > 0)
        {
            var byDecision = preserved
                .GroupBy(static entry => entry.Item.Decision)
                .OrderBy(static group => group.Key)
                .Select(static group => $"{group.Key}={group.Count()}");
            execution.LogMessages.Add($"Preserved {preserved.Count} expired file(s): {string.Join(", ", byDecision)}" +
                (preserved.Count > MaxPreservedLogLines ? $" (first {MaxPreservedLogLines} listed)." : "."));
        }

        if (options.DryRun)
        {
            foreach (var (file, _) in eligible)
                execution.LogMessages.Add($"[DRY RUN] Would delete: {file.FullName}");

            var wouldRecover = eligible.Sum(static entry => entry.Item.SizeBytes);
            return new MaintenanceResult
            {
                Success = true,
                Summary = $"Retention enforcement (dry run): would delete {eligible.Count} files older than {retentionDays} days ({wouldRecover / 1024.0 / 1024.0:F2} MB); preserved {preserved.Count}",
                TotalFiles = candidates.Count,
                FilesProcessed = eligible.Count,
                FilesSkipped = preservedCount,
                FilesFailed = 0,
                TotalBytesScanned = bytesScanned,
                BytesSaved = wouldRecover,
                IssuesFound = 0,
                IssuesResolved = 0
            };
        }

        if (eligible.Count == 0)
        {
            return new MaintenanceResult
            {
                Success = true,
                Summary = $"Retention enforcement: deleted 0 files older than {retentionDays} days; preserved {preservedCount}",
                TotalFiles = candidates.Count,
                FilesSkipped = preservedCount
            };
        }

        return await ExecuteAsync(eligible, preservedCount, basis, policy, execution, ct).ConfigureAwait(false);
    }

    private MaintenanceResult IntentFailure(Exception ex, int candidateCount, MaintenanceExecution execution,
        string operation = "Retention enforcement")
    {
        _logger.LogError(ex, "{Operation} deleted nothing: the disposition intent receipt could not be retained", operation);
        execution.LogMessages.Add($"No files deleted: the disposition intent receipt could not be retained ({ex.Message}).");
        return new MaintenanceResult
        {
            Success = false,
            Summary = $"{operation} deleted nothing: the disposition intent receipt could not be retained",
            TotalFiles = candidateCount,
            FilesSkipped = candidateCount
        };
    }

    /// <summary>
    /// Orphan cleanup under the same guard as retention: a DELETED_ or _temp name and an age only
    /// nominate a file. Holds, retained dependents, dependency coverage and the market-data scope
    /// decide, and every deletion is bound to an intent receipt and revalidated first.
    /// </summary>
    internal async Task<MaintenanceResult> RunOrphansAsync(
        Services.OrphanReport report,
        MaintenanceTaskOptions options,
        MaintenanceExecution execution,
        CancellationToken ct)
    {
        var ageDays = Math.Max(1, options.OrphanAgeDays);
        if (report.OrphanedFiles.Count == 0)
            return new MaintenanceResult { Success = true, Summary = "Orphan cleanup: no orphan candidates." };
        if (!Directory.Exists(_paths.RootPath))
            return new MaintenanceResult { Success = false, Summary = "The market-data root is unavailable." };

        using var sweep = options.DryRun ? null : await AcquireSweepAsync(ct).ConfigureAwait(false);
        var cutoff = DateTime.UtcNow.AddDays(-ageDays);
        var basis = await _assessor.CaptureBasisAsync(ct).ConfigureAwait(false);
        var assessed = report.OrphanedFiles
            .Select(orphan => _assessor.AssessOrphan(orphan, basis, cutoff))
            .ToList();
        var recent = assessed.Count(static entry => !entry.MeetsAgeThreshold);
        var preserved = assessed.Where(static entry => entry.MeetsAgeThreshold && !entry.IsEligible).ToList();
        var eligible = assessed.Where(static entry => entry.IsEligible)
            .Select(entry => (File: new FileInfo(Path.Combine(_paths.RootPath, entry.Assessment.RelativePath)), Item: entry.Assessment))
            .ToList();
        var busy = options.DryRun ? 0 : eligible.RemoveAll(entry => !CanLock(entry.File.FullName));
        if (busy > 0)
            execution.LogMessages.Add($"Preserved {busy} orphan candidate(s) because the writer lock was unavailable.");

        foreach (var entry in preserved.Take(MaxPreservedLogLines))
        {
            var item = entry.Assessment;
            var references = item.BlockingReferences.Count > 0 ? $" [{string.Join(", ", item.BlockingReferences)}]" : string.Empty;
            execution.LogMessages.Add($"Preserved orphan candidate {item.RelativePath} ({entry.OrphanReason}): {item.Decision}{references}. {item.Explanation}");
        }

        var preservedCount = preserved.Count + recent + busy;
        if (options.DryRun || eligible.Count == 0)
        {
            if (options.DryRun)
            {
                foreach (var (file, _) in eligible)
                    execution.LogMessages.Add($"[DRY RUN] Would delete orphan: {file.FullName}");
            }

            return new MaintenanceResult
            {
                Success = true,
                Summary = $"Orphan cleanup{(options.DryRun ? " (dry run)" : string.Empty)}: " +
                          $"{(options.DryRun ? "would delete" : "deleted")} {(options.DryRun ? eligible.Count : 0)} files; preserved {preservedCount}",
                TotalFiles = report.OrphanedFiles.Count,
                FilesProcessed = options.DryRun ? eligible.Count : 0,
                FilesSkipped = preservedCount,
                TotalBytesScanned = report.TotalOrphanedBytes,
                BytesSaved = options.DryRun ? eligible.Sum(static entry => entry.Item.SizeBytes) : 0,
                IssuesFound = report.OrphanedFiles.Count,
                IssuesResolved = 0
            };
        }

        var policy = new MarketDataRetentionPolicyBasis(ageDays, MarketDataRetentionPolicyAuthority.OrphanCleanup,
            $"Orphan cleanup of DELETED_ or _temp market-data files not written for {ageDays} days. This is a quiet period, not a retention period.");
        var result = await ExecuteAsync(eligible, preservedCount, basis, policy, execution, ct, operation: "Orphan cleanup").ConfigureAwait(false);
        return new MaintenanceResult
        {
            Success = result.Success,
            Summary = result.Summary,
            TotalFiles = report.OrphanedFiles.Count,
            FilesProcessed = result.FilesProcessed,
            FilesSkipped = result.FilesSkipped,
            FilesFailed = result.FilesFailed,
            TotalBytesScanned = report.TotalOrphanedBytes,
            BytesSaved = result.BytesSaved,
            IssuesFound = report.OrphanedFiles.Count,
            IssuesResolved = result.FilesProcessed
        };
    }

    private async Task<MaintenanceResult> ExecuteAsync(
        IReadOnlyList<(FileInfo File, MarketDataDispositionItem Item)> eligible,
        int preservedCount,
        MarketDataDispositionBasis basis,
        MarketDataRetentionPolicyBasis policy,
        MaintenanceExecution execution,
        CancellationToken ct,
        MarketDataScopedRetention.Selection? scope = null,
        TimeProvider? clock = null,
        string operation = "Retention enforcement")
    {
        var candidateCount = eligible.Count + preservedCount;
        // Hash every file before anything is deleted, and retain that intent first: a disposal
        // without retained evidence of what was disposed of must not happen.
        var planned = new List<(FileInfo File, MarketDataDispositionItem Item, string Sha256)>(eligible.Count);
        var unhashable = new List<MarketDataDisposedFile>();
        foreach (var (file, item) in eligible)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                _paths.EnsurePath(file.FullName);
                await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                var sha = await Sha256Digest.ComputeAsync(stream, ct).ConfigureAwait(false);
                planned.Add((file, item, sha));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                unhashable.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, null, "Skipped", $"Content could not be hashed: {ex.Message}"));
            }
        }

        // Compression or external removal during a long hash can reduce pressure. Re-measure
        // before recording the intent and never expand this batch on the refreshed inventory.
        if (policy.MaxTotalBytes is { } limit)
        {
            var excess = _assessor.EnumerateMarketDataFiles().Sum(RetainedBytes) - limit;
            var needed = 0;
            while (needed < planned.Count && excess > 0)
                excess -= RetainedBytes(planned[needed++].File);
            preservedCount += planned.Count - needed;
            planned.RemoveRange(needed, planned.Count - needed);
            if (planned.Count == 0)
                return new MaintenanceResult
                {
                    Success = true,
                    TotalFiles = candidateCount,
                    FilesSkipped = candidateCount,
                    Summary = "No further byte-budget removals were planned after rechecking the footprint."
                };
        }

        // An authorized desktop selection cannot widen, change bytes or silently shrink
        // between preview and intent. No valid intent means no disposal.
        if (scope is not null && (planned.Count != scope.Candidates.Count
            || scope.Expires <= clock!.GetUtcNow()
            || !planned.Select(entry => entry.Sha256).SequenceEqual(
                scope.Candidates.Select(candidate => candidate.File.Sha256), StringComparer.OrdinalIgnoreCase)))
            return new MaintenanceResult { Success = false, Summary = "The scoped preview is stale." };

        var receiptId = Guid.NewGuid().ToString("N");
        try
        {
            _paths.EnsurePath(_receipts.LogPath);
            await _assessor.EnsureContinuityAsync(ct).ConfigureAwait(false);
            await using (var evidence = await MarketDataEvidenceLock.EnterAsync(_paths.RootPath, ct).ConfigureAwait(false))
                await MarketDataEvidenceContinuity.EnsureAsync(_storageOptions, ct).ConfigureAwait(false);
            await _receipts.AppendAsync(new MarketDataDispositionReceipt(
                MarketDataDispositionReceiptLog.SchemaVersion,
                receiptId,
                execution.ExecutionId,
                MarketDataDispositionReceiptLog.IntentPhase,
                DateTimeOffset.UtcNow,
                policy,
                basis.Fingerprint,
                basis.HoldRevision,
                basis.Coverage,
                preservedCount,
                planned.Select(static entry => new MarketDataDisposedFile(entry.Item.RelativePath, entry.Item.SizeBytes, entry.Sha256, "Planned", null)).ToArray(),
                "Files listed here are about to be deleted; each is revalidated immediately before deletion."), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
        {
            return IntentFailure(ex, candidateCount, execution, operation);
        }

        var outcomes = new List<MarketDataDisposedFile>(unhashable);
        var deleted = 0;
        var skipped = unhashable.Count;
        var failed = 0;
        long bytesRecovered = 0;
        var interrupted = false;
        string? warning = null;
        try
        {
            foreach (var (file, item, sha) in planned)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var reason = await TryDisposeAsync(file, item, sha, ct).ConfigureAwait(false);
                    if (reason is not null)
                    {
                        skipped++;
                        outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Skipped", reason));
                        execution.LogMessages.Add($"Preserved {item.RelativePath}: {reason}");
                        continue;
                    }
                    deleted++;
                    bytesRecovered += item.SizeBytes;
                    string? detail = null;
                    if (File.Exists(file.FullName + ".sha256"))
                    {
                        detail = "A checksum remains after removal. Inspect the partition before reusing this path.";
                        warning = detail;
                    }
                    outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Deleted", detail));
                    execution.LogMessages.Add($"Deleted market data: {file.FullName}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or InvalidDataException)
                {
                    failed++;
                    outcomes.Add(new MarketDataDisposedFile(item.RelativePath, item.SizeBytes, sha, "Failed", ex.Message));
                    execution.LogMessages.Add($"Failed to delete {file.FullName}: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            var attempted = outcomes.Select(static outcome => outcome.RelativePath).ToHashSet(StringComparer.Ordinal);
            outcomes.AddRange(planned
                .Where(entry => !attempted.Contains(entry.Item.RelativePath))
                .Select(static entry => new MarketDataDisposedFile(entry.Item.RelativePath, entry.Item.SizeBytes, entry.Sha256, "NotAttempted", "The run was cancelled before this file was reached.")));
            throw;
        }
        finally
        {
            try
            {
                _paths.EnsurePath(_receipts.LogPath);
                await _receipts.AppendAsync(new MarketDataDispositionReceipt(
                    MarketDataDispositionReceiptLog.SchemaVersion,
                    receiptId,
                    execution.ExecutionId,
                    MarketDataDispositionReceiptLog.OutcomePhase,
                    DateTimeOffset.UtcNow,
                    policy,
                    basis.Fingerprint,
                    basis.HoldRevision,
                    basis.Coverage,
                    preservedCount,
                    outcomes,
                    interrupted
                        ? "The run was cancelled; files marked NotAttempted were left in place."
                        : "Deleted files cannot be recovered from Meridian; only an independent backup can restore them."), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
            {
                failed++;
                warning = "The disposition outcome could not be retained. Reconcile the intent receipt with storage before proceeding.";
                _logger.LogError(ex, "The disposition outcome receipt {ReceiptId} could not be retained; the intent receipt remains", receiptId);
                execution.LogMessages.Add($"The disposition outcome receipt could not be retained ({ex.Message}); the intent receipt remains.");
            }
        }

        if (scope is not null)
        {
            scope.Result = new RetentionScopeResponse(null, receiptId, outcomes.Select(entry =>
                new RetentionScopeOutcome(entry.RelativePath, entry.Outcome,
                    entry.Outcome == "Failed" ? "Host cleanup failed. Inspect the retained receipt." : entry.Detail)).ToArray(), warning);
        }

        return new MaintenanceResult
        {
            Success = failed == 0,
            Summary = $"{operation}: deleted {deleted} files, recovered {bytesRecovered / 1024.0 / 1024.0:F2} MB; preserved {preservedCount + skipped}",
            TotalFiles = candidateCount,
            FilesProcessed = deleted,
            FilesSkipped = preservedCount + skipped,
            FilesFailed = failed,
            TotalBytesScanned = eligible.Sum(static entry => entry.Item.SizeBytes),
            BytesSaved = bytesRecovered,
            IssuesFound = failed,
            IssuesResolved = 0
        };
    }

    private async Task<string?> TryDisposeAsync(
        FileInfo file, MarketDataDispositionItem item, string sha, CancellationToken ct)
    {
        var path = file.FullName;
        using (var lease = TryLock(path))
        {
            if (lease is null)
                return "Could not obtain the exclusive writer lock.";

            var current = await _assessor.RevalidateAsync(file, ct).ConfigureAwait(false);
            if (current.Decision != MarketDataDispositionDecision.Eligible)
                return $"No longer eligible: {current.Decision}. {current.Explanation}";

            if (current.FileFingerprint != item.FileFingerprint || !file.Exists)
                return "The file changed after it was assessed.";

            // Timestamps and lengths can survive a replacement. Bind the final bytes to the intent.
            _paths.EnsurePath(path);
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                if (await Sha256Digest.ComputeAsync(stream, ct).ConfigureAwait(false) != sha)
                    return "Content differs from the retained intent.";
            }

            // Never wait for a reference owner's private gate under the shared lease. A publisher
            // that enters during the scan changes the revision and forces a fresh decision later.
            Guid revision;
            await using (var before = await MarketDataEvidenceLock.EnterAsync(_paths.RootPath, ct).ConfigureAwait(false))
                revision = MarketDataEvidenceLock.Revision(before);

            current = await _assessor.RevalidateAsync(file, ct).ConfigureAwait(false);
            await using var publication = await MarketDataEvidenceLock.EnterAsync(_paths.RootPath, ct).ConfigureAwait(false);
            if (MarketDataEvidenceLock.Revision(publication) != revision)
                return "A dependency or hold publisher entered during verification.";
            if (current.Decision != MarketDataDispositionDecision.Eligible)
                return $"No longer eligible: {current.Decision}. {current.Explanation}";
            _paths.EnsurePath(path);
            _paths.EnsurePath(path + ".sha256");
            if (MarketDataDispositionAssessor.FileFingerprint(file) != item.FileFingerprint)
                return "The file changed during verification.";

            ct.ThrowIfCancellationRequested();
            // A failed unlink must leave a retained partition with its original checksum.
            file.Delete();
            try
            {
                File.Delete(path + ".sha256");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Removed {Path} but could not remove its checksum", path);
            }
            await AtomicFileWriter.SyncDirectoryAsync(file.DirectoryName!, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
    }

    private MarketDataRetentionPolicyBasis ResolveRetentionPolicyBasis(MaintenanceTaskOptions options, int retentionDays)
    {
        if (options.OverrideRetentionDays.HasValue)
        {
            return new MarketDataRetentionPolicyBasis(retentionDays, MarketDataRetentionPolicyAuthority.MaintenanceScheduleOverride,
                $"{retentionDays} days from the maintenance schedule's retention override.");
        }

        if (_storageOptions.RetentionDays.HasValue)
        {
            return new MarketDataRetentionPolicyBasis(retentionDays, MarketDataRetentionPolicyAuthority.HostConfiguration,
                $"{retentionDays} days from the host's configured storage retention.");
        }

        return new MarketDataRetentionPolicyBasis(retentionDays, MarketDataRetentionPolicyAuthority.ImplicitDefault,
            $"{retentionDays} days is the maintenance sweep's built-in fallback; no retention period is configured on the host.");
    }
}
