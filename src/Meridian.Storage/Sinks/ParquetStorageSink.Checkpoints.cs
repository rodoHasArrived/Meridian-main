using System.Runtime.CompilerServices;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;

namespace Meridian.Storage.Sinks;

public sealed partial class ParquetStorageSink
{
    private const string SequenceKey = "meridian.wal-sequences.";
    private sealed record Position(long Sequence);
    private readonly ConditionalWeakTable<MarketEvent, Position> _positions = new();
    private readonly HashSet<long> _backlogAtStartup = [];
    private long _earliestBacklogSequence = long.MaxValue;
    private readonly Dictionary<string, HashSet<long>> _recovered = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(long Hour, string Path, string Day)> _windowParts = new();
    private volatile string? _windowId;
    private WriteAheadLog? _wal;
    // Set and consumed only under _flushGate.
    private Dictionary<string, string>? _windowMetadata;

    internal async Task InitializeWindowAsync(WriteAheadLog wal, CancellationToken ct)
    {
        // Under the WAL owner lock. A replacement WAL can reuse sequence numbers.
        _wal = wal;
        var path = Path.Combine(wal.WalDirectory, "parquet-generation");
        if (!File.Exists(path))
            await AtomicFileWriter.WriteAsync(path, Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
        _windowId = Guid.ParseExact(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), "N").ToString("N");
    }

    internal void TrackSequence(MarketEvent evt, long sequence) =>
        _positions.AddOrUpdate(evt, new Position(sequence));

    // Retain the original WAL position across backlog serialization. Otherwise a crash after
    // redelivery but before the main WAL commit could append that row a second time.
    internal string? BacklogRecordType(MarketEvent evt) =>
        _positions.TryGetValue(evt, out var pos) ? FormattableString.Invariant($"UNDELIVERED.{_windowId}.{pos.Sequence}") : null;

    internal void RestoreBacklogPosition(string type, MarketEvent? evt)
    {
        var prefix = $"UNDELIVERED.{_windowId}.";
        if (!type.StartsWith(prefix, StringComparison.Ordinal) || !long.TryParse(type.AsSpan(prefix.Length), out var sequence))
            return;
        if (evt is null)
        {
            _backlogAtStartup.Add(sequence);
            _earliestBacklogSequence = Math.Min(_earliestBacklogSequence, sequence);
        }
        else
            TrackSequence(evt, sequence);
    }

    internal bool OwnedByBacklog(MarketEvent evt) =>
        _positions.TryGetValue(evt, out var pos) && _backlogAtStartup.Contains(pos.Sequence);

    internal ValueTask<bool> AlreadyDeliveredAsync(MarketEvent evt, CancellationToken ct) =>
        OwnedByBacklog(evt)
            ? ((IRecoveredEventSink)this).HoldsSinceCheckpointAsync(evt, static _ => null, ct)
            : ValueTask.FromResult(false);

    private string PrepareWindowWrite(string day, IReadOnlyList<MarketEvent> events, bool appendToDay)
    {
        // Interleaved symbols, missing deliveries and out-of-order recovery make a range alone
        // insufficient. Persist exact membership as deltas in the same atomic file as the rows.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        long previous = 0, first = long.MaxValue, last = 0;
        foreach (var evt in events)
        {
            if (!_positions.TryGetValue(evt, out var position))
                continue; // A separate sink backlog can redeliver rows outside this WAL.
            var sequence = position.Sequence;
            first = Math.Min(first, sequence);
            last = Math.Max(last, sequence);
            writer.Write7BitEncodedInt64(sequence - previous);
            previous = sequence;
        }
        var number = Interlocked.Increment(ref _partSequence);
        var part = FormattableString.Invariant($"{day}.h{CurrentHourKey() % 100:D2}.{_instanceId}-{number:D10}.{_windowId}.{(last == 0 ? 0 : first)}-{last}{PartFileExtension}");

        // Historical batches publish their rows directly into the day file.
        // Name their membership as the compactor would, without staging a part.
        var key = appendToDay ? SequenceKey + Path.GetFileName(part) : SequenceKey;
        _windowMetadata = new() { [key] = Convert.ToBase64String(stream.ToArray()) };
        return appendToDay ? day : part;
    }

