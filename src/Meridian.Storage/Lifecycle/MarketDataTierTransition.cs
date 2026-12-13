using System.Collections.Concurrent;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Lifecycle;

/// <summary>What happened to one market-data file a tier migration handled.</summary>
public static class MarketDataTierTransitionOutcome
{
    /// <summary>
    /// The target was written and its decompressed payload hash matched the source. Written before
    /// the source is deleted; the move is complete when the source no longer exists.
    /// </summary>
    public const string Moved = "Moved";

    /// <summary>The target was written and verified; the source was intentionally kept.</summary>
    public const string CopiedVerified = "CopiedVerified";

    /// <summary>The target was written without a payload comparison; the source was kept.</summary>
    public const string CopiedUnverified = "CopiedUnverified";

    /// <summary>The migration did not complete. Nothing in the target is a verified archive.</summary>
    public const string Failed = "Failed";
}

/// <summary>
/// Evidence retained for one market-data file a tier migration handled. The logical path is the
/// tier-independent identity of the partition; it does not change when the file changes tier or
/// compression.
/// </summary>
/// <param name="LogicalPayloadSha256">SHA-256 of the decompressed payload of the source, as compared
/// with the target. Null when the copy was not verified or the migration failed before hashing.</param>
/// <param name="SourceRetained">Whether the source still existed when the receipt was written.</param>
public sealed record MarketDataTierTransitionReceipt(
    int SchemaVersion,
    string ReceiptId,
    DateTimeOffset RecordedAtUtc,
    string LogicalPath,
    MarketDataPartitionScope Scope,
    string? SourceTier,
    string SourceRelativePath,
    string TargetTier,
    string? TargetRelativePath,
    long SourceBytes,
    long? TargetBytes,
    string? LogicalPayloadSha256,
    bool SourceRetained,
    string Outcome,
    string? Detail);

/// <summary>
/// Append-only log of tier transitions at <see cref="MarketDataLifecyclePaths.TierTransitionReceiptsPath"/>.
/// </summary>
/// <remarks>
/// The log gains one line per migrated file, so it appends in place with
/// <see cref="JsonlAppendWriter"/> (fsynced before returning) rather than rewriting the whole file per
/// receipt. Appends to one path are serialized within the process. A crash mid-append can leave one
/// torn final line that was never acknowledged; readers skip it and the next append truncates it.
/// </remarks>
public sealed class MarketDataTierTransitionLog
{
    public const int SchemaVersion = 1;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> AppendGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _storageRoot;
    private readonly string _path;

    public MarketDataTierTransitionLog(string storageRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        _storageRoot = Path.GetFullPath(storageRoot);
        _path = MarketDataLifecyclePaths.TierTransitionReceiptsPath(storageRoot);
    }

    public string LogPath => _path;

    /// <summary>A path relative to the storage root when the file lies inside it, otherwise the full path.</summary>
    public string DisplayPath(string fullPath)
    {
        var relative = Path.GetRelativePath(_storageRoot, Path.GetFullPath(fullPath));
        return (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? Path.GetFullPath(fullPath)
            : relative).Replace('\\', '/');
    }

    /// <summary>Resolves a path written by <see cref="DisplayPath"/>.</summary>
    public string ResolvePath(string displayPath) =>
        Path.IsPathRooted(displayPath) ? displayPath : Path.GetFullPath(Path.Combine(_storageRoot, displayPath));

    public async Task AppendAsync(MarketDataTierTransitionReceipt receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var line = JsonSerializer.Serialize(receipt, MarketDataLifecycleJsonContext.Default.MarketDataTierTransitionReceipt);
        var gate = AppendGates.GetOrAdd(_path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await JsonlAppendWriter.AppendLinesAsync(_path, [line], ct).ConfigureAwait(false);
            // A move can delete the original as soon as this append returns. Confirm both
            // the log entry and the lifecycle directory, including after an interrupted creation.
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(Path.GetDirectoryName(_path)!, ct).ConfigureAwait(false);
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_storageRoot, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads every retained receipt in write order. A receipt with an unsupported schema version is
    /// refused rather than reinterpreted.
    /// </summary>
    public async Task<IReadOnlyList<MarketDataTierTransitionReceipt>> ReadAllAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_path))
            return [];

        string content;
        await using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
            content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        // Only newline-terminated lines were acknowledged. A trailing fragment is a torn append.
        var lastNewline = content.LastIndexOf('\n');
        var committed = lastNewline < 0 ? string.Empty : content[..(lastNewline + 1)];

