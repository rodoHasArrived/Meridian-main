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
            _backlogAtStartup.Add(sequence);
        else
            TrackSequence(evt, sequence);
    }

    internal bool OwnedByBacklog(MarketEvent evt) =>
        _positions.TryGetValue(evt, out var pos) && _backlogAtStartup.Contains(pos.Sequence);

    internal ValueTask<bool> AlreadyDeliveredAsync(MarketEvent evt, CancellationToken ct) =>
        OwnedByBacklog(evt)
            ? ((IRecoveredEventSink)this).HoldsSinceCheckpointAsync(evt, static _ => null, ct)
            : ValueTask.FromResult(false);

    private string NewWindowPart(string day, IReadOnlyList<MarketEvent> events)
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
        _windowMetadata = new() { [SequenceKey] = Convert.ToBase64String(stream.ToArray()) };
        var number = Interlocked.Increment(ref _partSequence);
        return FormattableString.Invariant($"{day}.h{CurrentHourKey() % 100:D2}.{_instanceId}-{number:D10}.{_windowId}.{(last == 0 ? 0 : first)}-{last}{PartFileExtension}");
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
                    await using var partition = await ArchiveAppendLock.AcquireAsync(day, TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                    await using var lease = await _seals.EnterWriteAsync(ct).ConfigureAwait(false);
                    var contract = ContractFor(day);
                    var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
                    void Remember(string name, string encoded)
                    {
                        if (receipts.TryGetValue(name, out var prior))
                        {
                            if (prior != encoded)
                                throw new InvalidDataException("Conflicting WAL receipts for one Parquet part.");
                            return;
                        }
                        ValidateMembership(name, encoded);
                        receipts.Add(name, encoded);
                        Decode(encoded, held);
                    }
                    foreach (var part in Directory.EnumerateFiles(directory, "*" + marker + "*" + PartFileExtension))
                    {
                        if (TryGetDayPath(part) != day || AlreadyCommitted(part))
                            continue;
                        var metadata = await ReadCustomMetadataAsync(part, ct).ConfigureAwait(false);
                        if (!await ReadParquetFileAsync(part, (reader, _) =>
                            Task.FromResult(contract.Matches(reader)), ct).ConfigureAwait(false))
                            throw new InvalidDataException("Cannot establish schema for a WAL checkpoint.");
                        Remember(Path.GetFileName(part), metadata[SequenceKey]);
                    }

                    // The previous process may already have closed the hour before its WAL commit.
                    var files = new List<string>();
                    var (primary, alternate) = await CandidatesAsync(day, contract, files, ct).ConfigureAwait(false);
                    if (Present(primary))
                        files.Add(primary);
                    if (Present(alternate))
                        files.Add(alternate);
                    foreach (var file in files)
                    {
                        var footer = await ReadCustomMetadataAsync(file, ct).ConfigureAwait(false);
                        var names = footer.TryGetValue(CompactedPartsMetadataKey, out var list)
                            ? list.Split('|').ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
                        foreach (var name in names.Where(n => n.Contains(marker, StringComparison.Ordinal) && !AlreadyCommitted(n)))
                        {
                            if (!footer.ContainsKey(SequenceKey + name))
                                throw new InvalidDataException("Missing exact WAL membership.");
                        }
                        var relevant = footer.Where(pair => pair.Key.StartsWith(SequenceKey, StringComparison.Ordinal) &&
                            pair.Key.Contains(marker, StringComparison.Ordinal) && !AlreadyCommitted(pair.Key)).ToArray();
                        if (relevant.Length == 0)
                            continue;
                        if (!await ReadParquetFileAsync(file, (reader, _) =>
                            Task.FromResult(contract.Matches(reader)), ct).ConfigureAwait(false))
                            throw new InvalidDataException("Incompatible file claims current WAL membership.");
                        foreach (var (key, value) in relevant)
                        {
                            var name = key[SequenceKey.Length..];
                            if (!names.Contains(name) || TryGetDayPath(name) != Path.GetFileName(day))
                                throw new InvalidDataException("Unbound Parquet checkpoint receipt.");
                            Remember(name, value);
                        }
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
        var end = name.LastIndexOf(PartFileExtension, StringComparison.Ordinal);
        var dash = name.LastIndexOf('-');
        return dash >= 0 && end > dash && long.TryParse(name.AsSpan(dash + 1, end - dash - 1), out var last)
            && last <= _wal!.RecoveredThrough;
    }

    // The filename's range is only a consistency check, never evidence for a gap.
    private static void ValidateMembership(string name, string? encoded)
    {
        var tokens = name.Split('.');
        if (tokens.Length < 4 || !Guid.TryParseExact(tokens[^3], "N", out _))
        {
            if (encoded is not null)
                throw new InvalidDataException("Checkpoint evidence without a WAL generation.");
            return;
        }
        var limits = tokens[^2].Split('-');
        if (encoded is null || limits.Length != 2 || !long.TryParse(limits[0], out var first) ||
            !long.TryParse(limits[1], out var last))
            throw new InvalidDataException("Incomplete WAL checkpoint evidence.");
        var members = new HashSet<long>();
        Decode(encoded, members);
        if (members.Count == 0 ? first != 0 || last != 0 : members.Min() != first || members.Max() != last)
            throw new InvalidDataException("WAL sequence bounds disagree with exact membership.");
    }

    private static void Decode(string encoded, HashSet<long> held)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(encoded));
        using var reader = new BinaryReader(stream);
        long sequence = 0;
        while (stream.Position < stream.Length)
        {
            sequence = checked(sequence + reader.Read7BitEncodedInt64());
            if (sequence <= 0 || !held.Add(sequence))
                throw new InvalidDataException("Invalid or overlapping WAL sequence membership.");
        }
    }

    void IRecoveredEventSink.EndRecovery()
    {
        _recovered.Clear();
        _backlogAtStartup.Clear();
    }
}
