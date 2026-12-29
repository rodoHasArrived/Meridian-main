using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Lifecycle;

/// <summary>Whether an archived market-data partition can be brought back to active storage.</summary>
public enum MarketDataArchiveRetrievalReadiness : byte
{
    /// <summary>A verified archive exists, matches its receipt, and the original location is free.</summary>
    Retrievable,

    /// <summary>A file already exists at the original location; nothing needs to be retrieved.</summary>
    AlreadyAvailable,

    /// <summary>No successful tier transition is recorded for this logical partition.</summary>
    NoArchiveRecorded,

    /// <summary>The archived copy is gone from where its receipt put it.</summary>
    ArchiveMissing,

    /// <summary>The archived copy no longer matches the hash recorded when it was archived.</summary>
    ArchiveAltered,

    /// <summary>The archived copy cannot be opened or decompressed.</summary>
    ArchiveUnreadable,

    /// <summary>The archive was copied without verification, so equivalence cannot be proven.</summary>
    ArchiveUnverifiable,

    /// <summary>The receipt's original location is outside storage, in a system directory, or names a different partition.</summary>
    DestinationNotPermitted,

    /// <summary>The original representation is not one retrieval can write (only .jsonl and gzip are).</summary>
    UnsupportedRepresentation
}

/// <summary>
/// Read-only assessment of retrieving one archived partition. Binds a later retrieval to
/// <see cref="ReceiptId"/>: a retrieval naming a different receipt is refused as stale.
/// </summary>
public sealed record MarketDataArchiveRetrievalPreview(
    DateTimeOffset PreparedAtUtc,
    string LogicalPath,
    MarketDataPartitionScope? Scope,
    string? ReceiptId,
    DateTimeOffset? ArchivedAtUtc,
    string? ArchiveTier,
    string? ArchiveRelativePath,
    long? ArchiveBytes,
    string? DestinationTier,
    string? DestinationRelativePath,
    string? ExpectedSha256,
    string? ActualSha256,
    MarketDataArchiveRetrievalReadiness Readiness,
    bool CanRetrieve,
    string Explanation,
    IReadOnlyList<string> Limitations);

/// <summary>An authorized request to retrieve the archive a preview described.</summary>
/// <param name="ExpectedReceiptId">The <see cref="MarketDataArchiveRetrievalPreview.ReceiptId"/> the operator reviewed.</param>
public sealed record MarketDataArchiveRetrievalRequest(string LogicalPath, string ExpectedReceiptId, string Reason);

/// <summary>What a retrieval request did.</summary>
public enum MarketDataArchiveRetrievalStatus : byte
{
    /// <summary>A verified copy now exists at the original location; the archive is untouched.</summary>
    Retrieved,

    /// <summary>The refreshed assessment did not allow retrieval; nothing was written.</summary>
    Refused,

    /// <summary>The archive receipt changed since the preview; nothing was written.</summary>
    StalePreview,

    /// <summary>Retrieval started but did not complete; nothing was placed at the original location.</summary>
    Failed
}

/// <summary>Result of a retrieval request.</summary>
public sealed record MarketDataArchiveRetrievalResult(
    MarketDataArchiveRetrievalStatus Status,
    string? RetrievalId,
    string? DestinationRelativePath,
    string? MaterializedSha256,
    long? MaterializedBytes,
    string Explanation,
    MarketDataArchiveRetrievalPreview Assessment);

/// <summary>
/// Evidence retained for a retrieval. An <c>Intent</c> line is written before anything is placed at
/// the original location; an <c>Outcome</c> line after. An intent without an outcome is an
/// interrupted retrieval.
/// </summary>
public sealed record MarketDataArchiveRetrievalReceipt(
    int SchemaVersion,
    string RetrievalId,
    string Phase,
    DateTimeOffset RecordedAtUtc,
    string LogicalPath,
    string ArchiveReceiptId,
    string ArchiveRelativePath,
    string DestinationRelativePath,
    string ExpectedSha256,
    string? MaterializedSha256,
    long? MaterializedBytes,
    string Actor,
    string Reason,
    string? Outcome,
    string? Detail);

/// <summary>Append-only log of archive retrievals at <see cref="MarketDataLifecyclePaths.ArchiveRetrievalReceiptsPath"/>.</summary>
public sealed class MarketDataArchiveRetrievalLog
{
    public const int SchemaVersion = 1;
    public const string IntentPhase = "Intent";
    public const string OutcomePhase = "Outcome";
    public const string RetrievedOutcome = "Retrieved";
    public const string FailedOutcome = "Failed";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> AppendGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _path;

