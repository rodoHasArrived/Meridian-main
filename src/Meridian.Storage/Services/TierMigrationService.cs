using System.IO.Compression;
using System.Threading;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Core.Logging;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Serilog;

namespace Meridian.Storage.Services;

/// <summary>
/// Service for managing data migration between storage tiers.
/// </summary>
public sealed class TierMigrationService : ITierMigrationService
{
    private static readonly string[] DataExtensions =
    [
        ".jsonl",
        ".jsonl.gz",
        ".jsonl.zst",
        ".jsonl.lz4",
        ".jsonl.br",
        ".jsonl.gzip",
        ".parquet"
    ];

    private readonly StorageOptions _options;
    private readonly ISourceRegistry? _sourceRegistry;
    private readonly RootedPathGuard _sourceGuard;
    private readonly MarketDataTierTransitionLog _transitions;
    private readonly JsonlStoragePolicy _pathPolicy;
    private readonly ResearchWorkingSetSealedPartitions _sealedPartitions;
    private readonly ILogger _log = LoggingSetup.ForContext<TierMigrationService>();
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public TierMigrationService(StorageOptions options, ISourceRegistry? sourceRegistry = null)
    {
        _options = options;
        _sourceRegistry = sourceRegistry;
        _sourceGuard = new RootedPathGuard(options.RootPath);
        _transitions = new MarketDataTierTransitionLog(options.RootPath);
        _pathPolicy = new JsonlStoragePolicy(options);
        _sealedPartitions = new ResearchWorkingSetSealedPartitions(options);
    }

