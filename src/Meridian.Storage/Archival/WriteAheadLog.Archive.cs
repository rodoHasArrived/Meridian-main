using System.IO.Compression;
using Prometheus;

namespace Meridian.Storage.Archival;

// Retention of the compressed copies TruncateAsync leaves in archive/.
public sealed partial class WriteAheadLog
{
    private const string ArchiveDirectoryName = "archive";
    private const string ArchiveSuffix = ".wal.gz";
    private const string DamagedArchiveSuffix = ".wal.damaged.gz";

    // Each candidate is decompressed and verified before it may be deleted. The bound keeps the
    // first pass over a large existing backlog from holding up truncation; later passes continue.
    private const int MaxArchivesPrunedPerPass = 8;
    private static readonly TimeSpan ArchivePruneInterval = TimeSpan.FromHours(1);

    private static readonly Gauge WalArchiveBytes = Metrics.CreateGauge(
        "mdc_wal_archive_bytes",
        "Bytes of archived WAL segments on disk, by WAL directory name",
        new GaugeConfiguration { LabelNames = ["wal"] });

    // Guarded by _truncateLock.
    private DateTime _nextArchivePruneUtc = DateTime.MinValue;

    /// <summary>
    /// Deletes archives past <see cref="WalOptions.ArchiveRetention"/> or, oldest first, beyond
    /// <see cref="WalOptions.ArchiveMaxBytes"/>. An archive with any damaged record or payload is
    /// renamed to <c>*.wal.damaged.gz</c> and kept: it is the only evidence of what was lost.
    /// Assumes the caller holds <see cref="_truncateLock"/>.
    /// </summary>
    private async Task PruneArchivesAsync(bool archivedNow, CancellationToken ct)
    {
        if (!_options.ArchiveAfterTruncate || (!archivedNow && DateTime.UtcNow < _nextArchivePruneUtc))
            return;

        var archiveDirectory = new DirectoryInfo(Path.Combine(_walDirectory, ArchiveDirectoryName));
        var more = false;
        try
        {
            if (archiveDirectory.Exists && (_options.ArchiveRetention is not null || _options.ArchiveMaxBytes is not null))
                more = await PruneArchivesCoreAsync(archiveDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Truncation already succeeded; a file that cannot be removed now is retried later.
            _log.Warning(ex, "Could not prune WAL archives in {ArchiveDirectory}; it will be retried", archiveDirectory.FullName);
        }

        _nextArchivePruneUtc = more ? DateTime.MinValue : DateTime.UtcNow + ArchivePruneInterval;
        archiveDirectory.Refresh();
        WalArchiveBytes
            .WithLabels(Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_walDirectory))))
            .Set(archiveDirectory.Exists ? archiveDirectory.EnumerateFiles().Sum(static f => f.Length) : 0);
    }

    // Returns whether prunable archives remain because the pass reached its bound.
    private async Task<bool> PruneArchivesCoreAsync(DirectoryInfo archiveDirectory, CancellationToken ct)
    {
        var archives = archiveDirectory.EnumerateFiles("*" + ArchiveSuffix)
            .OrderBy(static f => f.LastWriteTimeUtc)
            .ThenBy(static f => f.Name, StringComparer.Ordinal)
            .ToList();
        var remainingBytes = archives.Sum(static f => f.Length);
        var cutoff = DateTime.UtcNow - _options.ArchiveRetention;
        var handled = 0;

        foreach (var archive in archives)
        {
            var expired = cutoff is not null && archive.LastWriteTimeUtc < cutoff;
            if (!expired && !(remainingBytes > _options.ArchiveMaxBytes))
                return false;
            if (handled++ == MaxArchivesPrunedPerPass)
                return true;

            ct.ThrowIfCancellationRequested();
            var length = archive.Length;
            if (await IsArchiveIntactAsync(archive.FullName, ct).ConfigureAwait(false))
            {
                archive.Delete();
                _log.Information("Deleted WAL archive {Archive} ({Bytes} bytes) under archive retention", archive.FullName, length);
            }
            else
            {
                var keptPath = archive.FullName[..^ArchiveSuffix.Length] + DamagedArchiveSuffix;
                File.Move(archive.FullName, keptPath, overwrite: false);
                _log.Warning("WAL archive {Archive} holds damaged records and is kept as {KeptPath}", archive.Name, keptPath);
            }

            remainingBytes -= length;
        }

        return false;
    }

    private async Task<bool> IsArchiveIntactAsync(string archivePath, CancellationToken ct)
    {
        try
        {
            await using var file = File.OpenRead(archivePath);
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            await foreach (var record in ScanSegmentAsync(gzip, ct).ConfigureAwait(false))
            {
                if (record is null ||
                    (record.RecordType != "COMMIT" && _options.IsPayloadReadable?.Invoke(record) == false))
                {
                    return false;
                }
            }

            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