    public MarketDataArchiveRetrievalLog(string storageRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        _path = MarketDataLifecyclePaths.ArchiveRetrievalReceiptsPath(storageRoot);
    }

    public string LogPath => _path;

    public async Task AppendAsync(MarketDataArchiveRetrievalReceipt receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var line = JsonSerializer.Serialize(receipt, MarketDataLifecycleJsonContext.Default.MarketDataArchiveRetrievalReceipt);
        var gate = AppendGates.GetOrAdd(_path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await JsonlAppendWriter.AppendLinesAsync(_path, [line], ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Every retained receipt in write order. An unsupported schema version is refused.</summary>
    public async Task<IReadOnlyList<MarketDataArchiveRetrievalReceipt>> ReadAllAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
            return [];

        string content;
        await using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
            content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        // Only newline-terminated lines were acknowledged; a trailing fragment is a torn append.
        var lastNewline = content.LastIndexOf('\n');
        var committed = lastNewline < 0 ? string.Empty : content[..(lastNewline + 1)];
        var receipts = new List<MarketDataArchiveRetrievalReceipt>();
        var lineNumber = 0;
        foreach (var line in committed.Split('\n'))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            MarketDataArchiveRetrievalReceipt? receipt;
            try
            {
                receipt = JsonSerializer.Deserialize(line, MarketDataLifecycleJsonContext.Default.MarketDataArchiveRetrievalReceipt);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Archive retrieval receipt on line {lineNumber} cannot be read: {ex.Message}", ex);
            }

            if (receipt is null)
                throw new InvalidDataException($"Archive retrieval receipt on line {lineNumber} is empty.");
            if (receipt.SchemaVersion != SchemaVersion)
            {
                throw new InvalidDataException(
                    $"Archive retrieval receipt on line {lineNumber} has schema version {receipt.SchemaVersion}; this host reads version {SchemaVersion}.");
            }

            receipts.Add(receipt);
        }

        return receipts;
    }

    /// <summary>Retrieval ids with an intent but no outcome.</summary>
    public static IReadOnlyList<string> InterruptedIds(IReadOnlyList<MarketDataArchiveRetrievalReceipt> receipts)
    {
        var finished = receipts.Where(static r => r.Phase == OutcomePhase).Select(static r => r.RetrievalId).ToHashSet(StringComparer.Ordinal);
        return receipts
            .Where(r => r.Phase == IntentPhase && !finished.Contains(r.RetrievalId))
            .Select(static r => r.RetrievalId)
            .ToArray();
    }
}

/// <summary>
/// Brings an archived market-data partition back to the location it occupied before tier migration
/// moved it, as a verified copy. The archive is never removed or changed, and an existing file is
/// never overwritten.
/// </summary>
/// <remarks>
/// <para>Preview and retrieval are separate operations. <see cref="PreviewAsync"/> only reads.
/// <see cref="RetrieveAsync"/> requires the receipt id the operator reviewed and re-runs the whole
/// assessment under a per-partition gate before writing.</para>
/// <para>The archived copy is hashed against its receipt before anything is written. The payload is
/// materialized beside the destination under a <c>.retrieving</c> name (no market-data reader treats
/// it as data), re-hashed, fsynced and renamed into place without overwrite. If any step fails the
/// staging file is removed and the original location stays empty.</para>
/// <para>Retrieval restores the observations that were archived. It does not show they were correct,
/// and it does not re-establish anything that depended on files moved by other means.</para>
/// </remarks>
public sealed class MarketDataArchiveRetrievalService
{
    private const string StagingSuffix = ".retrieving";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PartitionGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly StorageOptions _options;
    private readonly string _storageRoot;
    private readonly MarketDataTierTransitionLog _transitions;
    private readonly MarketDataArchiveRetrievalLog _retrievals;
    private readonly TimeProvider _time;

