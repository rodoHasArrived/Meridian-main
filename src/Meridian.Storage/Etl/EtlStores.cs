using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meridian.Core.Logging;
using Meridian.Contracts.Etl;
using Meridian.Storage.Archival;
using Serilog;

namespace Meridian.Storage.Etl;

/// <summary>
/// Stages ETL source streams as files and records their checksums and metadata.
/// </summary>
public sealed class EtlStagingStore : IEtlStagingStore
{
    private readonly ILogger _log = LoggingSetup.ForContext<EtlStagingStore>();
    private readonly string _rootPath;

    public EtlStagingStore(string dataRoot)
    {
        _rootPath = Path.Combine(dataRoot, "_etl", "staging");
        Directory.CreateDirectory(_rootPath);
    }

    public async Task<EtlStagedFile> StageAsync(string jobId, EtlRemoteFile file, Stream sourceStream, CancellationToken ct = default)
    {
        var fileName = ValidateFileName(file.Name);
        var jobPath = Path.Combine(_rootPath, jobId);
        Directory.CreateDirectory(jobPath);
        var destinationPath = Path.Combine(jobPath, fileName);
        string checksum;
        long totalBytes = 0;

        await using (var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.Read, 81920, useAsync: true))
        using (var sha = SHA256.Create())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                sha.TransformBlock(buffer, 0, read, null, 0);
                totalBytes += read;
            }
            sha.TransformFinalBlock([], 0, 0);
            checksum = Convert.ToHexStringLower(sha.Hash!);
        }

        _log.Information("Staged ETL file {FileName} for job {JobId}", file.Name, jobId);
        return new EtlStagedFile
        {
            OriginalPath = file.Path,
            StagedPath = destinationPath,
            FileName = fileName,
            ChecksumSha256 = checksum,
            SizeBytes = totalBytes
        };
    }

    private static string ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidOperationException("ETL staged file name is required.");

        if (!Path.GetFileName(fileName).Equals(fileName, StringComparison.Ordinal) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName is "." or "..")
        {
            throw new InvalidOperationException("ETL staged file name must not contain path segments.");
        }

        return fileName;
    }
}

/// <summary>
/// Retains ETL audit events and resumable job checkpoints under the configured data root.
/// </summary>
public sealed class EtlAuditStore
{
    private readonly string _auditRoot;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = false };

    public EtlAuditStore(string dataRoot)
    {
        _auditRoot = Path.Combine(dataRoot, "_etl", "audit");
        Directory.CreateDirectory(_auditRoot);
    }

    public async Task WriteEventAsync(string jobId, EtlAuditEvent auditEvent, CancellationToken ct = default)
    {
        var path = GetAuditPath(jobId, "events.jsonl");
        await DurableLineAppender.AppendLineAsync(path, JsonSerializer.Serialize(auditEvent, _jsonOptions), ct).ConfigureAwait(false);
    }

    public async Task SaveCheckpointAsync(string jobId, EtlCheckpointToken checkpoint, CancellationToken ct = default)
    {
        var path = GetAuditPath(jobId, "checkpoint.json");
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(checkpoint, _jsonOptions), ct).ConfigureAwait(false);
    }

    public async Task<EtlCheckpointToken?> LoadCheckpointAsync(string jobId, CancellationToken ct = default)
    {
        var path = GetAuditPath(jobId, "checkpoint.json");
        if (!File.Exists(path))
            return null;

        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<EtlCheckpointToken>(json, _jsonOptions);
    }

    public string GetAuditPath(string jobId, string fileName)
        => Path.Combine(_auditRoot, jobId, fileName);
}

