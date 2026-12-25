using System.Text.Json;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Sinks;

/// <summary>
/// The plain files one sink has written and that are not compressed yet, kept across restarts so a day
/// written before a restart is still recognized as the sink's own.
/// </summary>
internal sealed class JsonlSinkFileRecord(string path)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HashSet<string>? _files;

    /// <summary>Adds files; writes only when one is new, which is a few times a day per symbol.</summary>
    public async Task AddAsync(IEnumerable<string> files, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var known = await LoadAsync(ct).ConfigureAwait(false);
            var added = files.Where(file => !known.Contains(file)).ToArray();
            if (added.Length == 0)
                return;
            var next = new HashSet<string>(known, known.Comparer);
            next.UnionWith(added);
            await SaveAsync(next, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The recorded files that still exist as plain JSONL; the others are forgotten.</summary>
    public async Task<IReadOnlyList<string>> ReadPlainAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var known = await LoadAsync(ct).ConfigureAwait(false);
            var plain = known.Where(File.Exists).ToHashSet(known.Comparer);
            if (plain.Count < known.Count)
                await SaveAsync(plain, ct).ConfigureAwait(false);
            return plain.Order(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveAsync(HashSet<string> files, CancellationToken ct)
    {
        await AtomicFileWriter.WriteAsync(path,
            JsonSerializer.Serialize(files.Order(StringComparer.Ordinal).ToArray(), SinkCheckpointJsonContext.Default.StringArray), ct).ConfigureAwait(false);
        _files = files;
    }

    private async Task<HashSet<string>> LoadAsync(CancellationToken ct)
    {
        if (_files is not null)
            return _files;
        string[] files = [];
        try
        {
            files = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                SinkCheckpointJsonContext.Default.StringArray) ?? [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // Nothing recorded, or unusable: the files it named stay plain, which every reader accepts.
        }

        return _files = new HashSet<string>(files, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }
}
