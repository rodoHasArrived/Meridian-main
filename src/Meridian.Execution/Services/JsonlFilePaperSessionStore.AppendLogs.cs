using System.Text.Json;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Services;

public sealed partial class JsonlFilePaperSessionStore
{
    // orders.jsonl, fills.jsonl and fills.applied.jsonl are appended in place. A crash part-way
    // through an append can leave one final line without its newline, and that line was never
    // acknowledged. Readers and the next append apply one rule to such a tail:
    //   - a whole JSON object is a record that only lacks its newline: it is read, and terminated
    //     by the next append. No strict prefix of a JSON object is itself valid JSON, so a torn
    //     record cannot pass for a whole one;
    //   - anything else is a torn append: it is ignored, and truncated by the next append.
    // Terminated lines are always committed, so an unreadable one is still corruption.

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Durably appends one line without rewriting the log. The caller holds <see cref="_appendLock"/>.
    /// </summary>
    private async Task AppendLogLineUnderLockAsync(string path, string line, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _pathGuard.EnsurePath(path);
        await TerminateWholeFinalRecordAsync(path, ct).ConfigureAwait(false);
        await JsonlAppendWriter.AppendLinesAsync(path, [line], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the records of an append log, without a torn final line. Null when the log does not
    /// exist. The caller holds <see cref="_appendLock"/>, so an append in progress is never seen.
    /// </summary>
    private async Task<byte[]?> ReadLogRecordsUnderLockAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        _pathGuard.EnsurePath(path);
        var content = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var tailStart = content.AsSpan().LastIndexOf((byte)'\n') + 1;
        if (tailStart == content.Length || IsWholeRecord(content.AsMemory(tailStart)))
            return content;

        _logger.LogWarning("Ignoring an unterminated final paper-session record that was never acknowledged.");
        return content[..tailStart];
    }

    private static async Task TerminateWholeFinalRecordAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous);
        if (stream.Length == 0)
            return;
        stream.Position = stream.Length - 1;
        if (stream.ReadByte() == '\n')
            return;

        // Reached only after an interrupted append or for a hand-edited log.
        var content = new byte[stream.Length];
        stream.Position = 0;
        await stream.ReadExactlyAsync(content, ct).ConfigureAwait(false);
        if (!IsWholeRecord(content.AsMemory(content.AsSpan().LastIndexOf((byte)'\n') + 1)))
            return; // JsonlAppendWriter truncates the torn line.

        await stream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static bool IsWholeRecord(ReadOnlyMemory<byte> tail)
    {
        if (tail.Span.StartsWith(Utf8Bom))
            tail = tail[Utf8Bom.Length..];
        try
        {
            using var document = JsonDocument.Parse(tail);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