    private async Task<Dictionary<string, string>?> DayMetadataAsync(string path, bool appendToExisting, CancellationToken ct)
    {
        // Preserve every earlier publication, including when the next writer
        // is a standalone backfill with no WAL position of its own.
        if (!appendToExisting && _windowMetadata is null)
            return null;

        var metadata = appendToExisting
            ? await ReadCustomMetadataAsync(path, ct).ConfigureAwait(false)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (_windowMetadata is not null)
        {
            // A directly published batch has the same footer as a compacted part. Keep
            // its name and its exact membership together so readers can cross-check both.
            var batches = metadata.TryGetValue(CompactedPartsMetadataKey, out var list)
                ? new HashSet<string>(list.Split('|', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, value) in _windowMetadata)
            {
                metadata.Add(key, value);
                batches.Add(key[SequenceKey.Length..]);
            }
            metadata[CompactedPartsMetadataKey] = string.Join('|', batches.Order(StringComparer.Ordinal));
        }
        return metadata;
    }

    async ValueTask<bool> IRecoveredEventSink.HoldsSinceCheckpointAsync(
        MarketEvent evt, Func<MarketEvent, string?> identity, CancellationToken ct)
    {
        if (_windowId is null || !_positions.TryGetValue(evt, out var position))
            return false;
        var day = GetFilePath(evt);
        if (!_recovered.TryGetValue(day, out var held))
        {
            held = [];
            await _flushGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var directory = Path.GetDirectoryName(day)!;
                var marker = "." + _windowId + ".";
                if (Directory.Exists(directory))
                {
                    foreach (var part in Directory.EnumerateFiles(directory, "*" + marker + "*" + PartFileExtension))
                    {
                        if (TryGetDayPath(part) != day || AlreadyCommitted(part))
                            continue;
                        var metadata = await ReadCustomMetadataAsync(part, ct).ConfigureAwait(false);
                        Decode(metadata[SequenceKey], held);
                    }

                    // The previous process may already have closed the hour before its WAL commit.
                    var files = new List<string>();
                    var current = await _seals.WritablePathAsync(day, ct, files).ConfigureAwait(false);
                    if (File.Exists(current))
                        files.Add(current);
                    foreach (var file in files)
                    {
                        foreach (var (key, value) in await ReadCustomMetadataAsync(file, ct).ConfigureAwait(false))
                            if (key.StartsWith(SequenceKey, StringComparison.Ordinal) && key.Contains(marker, StringComparison.Ordinal) && !AlreadyCommitted(key))
                                Decode(value, held);
                    }
                }
                _recovered.Add(day, held);
            }
            finally
            {
                _flushGate.Release();
            }
        }
        return held.Contains(position.Sequence);
    }

    private bool AlreadyCommitted(string name)
    {
        if (!name.EndsWith(PartFileExtension, StringComparison.Ordinal))
            return false;

        // The extension also contains a dash. Only parse the range before it.
        // A committed WAL prefix can still contain work owned by the backlog.
        var stem = name.AsSpan(0, name.Length - PartFileExtension.Length);
        var dash = stem.LastIndexOf('-');
        return dash >= 0 && long.TryParse(stem[(dash + 1)..], out var last)
            && last <= _wal!.RecoveredThrough && last < _earliestBacklogSequence;
    }

    private void Decode(string encoded, HashSet<long> held)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(encoded));
        using var reader = new BinaryReader(stream);
        long sequence = 0;
        while (stream.Position < stream.Length)
        {
            sequence = checked(sequence + reader.Read7BitEncodedInt64());
            if (sequence > _wal!.RecoveredThrough || _backlogAtStartup.Contains(sequence))
                held.Add(sequence);
        }
    }

    void IRecoveredEventSink.EndRecovery()
    {
        _recovered.Clear();
        _backlogAtStartup.Clear();
        _earliestBacklogSequence = long.MaxValue;
    }
}
