using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Lifecycle;

/// <summary>Recent receipts, newest first, with interrupted runs from the complete history.</summary>
public sealed record MarketDataDispositionReceiptSummary(
    int TotalReceipts,
    IReadOnlyList<string> InterruptedReceiptIds,
    IReadOnlyList<MarketDataDispositionReceipt> Receipts);

/// <summary>Append-only receipt log at <see cref="MarketDataLifecyclePaths.DispositionReceiptsPath"/>.</summary>
/// <remarks>
/// The JSONL file itself is the cross-process lock. A separate checkpoint outside _lifecycle
/// identifies its last durable prefix. A crash may leave complete additional lines, which
/// are validated on the next open. A torn line requires investigation and is never truncated.
/// </remarks>
public sealed class MarketDataDispositionReceiptLog
{
    public const int SchemaVersion = 1;
    public const string IntentPhase = "Intent";
    public const string OutcomePhase = "Outcome";

    private readonly RootedPathGuard _paths;
    private readonly string _directory;
    private readonly string _checkpointPath;
    private Checkpoint? _validated;

    public MarketDataDispositionReceiptLog(string storageRoot)
    {
        _paths = new RootedPathGuard(storageRoot);
        LogPath = MarketDataLifecyclePaths.DispositionReceiptsPath(_paths.RootPath);
        _directory = Path.GetDirectoryName(LogPath)!;
        _checkpointPath = Path.Combine(_paths.RootPath, ".market-data-disposition-receipts.v1");
    }

    public string LogPath { get; }

    public async Task AppendAsync(MarketDataDispositionReceipt receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ct.ThrowIfCancellationRequested();
        Validate(receipt);
        var record = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(record))
            JsonSerializer.Serialize(json, receipt, MarketDataLifecycleJsonContext.Default.MarketDataDispositionReceipt);
        record.GetSpan(1)[0] = (byte)'\n';
        record.Advance(1);

        // Refuse to recreate missing evidence. The same check applies after obtaining the
        // exclusive handle, in case another process completed an append while we waited.
        _paths.EnsurePath(_paths.RootPath);
        if (!LogExists())
            Directory.CreateDirectory(_directory);
        _paths.EnsurePath(LogPath);
        await using var stream = await OpenWriterAsync(ct).ConfigureAwait(false);
        _paths.EnsurePath(LogPath);
        var length = stream.Length;
        var (fingerprint, checkpoint) = await VerifyAsync(stream, ct).ConfigureAwait(false);
        // A checkpoint supplied by another process or a backup cannot certify JSON semantics.
        // Only skip parsing bytes verified by this instance and hashed again under the lock.
        if (checkpoint is null || checkpoint != _validated || checkpoint.Length != length)
            await ParseAsync(stream, null, ct).ConfigureAwait(false);

        _paths.EnsurePath(LogPath);
        if (stream.Length != length)
            throw new InvalidDataException("The disposition receipt history changed during verification.");
        ct.ThrowIfCancellationRequested();
        // Do not interrupt a record or its acknowledgement once publication has started.
        stream.Position = length;
        await stream.WriteAsync(record.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(_directory, CancellationToken.None).ConfigureAwait(false);
        fingerprint.Append(record.WrittenSpan);
        var committed = new Checkpoint(stream.Length, fingerprint.Digest);
        _paths.EnsurePath(_checkpointPath);
        await AtomicFileWriter.WriteAsync(_checkpointPath, FormattableString.Invariant($"{committed.Length}:{committed.Digest}"),
            CancellationToken.None).ConfigureAwait(false);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(_paths.RootPath, CancellationToken.None).ConfigureAwait(false);
        _validated = committed;
    }

    /// <summary>Reads every retained receipt in write order.</summary>
    public async Task<IReadOnlyList<MarketDataDispositionReceipt>> ReadAllAsync(CancellationToken ct = default)
    {
        var receipts = new List<MarketDataDispositionReceipt>();
        await ReadAsync(receipts.Add, ct).ConfigureAwait(false);
        return receipts;
    }

    /// <summary>Retains only the requested receipt details and historical run IDs in memory.</summary>
    public async Task<MarketDataDispositionReceiptSummary> ReadSummaryAsync(int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var recent = new Queue<MarketDataDispositionReceipt>();
        var intents = new List<string>();
        var outcomes = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        await ReadAsync(receipt =>
        {
            count++;
            if (receipt.Phase == IntentPhase)
                intents.Add(receipt.ReceiptId);
            else
                outcomes.Add(receipt.ReceiptId);

            if (limit == 0)
                return;
            if (recent.Count == limit)
                recent.Dequeue();
            recent.Enqueue(receipt);
        }, ct).ConfigureAwait(false);
        return new(count, intents.Where(id => !outcomes.Contains(id)).ToArray(), recent.Reverse().ToArray());
    }

    private bool LogExists()
    {
        if (LifecycleEvidencePath.Exists(_directory, directory: true) &&
            LifecycleEvidencePath.Exists(LogPath, directory: false))
            return true;

        if (_validated is not null || LifecycleEvidencePath.Exists(_checkpointPath, directory: false))
            throw new InvalidDataException("The retained disposition receipt log is missing.");
        return false;
    }

