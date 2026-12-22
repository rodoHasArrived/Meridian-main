using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Services;

public sealed partial class JsonlFilePaperSessionStore
{
    private const int MaxIndexedSessions = 16;

    // Claiming and acknowledging a fill each need the session's earlier fills. The verified log is
    // kept between appends and reused only while both files still have the length and write time
    // seen after the last verified read or append, so any other change forces a full, strict reload.
    // Read operations never use it. Guarded by _appendLock.
    private readonly Dictionary<string, (FillLogStamp Stamp, Dictionary<Guid, PaperSessionFillRecord> Fills)> _fillIndexes =
        new(StringComparer.Ordinal);

    private readonly record struct FillLogStamp(
        long ClaimBytes, DateTime ClaimsWrittenUtc, long AcknowledgementBytes, DateTime AcknowledgementsWrittenUtc);

    private async Task<Dictionary<Guid, PaperSessionFillRecord>> GetFillIndexUnderLockAsync(
        string sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stamp = ReadFillLogStamp(sessionId);
        if (_fillIndexes.TryGetValue(sessionId, out var indexed) && indexed.Stamp == stamp)
            return indexed.Fills;

        _fillIndexes.Remove(sessionId);
        var fills = (await LoadFillRecordsCoreAsync(sessionId, ct).ConfigureAwait(false))
            .ToDictionary(static record => record.FillId);
        RetainFillIndex(sessionId, stamp, fills);
        return fills;
    }

    private async Task AppendIndexedLineUnderLockAsync(
        string sessionId,
        string path,
        string line,
        Dictionary<Guid, PaperSessionFillRecord> fills,
        Action indexLine,
        CancellationToken ct)
    {
        // A line appended after a torn tail is not readable, and a failed append leaves the file
        // unknown. Neither may be indexed, so the next operation reloads and reports it.
        var appendsWholeLine = EndsAtLineBoundary(path);
        _fillIndexes.Remove(sessionId);
        await AppendLineUnderLockAsync(path, line, ct).ConfigureAwait(false);
        if (!appendsWholeLine)
            return;

        try
        {
            // The append is already durable: indexing trouble must not report it as failed.
            indexLine();
            RetainFillIndex(sessionId, ReadFillLogStamp(sessionId), fills);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Paper-session fill index will be rebuilt for {SessionId}", sessionId);
        }
    }

    private void RetainFillIndex(string sessionId, FillLogStamp stamp, Dictionary<Guid, PaperSessionFillRecord> fills)
    {
        if (_fillIndexes.Count >= MaxIndexedSessions)
            _fillIndexes.Clear();
        _fillIndexes[sessionId] = (stamp, fills);
    }

    private FillLogStamp ReadFillLogStamp(string sessionId)
    {
        var claims = Read(FillsPath(sessionId));
        var acknowledgements = Read(FillApplicationsPath(sessionId));
        return new FillLogStamp(claims.Bytes, claims.WrittenUtc, acknowledgements.Bytes, acknowledgements.WrittenUtc);

        (long Bytes, DateTime WrittenUtc) Read(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return (-1, default);
            _pathGuard.EnsurePath(path);
            return (file.Length, file.LastWriteTimeUtc);
        }
    }

    private static bool EndsAtLineBoundary(string path)
    {
        if (!File.Exists(path))
            return true;
        using var stream = File.OpenRead(path);
        if (stream.Length == 0)
            return true;
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() == '\n';
    }
}