/// <summary>
/// Appends rejected ETL records to the job's retained rejection output.
/// </summary>
public sealed class EtlRejectSink
{
    private readonly string _rejectRoot;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = false };

    public EtlRejectSink(string dataRoot)
    {
        _rejectRoot = Path.Combine(dataRoot, "_etl", "rejects");
        Directory.CreateDirectory(_rejectRoot);
    }

    public async Task AppendAsync(string jobId, EtlRejectRecord record, CancellationToken ct = default)
    {
        var path = Path.Combine(_rejectRoot, jobId, "rejects.jsonl");
        await DurableLineAppender.AppendLineAsync(path, JsonSerializer.Serialize(record, _jsonOptions), ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Appends whole JSONL lines to retained logs (ETL audit and reject logs, strategy decision
/// traces). Concurrent appends to the same file are serialized so lines cannot interleave, and
/// each append is flushed to disk before returning so an acknowledged record survives a crash.
/// </summary>
public static class DurableLineAppender
{
    // Striped rather than per-path so the lock table cannot grow with the number of jobs.
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, 64).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    // Windows (and default macOS) file systems are case-insensitive, so differently cased
    // spellings of one path must land on the same stripe or they would not be serialized.
    private static readonly StringComparer PathHashComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    public static async Task AppendLineAsync(string path, string line, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(path);
        var stripe = Stripes[(PathHashComparer.GetHashCode(fullPath) & int.MaxValue) % Stripes.Length];
        var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);

        await stripe.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(fullPath)!;
            var createdDirectory = !Directory.Exists(directory);
            if (createdDirectory)
                Directory.CreateDirectory(directory);
            var createdFile = !File.Exists(fullPath);

            // Once the lock is held the line is written in full: cancelling mid-write could
            // leave a torn record that later readers would have to skip.
            await using var stream = new FileStream(
                fullPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous);
            await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
            await stream.DisposeAsync().ConfigureAwait(false);

            // A flushed file is not durable until its directory entry is: after power loss a
            // never-synced new file (or new job directory) can vanish with acknowledged records.
            // Best effort: the line is already appended, and a throw would make the caller retry
            // and append it twice.
            if (createdFile)
                await AtomicFileWriter.SyncDirectoryAsync(directory, CancellationToken.None).ConfigureAwait(false);
            if (createdDirectory && Path.GetDirectoryName(directory) is { Length: > 0 } parent)
                await AtomicFileWriter.SyncDirectoryAsync(parent, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            stripe.Release();
        }
    }

    /// <summary>
    /// Appends <paramref name="lines"/> as one write and flushes them to disk before returning.
    /// </summary>
    /// <remarks>
    /// A crash can tear only the end of the last write. When the file does not end in a newline,
    /// one is written first, so the torn fragment stays a single unreadable line and the first new
    /// line is not glued onto it. Readers must skip a line they cannot parse.
    /// </remarks>
    public static async Task AppendLinesAsync(string path, IReadOnlyList<string> lines, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count == 0)
            return;

        var fullPath = Path.GetFullPath(path);
        var stripe = Stripes[(PathHashComparer.GetHashCode(fullPath) & int.MaxValue) % Stripes.Length];
        var content = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Contains('\n', StringComparison.Ordinal) || line.Contains('\r', StringComparison.Ordinal))
                throw new ArgumentException("A retained line cannot contain a line break.", nameof(lines));
            content.Append(line).Append('\n');
        }

        await stripe.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(fullPath)!;
            var createdDirectory = !Directory.Exists(directory);
            if (createdDirectory)
                Directory.CreateDirectory(directory);
            var createdFile = !File.Exists(fullPath);

            await using var stream = new FileStream(
                fullPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous);
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                var last = new byte[1];
                var read = await stream.ReadAsync(last, CancellationToken.None).ConfigureAwait(false);
                if (read == 1 && last[0] != (byte)'\n')
                    content.Insert(0, '\n');
            }

            stream.Seek(0, SeekOrigin.End);
            // Once the lock is held the lines are written in full: cancelling mid-write could
            // leave a torn record.
            await stream.WriteAsync(Encoding.UTF8.GetBytes(content.ToString()), CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
            await stream.DisposeAsync().ConfigureAwait(false);

            if (createdFile)
                await AtomicFileWriter.SyncDirectoryAsync(directory, CancellationToken.None).ConfigureAwait(false);
            if (createdDirectory && Path.GetDirectoryName(directory) is { Length: > 0 } parent)
                await AtomicFileWriter.SyncDirectoryAsync(parent, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            stripe.Release();
        }
    }
}