    private async Task<FileStream> OpenWriterAsync(CancellationToken ct)
    {
        try
        {
            return await ArchiveAppendLock.AcquireLockFileAsync(LogPath, FileShare.None, TimeSpan.FromSeconds(10), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new IOException("The disposition receipt log is busy.", ex);
        }
    }

    private async Task ReadAsync(Action<MarketDataDispositionReceipt> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            _paths.EnsurePath(_paths.RootPath);
            if (!LogExists())
                return;
            _paths.EnsurePath(LogPath);
            await using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await VerifyAsync(stream, ct).ConfigureAwait(false);
            await ParseAsync(stream, consume, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("The disposition receipt log is unavailable.", ex);
        }
    }

    private sealed record Checkpoint(long Length, string Digest);

    private async Task<(Fingerprint Fingerprint, Checkpoint? Checkpoint)> VerifyAsync(FileStream stream, CancellationToken ct)
    {
        var length = stream.Length;
        if (length > 0)
        {
            stream.Position = length - 1;
            if (stream.ReadByte() != '\n')
                throw new InvalidDataException("The final disposition receipt line is incomplete.");
            stream.Position = 0;
        }

        var fingerprint = new Fingerprint();
        Checkpoint? checkpoint = null;
        if (_validated is { } previous)
        {
            if (previous.Length > length)
                throw new InvalidDataException("The disposition receipt history was truncated.");
            await fingerprint.ReadToAsync(stream, previous.Length, ct).ConfigureAwait(false);
            if (fingerprint.Digest != previous.Digest)
                throw new InvalidDataException("The previously validated disposition receipt history has changed.");
        }
        _paths.EnsurePath(_checkpointPath);
        if (LifecycleEvidencePath.Exists(_checkpointPath, directory: false))
        {
            if (new FileInfo(_checkpointPath).Length > 128)
                throw new InvalidDataException("The disposition receipt checkpoint is too large.");
            var fields = (await File.ReadAllTextAsync(_checkpointPath, ct).ConfigureAwait(false)).Split(':');
            if (fields.Length != 2 || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var committed)
                || committed < 1 || committed > length || !Sha256Digest.IsCanonical(fields[1]))
                throw new InvalidDataException("The disposition receipt checkpoint is invalid or its history was truncated.");

            await fingerprint.ReadToAsync(stream, committed, ct).ConfigureAwait(false);
            if (stream.Position != committed || fingerprint.Digest != fields[1])
                throw new InvalidDataException("The retained disposition receipt history differs from its checkpoint.");
            checkpoint = new Checkpoint(committed, fields[1]);
        }

        if (_validated is not null && (checkpoint is null || checkpoint.Length < _validated.Length))
            throw new InvalidDataException("The disposition receipt checkpoint is missing or has regressed.");
        await fingerprint.ReadToAsync(stream, length, ct).ConfigureAwait(false);
        return (fingerprint, checkpoint);
    }

    private static async Task ParseAsync(FileStream stream, Action<MarketDataDispositionReceipt>? consume, CancellationToken ct)
    {
        stream.Position = 0;
        using var reader = new StreamReader(stream, new UTF8Encoding(true, true),
            detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
        try
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var receipt = JsonSerializer.Deserialize(line, MarketDataLifecycleJsonContext.Default.MarketDataDispositionReceipt)
                    ?? throw new InvalidDataException("A retained disposition receipt is empty.");
                Validate(receipt);
                consume?.Invoke(receipt);
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("A disposition receipt contains invalid UTF-8.", ex);
        }
    }

    private static void Validate(MarketDataDispositionReceipt receipt)
    {
        if (receipt.SchemaVersion != SchemaVersion)
            throw new InvalidDataException($"Unsupported disposition receipt version {receipt.SchemaVersion}.");
        if (receipt.Phase is not (IntentPhase or OutcomePhase) || string.IsNullOrWhiteSpace(receipt.ReceiptId)
            || receipt.Files is null || receipt.Coverage is null || receipt.Policy is null
            || receipt.Policy.MaxTotalBytes is not null &&
                (receipt.Policy.MaxTotalBytes < 0 || receipt.Policy.RetentionDays != 0 ||
                 receipt.Policy.Authority != MarketDataRetentionPolicyAuthority.HostConfiguration))
            throw new InvalidDataException("A retained disposition receipt has invalid metadata.");
    }

    // V1 folds fixed-size blocks so reading the old prefix once also computes the new checkpoint.
    // Each step hashes the previous lowercase hex digest (initially empty) followed by the block's
    // lowercase SHA-256. The partial final block stays open until the new line is incorporated.
    private sealed class Fingerprint
    {
        private readonly byte[] _buffer = new byte[65536];
        private string _completed = string.Empty;
        private int _used;

        internal string Digest => _used == 0 ? _completed : Sha256Digest.ComputeUtf8(
            _completed + Sha256Digest.Compute(_buffer.AsSpan(0, _used)));

        internal async Task ReadToAsync(FileStream stream, long end, CancellationToken ct)
        {
            while (stream.Position < end)
            {
                var count = (int)Math.Min(end - stream.Position, _buffer.Length - _used);
                await stream.ReadExactlyAsync(_buffer.AsMemory(_used, count), ct).ConfigureAwait(false);
                Advance(count);
            }
        }

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                var count = Math.Min(bytes.Length, _buffer.Length - _used);
                bytes[..count].CopyTo(_buffer.AsSpan(_used));
                Advance(count);
                bytes = bytes[count..];
            }
        }

        private void Advance(int count)
        {
            _used += count;
            if (_used == _buffer.Length)
            {
                _completed = Digest;
                _used = 0;
            }
        }
    }
}
