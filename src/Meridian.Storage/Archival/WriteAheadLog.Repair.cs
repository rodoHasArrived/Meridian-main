using System.Globalization;
using System.Text;

namespace Meridian.Storage.Archival;

// Segment repair: scan, quarantine of originals, and in-place rewrite.
public sealed partial class WriteAheadLog
{
    private const string QuarantineDirectoryName = "quarantine";
    private const string RepairTempSuffix = ".repair";
    private const int MaxRepairFindings = 1000;

    /// <summary>
    /// Repairs all WAL files by scanning every record, validating checksums,
    /// and rewriting segments that contain corrupted records with only their valid records.
    /// The original of every rewritten segment is first copied to the <c>quarantine</c>
    /// subdirectory, so the corrupt bytes stay available for inspection.
    /// </summary>
    /// <remarks>
    /// An interrupted final write (an unterminated, unparseable last line) is reported as an
    /// incomplete tail, not as corruption, and does not cause a rewrite: recovery already
    /// ignores it.
    /// </remarks>
    /// <exception cref="WalDirectoryInUseException">Another live instance owns the directory.</exception>
    public async Task<WalRepairResult> RepairAsync(CancellationToken ct = default)
    {
        // A repair rewrites segments in place, which is only safe when no other process can be
        // writing them; an instance that never initialized cannot tell which segment is live.
        AcquireOwnership();
        // Truncation deletes and rewrites committed segments. Rewriting a segment while a
        // truncation runs could restore records it has just removed, so they would replay.
        await _truncateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RepairCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _truncateLock.Release();
        }
    }

    private async Task<WalRepairResult> RepairCoreAsync(CancellationToken ct)
    {
        _log.Information("Starting WAL repair in {WalDirectory}", _walDirectory);

        // A repair that died between writing its temp file and the rename leaves the temp
        // behind. The original segment is intact, so the leftover is only clutter.
        foreach (var stale in Directory.GetFiles(_walDirectory, "*.wal" + RepairTempSuffix))
            File.Delete(stale);

        var walFiles = Directory.GetFiles(_walDirectory, "*.wal")
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        int totalRecords = 0;
        int validRecords = 0;
        int corruptedRecords = 0;
        int incompleteTails = 0;
        int repairedFiles = 0;
        var quarantined = new List<string>();
        var findings = new List<WalRepairFinding>();

        void AddFinding(string file, int lineNumber, WalRepairFindingKind kind, long? sequence)
        {
            if (findings.Count < MaxRepairFindings)
                findings.Add(new WalRepairFinding(Path.GetFileName(file), lineNumber, kind, sequence));
        }

        foreach (var walFile in walFiles)
        {
            ct.ThrowIfCancellationRequested();

            // Skip the currently active WAL file entirely; it may still be open for writes.
            if (string.Equals(walFile, _currentWalPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The file that was open at crash time is still worth scanning so callers get an
            // accurate corruption/retention report, but it is not eligible for in-place rewrite.
            var canRewriteInPlace = !string.Equals(
                walFile,
                _lastRecoveredWalPath,
                StringComparison.OrdinalIgnoreCase);

            var fileValidRecords = new List<WalRecord>();
            int fileCorruptedCount = 0;
            var retainedHeader = string.Empty;

            // Read the raw file directly to count both valid and corrupted records,
            // rather than going through ReadWalFileAsync which filters corrupted ones out.
            await using (var stream = new FileStream(
                walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var terminatedTail = IsTailTerminated(stream);
                using var reader = new StreamReader(stream);

                // Read and validate header
                var header = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (header == null || !TryParseWalHeader(header, out var version))
                {
                    _log.Warning("Skipping WAL file with invalid or unsupported header during repair: {File}", walFile);
                    AddFinding(walFile, 1, WalRepairFindingKind.InvalidHeader, null);
                    continue;
                }
                retainedHeader = header;

                var lineNumber = 1;
                while (!reader.EndOfStream)
                {
                    // Cancellation must throw, never end the scan early: a partial list of
                    // valid records would otherwise be written back as the whole segment.
                    ct.ThrowIfCancellationRequested();

                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    lineNumber++;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    // Same rule as recovery: an invalid, unterminated final line is a write the
                    // crash interrupted before it was acknowledged, not a damaged record.
                    var incompleteTail = !terminatedTail && reader.EndOfStream;

                    long? parsedSequence = null;
                    WalRecord? record = null;
                    var parts = line.Split('|', 5);
                    if (parts.Length >= 5 &&
                        long.TryParse(parts[0], out var sequence) &&
                        DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
                    {
                        parsedSequence = sequence;
                        var expectedChecksum = WalChecksum.Compute(sequence, timestamp, parts[2], parts[4], version);
                        if (string.Equals(parts[3], expectedChecksum, StringComparison.Ordinal))
                        {
                            record = new WalRecord
                            {
                                Sequence = sequence,
                                Timestamp = timestamp,
                                RecordType = parts[2],
                                Checksum = parts[3],
                                Payload = parts[4]
                            };
                        }
                    }

                    if (record is not null)
                    {
                        totalRecords++;
                        validRecords++;
                        fileValidRecords.Add(record);
                        continue;
                    }

                    if (incompleteTail)
                    {
                        incompleteTails++;
                        AddFinding(walFile, lineNumber, WalRepairFindingKind.IncompleteTail, null);
                        _log.Information(
                            "Repair: incomplete final write in {File} is not corruption and is left in place",
                            walFile);
                        continue;
                    }

                    totalRecords++;
                    fileCorruptedCount++;
                    corruptedRecords++;
                    AddFinding(walFile, lineNumber, WalRepairFindingKind.CorruptRecord, parsedSequence);
                    _log.Warning(
                        "Repair: corrupted record at line {Line} (sequence {Sequence}) in {File}",
                        lineNumber, parsedSequence, walFile);
                }
            }

            // Only rewrite files that are eligible for in-place repair and actually contain corruption.
            if (fileCorruptedCount > 0 && canRewriteInPlace)
            {
                var tempPath = walFile + RepairTempSuffix;

                await using (var outStream = new FileStream(
                    tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 64 * 1024, FileOptions.WriteThrough | FileOptions.Asynchronous))
                {
                    await using var writer = new StreamWriter(outStream, Encoding.UTF8, bufferSize: 32 * 1024);

                    // Write header
                    await writer.WriteLineAsync(retainedHeader);

                    // Write valid records
                    foreach (var record in fileValidRecords)
                    {
                        ct.ThrowIfCancellationRequested();
                        var recordLine = $"{record.Sequence}|{record.Timestamp:O}|{record.RecordType}|{record.Checksum}|{record.Payload}";
                        await writer.WriteLineAsync(recordLine);
                    }

                    await writer.FlushAsync();

                    // Force the repaired contents to physical disk before the atomic rename, so a
                    // crash immediately after the rename cannot surface a temp file whose bytes
                    // never left the OS cache. Mirrors the truncate path's flush-to-disk.
                    await outStream.FlushAsync(ct).ConfigureAwait(false);
                    outStream.Flush(flushToDisk: true);
                }

                // The rename below destroys the corrupt lines. Keep the original first, as
                // recovery and truncation do for files they cannot trust; if the copy cannot be
                // made durable the segment is left exactly as it was.
                string quarantinePath;
                try
                {
                    quarantinePath = await QuarantineOriginalAsync(walFile, ct).ConfigureAwait(false);
                }
                catch
                {
                    File.Delete(tempPath);
                    throw;
                }
                quarantined.Add(quarantinePath);

                // Replace the original with the repaired file in a single atomic rename.
                // A prior File.Delete + File.Move sequence had a crash window between the two
                // calls in which the WAL file could be lost entirely; File.Move(overwrite: true)
                // is an atomic replace on the same volume.
                File.Move(tempPath, walFile, overwrite: true);

                // Make the rename durable so the repaired file survives a crash or power loss.
                // post-commit (the repaired file is already in place): must not observe cancellation.
                await AtomicFileWriter.SyncDirectoryAsync(
                    Path.GetDirectoryName(walFile) ?? _walDirectory, CancellationToken.None);

                repairedFiles++;

                _log.Information(
                    "Repaired WAL file {File}: kept {ValidCount} records, removed {CorruptedCount} corrupted; original kept at {QuarantinePath}",
                    walFile, fileValidRecords.Count, fileCorruptedCount, quarantinePath);
            }
            else if (fileCorruptedCount > 0)
            {
                _log.Information(
                    "Scanned WAL file {File}: kept {ValidCount} records and found {CorruptedCount} corrupted, but skipped in-place rewrite because it was the last recovered file",
                    walFile, fileValidRecords.Count, fileCorruptedCount);
            }
        }

        var result = new WalRepairResult(totalRecords, validRecords, corruptedRecords, repairedFiles)
        {
            IncompleteTailRecords = incompleteTails,
            QuarantinedFiles = quarantined,
            Findings = findings
        };

        _log.Information(
            "WAL repair complete: {TotalRecords} total, {ValidRecords} valid, {CorruptedRecords} corrupted, {IncompleteTails} incomplete tails, {RepairedFiles} files repaired",
            result.TotalRecords, result.ValidRecords, result.CorruptedRecords, result.IncompleteTailRecords, result.RepairedFiles);

        return result;
    }

    // Copies a segment that is about to be rewritten into the quarantine subdirectory and makes
    // the copy durable. Top-level "*.wal" listings never see it: it lives one level down and
    // does not carry the segment extension.
    private async Task<string> QuarantineOriginalAsync(string walFile, CancellationToken ct)
    {
        var quarantineDirectory = Path.Combine(_walDirectory, QuarantineDirectoryName);
        var created = !Directory.Exists(quarantineDirectory);
        Directory.CreateDirectory(quarantineDirectory);

        var baseName = $"{Path.GetFileName(walFile)}.{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}";
        var quarantinePath = Path.Combine(quarantineDirectory, baseName + ".quarantined");
        for (var disambiguator = 1; File.Exists(quarantinePath); disambiguator++)
            quarantinePath = Path.Combine(quarantineDirectory, $"{baseName}_{disambiguator}.quarantined");

        await using (var source = new FileStream(
            walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var destination = new FileStream(
            quarantinePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous))
        {
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            await destination.FlushAsync(ct).ConfigureAwait(false);
            destination.Flush(flushToDisk: true);
        }

        await AtomicFileWriter.SyncDirectoryOrThrowAsync(quarantineDirectory, ct).ConfigureAwait(false);
        if (created)
            await AtomicFileWriter.SyncDirectoryOrThrowAsync(_walDirectory, ct).ConfigureAwait(false);

        return quarantinePath;
    }
}

/// <summary>
/// Result of a WAL repair operation.
/// </summary>
public sealed record WalRepairResult(
    int TotalRecords,
    int ValidRecords,
    int CorruptedRecords,
    int RepairedFiles)
{
    /// <summary>
    /// Interrupted final writes found: an unterminated, unparseable last line. These are not
    /// corruption, are not counted in <see cref="TotalRecords"/>, and are left in place.
    /// </summary>
    public int IncompleteTailRecords { get; init; }

    /// <summary>Full paths of the original segments copied aside before being rewritten.</summary>
    public IReadOnlyList<string> QuarantinedFiles { get; init; } = [];

    /// <summary>Where each problem was found, capped at the first 1000.</summary>
    public IReadOnlyList<WalRepairFinding> Findings { get; init; } = [];
}

/// <summary>What a repair scan found at one location.</summary>
public enum WalRepairFindingKind
{
    /// <summary>A complete line that is malformed or fails its checksum.</summary>
    CorruptRecord,

    /// <summary>An interrupted final write; harmless and ignored by recovery.</summary>
    IncompleteTail,

    /// <summary>The segment header is missing, invalid or an unsupported version; the file was not scanned.</summary>
    InvalidHeader
}

/// <summary>One location reported by a repair scan.</summary>
/// <param name="File">Segment file name.</param>
/// <param name="LineNumber">1-based line number in the segment; the header is line 1.</param>
/// <param name="Kind">What was found.</param>
/// <param name="Sequence">The record's sequence number when it could still be parsed.</param>
public sealed record WalRepairFinding(string File, int LineNumber, WalRepairFindingKind Kind, long? Sequence);