    public async Task<MigrationResult> MigrateAsync(
        string sourcePath,
        StorageTier targetTier,
        MigrationOptions options,
        CancellationToken ct = default)
    {
        var startTime = DateTime.UtcNow;
        var filesProcessed = 0;
        var filesFailed = 0;
        long bytesProcessed = 0;
        long bytesSaved = 0;
        var errors = new List<string>();

        if (options.ParallelFiles <= 0)
        {
            return new MigrationResult(
                Success: false,
                FilesProcessed: 0,
                FilesFailed: 0,
                BytesProcessed: 0,
                BytesSaved: 0,
                Duration: DateTime.UtcNow - startTime,
                Errors: new[] { "ParallelFiles must be at least 1 for tier migration." }
            );
        }

        var tierConfig = GetTierConfig(targetTier);
        if (tierConfig == null)
        {
            return new MigrationResult(
                Success: false,
                FilesProcessed: 0,
                FilesFailed: 0,
                BytesProcessed: 0,
                BytesSaved: 0,
                Duration: TimeSpan.Zero,
                Errors: new[] { $"No configuration found for tier: {targetTier}" }
            );
        }

        // This surface is reachable from operator HTTP endpoints, so pin the source inside the
        // storage root before any filesystem access: an unconstrained source path would let a
        // request read — and with DeleteSource, delete — arbitrary files the process can touch.
        var storageRoot = _sourceGuard.RootPath;
        var storageRootPrefix = Path.EndsInDirectorySeparator(storageRoot)
            ? storageRoot
            : storageRoot + Path.DirectorySeparatorChar;
        string resolvedSourcePath;
        List<string> files;
        try
        {
            resolvedSourcePath = Path.GetFullPath(sourcePath);
            if (!resolvedSourcePath.StartsWith(storageRootPrefix, PathComparison)
                && !string.Equals(resolvedSourcePath, storageRoot, PathComparison))
                return RefusedSource("Refusing migration: source path resolves outside the storage root.");

            if (IsLifecycleState(resolvedSourcePath) || IsLifecycleState(tierConfig.Path))
                return RefusedSource("Refusing migration through system directories. Lifecycle receipts must remain in the lifecycle directory.");

            if (!MarketDataRetentionScope.IsEligibleDirectory(_options, resolvedSourcePath)
                || !IsAllowedTarget(tierConfig.Path))
                return RefusedSource("Refusing migration through a protected record store or system directory.");

            files = GetFilesToMigrate(resolvedSourcePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException
            or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return RefusedSource("Refusing migration: source path is invalid, inaccessible, or crosses a symbolic link or reparse point.");
        }

        // A move deletes the source. A partition an active research working set sealed must stay where
        // it was sealed, or the working set reads it as missing and refuses every replay bound to it.
        // Copies keep their source, so they are not restricted. When a manifest cannot be read, which
        // partitions are sealed is unknown, and nothing is moved.
        var skipped = new System.Collections.Concurrent.ConcurrentBag<SkippedMigration>();
        if (options.DeleteSource && files.Count > 0)
        {
            ResearchWorkingSetSealedPartitionSnapshot sealedSnapshot;
            try
            {
                sealedSnapshot = await _sealedPartitions.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return RefusedSource("Refusing migration: the working-set evidence directory is invalid or inaccessible.");
            }

            var movable = new List<string>(files.Count);
            foreach (var file in files)
            {
                if (SealedReason(sealedSnapshot, file) is { } reason)
                    skipped.Add(new SkippedMigration(file, reason.Explanation, reason.WorkingSetIds));
                else
                    movable.Add(file);
            }

            files = movable;
        }

        // Match the retention sweep's order: root, partition writer, then evidence. The sweep
        // must not retire a verified target just before the original is removed.
        await using var sweep = files.Count == 0 ? null : await ExclusiveFileLock.AcquireAsync(
            _sourceGuard.ResolvePath(".market-data-retention.lock"), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        var semaphore = new SemaphoreSlim(options.ParallelFiles);

        var tasks = files.Select(async file =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var result = await MigrateFileAsync(file, tierConfig, options, ct);
                if (result.SourceKeptReason is { } kept)
                    skipped.Add(new SkippedMigration(file, kept.Explanation, kept.WorkingSetIds));
                Interlocked.Increment(ref filesProcessed);
                Interlocked.Add(ref bytesProcessed, result.OriginalSize);
                Interlocked.Add(ref bytesSaved, result.OriginalSize - result.NewSize);

                options.OnProgress?.Invoke(new MigrationProgress(
                    CurrentFile: file,
                    FilesProcessed: filesProcessed,
                    TotalFiles: files.Count,
                    BytesProcessed: bytesProcessed
                ));
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref filesFailed);
                lock (errors)
                {
                    errors.Add($"{file}: {ex.Message}");
                }
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        return new MigrationResult(
            Success: filesFailed == 0,
            FilesProcessed: filesProcessed,
            FilesFailed: filesFailed,
            BytesProcessed: bytesProcessed,
            BytesSaved: bytesSaved,
            Duration: DateTime.UtcNow - startTime,
            Errors: errors,
            Skipped: skipped.OrderBy(static item => item.SourcePath, StringComparer.Ordinal).ToArray()
        );

        MigrationResult RefusedSource(string error) => new(
            Success: false, FilesProcessed: 0, FilesFailed: 0,
            BytesProcessed: 0, BytesSaved: 0, Duration: DateTime.UtcNow - startTime,
            Errors: [error]);
    }

    /// <summary>
    /// Plans every move from an age-bounded tier to the next tier in the chain for files that are
    /// due now or become due within <paramref name="horizon"/>. Each action carries its
    /// <see cref="PlannedMigrationAction.DueAt"/>; callers that execute a plan should pass
    /// <see cref="TimeSpan.Zero"/> so nothing moves before its tier's age limit.
    /// </summary>
    /// <remarks>
    /// The chain is the tiers with <see cref="TierConfig.MaxAgeDays"/> in ascending age, followed by
    /// the tiers without one (normally the final archive tier) in configuration order, so the last
    /// age-bounded tier now migrates into the archive tier instead of never moving. A tier whose
    /// name is not a <see cref="StorageTier"/> cannot be addressed by <see cref="MigrateAsync"/>
    /// and is left out of the chain rather than silently mapped to another tier.
    /// </remarks>
    public Task<MigrationPlan> PlanMigrationAsync(TimeSpan horizon, CancellationToken ct = default)
    {
        var actions = new List<PlannedMigrationAction>();
        var now = DateTime.UtcNow;
        if (horizon < TimeSpan.Zero)
            horizon = TimeSpan.Zero;

        if (_options.Tiering?.Enabled != true || _options.Tiering.Tiers.Count == 0)
        {
            return Task.FromResult(new MigrationPlan(
                GeneratedAt: DateTimeOffset.UtcNow,
                Horizon: horizon,
                Actions: actions,
                EstimatedBytesToMigrate: 0,
                EstimatedDuration: TimeSpan.Zero
            ));
        }

        var chain = _options.Tiering.Tiers
            .Where(t => t.MaxAgeDays.HasValue)
            .OrderBy(t => t.MaxAgeDays!.Value)
            .Concat(_options.Tiering.Tiers.Where(t => !t.MaxAgeDays.HasValue))
            .Select(t => (Config: t, Parsed: Enum.TryParse<StorageTier>(t.Name, true, out var parsed), Tier: parsed))
            .Where(t => t.Parsed)
            .ToList();

        for (int i = 0; i < chain.Count - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sourceTier = chain[i].Config;
            if (!sourceTier.MaxAgeDays.HasValue)
                break; // unbounded tiers sit at the end of the chain and never age out

            var targetTier = chain[i + 1];
            var maxAge = TimeSpan.FromDays(sourceTier.MaxAgeDays.Value);
            var planCutoff = now - maxAge + horizon;

            if (!Directory.Exists(sourceTier.Path) || !IsAllowedTarget(targetTier.Config.Path))
                continue;

            var eligibleFiles = MarketDataMaintenanceFiles.Enumerate(_options, sourceTier.Path)
                .Where(IsDataFile)
                .Select(f => new FileInfo(f))
                .Where(f => f.LastWriteTimeUtc < planCutoff)
                .ToList();

            foreach (var file in eligibleFiles)
            {
                var dueAt = new DateTimeOffset(file.LastWriteTimeUtc + maxAge, TimeSpan.Zero);
                actions.Add(new PlannedMigrationAction(
                    SourcePath: file.FullName,
                    TargetTier: targetTier.Tier,
                    Reason: dueAt <= now
                        ? $"Age > {sourceTier.MaxAgeDays} days"
                        : $"Reaches {sourceTier.MaxAgeDays} days on {dueAt:yyyy-MM-dd}",
                    SizeBytes: file.Length,
                    FileAge: now - file.LastWriteTimeUtc,
                    EstimatedSavings: EstimateSavings(file, sourceTier, targetTier.Config),
                    DueAt: dueAt
                ));
            }
        }

        var totalBytes = actions.Sum(a => a.SizeBytes);
        var estimatedDuration = TimeSpan.FromSeconds(totalBytes / (50 * 1024 * 1024)); // ~50MB/s estimate

        return Task.FromResult(new MigrationPlan(
            GeneratedAt: DateTimeOffset.UtcNow,
            Horizon: horizon,
            Actions: actions,
            EstimatedBytesToMigrate: totalBytes,
            EstimatedDuration: estimatedDuration
        ));
    }

    public StorageTier DetermineTargetTier(string filePath)
    {
        if (_options.Tiering?.Enabled != true)
            return StorageTier.Hot;

        var fileInfo = new FileInfo(filePath);
        var age = DateTime.UtcNow - fileInfo.LastWriteTimeUtc;

        foreach (var tier in _options.Tiering.Tiers.OrderBy(t => t.MaxAgeDays ?? int.MaxValue))
        {
            if (!tier.MaxAgeDays.HasValue || age.TotalDays <= tier.MaxAgeDays.Value)
            {
                return Enum.TryParse<StorageTier>(tier.Name, true, out var result) ? result : StorageTier.Hot;
            }
        }

        return StorageTier.Archive;
    }

    public Task<TierStatistics> GetTierStatisticsAsync(CancellationToken ct = default)
    {
        var tierStats = new Dictionary<StorageTier, TierInfo>();

        if (_options.Tiering?.Tiers != null)
        {
            foreach (var tierConfig in _options.Tiering.Tiers)
            {
                if (!Enum.TryParse<StorageTier>(tierConfig.Name, true, out var tier))
                    continue;

                var info = new TierInfo(
                    FileCount: 0,
                    TotalBytes: 0,
                    OldestFile: null,
                    NewestFile: null
                );

                if (Directory.Exists(tierConfig.Path))
                {
                    var files = Directory.EnumerateFiles(tierConfig.Path, "*", SearchOption.AllDirectories)
                        .Select(f => new FileInfo(f))
                        .ToList();

                    info = new TierInfo(
                        FileCount: files.Count,
                        TotalBytes: files.Sum(f => f.Length),
                        OldestFile: files.Count > 0 ? files.Min(f => f.LastWriteTimeUtc) : null,
                        NewestFile: files.Count > 0 ? files.Max(f => f.LastWriteTimeUtc) : null
                    );
                }

                tierStats[tier] = info;
            }
        }

        return Task.FromResult(new TierStatistics(
            GeneratedAt: DateTimeOffset.UtcNow,
            TierInfo: tierStats
        ));
    }

    private bool IsLifecycleState(string path)
    {
        var root = Path.Combine(_sourceGuard.RootPath, MarketDataLifecyclePaths.DirectoryName);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return string.Equals(full, root, PathComparison) || full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
    }

    // A configured external volume is a supported destination. An internal tier is still
    // subject to the record directories reserved by the host.
    private bool IsAllowedTarget(string directory)
    {
        var relative = Path.GetRelativePath(_sourceGuard.RootPath, directory);
        return Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || MarketDataRetentionScope.IsEligibleDirectory(_options, directory);
    }

    private TierConfig? GetTierConfig(StorageTier tier)
    {
        return _options.Tiering?.Tiers.FirstOrDefault(t =>
            t.Name.Equals(tier.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    private List<string> GetFilesToMigrate(string sourcePath)
    {
        // Select names discovered beneath the configured root. Request text only selects an
        // entry; it is never passed to Exists/Enumerate or used to open a file.
        var discovered = _sourceGuard.RootPath;
        _sourceGuard.EnsurePath(discovered);
        if (!Directory.Exists(discovered))
            return [];
        var relative = Path.GetRelativePath(discovered, sourcePath);
        if (relative != ".")
        {
            foreach (var segment in relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Directory.Exists(discovered))
                    return [];
                var match = Directory.EnumerateFileSystemEntries(discovered, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(entry => string.Equals(Path.GetFileName(entry), segment, StringComparison.Ordinal));
                if (match is null && OperatingSystem.IsWindows())
                    match = Directory.EnumerateFileSystemEntries(discovered, "*", SearchOption.TopDirectoryOnly)
                        .Where(entry => string.Equals(Path.GetFileName(entry), segment, PathComparison))
                        .Take(2).SingleOrDefault(); // Refuse ambiguous case aliases instead of selecting another file.
                if (match is null)
                    return [];
                _sourceGuard.EnsurePath(match);
                discovered = match;
            }
        }

        if (!File.GetAttributes(discovered).HasFlag(FileAttributes.Directory))
            return [discovered];

        return MarketDataMaintenanceFiles.Enumerate(_options, discovered, IsDataFile).ToList();
    }

    private static bool IsDataFile(string path)
        => DataExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Migrates one file and retains a tier-transition receipt for it: <c>Moved</c> or
    /// <c>Copied*</c> when the target was written, <c>Failed</c> otherwise. A move's receipt is
    /// written before the source is deleted, so a source is never removed without retained evidence.
    /// </summary>
    private async Task<FileMigrationResult> MigrateFileAsync(
        string sourcePath,
        TierConfig targetTier,
        MigrationOptions options,
        CancellationToken ct)
    {
        try
        {
            return await MigrateFileCoreAsync(sourcePath, targetTier, options, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await TryRecordFailedTransitionAsync(sourcePath, targetTier, ex).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<FileMigrationResult> MigrateFileCoreAsync(
        string sourcePath,
        TierConfig targetTier,
        MigrationOptions options,
        CancellationToken ct)
    {
        // Defense-in-depth re-validation at the per-file chokepoint: every downstream
        // filesystem touch (read, hash, delete) uses this normalized, root-contained path.
        // MigrateAsync already refused out-of-root sources, so files can only be inside the
        // storage root here; this local guard makes that invariant self-evident.
        sourcePath = Path.GetFullPath(sourcePath);
        var storageRoot = _sourceGuard.RootPath;
        var storageRootPrefix = Path.EndsInDirectorySeparator(storageRoot)
            ? storageRoot
            : storageRoot + Path.DirectorySeparatorChar;
        if (!sourcePath.StartsWith(storageRootPrefix, PathComparison))
        {
            throw new InvalidOperationException(
                $"Refusing to migrate '{sourcePath}': the file escapes the storage root.");
        }
        _sourceGuard.EnsurePath(sourcePath);
        if (!IsDataFile(sourcePath) || !MarketDataRetentionScope.IsEligible(_options, sourcePath))
        {
            throw new InvalidOperationException(
                $"Refusing to migrate '{sourcePath}': only market data outside protected record stores and system directories can be migrated.");
        }

        // With DeleteSource, events a sink appends after the copy would be deleted with the
        // source. Hold both writer fences from before the copy until the delete, in the same
        // order Defrag and compression take them. A missing lock file must be created so a
        // first writer cannot begin during the copy. Archives use the append lock instead.
        if (!JsonlWriteFence.TryEnterExclusive(sourcePath, out var fence))
            throw new IOException($"Refusing to migrate a file that is open for writing: {sourcePath}");
        using var heldFence = fence;
        var archive = CompressedJsonlStream.IsCompressed(sourcePath);
        _sourceGuard.EnsurePath(archive ? ArchiveAppendLock.PathFor(sourcePath) : JsonlWriterLock.PathFor(sourcePath));
        var locked = archive ? ArchiveAppendLock.TryAcquire(sourcePath, out var writerLease)
            : JsonlWriterLock.TryAcquireExclusive(sourcePath, out writerLease);
        if (!locked || writerLease is null)
            throw new IOException($"Refusing to migrate a file another process has open for writing: {sourcePath}");
        using var heldWriterLock = writerLease;

        var sourceInfo = new FileInfo(sourcePath);
        var originalSize = sourceInfo.Length;

        // Determine target path. The path inside the tier is taken relative to the tier folder the
        // source already sits in, so hot/AAPL/x moves to warm/AAPL/x. Relative to the storage root
        // it became warm/hot/AAPL/x, then cold/warm/hot/AAPL/x, one more folder per migration.
        // The migrated file must land inside the target tier's root: a source outside the storage
        // root produces ".." segments, and writing (or later deleting) through such a path would
        // escape the tier directory.
        var relativePath = MarketDataStorageLocation.Resolve(_options, sourcePath).TierRelativePath;
        var tierRoot = Path.GetFullPath(targetTier.Path);
        var targetPath = Path.GetFullPath(Path.Combine(tierRoot, relativePath));
        if (!IsAllowedTarget(DirectoryOfOrCurrent(targetPath)))
            throw new InvalidOperationException("Refusing to write market data into a protected record store or system directory.");
        var tierPrefix = Path.EndsInDirectorySeparator(tierRoot) ? tierRoot : tierRoot + Path.DirectorySeparatorChar;
        if (!targetPath.StartsWith(tierPrefix, PathComparison)
            && !string.Equals(targetPath, tierRoot, PathComparison))
        {
            throw new InvalidOperationException(
                $"Refusing to migrate '{sourcePath}': the resolved target '{targetPath}' escapes tier root '{tierRoot}'.");
        }

        // Reject conversions this service does not actually implement. Renaming the target
        // extension without converting the payload would ship mislabeled bytes and — with
        // DeleteSource — destroy the only correct copy.
        if (string.Equals(targetTier.Format, "parquet", StringComparison.OrdinalIgnoreCase)
            && !sourcePath.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"Tier '{targetTier.Path}' requests parquet format, but converting '{Path.GetExtension(sourcePath)}' " +
                "sources to parquet is not implemented. Configure the tier with Format 'jsonl' or migrate parquet sources only.");
        }

        if (targetTier.Compression.HasValue && targetTier.Compression != CompressionCodec.None)
        {
            if (targetTier.Compression != CompressionCodec.Gzip)
            {
                throw new NotSupportedException(
                    $"Tier '{targetTier.Path}' requests {targetTier.Compression} compression, but only Gzip is implemented " +
                    "for tier migration. Configure the tier with Gzip or no compression.");
            }

            targetPath = RemoveCompressionExtension(targetPath) + ".gz";
        }
        else if (targetTier.Compression == CompressionCodec.None)
        {
            targetPath = RemoveCompressionExtension(targetPath);
        }

        var targetGuard = new RootedPathGuard(tierRoot);
        targetGuard.EnsurePath(targetPath);

        if (string.Equals(sourcePath, targetPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Tier migration source and target must be different files.");

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        targetGuard.EnsurePath(targetPath);

        // Copy off the publication path. This allows a concurrent seal during a long copy and
        // avoids overwriting an existing archive with a new or unverified representation.
        var suffix = CompressedJsonlStream.IsCompressed(targetPath) ? Path.GetExtension(targetPath) : string.Empty;
        var staged = Path.Combine(DirectoryOfOrCurrent(targetPath), $".{Guid.NewGuid():N}.tier-tmp{suffix}");
        try
        {
            string? payloadSha256 = null;
            if (options.VerifyChecksum || options.DeleteSource)
                payloadSha256 = await CopyWithVerificationAsync(sourcePath, staged, targetTier, targetGuard, ct);
            else
                await CopyFileAsync(sourcePath, staged, targetTier, targetGuard, ct);

            await using var publication = await MarketDataEvidenceLock.EnterAsync(storageRoot, ct).ConfigureAwait(false);
            var seals = await _sealedPartitions.ReadFreshAsync(ct).ConfigureAwait(false);
            if (SealedReason(seals, targetPath) is { } blocked)
                throw new IOException($"Cannot publish tier destination: {blocked.Explanation}");
            targetGuard.EnsurePath(staged);
            targetGuard.EnsurePath(targetPath);
            ct.ThrowIfCancellationRequested();
            if (!await TryPublishStagedAsync(staged, targetPath, sourcePath, targetGuard, payloadSha256, ct).ConfigureAwait(false))
            {
                throw new IOException(
                    $"Refusing to publish '{sourcePath}': tier destination '{targetPath}' already exists with different content. It was left unchanged; reconcile it before migrating this partition again.");
            }
            return await FinishPublicationAsync(sourcePath, targetPath, targetTier, options, targetGuard,
                originalSize, payloadSha256, seals, ct).ConfigureAwait(false);
        }
        finally
        {
            targetGuard.EnsurePath(staged);
            File.Delete(staged);
        }
    }

    /// <summary>
    /// Publishes the verified staged copy without replacing an existing destination. A destination
    /// can already exist after an earlier run kept its source (a seal applied during staging, a
    /// failure after publication, or a copy that retains its source). When its logical payload
    /// matches the staged copy it is treated as already published, so the rerun completes; any
    /// other destination is left untouched and the migration is refused.
    /// </summary>
    private async Task<bool> TryPublishStagedAsync(string staged, string targetPath, string sourcePath,
        RootedPathGuard targetGuard, string? stagedSha256, CancellationToken ct)
    {
        try
        {
            ExclusiveFilePublisher.PublishNew(staged, targetPath);
            return true;
        }
        catch (IOException) when (File.Exists(targetPath))
        {
            // Fall through to reconcile the existing destination with the staged copy.
        }

        var stagedHash = stagedSha256
            ?? Convert.ToHexStringLower(await ComputeLogicalPayloadHashAsync(staged, targetGuard, ct).ConfigureAwait(false));
        string existingHash;
        try
        {
            existingHash = Convert.ToHexStringLower(
                await ComputeLogicalPayloadHashAsync(targetPath, targetGuard, ct).ConfigureAwait(false));
        }
        catch (InvalidDataException ex)
        {
            _log.Warning(ex,
                "Tier migration of {SourcePath} refused: existing destination {TargetPath} cannot be decoded; it was left unchanged",
                sourcePath, targetPath);
            return false;
        }

        if (!string.Equals(stagedHash, existingHash, StringComparison.Ordinal))
        {
            _log.Warning(
                "Tier migration of {SourcePath} refused: existing destination {TargetPath} has payload {ExistingSha256} but the verified copy has {StagedSha256}; the destination was left unchanged",
                sourcePath, targetPath, existingHash, stagedHash);
            return false;
        }

        _log.Information(
            "Tier migration of {SourcePath} found destination {TargetPath} already published with the same payload {PayloadSha256}; discarding the staged copy",
            sourcePath, targetPath, stagedHash);
        targetGuard.EnsurePath(staged);
        File.Delete(staged);
        return true;
    }

    private async Task<FileMigrationResult> FinishPublicationAsync(string sourcePath, string targetPath,
        TierConfig targetTier, MigrationOptions options, RootedPathGuard targetGuard, long originalSize,
        string? payloadSha256, ResearchWorkingSetSealedPartitionSnapshot seals, CancellationToken ct)
    {
        targetGuard.EnsurePath(targetPath);
        var targetInfo = new FileInfo(targetPath);

        // Confirm publication of the final name before recording a verified archive.
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(DirectoryOfOrCurrent(targetPath), ct);
        if (!options.DeleteSource)
        {
            await RecordTransitionAsync(sourcePath, originalSize, targetTier, targetPath, targetInfo.Length, payloadSha256,
                payloadSha256 is null ? MarketDataTierTransitionOutcome.CopiedUnverified : MarketDataTierTransitionOutcome.CopiedVerified,
                sourceRetained: true, detail: null, ct).ConfigureAwait(false);
        }

        // Delete source if requested
        if (options.DeleteSource)
        {
            // Validate the migrated file actually landed on disk before removing the source of
            // truth. A missing or empty target (for a non-empty source) means the copy did not
            // complete, so deleting the source would lose data irrecoverably.
            targetInfo.Refresh();
            if (!targetInfo.Exists || (originalSize > 0 && targetInfo.Length == 0))
            {
                throw new IOException(
                    $"Refusing to delete source '{sourcePath}': migrated file '{targetPath}' is missing or empty.");
            }

            // A working set may have sealed the source during staging. The final snapshot was
            // refreshed under the publication lease, which is held through source retirement.
            var sealedNow = SealedReason(seals, sourcePath);
            if (sealedNow is not null)
            {
                await RecordTransitionAsync(sourcePath, originalSize, targetTier, targetPath, targetInfo.Length, payloadSha256,
                    MarketDataTierTransitionOutcome.CopiedVerified, sourceRetained: true,
                    detail: $"Source kept: {sealedNow.Explanation}", ct).ConfigureAwait(false);
                return new FileMigrationResult(sourcePath, targetPath, originalSize, targetInfo.Length, sealedNow);
            }

            // Evidence first: if the receipt cannot be retained, the source stays and the verified
            // copy is left beside it, which is a duplicate, never a loss.
            await RecordTransitionAsync(sourcePath, originalSize, targetTier, targetPath, targetInfo.Length, payloadSha256,
                MarketDataTierTransitionOutcome.Moved, sourceRetained: true,
                detail: "Verified copy written; the source is deleted after this receipt.", ct).ConfigureAwait(false);

            // The append fsyncs the receipt's bytes, but only best-effort syncs the directory entry
            // of a newly created log. Confirm the log's directory and its parent (the entry for a
            // newly created _lifecycle) are durable before removing the only other copy.
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(DirectoryOfOrCurrent(_transitions.LogPath), ct).ConfigureAwait(false);
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_sourceGuard.RootPath, ct).ConfigureAwait(false);

            _sourceGuard.EnsurePath(sourcePath);
            targetGuard.EnsurePath(targetPath);
            File.Delete(sourcePath);

            // Make the deletion durable so the source cannot reappear after a crash. This runs
            // post-commit (the source is already gone), so it must not observe caller cancellation
            // and report an already-completed migration as failed.
            await AtomicFileWriter.SyncDirectoryAsync(DirectoryOfOrCurrent(sourcePath), CancellationToken.None);
        }

        return new FileMigrationResult(
            SourcePath: sourcePath,
            TargetPath: targetPath,
            OriginalSize: originalSize,
            NewSize: targetInfo.Length
        );
    }

    // Returns the file's directory, falling back to the current directory for relative paths
    // that have no directory component (e.g. "session.jsonl"), which would otherwise yield an
    // empty string and fault the directory fsync.
    private static string DirectoryOfOrCurrent(string path)
    {
        var directory = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(directory) ? "." : directory;
    }

    private async Task CopyFileAsync(string source, string target, TierConfig tierConfig,
        RootedPathGuard targetGuard, CancellationToken ct)
    {
        // Route through the atomic writer (temp file + fsync + rename + directory sync) so a
        // crash mid-copy can never leave a partial file at the final target path.
        targetGuard.EnsurePath(target);
        await AtomicFileWriter.WriteStreamAsync(target, async targetStream =>
        {
            _sourceGuard.EnsurePath(source);
            await using var sourceStream = File.OpenRead(source);
            // Decode with the same magic-byte/codec rules as the production replay readers.
            // A configured codec is a transcode; an unspecified codec preserves the source bytes.
            await using var payload = tierConfig.Compression.HasValue
                ? CompressedJsonlStream.Decompress(sourceStream, source)
                : sourceStream;

            if (tierConfig.Compression == CompressionCodec.Gzip)
            {
                // leaveOpen so the GZipStream trailer is flushed on dispose without closing
                // the temp stream the atomic writer still needs to fsync.
                await using var gzip = new GZipStream(targetStream, CompressionLevel.Optimal, leaveOpen: true);
                await payload.CopyToAsync(gzip, ct);
            }
            else
            {
                await payload.CopyToAsync(targetStream, ct);
            }
            // Recheck after the potentially long copy and gzip trailer disposal, before
            // the atomic writer can publish through this destination's parent chain.
            targetGuard.EnsurePath(target);
        }, ct);
    }

    private async Task<string> CopyWithVerificationAsync(string source, string target, TierConfig tierConfig,
        RootedPathGuard targetGuard, CancellationToken ct)
    {
        var sourceHash = await ComputeLogicalPayloadHashAsync(source, _sourceGuard, ct).ConfigureAwait(false);

        // Copy file
        await CopyFileAsync(source, target, tierConfig, targetGuard, ct).ConfigureAwait(false);

        var targetHash = await ComputeLogicalPayloadHashAsync(target, targetGuard, ct).ConfigureAwait(false);
        if (!sourceHash.AsSpan().SequenceEqual(targetHash))
        {
            targetGuard.EnsurePath(target);
            File.Delete(target);
            throw new IOException($"Checksum verification failed while migrating '{source}' to '{target}'.");
        }

        return Convert.ToHexStringLower(sourceHash);
    }

    private Task RecordTransitionAsync(
        string sourcePath,
        long sourceBytes,
        TierConfig targetTier,
        string? targetPath,
        long? targetBytes,
        string? payloadSha256,
        string outcome,
        bool sourceRetained,
        string? detail,
        CancellationToken ct)
    {
        var location = MarketDataStorageLocation.Resolve(_options, sourcePath);
        var receipt = new MarketDataTierTransitionReceipt(
            MarketDataTierTransitionLog.SchemaVersion,
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            location.LogicalPath,
            MarketDataPartitionScope.FromPath(_options, _pathPolicy, sourcePath),
            location.TierName,
            _transitions.DisplayPath(sourcePath),
            targetTier.Name,
            targetPath is null ? null : _transitions.DisplayPath(targetPath),
            sourceBytes,
            targetBytes,
            payloadSha256,
            sourceRetained,
            outcome,
            detail);
        return _transitions.AppendAsync(receipt, ct);
    }

    /// <summary>
    /// Best effort: a failure receipt that cannot be written must not mask the original failure.
    /// Whatever the target holds after a failure is not a verified archive.
    /// </summary>
    private async Task TryRecordFailedTransitionAsync(string sourcePath, TierConfig targetTier, Exception failure)
    {
        try
        {
            var full = Path.GetFullPath(sourcePath);
            var exists = File.Exists(full);
            await RecordTransitionAsync(full, exists ? new FileInfo(full).Length : 0, targetTier, targetPath: null, targetBytes: null,
                payloadSha256: null, MarketDataTierTransitionOutcome.Failed, sourceRetained: exists,
                detail: failure is OperationCanceledException ? "Cancelled before the move completed." : $"{failure.GetType().Name}: {failure.Message}",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The migration result still reports the original failure.
        }
    }

    private SourceKeptReason? SealedReason(ResearchWorkingSetSealedPartitionSnapshot snapshot, string fullPath)
    {
        if (!snapshot.IsComplete)
        {
            return new SourceKeptReason(
                $"{snapshot.Problems.Count} research working-set manifest(s) cannot be read, so whether this partition is sealed is unknown; it was not moved.",
                []);
        }

        var relative = Path.GetRelativePath(_sourceGuard.RootPath, Path.GetFullPath(fullPath)).Replace('\\', '/');
        return snapshot.SealedBy.TryGetValue(relative, out var ids)
            ? new SourceKeptReason(
                $"sealed by active research working set(s) {string.Join(", ", ids)}; moving it would break their replay check. Retire them to allow the move.",
                ids)
            : null;
    }

    private static async Task<byte[]> ComputeLogicalPayloadHashAsync(string path, RootedPathGuard guard, CancellationToken ct)
    {
        guard.EnsurePath(path);
        await using var fileStream = File.OpenRead(path);
        await using var payload = CompressedJsonlStream.Decompress(fileStream, path);
        return await Sha256Digest.ComputeBytesAsync(payload, ct).ConfigureAwait(false);
    }

    private static string RemoveCompressionExtension(string path)
    {
        foreach (var extension in new[] { ".gzip", ".gz", ".zst", ".lz4", ".br" })
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return path[..^extension.Length];
        }
        return path;
    }

    private long EstimateSavings(FileInfo file, TierConfig source, TierConfig target)
    {
        // Estimate compression savings
        if (target.Compression.HasValue && source.Compression != target.Compression)
        {
            return target.Compression switch
            {
                CompressionCodec.Gzip => (long)(file.Length * 0.7), // ~30% savings
                CompressionCodec.Zstd => (long)(file.Length * 0.8), // ~20% additional
                _ => 0
            };
        }
        return 0;
    }
}

/// <summary>
/// Interface for tier migration service.
/// </summary>
public interface ITierMigrationService
{
    Task<MigrationResult> MigrateAsync(string sourcePath, StorageTier targetTier, MigrationOptions options, CancellationToken ct = default);
    Task<MigrationPlan> PlanMigrationAsync(TimeSpan horizon, CancellationToken ct = default);
    StorageTier DetermineTargetTier(string filePath);
    Task<TierStatistics> GetTierStatisticsAsync(CancellationToken ct = default);
}

// Migration types
public sealed record MigrationOptions(
    bool DeleteSource = false,
    bool VerifyChecksum = true,
    bool ConvertFormat = false,
    int ParallelFiles = 4,
    Action<MigrationProgress>? OnProgress = null
);

public sealed record MigrationProgress(
    string CurrentFile,
    int FilesProcessed,
    int TotalFiles,
    long BytesProcessed
);

public sealed record MigrationResult(
    bool Success,
    int FilesProcessed,
    int FilesFailed,
    long BytesProcessed,
    long BytesSaved,
    TimeSpan Duration,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SkippedMigration>? Skipped = null
);

/// <summary>
/// A file a move left in place on purpose (not a failure). The source is intact; if a verified copy
/// was already written it is recorded as <see cref="MarketDataTierTransitionOutcome.CopiedVerified"/>.
/// </summary>
public sealed record SkippedMigration(string SourcePath, string Reason, IReadOnlyList<string> WorkingSetIds);

/// <summary>Why a move kept its source.</summary>
public sealed record SourceKeptReason(string Explanation, IReadOnlyList<string> WorkingSetIds);

public sealed record MigrationPlan(
    DateTimeOffset GeneratedAt,
    TimeSpan Horizon,
    IReadOnlyList<PlannedMigrationAction> Actions,
    long EstimatedBytesToMigrate,
    TimeSpan EstimatedDuration
);

/// <param name="DueAt">
/// When the file reaches its tier's age limit. A plan built with a look-ahead horizon also holds
/// actions that are not due yet; only actions due at or before now should be executed.
/// </param>
public sealed record PlannedMigrationAction(
    string SourcePath,
    StorageTier TargetTier,
    string Reason,
    long SizeBytes,
    TimeSpan FileAge,
    long EstimatedSavings,
    DateTimeOffset? DueAt = null
);

public sealed record FileMigrationResult(
    string SourcePath,
    string TargetPath,
    long OriginalSize,
    long NewSize,
    SourceKeptReason? SourceKeptReason = null
);

public sealed record TierStatistics(
    DateTimeOffset GeneratedAt,
    Dictionary<StorageTier, TierInfo> TierInfo
);

public sealed record TierInfo(
    int FileCount,
    long TotalBytes,
    DateTime? OldestFile,
    DateTime? NewestFile
);