    public MarketDataArchiveRetrievalService(StorageOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RootPath);
        _options = options;
        _storageRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));
        _transitions = new MarketDataTierTransitionLog(_storageRoot);
        _retrievals = new MarketDataArchiveRetrievalLog(_storageRoot);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Test seam: runs after the staged copy is verified and before it is moved into place.</summary>
    internal Func<CancellationToken, Task>? BeforePlacement { get; set; }

    /// <summary>
    /// Read-only. Reports whether the latest verified archive of <paramref name="logicalPath"/> can be
    /// retrieved and where it would go. Throws <see cref="InvalidDataException"/> when the tier
    /// transition receipt log cannot be read.
    /// </summary>
    public async Task<MarketDataArchiveRetrievalPreview> PreviewAsync(string logicalPath, CancellationToken ct = default)
    {
        var normalized = NormalizeLogicalPath(logicalPath);
        var receipts = await _transitions.ReadAllAsync(ct).ConfigureAwait(false);
        return await AssessAsync(normalized, receipts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieves the archive a preview described. Throws <see cref="ArgumentException"/> for a missing
    /// reason or logical path, and <see cref="InvalidDataException"/> when a receipt log cannot be read.
    /// </summary>
    public async Task<MarketDataArchiveRetrievalResult> RetrieveAsync(
        MarketDataArchiveRetrievalRequest request,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("A reason is required to retrieve archived data.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.ExpectedReceiptId))
            throw new ArgumentException("The archive receipt id from the preview is required.", nameof(request));

        var logicalPath = NormalizeLogicalPath(request.LogicalPath);
        var gate = PartitionGates.GetOrAdd(_storageRoot + "|" + logicalPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Refresh everything under the gate: a migration, a second retrieval or a writer may have
            // changed the picture since the operator reviewed the preview.
            var receipts = await _transitions.ReadAllAsync(ct).ConfigureAwait(false);
            var assessment = await AssessAsync(logicalPath, receipts, ct).ConfigureAwait(false);

            if (!string.Equals(assessment.ReceiptId, request.ExpectedReceiptId, StringComparison.Ordinal))
            {
                return new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.StalePreview, null, null, null, null,
                    "The archive record changed since the preview was prepared. Review a new preview before retrieving.", assessment);
            }

            if (!assessment.CanRetrieve)
            {
                return new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.Refused, null, null, null, null,
                    assessment.Explanation, assessment);
            }

            return await MaterializeAsync(assessment, request.Reason.Trim(), actor, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MarketDataArchiveRetrievalResult> MaterializeAsync(
        MarketDataArchiveRetrievalPreview assessment,
        string reason,
        string actor,
        CancellationToken ct)
    {
        var archivePath = _transitions.ResolvePath(assessment.ArchiveRelativePath!);
        var destinationPath = _transitions.ResolvePath(assessment.DestinationRelativePath!);
        var expected = assessment.ExpectedSha256!;
        var retrievalId = Guid.NewGuid().ToString("N");
        var directory = Path.GetDirectoryName(destinationPath)!;
        var staging = Path.Combine(directory, "." + Path.GetFileName(destinationPath) + "." + retrievalId + StagingSuffix);

        // Evidence first: if the intent cannot be retained, nothing is written.
        await _retrievals.AppendAsync(Receipt(MarketDataArchiveRetrievalLog.IntentPhase, null, null, null, null), ct).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(directory);
            await using (var target = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await using (var source = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous))
                await using (var payload = CompressedJsonlStream.Decompress(source, archivePath))
                {
                    if (IsGzip(destinationPath))
                    {
                        await using var gzip = new GZipStream(target, CompressionLevel.Optimal, leaveOpen: true);
                        await payload.CopyToAsync(gzip, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await payload.CopyToAsync(target, ct).ConfigureAwait(false);
                    }
                }

                await target.FlushAsync(ct).ConfigureAwait(false);
                target.Flush(flushToDisk: true);
            }

            var staged = await LogicalHashAsync(staging, ct).ConfigureAwait(false);
            if (!Sha256Digest.FixedEquals(staged, expected))
                throw new IOException("The retrieved data does not match the hash recorded when it was archived.");

            if (BeforePlacement is { } hook)
                await hook(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // No overwrite: a file that appeared at the destination since the assessment wins, and
            // this retrieval fails without touching it.
            ExclusiveFilePublisher.PublishNew(staging, destinationPath);
        }
        catch (Exception ex)
        {
            TryDelete(staging);
            var detail = ex is OperationCanceledException
                ? "Cancelled before the retrieved copy was placed."
                : $"{ex.GetType().Name}: {ex.Message}";
            await TryAppendOutcomeAsync(Receipt(MarketDataArchiveRetrievalLog.OutcomePhase, null, null,
                MarketDataArchiveRetrievalLog.FailedOutcome, detail)).ConfigureAwait(false);
            if (ex is OperationCanceledException)
                throw;
            return new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.Failed, retrievalId, null, null, null,
                $"Retrieval did not complete; nothing was placed at the original location and the archive is unchanged. {detail}", assessment);
        }

        // Committed: the verified copy is in place. Post-commit steps do not observe cancellation.
        await AtomicFileWriter.SyncDirectoryAsync(directory, CancellationToken.None).ConfigureAwait(false);
        var bytes = new FileInfo(destinationPath).Length;
        await TryAppendOutcomeAsync(Receipt(MarketDataArchiveRetrievalLog.OutcomePhase, expected, bytes,
            MarketDataArchiveRetrievalLog.RetrievedOutcome, "Verified copy placed at the original location; the archive was kept.")).ConfigureAwait(false);

        return new MarketDataArchiveRetrievalResult(MarketDataArchiveRetrievalStatus.Retrieved, retrievalId,
            assessment.DestinationRelativePath, expected, bytes,
            "The archived data was copied back to its original location and matches the hash recorded when it was archived. The archive was kept.",
            assessment);

        MarketDataArchiveRetrievalReceipt Receipt(string phase, string? materialized, long? size, string? outcome, string? detail) => new(
            MarketDataArchiveRetrievalLog.SchemaVersion, retrievalId, phase, _time.GetUtcNow(), assessment.LogicalPath,
            assessment.ReceiptId!, assessment.ArchiveRelativePath!, assessment.DestinationRelativePath!, expected,
            materialized, size, actor, reason, outcome, detail);
    }

    private async Task TryAppendOutcomeAsync(MarketDataArchiveRetrievalReceipt receipt)
    {
        try
        {
            await _retrievals.AppendAsync(receipt, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The intent stays without an outcome, which reads as an interrupted retrieval.
        }
    }

    private async Task<MarketDataArchiveRetrievalPreview> AssessAsync(
        string logicalPath,
        IReadOnlyList<MarketDataTierTransitionReceipt> receipts,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var limitations = new List<string>
        {
            "Retrieval copies the archive back; the archived copy is never removed or changed.",
            "A verified hash shows the retrieved data is what was archived; it does not show the original observations were correct.",
            "Only partitions archived by tier migration with a retained receipt can be retrieved."
        };

        MarketDataTierTransitionReceipt? latest = null;
        foreach (var receipt in receipts)
        {
            if (receipt.Outcome != MarketDataTierTransitionOutcome.Failed && receipt.TargetRelativePath is not null &&
                string.Equals(receipt.LogicalPath, logicalPath, StringComparison.Ordinal))
            {
                latest = receipt;
            }
        }

        if (latest is null)
        {
            return new MarketDataArchiveRetrievalPreview(now, logicalPath, null, null, null, null, null, null, null, null, null, null,
                MarketDataArchiveRetrievalReadiness.NoArchiveRecorded, false,
                "No completed tier migration is recorded for this partition, so there is no verified archive to retrieve.", limitations);
        }

        var archivePath = _transitions.ResolvePath(latest.TargetRelativePath!);
        var archiveBytes = File.Exists(archivePath) ? new FileInfo(archivePath).Length : (long?)null;

        MarketDataArchiveRetrievalPreview Result(MarketDataArchiveRetrievalReadiness readiness, string? actual, string explanation) => new(
            now, logicalPath, latest.Scope, latest.ReceiptId, latest.RecordedAtUtc, latest.TargetTier, latest.TargetRelativePath,
            archiveBytes, latest.SourceTier, latest.SourceRelativePath, latest.LogicalPayloadSha256, actual, readiness,
            readiness == MarketDataArchiveRetrievalReadiness.Retrievable, explanation, limitations);

        if (!IsPermittedDestination(latest, out var destinationPath, out var destinationProblem))
            return Result(MarketDataArchiveRetrievalReadiness.DestinationNotPermitted, null, destinationProblem);

        if (!IsSupportedRepresentation(destinationPath))
        {
            return Result(MarketDataArchiveRetrievalReadiness.UnsupportedRepresentation, null,
                "The original file format cannot be written by retrieval (only uncompressed and gzip JSONL can).");
        }

        if (File.Exists(destinationPath))
        {
            return Result(MarketDataArchiveRetrievalReadiness.AlreadyAvailable, null,
                "A file already exists at the original location. Retrieval never overwrites it.");
        }

        if (archiveBytes is null)
        {
            return Result(MarketDataArchiveRetrievalReadiness.ArchiveMissing, null,
                "The archived copy is gone from where its receipt put it. Only an independent backup can restore this partition.");
        }

        if (latest.LogicalPayloadSha256 is null)
        {
            return Result(MarketDataArchiveRetrievalReadiness.ArchiveUnverifiable, null,
                "This archive was copied without verification, so a retrieved copy could not be shown to be the archived data.");
        }

        string actual;
        try
        {
            actual = await LogicalHashAsync(archivePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Result(MarketDataArchiveRetrievalReadiness.ArchiveUnreadable, null, $"The archived copy cannot be read: {ex.Message}");
        }

        if (!Sha256Digest.FixedEquals(actual, latest.LogicalPayloadSha256))
        {
            return Result(MarketDataArchiveRetrievalReadiness.ArchiveAltered, actual,
                "The archived data no longer matches the hash recorded when it was archived, so it is not retrieved.");
        }

        if (latest.SourceTier is not null)
        {
            limitations.Add("After retrieval the partition exists in two tiers until one copy is migrated again. Readers that scan " +
                "every tier would see both copies.");
        }

        return Result(MarketDataArchiveRetrievalReadiness.Retrievable, actual,
            "The archive matches its receipt and the original location is free. Retrieval would place a verified copy there.");
    }

    /// <summary>
    /// The receipt's original location must lie inside the storage root or a configured tier, outside
    /// system directories, and name the same logical partition. A receipt edited to point elsewhere
    /// is refused rather than followed.
    /// </summary>
    private bool IsPermittedDestination(MarketDataTierTransitionReceipt receipt, out string destinationPath, out string problem)
    {
        destinationPath = string.Empty;
        problem = string.Empty;
        try
        {
            destinationPath = _transitions.ResolvePath(receipt.SourceRelativePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = "The original location recorded in the receipt is not a valid path.";
            return false;
        }

        var bases = new List<string> { _storageRoot };
        foreach (var tier in _options.Tiering?.Tiers ?? [])
        {
            if (!string.IsNullOrWhiteSpace(tier.Path))
                bases.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tier.Path)));
        }

        var path = destinationPath;
        var inside = bases.Any(root => path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison));
        if (!inside)
        {
            problem = "The original location recorded in the receipt is outside the storage root and every configured tier.";
            return false;
        }

        foreach (var root in bases)
        {
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, PathComparison))
                continue;
            if (MarketDataDispositionAssessor.IsUnderSystemDirectory(root, path) || path.EndsWith(StagingSuffix, PathComparison))
            {
                problem = "The original location recorded in the receipt is a system directory, not market data.";
                return false;
            }

            try
            {
                new RootedPathGuard(root).EnsurePath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problem = "The original location recorded in the receipt crosses a link or is not a safe path.";
                return false;
            }
        }

        if (!string.Equals(MarketDataStorageLocation.Resolve(_options, path).LogicalPath, receipt.LogicalPath, StringComparison.Ordinal))
        {
            problem = "The original location recorded in the receipt names a different partition than the receipt's logical path.";
            return false;
        }

        return true;
    }

    private static bool IsSupportedRepresentation(string path) =>
        path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || IsGzip(path);

    private static bool IsGzip(string path) =>
        path.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jsonl.gzip", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> LogicalHashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        await using var payload = CompressedJsonlStream.Decompress(stream, path);
        return await Sha256Digest.ComputeAsync(payload, ct).ConfigureAwait(false);
    }

    private static string NormalizeLogicalPath(string? logicalPath)
    {
        if (string.IsNullOrWhiteSpace(logicalPath))
            throw new ArgumentException("A logical partition path is required.", nameof(logicalPath));
        var normalized = logicalPath.Trim().Replace('\\', '/');
        if (Path.IsPathRooted(normalized) || normalized.Split('/').Any(static segment => segment is "" or "." or ".."))
            throw new ArgumentException("The logical partition path must be relative and must not contain '.' or '..' segments.", nameof(logicalPath));
        return normalized;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover .retrieving file is never read as market data.
        }
    }
}
