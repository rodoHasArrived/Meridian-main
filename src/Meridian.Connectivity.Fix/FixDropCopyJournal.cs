using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Connectivity.Fix;

/// <summary>One received application message, retained verbatim.</summary>
public sealed record FixJournalEntry(
    [property: JsonPropertyName("receivedAtUtc")] DateTimeOffset ReceivedAtUtc,
    [property: JsonPropertyName("raw")] string Raw);

[JsonSerializable(typeof(FixJournalEntry))]
internal sealed partial class FixJournalJsonContext : JsonSerializerContext;

/// <summary>
/// Append-only, fsync-per-entry journal of every application message received on the session,
/// admitted or not. It is the evidence that the book is rebuilt from after a restart, so the
/// book never depends on QuickFIX/n's own message store (which holds sent messages only).
/// <para>
/// Ordering with QuickFIX/n: the entry is flushed before <c>FromApp</c> returns, and QuickFIX/n
/// advances the inbound sequence number only after <c>FromApp</c> returns. A crash between the
/// two produces a resend of a journaled message, which the book absorbs as a duplicate ExecID.
/// </para>
/// </summary>
public sealed class FixDropCopyJournal : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private FileStream? _stream;

    public FixDropCopyJournal(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public string Path => _path;

    /// <summary>
    /// Reads every complete entry. A final line without a terminating newline is the trace of an
    /// interrupted append and is discarded; any other unreadable line fails closed.
    /// </summary>
    public IReadOnlyList<FixJournalEntry> ReadAll(out bool discardedTornTail)
    {
        discardedTornTail = false;
        if (!File.Exists(_path))
            return [];
        var text = File.ReadAllText(_path, Encoding.UTF8);
        var lines = text.Split('\n');
        var entries = new List<FixJournalEntry>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var isLast = i == lines.Length - 1;
            if (line.Length == 0)
                continue;
            FixJournalEntry? entry = null;
            try
            {
                entry = JsonSerializer.Deserialize(line, FixJournalJsonContext.Default.FixJournalEntry);
            }
            catch (JsonException) when (isLast)
            {
                discardedTornTail = true;
                continue;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"FIX drop-copy journal line {i + 1} is unreadable; refusing to rebuild a partial book.", ex);
            }
            if (entry is null || string.IsNullOrEmpty(entry.Raw))
                throw new InvalidDataException($"FIX drop-copy journal line {i + 1} is empty.");
            if (isLast)
            {
                // A complete JSON object without its newline is still a torn append.
                discardedTornTail = true;
                continue;
            }
            entries.Add(entry);
        }
        return entries;
    }

    public void Append(FixJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var bytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(entry, FixJournalJsonContext.Default.FixJournalEntry) + "\n");
        lock (_gate)
        {
            var stream = _stream ??= OpenForAppend();
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
    }

    private FileStream OpenForAppend()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!);
        var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        // Cut a torn tail so the next entry starts on a clean line.
        var length = stream.Length;
        if (length > 0)
        {
            var lastNewline = -1L;
            var buffer = new byte[1];
            for (var pos = length - 1; pos >= 0; pos--)
            {
                stream.Position = pos;
                stream.ReadExactly(buffer);
                if (buffer[0] == (byte)'\n')
                {
                    lastNewline = pos;
                    break;
                }
            }
            stream.SetLength(lastNewline + 1);
        }
        stream.Position = stream.Length;
        return stream;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }
}