        var receipts = new List<MarketDataTierTransitionReceipt>();
        var lineNumber = 0;
        foreach (var line in committed.Split('\n'))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            MarketDataTierTransitionReceipt? receipt;
            try
            {
                receipt = JsonSerializer.Deserialize(line, MarketDataLifecycleJsonContext.Default.MarketDataTierTransitionReceipt);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Tier transition receipt on line {lineNumber} cannot be read: {ex.Message}", ex);
            }

            if (receipt is null)
                throw new InvalidDataException($"Tier transition receipt on line {lineNumber} is empty.");
            if (receipt.SchemaVersion != SchemaVersion)
            {
                throw new InvalidDataException(
                    $"Tier transition receipt on line {lineNumber} has schema version {receipt.SchemaVersion}; this host reads version {SchemaVersion}.");
            }

            receipts.Add(receipt);
        }

        return receipts;
    }
}

/// <summary>How the current copy of an archived partition compares with its retained receipt.</summary>
public enum MarketDataArchiveIntegrityStatus : byte
{
    /// <summary>The archived file exists and its decompressed payload matches the receipt hash.</summary>
    Verified,

    /// <summary>The archived file no longer exists where the receipt put it.</summary>
    Missing,

    /// <summary>The archived file exists but its payload no longer matches the receipt hash.</summary>
    Altered,

    /// <summary>The archived file cannot be read or decompressed.</summary>
    Unreadable,

    /// <summary>The receipt has no payload hash (an unverified copy), so the file cannot be checked.</summary>
    Unverifiable
}

/// <summary>The integrity check of one archived logical partition.</summary>
public sealed record MarketDataArchiveIntegrityItem(
    string LogicalPath,
    MarketDataPartitionScope Scope,
    string TargetTier,
    string TargetRelativePath,
    string ReceiptId,
    DateTimeOffset ArchivedAtUtc,
    string? ExpectedSha256,
    string? ActualSha256,
    bool SourceStillPresent,
    MarketDataArchiveIntegrityStatus Status,
    string Explanation);

/// <summary>A failed migration recorded in the receipt log.</summary>
public sealed record MarketDataFailedTierTransition(
    string LogicalPath,
    string SourceRelativePath,
    string TargetTier,
    bool SourceRetained,
    DateTimeOffset RecordedAtUtc,
    string? Detail);

/// <summary>Result of re-checking archived partitions against their retained receipts.</summary>
public sealed record MarketDataArchiveIntegrityReport(
    DateTimeOffset CheckedAtUtc,
    int TotalReceipts,
    int ArchivedPartitionCount,
    int CheckedCount,
    bool Truncated,
    int VerifiedCount,
    int MissingCount,
    int AlteredCount,
    int UnreadableCount,
    int UnverifiableCount,
    IReadOnlyList<MarketDataArchiveIntegrityItem> Items,
    IReadOnlyList<MarketDataFailedTierTransition> FailedTransitions,
    IReadOnlyList<string> Limitations);

/// <summary>
/// Re-checks archived market-data partitions against the receipts tier migration retained. Read-only:
/// it opens and hashes archived files and changes nothing.
/// </summary>
public sealed class MarketDataArchiveIntegrityChecker
{
    /// <summary>Most archived partitions one check hashes.</summary>
    public const int MaxCheckedPartitions = 1000;

    private readonly MarketDataTierTransitionLog _log;
    private readonly TimeProvider _time;

