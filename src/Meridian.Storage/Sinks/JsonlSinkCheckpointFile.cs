using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;

namespace Meridian.Storage.Sinks;

/// <summary>
/// Persists <see cref="SinkCheckpoint"/> for <see cref="JsonlStorageSink"/> and reads the part of a
/// JSONL file written after it.
/// </summary>
internal sealed class JsonlSinkCheckpointFile(string path)
{
    // Entries for files nobody appended to for this long cannot belong to an uncommitted window.
    private static readonly TimeSpan KeepUntouched = TimeSpan.FromDays(2);

    private Dictionary<string, long>? _lengths;

    /// <summary>
    /// Merges and writes the lengths. Written to a temporary file and renamed, without an fsync: losing
    /// the record costs a longer scan, so it is not worth a disk flush on every checkpoint.
    /// </summary>
    public async Task SaveAsync(SinkCheckpoint checkpoint, CancellationToken ct)
    {
        var lengths = await LoadAsync(ct).ConfigureAwait(false);
        foreach (var (file, length) in checkpoint.FileLengths)
            lengths[file] = length;
        foreach (var file in lengths.Keys.Where(file => !checkpoint.FileLengths.ContainsKey(file)
                     && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KeepUntouched).ToArray())
            lengths.Remove(file);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary,
            JsonSerializer.Serialize(lengths, SinkCheckpointJsonContext.Default.DictionaryStringInt64), ct).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    internal sealed record RecoveredFile(
        string Name, JsonlFileIdentity? Id, long Length, DateTime Modified, HashSet<string> Identities)
    {
        public long ScanStart { get; init; }
        public bool CompleteTail { get; init; }
        public bool Compressed => Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Identities of the events in <paramref name="file"/> that follow the last checkpoint.</summary>
    public async Task<RecoveredFile?> ReadIdentitiesAsync(
        string file, Func<MarketEvent, string?> identity, RecoveredFile? cached,
        string key, long ownEnd, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var source = Open(file);
        if (source is null)
            return null;

        // Never answer a recovery lookup from an unverified earlier incarnation
        // of this path. This also recognizes a plain-to-archive transition.
        var id = JsonlFileIdentity.Read(source.SafeFileHandle);
        var length = source.Length;
        var modified = File.GetLastWriteTimeUtc(source.SafeFileHandle);
        if (id.HasValue && cached is not null && cached.Name == source.Name && cached.Id == id)
        {
            if (cached.Length == length && cached.Modified == modified)
                return cached;

            // Recovery may itself append every missing WAL record to this
            // file. Reuse a negative answer from the pre-recovery window
            // when our own appends grew the same plain file. Never infer
            // that a record survived from stale positive evidence.
            if (cached.CompleteTail && length > cached.Length && length == ownEnd &&
                !cached.Identities.Contains(key))
                return cached;
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        var result = new RecoveredFile(source.Name, id, length, modified, identities);
        Stream content = source;
        var terminated = true;
        if (result.Compressed)
        {
            content = new GZipStream(source, CompressionMode.Decompress);
        }
        else
        {
            // The writer truncates an unterminated last line before it appends again, so that line
            // does not count as stored even when it happens to be complete JSON.
            terminated = EndsLine(source, source.Length);
            var lengths = await LoadAsync(ct).ConfigureAwait(false);
            if (lengths.TryGetValue(file, out var start) && EndsLine(source, start))
                source.Position = start;
            else
                source.Position = 0;
        }

        // Bound the physical recovery check by the same verified newline
        // as the identity scan. Previously committed history is immutable.
        var scanStart = source.Position;
        using var reader = new StreamReader(content, Encoding.UTF8);
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        while (line is not null)
        {
            var next = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            var current = line;
            line = next;
            if (current.Length == 0 || (next is null && !terminated))
                continue;
            try
            {
                if (JsonSerializer.Deserialize(current, MarketDataJsonContext.Default.MarketEvent) is { } stored
                    && identity(stored) is { } storedKey)
                    identities.Add(storedKey);
            }
            catch (JsonException)
            {
                // A torn or damaged line is not a stored event; its log record is replayed.
            }
        }

        return result with { ScanStart = scanStart, CompleteTail = !result.Compressed && terminated };
    }

    private static FileStream? Open(string file)
    {
        foreach (var candidate in new[] { file, file + ".gz" })
        {
            try
            {
                return new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
            }
        }

        return null;
    }

    // A file that was replaced or shortened since the checkpoint is read from its start.
    private static bool EndsLine(FileStream source, long position)
    {
        if (position <= 0 || position > source.Length)
            return false;
        source.Position = position - 1;
        return source.ReadByte() == '\n';
    }

    private async Task<Dictionary<string, long>> LoadAsync(CancellationToken ct)
    {
        if (_lengths is not null)
            return _lengths;
        try
        {
            _lengths = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                SinkCheckpointJsonContext.Default.DictionaryStringInt64);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // No usable record: every file is scanned from its start.
        }

        return _lengths ??= new Dictionary<string, long>(StringComparer.Ordinal);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, long>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class SinkCheckpointJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
