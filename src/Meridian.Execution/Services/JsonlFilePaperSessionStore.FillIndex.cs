using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Services;

public sealed partial class JsonlFilePaperSessionStore
{
    private const int MaxIndexedSessions = 16;

    // Claiming and acknowledging a fill each need the session's earlier fills. The verified log is
    // kept between appends and reused only while both files still hold exactly the bytes that were
    // verified or appended here, so any other change forces a full, strict reload.
    // Read operations never use it. Guarded by _appendLock.
    private readonly Dictionary<string, FillIndex> _fillIndexes = new(StringComparer.Ordinal);

    private sealed record FillIndex(
        RetainedLog Claims, RetainedLog Acknowledgements, Dictionary<Guid, PaperSessionFillRecord> Fills) : IDisposable
    {
        public void Dispose()
        {
            Claims.Dispose();
            Acknowledgements.Dispose();
        }
    }

    private async Task<FillIndex> GetFillIndexUnderLockAsync(string sessionId, CancellationToken ct)
    {
        var claims = await ReadLogAsync(FillsPath(sessionId), ct).ConfigureAwait(false);
        var acknowledgements = await ReadLogAsync(FillApplicationsPath(sessionId), ct).ConfigureAwait(false);
        if (_fillIndexes.TryGetValue(sessionId, out var indexed)
            && indexed.Claims.HasSameContent(claims)
            && indexed.Acknowledgements.HasSameContent(acknowledgements))
        {
            claims.Dispose();
            acknowledgements.Dispose();
            return indexed;
        }

        ForgetFillIndex(sessionId);
        var (claimRecords, acknowledgementRecords) = await ReadFillLogsUnderLockAsync(sessionId, ct).ConfigureAwait(false);
        var fills = (await ParseFillRecordsAsync(sessionId, claimRecords, acknowledgementRecords, ct).ConfigureAwait(false))
            .ToDictionary(static record => record.FillId);
        if (_fillIndexes.Count >= MaxIndexedSessions)
        {
            foreach (var other in _fillIndexes.Keys.ToArray())
                ForgetFillIndex(other);
        }

        return _fillIndexes[sessionId] = new FillIndex(claims, acknowledgements, fills);
    }

    private async Task AppendIndexedLineUnderLockAsync(
        string sessionId, string path, string line, RetainedLog log, Action indexLine, CancellationToken ct)
    {
        try
        {
            await AppendLogLineUnderLockAsync(path, line, ct).ConfigureAwait(false);
        }
        catch
        {
            ForgetFillIndex(sessionId);
            throw;
        }

        try
        {
            // The append first terminated or truncated an unterminated final line, so the retained
            // hash no longer describes the bytes before this line. The next operation reloads them.
            if (!log.EndsAtLineBoundary)
            {
                ForgetFillIndex(sessionId);
                return;
            }

            // The append is already durable: indexing trouble must not report it as failed.
            indexLine();
            log.AppendLine(line);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgetFillIndex(sessionId);
            _logger.LogWarning(exception, "Paper-session fill index will be rebuilt for {SessionId}", sessionId);
        }
    }

    private void ForgetFillIndex(string sessionId)
    {
        if (_fillIndexes.Remove(sessionId, out var index))
            index.Dispose();
    }

    private async Task<RetainedLog> ReadLogAsync(string path, CancellationToken ct)
    {
        var log = new RetainedLog();
        if (!File.Exists(path))
            return log;

        _pathGuard.EnsurePath(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await log.ReadAsync(stream, ct).ConfigureAwait(false);
        return log;
    }

    /// <summary>The SHA-256 of a log's bytes, extended by each line appended to it.</summary>
    private sealed class RetainedLog : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private bool _exists;

        public bool EndsAtLineBoundary { get; private set; } = true;

        public async Task ReadAsync(Stream stream, CancellationToken ct)
        {
            _exists = true;
            var buffer = new byte[65536];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                _hash.AppendData(buffer, 0, read);
                EndsAtLineBoundary = buffer[read - 1] == (byte)'\n';
            }
        }

        public void AppendLine(string line)
        {
            _exists = true;
            // JsonlAppendWriter ends every line with LF on every platform.
            _hash.AppendData(Encoding.UTF8.GetBytes(line + '\n'));
        }

        public bool HasSameContent(RetainedLog other)
            => _exists == other._exists
                && CryptographicOperations.FixedTimeEquals(_hash.GetCurrentHash(), other._hash.GetCurrentHash());

        public void Dispose() => _hash.Dispose();
    }
}
