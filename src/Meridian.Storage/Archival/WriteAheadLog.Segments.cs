using System.Globalization;
using System.Text;
using Meridian.Core.IO;

namespace Meridian.Storage.Archival;

// Segment-level safety: crash-created stubs and adoption of segments from an earlier layout.
public sealed partial class WriteAheadLog
{
    // A header is about 45 bytes. Anything longer without a line break is not a header the crash
    // cut short; it stays where it is and is reported as corruption.
    private const int MaxStubBytes = 256;

    // Highest base sequence named by a stub this instance moved away. The name of a stub can be
    // the only remaining evidence of how far numbering had got, so it outlives the file.
    private long _quarantinedBaseSequence;

    // Segments whose unreadable header was already counted and signalled. Every pass over the
    // directory reads such a segment again; it is still one corruption.
    private readonly HashSet<string> _reportedInvalidHeaders = new(StringComparer.Ordinal);

    private bool HasReportedInvalidHeader(string walFile)
    {
        lock (_reportedInvalidHeaders)
            return _reportedInvalidHeaders.Contains(walFile);
    }

    private bool TryReportInvalidHeader(string walFile)
    {
        lock (_reportedInvalidHeaders)
            return _reportedInvalidHeaders.Add(walFile);
    }

    /// <summary>
    /// Moves segments that a crash created but never finished opening into <c>quarantine/</c>.
    /// Assumes this instance owns the directory and has no active segment yet.
    /// </summary>
    private async Task QuarantineStubSegmentsAsync(CancellationToken ct)
    {
        foreach (var walFile in Directory.GetFiles(_walDirectory, "*.wal").OrderBy(f => f, StringComparer.Ordinal))
            await TryQuarantineStubAsync(walFile, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Quarantines <paramref name="walFile"/> when it is a stub: a segment this log named, holding
    /// a partial header and no line break. Records are newline-framed and follow the header line,
    /// so such a file cannot hold one. The caller guarantees no writer has the file open.
    /// </summary>
    private async Task<bool> TryQuarantineStubAsync(string walFile, CancellationToken ct)
    {
        if (!TryParseSegmentBaseSequence(walFile, out var baseSequence) ||
            !await IsStubAsync(walFile, ct).ConfigureAwait(false))
        {
            return false;
        }

        _quarantinedBaseSequence = Math.Max(_quarantinedBaseSequence, baseSequence);
        var quarantinePath = await QuarantineOriginalAsync(walFile, ct).ConfigureAwait(false);
        File.Delete(walFile);
        // post-commit (the stub is already gone): must not observe cancellation.
        await AtomicFileWriter.SyncDirectoryAsync(_walDirectory, CancellationToken.None).ConfigureAwait(false);
        _log.Warning(
            "WAL segment {File} was created but never finished opening and holds no records; moved to {QuarantinePath}",
            walFile, quarantinePath);
        return true;
    }

    private static async Task<bool> IsStubAsync(string walFile, CancellationToken ct)
    {
        await using var stream = new FileStream(walFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // An empty file is already handled as a segment with nothing in it.
        if (stream.Length is 0 or > MaxStubBytes)
            return false;

        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (bytes.AsSpan().IndexOfAny((byte)'\n', (byte)'\r') >= 0)
            return false;

        // A header that is complete except for its line break still opens as an empty segment.
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        return !TryParseWalHeader(await reader.ReadToEndAsync(ct).ConfigureAwait(false), out _);
    }

    /// <summary>
    /// Decides whether the legacy segments may be merged into this directory. They may not when
    /// they reuse sequence numbers this directory already holds: commits are cumulative by
    /// sequence, so a commit from either history would silently acknowledge the other's records.
    /// </summary>
    /// <remarks>
    /// Legacy segments that continue after this directory's last sequence are what an adoption
    /// interrupted part-way leaves behind, and are still adopted. An overlapping history that was
    /// fully committed holds nothing to replay, so it is left in place without blocking startup.
    /// </remarks>
    /// <exception cref="WalLegacySegmentConflictException">
    /// The histories overlap and the legacy one still holds uncommitted records.
    /// </exception>
    private async Task<bool> CanAdoptLegacySegmentsAsync(
        string legacyDirectory,
        IReadOnlyList<string> legacySegments,
        CancellationToken ct)
    {
        var ownSegments = Directory.GetFiles(_walDirectory, "*.wal");
        if (ownSegments.Length == 0)
            return true;

        var own = await ReadHistoryAsync(ownSegments, ct).ConfigureAwait(false);
        var legacy = await ReadHistoryAsync(legacySegments, ct).ConfigureAwait(false);
        if (legacy.Floor >= own.Last)
            return true;

        if (legacy.HasUncommitted)
            throw new WalLegacySegmentConflictException(legacyDirectory, _walDirectory, legacy.Floor, legacy.Last, own.Last);

        _log.Warning(
            "Legacy WAL segments in {LegacyDirectory} reuse sequences already held by {WalDirectory} and were not adopted. " +
            "Every record in them was committed, so nothing needs replay; the files stay in place and can be removed",
            legacyDirectory, _walDirectory);
        return false;
    }

    /// <summary>
    /// The sequences a set of segments covers: every record is above <c>Floor</c> and at or below
    /// <c>Last</c>. A segment with no usable name and no readable record has an unknown floor,
    /// reported as zero.
    /// </summary>
    private static async Task<(long Floor, long Last, bool HasUncommitted)> ReadHistoryAsync(
        IEnumerable<string> segments, CancellationToken ct)
    {
        var floor = long.MaxValue;
        long last = 0;
        long committed = 0;
        long lastData = 0;
        foreach (var segment in segments)
        {
            var lowest = long.MaxValue;
            await using (var stream = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await foreach (var record in ScanSegmentAsync(stream, ct).ConfigureAwait(false))
                {
                    if (record is null)
                        continue;
                    lowest = Math.Min(lowest, record.Sequence);
                    last = Math.Max(last, record.Sequence);
                    if (record.RecordType != "COMMIT")
                        lastData = Math.Max(lastData, record.Sequence);
                    else if (long.TryParse(record.Payload, out var through))
                        committed = Math.Max(committed, through);
                }
            }

            if (TryParseSegmentBaseSequence(segment, out var baseSequence))
            {
                floor = Math.Min(floor, baseSequence);
                last = Math.Max(last, baseSequence);
            }
            else
            {
                floor = Math.Min(floor, lowest == long.MaxValue ? 0 : lowest - 1);
            }
        }

        return (floor, last, lastData > committed);
    }

    /// <summary>
    /// Reads a segment without touching the corruption counters or events: valid records are
    /// yielded, and <see langword="null"/> stands for an unreadable header or a damaged record.
    /// An interrupted final write is not damage and is not reported.
    /// </summary>
    private static async IAsyncEnumerable<WalRecord?> ScanSegmentAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var lines = new FramedLineReader(reader);
        var (header, _) = await lines.ReadAsync(ct).ConfigureAwait(false);
        if (header is null)
            yield break;

        if (!TryParseWalHeader(header, out var version))
        {
            yield return null;
            yield break;
        }

        while (true)
        {
            var (line, terminated) = await lines.ReadAsync(ct).ConfigureAwait(false);
            if (line is null)
                yield break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var record = TryParseRecord(line, version);
            if (record is null && !terminated)
                yield break;
            yield return record;
        }
    }

    private static WalRecord? TryParseRecord(string line, int version)
    {
        var parts = line.Split('|', 5);
        if (parts.Length < 5 ||
            !long.TryParse(parts[0], out var sequence) ||
            !DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp) ||
            !string.Equals(parts[3], WalChecksum.Compute(sequence, timestamp, parts[2], parts[4], version), StringComparison.Ordinal))
        {
            return null;
        }

        return new WalRecord
        {
            Sequence = sequence,
            Timestamp = timestamp,
            RecordType = parts[2],
            Checksum = parts[3],
            Payload = parts[4]
        };
    }

    // Reads lines and says whether each ended in a line break. StreamReader does not report that,
    // and a decompressed archive cannot be sought to look at its last byte.
    private sealed class FramedLineReader(StreamReader reader)
    {
        private readonly char[] _buffer = new char[16 * 1024];
        private readonly StringBuilder _partial = new();
        private int _position;
        private int _length;

        public async ValueTask<(string? Text, bool Terminated)> ReadAsync(CancellationToken ct)
        {
            _partial.Clear();
            while (true)
            {
                if (_position == _length)
                {
                    _length = await reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                    _position = 0;
                    if (_length == 0)
                        return _partial.Length == 0 ? (null, true) : (_partial.ToString(), false);
                }

                var newline = Array.IndexOf(_buffer, '\n', _position, _length - _position);
                var end = newline < 0 ? _length : newline;
                _partial.Append(_buffer, _position, end - _position);
                _position = newline < 0 ? _length : newline + 1;
                if (newline < 0)
                    continue;

                if (_partial.Length > 0 && _partial[^1] == '\r')
                    _partial.Length--;
                return (_partial.ToString(), true);
            }
        }
    }
}

/// <summary>
/// Thrown when segments in the pre-workload WAL directory reuse sequence numbers that the
/// workload's own directory already holds, which happens when an older version ran again after
/// the upgrade. Nothing is moved: merging the two would lose records from one of them.
/// </summary>
public sealed class WalLegacySegmentConflictException : IOException
{
    public WalLegacySegmentConflictException(
        string legacyDirectory, string walDirectory, long legacyFloor, long legacyLast, long ownLast)
        : base(
            $"WAL segments in '{legacyDirectory}' (sequences {legacyFloor + 1} to {legacyLast}) overlap the sequences already used in " +
            $"'{walDirectory}' (up to {ownLast}), so they were not adopted and no file was moved. An older version probably ran after " +
            "the upgrade. Run that version once more and shut it down cleanly so it commits its own records, or move those .wal files to another folder to start without them.")
    {
        LegacyDirectory = legacyDirectory;
        WalDirectory = walDirectory;
    }

    /// <summary>The shared directory whose segments were refused.</summary>
    public string LegacyDirectory { get; }

    /// <summary>The workload directory that would have adopted them.</summary>
    public string WalDirectory { get; }
}
