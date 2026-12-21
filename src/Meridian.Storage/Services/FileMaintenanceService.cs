using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Core.Logging;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Serilog;

namespace Meridian.Storage.Services;

/// <summary>
/// Service for file health monitoring, self-healing, and maintenance operations.
/// </summary>
public sealed partial class FileMaintenanceService : IFileMaintenanceService
{
    private readonly ILogger _log = LoggingSetup.ForContext<FileMaintenanceService>();
    private readonly StorageOptions _options;
    private readonly RootedPathGuard _paths;
    private readonly ResearchWorkingSetSealedPartitions _seals;
    private readonly ISourceRegistry? _sourceRegistry;
    private static readonly string[] DataExtensions = { ".jsonl", ".jsonl.gz", ".jsonl.zst", ".jsonl.lz4", ".jsonl.br", ".parquet" };

    public FileMaintenanceService(StorageOptions options, ISourceRegistry? sourceRegistry = null)
    {
        _options = options;
        _paths = new RootedPathGuard(options.RootPath);
        _seals = new ResearchWorkingSetSealedPartitions(options);
        _sourceRegistry = sourceRegistry;
    }

    // Take after all writer leases and keep through publication and retirement. Sealing uses
    // this same root lease from selection through manifest publication.
    private async Task<FileStream> EnterUnsealedAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        var lease = await MarketDataEvidenceLock.EnterAsync(_paths.RootPath, ct).ConfigureAwait(false);
        try
        {
            var snapshot = await _seals.ReadFreshAsync(ct).ConfigureAwait(false);
            foreach (var path in paths)
            {
                _paths.EnsurePath(path);
                EnsureUnsealed(snapshot, path);
            }
            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void EnsureUnsealed(ResearchWorkingSetSealedPartitionSnapshot snapshot, string path)
    {
        if (!snapshot.IsComplete)
            throw new InvalidDataException("Cannot establish research seals because working-set evidence is incomplete.");
        var relative = Path.GetRelativePath(_paths.RootPath, path).Replace('\\', '/');
        if (snapshot.SealedBy.TryGetValue(relative, out var ids))
            throw new IOException($"Partition '{relative}' is sealed by active research working set(s) {string.Join(", ", ids)}.");
    }

    public async Task<HealthReport> RunHealthCheckAsync(HealthCheckOptions options, CancellationToken ct = default)
    {
        var startTime = DateTime.UtcNow;
        var issues = new ConcurrentBag<HealthIssue>();
        var statistics = new HealthStatistics();

        var paths = options.Paths?.Length > 0 && options.Paths[0] != "*"
            ? options.Paths
            : new[] { _options.RootPath };

        var allFiles = new List<FileInfo>();
        foreach (var path in paths)
        {
            if (!Directory.Exists(path))
                continue;

            var files = MarketDataMaintenanceFiles.Enumerate(_options, path)
                .Where(f => DataExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                .Select(f => new FileInfo(f))
                .ToList();

            allFiles.AddRange(files);
        }

        statistics.TotalFiles = allFiles.Count;
        statistics.TotalBytes = allFiles.Sum(f => f.Length);

        if (allFiles.Count > 0)
        {
            statistics.OldestFile = allFiles.Min(f => f.LastWriteTimeUtc);
            statistics.NewestFile = allFiles.Max(f => f.LastWriteTimeUtc);
        }

        // Run health checks in parallel
        var semaphore = new SemaphoreSlim(options.ParallelChecks);
        var tasks = allFiles.Select(async file =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                await CheckFileHealthAsync(file, options, issues, ct);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        // Check for orphaned files if registry available
        if (options.CheckManifestConsistency && _sourceRegistry != null)
        {
            CheckOrphanedFiles(allFiles, issues);
        }

        // Calculate statistics
        statistics.HealthyFiles = allFiles.Count - issues.Count(i => i.Severity == IssueSeverity.Critical || i.Severity == IssueSeverity.Warning);
        statistics.WarningFiles = issues.Count(i => i.Severity == IssueSeverity.Warning);
        statistics.CorruptedFiles = issues.Count(i => i.Severity == IssueSeverity.Critical && i.Type == IssueType.ChecksumMismatch);
        statistics.OrphanedFiles = issues.Count(i => i.Type == IssueType.OrphanedFile);

        // Calculate compression ratio and fragmentation
        var compressedFiles = allFiles.Where(f => f.Extension != ".jsonl").ToList();
        if (compressedFiles.Count > 0)
        {
            // Estimate compression ratio (actual would require decompressing)
            statistics.CompressionRatio = 5.0f; // Default estimate
        }

        // Fragmentation: small files percentage
        var smallFiles = allFiles.Count(f => f.Length < 1024 * 1024); // < 1MB
        statistics.FragmentationPct = allFiles.Count > 0
            ? (double)smallFiles / allFiles.Count * 100
            : 0;

        return new HealthReport(
            ReportId: Guid.NewGuid().ToString(),
            GeneratedAt: DateTime.UtcNow,
            ScanDurationMs: (long)(DateTime.UtcNow - startTime).TotalMilliseconds,
            Summary: new HealthSummary(
                statistics.TotalFiles,
                statistics.TotalBytes,
                statistics.HealthyFiles,
                statistics.WarningFiles,
                statistics.CorruptedFiles,
                statistics.OrphanedFiles
            ),
            Issues: issues.OrderByDescending(i => i.Severity).ToList(),
            Statistics: statistics
        );
    }

    public async Task<RepairResult> RepairAsync(RepairOptions options, CancellationToken ct = default)
    {
        var filesRepaired = 0;
        var filesChanged = 0;
        var errors = new List<string>();
        var recoveryCopies = new List<string>();

        // First run health check to identify issues
        var healthCheck = await RunHealthCheckAsync(new HealthCheckOptions
        {
            ValidateChecksums = true,
            CheckSequenceContinuity = true,
            IdentifyCorruption = true,
            ParallelChecks = 4
        }, ct);

        // A file can have several issues. Back it up and mutate it only once, and include
        // issues requiring manual recovery so they cannot disappear from the result.
        var issueGroups = healthCheck.Issues
            .Where(i => i.Severity >= IssueSeverity.Warning && MatchesScope(i, options))
            .GroupBy(i => i.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();

        if (options.Strategy is not (RepairStrategy.TruncateCorrupted or RepairStrategy.RecompressOptimal))
        {
            return new RepairResult(issueGroups.Count, 0,
                [$"Repair strategy {options.Strategy} is unsupported by file repair. Use storage search for index rebuilding, defragmentation for merging, or an explicit restore/re-ingest workflow."],
                options.DryRun, null);
        }

        if (options.DryRun)
        {
            return new RepairResult(
                FilesProcessed: issueGroups.Count,
                FilesRepaired: 0,
                Errors: new List<string>(),
                DryRun: true,
                PlannedActions: issueGroups.Select(group => $"{options.Strategy}: {group.Key}").ToList()
            );
        }

        if (!await CreateRequiredBackupsAsync(issueGroups.Select(group => group.Key),
                options.BackupBeforeRepair, options.BackupPath, "repair", recoveryCopies, errors, ct))
            return new RepairResult(issueGroups.Count, 0, errors, false, null) { RecoveryCopies = recoveryCopies };

        foreach (var group in issueGroups)
        {
            ct.ThrowIfCancellationRequested();

            if (group.Any(issue => !issue.AutoRepairable))
            {
                errors.Add($"Unresolved issues for {group.Key} require manual recovery: {string.Join(", ", group.Select(issue => issue.Type))}.");
                continue;
            }

            try
            {
                if (options.Strategy == RepairStrategy.RecompressOptimal)
                {
                    // Changing encoding cannot correct damaged data or establish which bytes were
                    // authoritative before a checksum mismatch. Re-encoding would publish the damaged
                    // bytes under a fresh archive checksum and delete the source and its retained
                    // checksum, after which the same damage reads as healthy. Leave the file as found.
                    errors.Add($"Unresolved issues for {group.Key}: recompression cannot repair {string.Join(", ", group.Select(issue => issue.Type))}; the file was left unchanged. Restore or repair its evidence, then compress the healthy file.");
                    continue;
                }

                var repaired = options.Strategy switch
                {
                    RepairStrategy.TruncateCorrupted => await TruncateCorruptedAsync(group.Key, recoveryCopies, ct),
                    _ => false
                };

                if (!repaired)
                {
                    errors.Add($"Unresolved issues for {group.Key}: {options.Strategy} made no repair.");
                    continue;
                }
                filesChanged++;

                var remaining = new ConcurrentBag<HealthIssue>();
                await CheckFileHealthAsync(new FileInfo(group.Key), new HealthCheckOptions(), remaining, ct);
                if (remaining.Any(issue => issue.Severity >= IssueSeverity.Warning))
                {
                    errors.Add($"Unresolved issues after repairing {group.Key}: {string.Join(", ", remaining.Select(issue => issue.Type))}.");
                    continue;
                }

                filesRepaired++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"Repair failed for {group.Key}: {ex.Message}");
            }
        }

        return new RepairResult(
            FilesProcessed: issueGroups.Count,
            FilesRepaired: filesRepaired,
            Errors: errors,
            DryRun: false,
            PlannedActions: null
        )
        { RecoveryCopies = recoveryCopies, FilesChanged = filesChanged };
    }

    public async Task<DefragResult> DefragmentAsync(DefragOptions options, CancellationToken ct = default)
    {
        var startTime = DateTime.UtcNow;
        var filesProcessed = 0;
        var filesCreated = 0;
        var filesDeleted = 0;
        var mergeGroupsAttempted = 0;
        var mergeGroupsSucceeded = 0;
        var errors = new List<string>();
        long bytesBefore = 0;
        long bytesAfter = 0;

        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxFileAge < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFileAge must not be negative.");
        if (options.MaxFilesPerMerge < 2)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFilesPerMerge must be at least two.");
        var now = DateTimeOffset.UtcNow;
        var cutoffDate = now.UtcDateTime - options.MaxFileAge;
        var policy = new JsonlStoragePolicy(_options);

        // Find small files eligible for merging. Only plain .jsonl files qualify: merging is a
        // text concatenation, and running it over compressed (.gz/.zst/.lz4) or parquet files
        // corrupted their bytes irreversibly before the originals were deleted.
        var allSmallDataFiles = MarketDataMaintenanceFiles.Enumerate(_options, _options.RootPath)
            .Where(f => DataExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .Select(f => new FileInfo(f))
            .Where(f => f.Length < options.MinFileSizeBytes && f.LastWriteTimeUtc < cutoffDate)
            .ToList();

        var smallFiles = allSmallDataFiles
            .Where(f => f.FullName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            // An old filesystem timestamp cannot prove that an event-time partition is closed.
            // Unknown/nonpartitioned paths stay untouched rather than guessing their identity.
            .Where(f => policy.TryParsePath(f.FullName) is { Date: { } start } &&
                        DefragPartitionEnd(start) is { } end && end <= now)
            .OrderBy(f => f.DirectoryName)
            .ThenBy(f => f.Name)
            .ToList();

        var excludedCount = allSmallDataFiles.Count - smallFiles.Count;
        if (excludedCount > 0)
        {
            _log.Information(
                "Defragmentation skipped {ExcludedCount} small compressed/binary files; only plain .jsonl files are merged",
                excludedCount);
        }

        // A directory can hold unrelated symbols, types, providers and event-time periods
        // (especially under Flat). Merge only fragments of the exact same partition.
        var groups = smallFiles
            .GroupBy(f => (f.DirectoryName, Metadata: policy.TryParsePath(f.FullName)))
            .Where(g => g.Count() >= 2);

        if (options.DryRun)
        {
            // Report the would-merge plan without touching the filesystem. The previous scheduler
            // wiring mapped DryRun onto PreserveOriginals, so a "dry run" still wrote real
            // merged_* files that duplicated events on replay.
            long plannedBytes = 0;
            var plannedFiles = 0;
            var plannedGroups = 0;
            var seals = await _seals.ReadFreshAsync(ct).ConfigureAwait(false);
            foreach (var group in groups)
            {
                var candidates = group.Take(options.MaxFilesPerMerge).ToList();
                try
                {
                    foreach (var file in candidates)
                        EnsureUnsealed(seals, file.FullName);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    errors.Add(ex.Message);
                    continue;
                }
                plannedFiles += candidates.Count;
                plannedBytes += candidates.Sum(f => f.Length);
                plannedGroups++;
            }

            _log.Information(
                "Defragmentation dry run: {PlannedFiles} files ({PlannedBytes} bytes) would be merged; no files were written or deleted",
                plannedFiles, plannedBytes);

            return new DefragResult(
                FilesProcessed: plannedFiles,
                FilesCreated: 0,
                BytesBefore: plannedBytes,
                BytesAfter: plannedBytes,
                CompressionImprovement: 0,
                Duration: DateTime.UtcNow - startTime,
                MergeGroupsAttempted: plannedGroups,
                MergeGroupsSucceeded: 0,
                FilesDeleted: 0,
                Errors: errors
            );
        }

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            var filesToMerge = group.Take(options.MaxFilesPerMerge).ToList();
            bytesBefore += filesToMerge.Sum(f => f.Length);
            filesProcessed += filesToMerge.Count;
            mergeGroupsAttempted++;
            var groupErrorCount = errors.Count;

            var leases = new List<IDisposable>();
            try
            {
                // Hold both writer fences until every source has been retired. Checking once
                // without holding the leases leaves a check/open/delete race with appenders.
                foreach (var file in filesToMerge)
                {
                    if (!JsonlWriteFence.TryEnterExclusive(file.FullName, out var fence))
                        throw new IOException($"Refusing to merge a file that is open for writing: {file.FullName}");
                    leases.Add(fence);
                    if (!JsonlWriterLock.TryAcquireExclusive(file.FullName, out var writerLock))
                        throw new IOException($"Refusing to merge a file another process has open for writing: {file.FullName}");
                    leases.Add(writerLock!);
                    RequireUnchangedSource(file.FullName, (file.Length, file.LastWriteTimeUtc));
                }
                await using var evidence = await EnterUnsealedAsync(filesToMerge.Select(file => file.FullName), ct).ConfigureAwait(false);
                var mergedPath = await MergeFilesAsync(filesToMerge, options, ct);
                if (!string.IsNullOrEmpty(mergedPath))
                {
                    var mergedInfo = new FileInfo(mergedPath);
                    bytesAfter += mergedInfo.Length;
                    filesCreated++;

                    if (!options.PreserveOriginals)
                    {
                        foreach (var file in filesToMerge)
                        {
                            var sourceLength = file.Length;
                            try
                            {
                                file.Delete();
                                filesDeleted++;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // A source file survived the merge. It must be surfaced: on replay the
                                // merged file and the undeleted original both contribute the same
                                // events, producing duplicates. Log it rather than swallowing it.
                                errors.Add($"Failed to delete merged-source file '{file.FullName}': {ex.Message}");
                                bytesAfter += sourceLength;
                                _log.Warning(
                                    ex,
                                    "Failed to delete merged-source file {FilePath} after defragmentation; duplicate events may appear on replay",
                                    file.FullName);
                            }
                        }
                    }
                    else
                    {
                        bytesAfter += filesToMerge.Sum(file => file.Length);
                    }

                    if (errors.Count == groupErrorCount)
                        mergeGroupsSucceeded++;
                }
                else
                {
                    errors.Add($"Defragmentation produced no merged file for a group of {filesToMerge.Count} files.");
                    bytesAfter += filesToMerge.Sum(file => file.Length);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Skip this group on error, but record why rather than dropping it silently.
                errors.Add($"Defragmentation failed for a group of {filesToMerge.Count} files: {ex.Message}");
                _log.Warning(ex, "Defragmentation failed for a file group of {FileCount} files; skipping the group", filesToMerge.Count);
                bytesAfter += filesToMerge.Sum(f => f.Length);
            }
            finally
            {
                for (var i = leases.Count - 1; i >= 0; i--)
                    leases[i].Dispose();
            }
        }

        return new DefragResult(
            FilesProcessed: filesProcessed,
            FilesCreated: filesCreated,
            BytesBefore: bytesBefore,
            BytesAfter: bytesAfter,
            CompressionImprovement: bytesBefore > 0 ? (double)(bytesBefore - bytesAfter) / bytesBefore * 100 : 0,
            Duration: DateTime.UtcNow - startTime,
            MergeGroupsAttempted: mergeGroupsAttempted,
            MergeGroupsSucceeded: mergeGroupsSucceeded,
            FilesDeleted: filesDeleted,
            Errors: errors
        );
    }

    public Task<OrphanReport> FindOrphansAsync(CancellationToken ct = default)
    {
        var orphans = new List<OrphanedFile>();

        var allFiles = MarketDataMaintenanceFiles.Enumerate(_options, _options.RootPath, includeTemporary: true)
            .Where(f => DataExtensions.Any(ext => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var filePath in allFiles)
        {
            ct.ThrowIfCancellationRequested();

            var reason = DetermineOrphanReason(filePath);
            if (reason != null)
            {
                orphans.Add(new OrphanedFile(
                    Path: filePath,
                    Reason: reason,
                    SizeBytes: new FileInfo(filePath).Length,
                    LastModified: File.GetLastWriteTimeUtc(filePath)
                ));
            }
        }

        return Task.FromResult(new OrphanReport(
            GeneratedAt: DateTime.UtcNow,
            OrphanedFiles: orphans,
            TotalOrphanedBytes: orphans.Sum(o => o.SizeBytes)
        ));
    }

    private static bool IsArchiveBeingAppended(FileInfo file, out FileStream? appendLease)
    {
        appendLease = null;
        return file.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            && !ArchiveAppendLock.TryAcquire(file.FullName, out appendLease);
    }

    private async Task CheckFileHealthAsync(FileInfo file, HealthCheckOptions options, ConcurrentBag<HealthIssue> issues, CancellationToken ct)
    {
        // Validate checksum if requested. An append retires and republishes a .gz archive's sidecar
        // under the archive append lock; holding it keeps the sidecar and the bytes from one
        // generation, and an archive being appended right now is checked on the next sweep.
        if (options.ValidateChecksums && !IsArchiveBeingAppended(file, out var appendLease))
        {
            using var heldAppendLease = appendLease;
            var checksumFile = file.FullName + ".sha256";
            if (File.Exists(checksumFile))
            {
                // Sidecars are written by AtomicFileWriter in sha256sum format
                // ("{checksum}  {filename}"), so only the first token is the hash.
                var expectedChecksum = (await File.ReadAllTextAsync(checksumFile, ct))
                    .Split(' ', 2)[0]
                    .Trim();
                var actualChecksum = await ComputeChecksumAsync(file.FullName, ct);

                if (!string.Equals(expectedChecksum, actualChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new HealthIssue(
                        Severity: IssueSeverity.Critical,
                        Type: IssueType.ChecksumMismatch,
                        Path: file.FullName,
                        ExpectedChecksum: expectedChecksum,
                        ActualChecksum: actualChecksum,
                        RecommendedAction: "restore_from_backup",
                        AutoRepairable: true
                    ));
                }
            }
            else if (file.Name.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase))
            {
                // Compression always publishes a sidecar with the archive, and a late append
                // retires it before changing the bytes and republishes it after. An archive with
                // no sidecar has lost its coverage (interrupted republish, manual removal), so
                // later truncation or corruption would otherwise pass every health check.
                issues.Add(new HealthIssue(
                    Severity: IssueSeverity.Warning,
                    Type: IssueType.MissingChecksum,
                    Path: file.FullName,
                    RecommendedAction: "republish_checksum",
                    AutoRepairable: false
                ));
            }
        }

        // Check for corruption (truncated files, invalid JSON)
        if (options.IdentifyCorruption)
        {
            try
            {
                using var stream = file.OpenRead();
                if (stream.Length == 0)
                {
                    issues.Add(new HealthIssue(
                        Severity: IssueSeverity.Warning,
                        Type: IssueType.EmptyFile,
                        Path: file.FullName,
                        RecommendedAction: "delete_or_regenerate",
                        AutoRepairable: true
                    ));
                }
                else if (file.Extension == ".jsonl")
                {
                    // Validate last line is complete JSON
                    stream.Seek(Math.Max(0, stream.Length - 4096), SeekOrigin.Begin);
                    using var reader = new StreamReader(stream);
                    var lastLines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (lastLines.Length > 0)
                    {
                        var lastLine = lastLines[^1];
                        try
                        {
                            JsonDocument.Parse(lastLine);
                        }
                        catch
                        {
                            issues.Add(new HealthIssue(
                                Severity: IssueSeverity.Warning,
                                Type: IssueType.TruncatedFile,
                                Path: file.FullName,
                                RecommendedAction: "truncate_corrupted",
                                AutoRepairable: true
                            ));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                issues.Add(new HealthIssue(
                    Severity: IssueSeverity.Critical,
                    Type: IssueType.UnreadableFile,
                    Path: file.FullName,
                    Details: ex.Message,
                    RecommendedAction: "restore_from_backup",
                    AutoRepairable: false
                ));
            }
        }

        // Check file permissions
        if (options.CheckFilePermissions)
        {
            try
            {
                using var _ = file.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (UnauthorizedAccessException)
            {
                issues.Add(new HealthIssue(
                    Severity: IssueSeverity.Warning,
                    Type: IssueType.PermissionDenied,
                    Path: file.FullName,
                    RecommendedAction: "fix_permissions",
                    AutoRepairable: false
                ));
            }
            catch (IOException)
            {
                // File is locked, which is OK for active files
            }
        }
    }

    private void CheckOrphanedFiles(List<FileInfo> files, ConcurrentBag<HealthIssue> issues)
    {
        foreach (var file in files)
        {
            var reason = DetermineOrphanReason(file.FullName);
            if (reason != null)
            {
                issues.Add(new HealthIssue(
                    Severity: IssueSeverity.Info,
                    Type: IssueType.OrphanedFile,
                    Path: file.FullName,
                    Details: reason,
                    RecommendedAction: "archive_or_delete",
                    AutoRepairable: false
                ));
            }
        }
    }

    private string? DetermineOrphanReason(string filePath)
    {
        // Only names inside the data root are meaningful; an ancestor such as
        // /backups/_temp-volume/data must never turn the whole store into orphans.
        var relative = Path.GetRelativePath(Path.GetFullPath(_options.RootPath), Path.GetFullPath(filePath));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Quarantine is retained recovery evidence, even beneath a temporary directory.
        if (parts.Any(part => part.StartsWith("_quarantine", StringComparison.OrdinalIgnoreCase)))
            return null;

        // Look for known orphan patterns
        foreach (var part in parts)
        {
            if (part.StartsWith("DELETED_", StringComparison.OrdinalIgnoreCase))
                return "symbol_marked_deleted";

            if (part.StartsWith("_temp", StringComparison.OrdinalIgnoreCase))
                return "temporary_file";

        }

        return null;
    }

    private async Task<string> ComputeChecksumAsync(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        return await Sha256Digest.ComputeAsync(stream, ct);
    }

    private static bool MatchesScope(HealthIssue issue, RepairOptions options)
    {
        switch (options.Scope)
        {
            case RepairScope.All:
                return true;
            case RepairScope.SingleFile:
                if (string.IsNullOrWhiteSpace(options.ScopeTarget))
                    throw new ArgumentException("RepairScope.SingleFile requires RepairOptions.ScopeTarget to name the file.", nameof(options));
                return string.Equals(Path.GetFullPath(issue.Path), Path.GetFullPath(options.ScopeTarget), StringComparison.OrdinalIgnoreCase);
            case RepairScope.Directory:
                if (string.IsNullOrWhiteSpace(options.ScopeTarget))
                    throw new ArgumentException("RepairScope.Directory requires RepairOptions.ScopeTarget to name the directory.", nameof(options));
                var directory = Path.GetFullPath(options.ScopeTarget)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return Path.GetFullPath(issue.Path).StartsWith(directory, StringComparison.OrdinalIgnoreCase);
            default:
                // Symbol/DateRange/EventType have no mapping from a HealthIssue path; matching
                // everything here silently repaired the entire store under a narrow-sounding scope.
                throw new NotSupportedException(
                    $"RepairScope.{options.Scope} is not supported; use All, SingleFile, or Directory.");
        }
    }

    private async Task<bool> TruncateCorruptedAsync(string filePath, List<string> recoveryCopies, CancellationToken ct)
    {
        // Line-level salvage only makes sense for plain JSONL. On compressed or binary formats
        // every "line" parses as invalid, and the old behaviour atomically rewrote the file as
        // empty — destroying the data this repair exists to protect.
        if (!filePath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"TruncateCorrupted repair only supports plain .jsonl files; '{Path.GetFileName(filePath)}' must be repaired by re-ingest or restore.");
        }

        // A file a sink still has open (typically today's file with a half-written last line)
        // must not be rewritten: the atomic rename would leave the sink appending to the
        // replaced inode, silently losing the rest of the day's events. Hold both writer fences
        // across both passes and the rename, in the same order Defrag and compression take them.
        if (!JsonlWriteFence.TryEnterExclusive(filePath, out var fence))
            throw new IOException($"Refusing to repair a file that is open for writing: {filePath}");
        using var fenceLease = fence;
        if (!JsonlWriterLock.TryAcquireExclusive(filePath, out var writerLock))
            throw new IOException($"Refusing to repair a file another process has open for writing: {filePath}");
        using var writerLease = writerLock;
        await using var evidence = await EnterUnsealedAsync([filePath], ct).ConfigureAwait(false);

        // Pass 1: stream the file, buffering only the rejected lines (bounded by corruption
        // volume) so multi-GB day files are never loaded whole into memory.
        var validCount = 0;
        var rejectedLines = new List<string>();
        await foreach (var line in File.ReadLinesAsync(filePath, ct))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                validCount++;
            }
            catch (JsonException)
            {
                // Salvage every parseable line rather than discarding the valid tail after the
                // first corrupt one; rejected lines are preserved in a sidecar for inspection.
                rejectedLines.Add(line);
            }
        }

        if (rejectedLines.Count == 0)
            return false;

        // Quarantine is recovery evidence. Create a fresh file rather than overwriting the
        // rejected lines from an earlier repair of this archive.
        var quarantinePath = filePath + $".{Guid.NewGuid():N}.corrupt-lines";
        await using (var stream = new FileStream(quarantinePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            // encoding: null selects BOM-less UTF-8; a BOM would corrupt line-oriented readers
            // (same rationale as AtomicFileWriter.Utf8NoBom).
            await using var writer = new StreamWriter(stream, encoding: null, leaveOpen: true);
            foreach (var line in rejectedLines)
                await writer.WriteLineAsync(line.AsMemory(), ct);
            await writer.FlushAsync(ct);
            stream.Flush(flushToDisk: true);
        }
        // Strict: pass 2 drops the rejected lines from the source, so the quarantine must be durable
        // first. On a throw the source is untouched; a retry writes a fresh quarantine file.
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(Path.GetDirectoryName(quarantinePath)!, CancellationToken.None);
        recoveryCopies.Add(quarantinePath);

        // Pass 2: stream the salvaged content into the atomic temp file. The source is re-read
        // and fully closed inside the callback, before the atomic rename replaces it.
        await AtomicFileWriter.WriteStreamAsync(filePath, async stream =>
        {
            await using var writer = new StreamWriter(stream, encoding: null, leaveOpen: true);
            await foreach (var line in File.ReadLinesAsync(filePath, ct))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                await writer.WriteLineAsync(line.AsMemory(), ct);
            }
        }, ct);

        _log.Information(
            "Truncate repair salvaged {ValidCount} lines and quarantined {RejectedCount} corrupt lines for {FilePath}",
            validCount, rejectedLines.Count, filePath);
        if (!await SalvageReproducesRetainedChecksumAsync(filePath, ct))
        {
            _log.Warning(
                "Truncate repair of {FilePath} removed corrupt lines, but the remaining records do not reproduce the retained checksum; the mismatch is left for restoration",
                filePath);
        }
        return true;
    }

    // A sidecar retains the checksum of the file as published. Salvage removes only lines that
    // never parsed, so a file published intact and then damaged by an appended tail reproduces
    // its checksum once the tail is gone. If it does not, parseable records were altered too:
    // rewriting the sidecar would bless them, so it is left as is and the mismatch stays visible.
    private async Task<bool> SalvageReproducesRetainedChecksumAsync(string filePath, CancellationToken ct)
    {
        var sidecarPath = filePath + ".sha256";
        if (!File.Exists(sidecarPath))
            return true;
        var expected = (await File.ReadAllTextAsync(sidecarPath, ct)).Split(' ', 2)[0].Trim();
        return string.Equals(expected, await ComputeChecksumAsync(filePath, ct), StringComparison.OrdinalIgnoreCase);
    }

    private DateTimeOffset? DefragPartitionEnd(DateTimeOffset start)
    {
        // The parser knows which path segment owns the partition. A provider, symbol or
        // prefix may also contain dates; heuristic scanning of the full path is unsafe here.
        if (_options.NamingConvention == FileNamingConvention.Canonical)
            return start.AddDays(1);
        return _options.DatePartition switch
        {
            DatePartition.Hourly => start.AddHours(1),
            DatePartition.Daily => start.AddDays(1),
            DatePartition.Monthly => start.AddMonths(1),
            _ => null
        };
    }

    private async Task<string?> MergeFilesAsync(List<FileInfo> files, DefragOptions options, CancellationToken ct)
    {
        if (files.Count == 0)
            return null;

        // Defense in depth behind DefragmentAsync's candidate filter: text concatenation is only
        // valid for plain .jsonl files, and the originals are deleted after a merge.
        var nonJsonl = files.FirstOrDefault(f => !f.FullName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase));
        if (nonJsonl is not null)
        {
            throw new NotSupportedException(
                $"Refusing to merge '{nonJsonl.Name}': only plain .jsonl files can be text-merged without corruption.");
        }

        var directory = files[0].DirectoryName!;
        // Retain the owning partition in the name; the policy parser recognizes this
        // reserved fragment suffix. A GUID also prevents two maintenance runs colliding.
        var stem = JsonlStoragePolicy.StripMergeSuffix(Path.GetFileNameWithoutExtension(files[0].Name));
        var mergedPath = Path.Combine(directory, $"{stem}.merged-{Guid.NewGuid():N}.jsonl");

        await AtomicFileWriter.WriteAsync(mergedPath, async writer =>
        {
            foreach (var file in files)
            {
                var content = await File.ReadAllTextAsync(file.FullName, ct);
                await writer.WriteAsync(content);
                if (!content.EndsWith('\n'))
                    await writer.WriteLineAsync();
            }
        }, ct);

        return mergedPath;
    }
}

/// <summary>
/// Interface for file maintenance service.
/// </summary>
public interface IFileMaintenanceService
{
    Task<HealthReport> RunHealthCheckAsync(HealthCheckOptions options, CancellationToken ct = default);
    Task<RepairResult> RepairAsync(RepairOptions options, CancellationToken ct = default);
    Task<FileCompressionResult> CompressAsync(FileCompressionOptions options, CancellationToken ct = default);
    Task<DefragResult> DefragmentAsync(DefragOptions options, CancellationToken ct = default);
    Task<OrphanReport> FindOrphansAsync(CancellationToken ct = default);
}

// Health check types
public sealed record HealthCheckOptions(
    bool ValidateChecksums = true,
    bool CheckSequenceContinuity = true,
    bool ValidateSchemas = true,
    bool CheckFilePermissions = true,
    bool IdentifyCorruption = true,
    bool CheckManifestConsistency = false,
    string[]? Paths = null,
    int ParallelChecks = 4
);

public sealed record HealthReport(
    string ReportId,
    DateTime GeneratedAt,
    long ScanDurationMs,
    HealthSummary Summary,
    IReadOnlyList<HealthIssue> Issues,
    HealthStatistics Statistics
);

public sealed record HealthSummary(
    int TotalFiles,
    long TotalBytes,
    int HealthyFiles,
    int WarningFiles,
    int CorruptedFiles,
    int OrphanedFiles
);

/// <summary>
/// Aggregates storage file counts, sizes, corruption, compression, fragmentation, and age statistics.
/// </summary>
public sealed class HealthStatistics
{
    public int TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public int HealthyFiles { get; set; }
    public int WarningFiles { get; set; }
    public int CorruptedFiles { get; set; }
    public int OrphanedFiles { get; set; }
    public double CompressionRatio { get; set; }
    public double FragmentationPct { get; set; }
    public DateTime? OldestFile { get; set; }
    public DateTime? NewestFile { get; set; }
}

public sealed record HealthIssue(
    IssueSeverity Severity,
    IssueType Type,
    string Path,
    string? ExpectedChecksum = null,
    string? ActualChecksum = null,
    string? Details = null,
    string RecommendedAction = "",
    bool AutoRepairable = false
);

public enum IssueSeverity : byte { Info, Warning, Critical }

public enum IssueType : byte
{
    ChecksumMismatch,
    SequenceGap,
    EmptyFile,
    TruncatedFile,
    UnreadableFile,
    PermissionDenied,
    OrphanedFile,
    SchemaViolation,
    MissingChecksum
}

// Repair types
public sealed record RepairOptions(
    RepairStrategy Strategy,
    bool DryRun = false,
    bool BackupBeforeRepair = true,
    string? BackupPath = null,
    RepairScope Scope = RepairScope.All,
    string? ScopeTarget = null
);

public enum RepairStrategy : byte
{
    RestoreFromBackup,
    BackfillFromSource,
    TruncateCorrupted,
    RebuildIndex,
    MergeFragments,
    RecompressOptimal
}

public enum RepairScope : byte { SingleFile, Directory, Symbol, DateRange, EventType, All }

public sealed record RepairResult(
    int FilesProcessed,
    int FilesRepaired,
    IReadOnlyList<string> Errors,
    bool DryRun,
    IReadOnlyList<string>? PlannedActions
)
{
    public IReadOnlyList<string> RecoveryCopies { get; init; } = [];
    public int FilesChanged { get; init; }
    public int FilesUnresolved => Math.Max(0, FilesProcessed - FilesRepaired);
}

// Defrag types
public sealed record DefragOptions(
    long MinFileSizeBytes = 1_048_576, // 1MB
    int MaxFilesPerMerge = 100,
    bool PreserveOriginals = false,
    System.IO.Compression.CompressionLevel TargetCompression = System.IO.Compression.CompressionLevel.Optimal,
    TimeSpan MaxFileAge = default,
    bool DryRun = false
)
{
    public TimeSpan MaxFileAge { get; init; } = MaxFileAge == default ? TimeSpan.FromDays(1) : MaxFileAge;

    public DefragOptions() : this(1_048_576) { }
}

public sealed record DefragResult(
    int FilesProcessed,
    int FilesCreated,
    long BytesBefore,
    long BytesAfter,
    double CompressionImprovement,
    TimeSpan Duration,
    int MergeGroupsAttempted = 0,
    int MergeGroupsSucceeded = 0,
    int FilesDeleted = 0,
    IReadOnlyList<string>? Errors = null
);

// Orphan types
public sealed record OrphanReport(
    DateTime GeneratedAt,
    IReadOnlyList<OrphanedFile> OrphanedFiles,
    long TotalOrphanedBytes
);

public sealed record OrphanedFile(
    string Path,
    string Reason,
    long SizeBytes,
    DateTime LastModified
);