    public MarketDataArchiveIntegrityChecker(string storageRoot, TimeProvider? timeProvider = null)
    {
        _log = new MarketDataTierTransitionLog(storageRoot);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Checks the latest successful transition of each logical partition, newest first. A later
    /// failed attempt does not hide an earlier verified archive.
    /// </summary>
    public async Task<MarketDataArchiveIntegrityReport> CheckAsync(int maxItems = 200, CancellationToken ct = default)
    {
        maxItems = Math.Clamp(maxItems, 1, MaxCheckedPartitions);
        var receipts = await _log.ReadAllAsync(ct).ConfigureAwait(false);

        var latestArchive = new Dictionary<string, MarketDataTierTransitionReceipt>(StringComparer.Ordinal);
        foreach (var receipt in receipts)
        {
            if (receipt.Outcome != MarketDataTierTransitionOutcome.Failed && receipt.TargetRelativePath is not null)
                latestArchive[receipt.LogicalPath] = receipt;
        }

        var ordered = latestArchive.Values
            .OrderByDescending(static receipt => receipt.RecordedAtUtc)
            .ThenBy(static receipt => receipt.LogicalPath, StringComparer.Ordinal)
            .ToArray();
        var selected = ordered.Take(maxItems).ToArray();

        var items = new List<MarketDataArchiveIntegrityItem>(selected.Length);
        foreach (var receipt in selected)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(await CheckOneAsync(receipt, ct).ConfigureAwait(false));
        }

        var archived = latestArchive.Keys.ToHashSet(StringComparer.Ordinal);
        var failed = receipts
            .Where(static receipt => receipt.Outcome == MarketDataTierTransitionOutcome.Failed)
            .GroupBy(static receipt => receipt.LogicalPath, StringComparer.Ordinal)
            .Select(static group => group.Last())
            // A failure followed by a successful retry is history, not an open problem.
            .Where(receipt => !latestArchive.TryGetValue(receipt.LogicalPath, out var ok) || ok.RecordedAtUtc < receipt.RecordedAtUtc)
            .OrderByDescending(static receipt => receipt.RecordedAtUtc)
            .Take(maxItems)
            .Select(static receipt => new MarketDataFailedTierTransition(
                receipt.LogicalPath, receipt.SourceRelativePath, receipt.TargetTier, receipt.SourceRetained, receipt.RecordedAtUtc, receipt.Detail))
            .ToArray();

        var limitations = new List<string>
        {
            "Read-only: archived files were opened and hashed; nothing was moved, deleted or changed.",
            "Only transitions recorded by tier migration are checked. Files moved by other means, or before receipts were kept, are not listed.",
            "A verified hash shows the archived bytes match what was archived; it does not show the original observations were correct."
        };
        if (ordered.Length > selected.Length)
            limitations.Add($"Only the {selected.Length} most recently archived of {ordered.Length} partitions were checked.");
        if (archived.Count == 0)
            limitations.Add("No archived partitions are recorded.");

        return new MarketDataArchiveIntegrityReport(
            _time.GetUtcNow(),
            receipts.Count,
            ordered.Length,
            items.Count,
            ordered.Length > selected.Length,
            items.Count(static item => item.Status == MarketDataArchiveIntegrityStatus.Verified),
            items.Count(static item => item.Status == MarketDataArchiveIntegrityStatus.Missing),
            items.Count(static item => item.Status == MarketDataArchiveIntegrityStatus.Altered),
            items.Count(static item => item.Status == MarketDataArchiveIntegrityStatus.Unreadable),
            items.Count(static item => item.Status == MarketDataArchiveIntegrityStatus.Unverifiable),
            items,
            failed,
            limitations);
    }

    private async Task<MarketDataArchiveIntegrityItem> CheckOneAsync(MarketDataTierTransitionReceipt receipt, CancellationToken ct)
    {
        var targetPath = _log.ResolvePath(receipt.TargetRelativePath!);
        var sourcePresent = File.Exists(_log.ResolvePath(receipt.SourceRelativePath));

        MarketDataArchiveIntegrityItem Item(MarketDataArchiveIntegrityStatus status, string? actual, string explanation) => new(
            receipt.LogicalPath, receipt.Scope, receipt.TargetTier, receipt.TargetRelativePath!, receipt.ReceiptId,
            receipt.RecordedAtUtc, receipt.LogicalPayloadSha256, actual, sourcePresent, status, explanation);

        if (!File.Exists(targetPath))
        {
            return Item(MarketDataArchiveIntegrityStatus.Missing, null, sourcePresent
                ? "The archived copy is gone; the original file is still present."
                : "The archived copy is gone and the original was removed by the move. Only an independent backup can restore it.");
        }

        string actual;
        try
        {
            await using var stream = File.OpenRead(targetPath);
            await using var payload = CompressedJsonlStream.Decompress(stream, targetPath);
            actual = await Sha256Digest.ComputeAsync(payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Item(MarketDataArchiveIntegrityStatus.Unreadable, null, $"The archived copy cannot be read: {ex.Message}");
        }

        if (receipt.LogicalPayloadSha256 is null)
        {
            return Item(MarketDataArchiveIntegrityStatus.Unverifiable, actual,
                "This copy was made without verification, so there is no archived hash to compare with.");
        }

        return string.Equals(actual, receipt.LogicalPayloadSha256, StringComparison.OrdinalIgnoreCase)
            ? Item(MarketDataArchiveIntegrityStatus.Verified, actual, "The archived data matches the hash recorded when it was archived.")
            : Item(MarketDataArchiveIntegrityStatus.Altered, actual, "The archived data no longer matches the hash recorded when it was archived.");
    }
}
