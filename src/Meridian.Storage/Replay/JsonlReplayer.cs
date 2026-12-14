using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using System.Text.Json;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;

namespace Meridian.Storage.Replay;

/// <summary>
/// Reads previously captured JSONL events (optionally compressed) from a file or directory and
/// replays them as <see cref="MarketEvent"/> objects in deterministic timestamp order.
/// </summary>
public sealed class JsonlReplayer
{
    internal const int SortRunRecordLimit = 4096;
    internal const int MaxMergeReaders = 16;
    private const int MaxReplayIoHandles = 128;
    private const int MaxOpenHandlesPerSort = MaxMergeReaders + 1;
    internal const int MaxConcurrentReplaySorts = MaxReplayIoHandles / MaxOpenHandlesPerSort;
    internal const int ReplayPageRecordLimit = 128;

    // Spool streams match the 64 KiB source-archive buffer. On Linux each async FileStream refill
    // is a thread-pool hop, so 4 KiB buffers (about ten events) dominated merge and page reads.
    // Worst case is MaxReplayIoHandles * 64 KiB = 8 MiB of buffers across all admitted sorts.
    private const int SpoolBufferSize = 64 * 1024;

    // Admission is taken atomically for each complete external-sort preparation. Seven admitted
    // sorts can open at most 7 * (16 input readers + 1 output writer) = 119 handles, below the
    // global budget. Page loads use the same gate and release it before any event is yielded.
    private static readonly SemaphoreSlim ReplayIoAdmissions = new(
        MaxConcurrentReplaySorts,
        MaxConcurrentReplaySorts);

    // Same-process replay readers serialize before taking an exclusive source lease. Bounded
    // stripes avoid retaining a semaphore for each historical path.
    private static readonly SemaphoreSlim[] SourceReadGates = Enumerable.Range(0, 64)
        .Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly string[] RequiredEnvelopeFields = ["timestamp", "symbol", "type", "schemaVersion", "payload"];
    private static readonly byte[][] RequiredEnvelopeFieldsUtf8 = RequiredEnvelopeFields
        .Select(static name => Encoding.UTF8.GetBytes(name)).ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _path;
    private readonly int _sortRunRecordLimit;
    private readonly int _maxMergeReaders;
    private readonly IReadOnlyDictionary<string, int>? _symbolOrder;
    private readonly string _spoolRoot;
    private readonly DateOnly? _fromUtcDate;
    private readonly DateOnly? _toUtcDate;

    public JsonlReplayer(string path)
        : this(path, SortRunRecordLimit, MaxMergeReaders)
    {
    }

    /// <summary>Replays only these effective symbols, using their ranks for equal timestamps.</summary>
    public JsonlReplayer(string path, IReadOnlyDictionary<string, int> symbolOrder)
        : this(path, SortRunRecordLimit, MaxMergeReaders, spoolRoot: null,
            symbolOrder ?? throw new ArgumentNullException(nameof(symbolOrder)))
    {
    }

    /// <summary>
    /// Replays only these effective symbols whose UTC timestamp date falls in
    /// <paramref name="fromUtcDate"/> through <paramref name="toUtcDate"/> inclusive. Every source
    /// record is still read and validated; records outside the window are dropped before they are
    /// spooled, sorted and merged, so the replayed events and their order are those of an
    /// unwindowed replay filtered by the same dates. A window that starts after it ends replays
    /// nothing, as that filter would.
    /// </summary>
    public JsonlReplayer(
        string path,
        IReadOnlyDictionary<string, int> symbolOrder,
        DateOnly fromUtcDate,
        DateOnly toUtcDate)
        : this(path, SortRunRecordLimit, MaxMergeReaders, spoolRoot: null,
            symbolOrder ?? throw new ArgumentNullException(nameof(symbolOrder)),
            fromUtcDate, toUtcDate)
    {
    }

    internal JsonlReplayer(
        string path,
        int sortRunRecordLimit,
        int maxMergeReaders,
        string? spoolRoot = null,
        IReadOnlyDictionary<string, int>? symbolOrder = null,
        DateOnly? fromUtcDate = null,
        DateOnly? toUtcDate = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        if (sortRunRecordLimit <= 0)
            throw new ArgumentOutOfRangeException(nameof(sortRunRecordLimit));
        if (maxMergeReaders is < 2 or > MaxMergeReaders)
            throw new ArgumentOutOfRangeException(nameof(maxMergeReaders));

        _sortRunRecordLimit = sortRunRecordLimit;
        _maxMergeReaders = maxMergeReaders;
        _spoolRoot = spoolRoot ?? Path.GetTempPath();
        if (symbolOrder is not null)
            _symbolOrder = new Dictionary<string, int>(symbolOrder, StringComparer.OrdinalIgnoreCase);
        _fromUtcDate = fromUtcDate;
        _toUtcDate = toUtcDate;
    }

    public async IAsyncEnumerable<MarketEvent> ReadEventsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!JsonlArchiveFiles.Exists(_path) && !Directory.Exists(_path))
            yield break;

        IReadOnlyList<string> files = JsonlArchiveFiles.Exists(_path)
            ? [_path]
            : JsonlArchiveFiles.Enumerate(_path)
                .OrderBy(static file => file, StringComparer.Ordinal)
                .ToArray();

        // A partition copied between tiers (a verified copy that kept its source, or a retrieved
        // archive) would otherwise be read once per tier. Receipts say which files are copies.
        if (files.Count > 1)
            files = await Meridian.Storage.Lifecycle.MarketDataTierCopyFilter.ExcludeRedundantCopiesAsync(_path, files, ct).ConfigureAwait(false);

        if (files.Count == 0)
            yield break;

        var spoolDirectory = Path.Combine(_spoolRoot, $"meridian-replay-sort-{Guid.NewGuid():N}");
        var runs = new List<string>();
        var replayCompleted = false;

        await ReplayIoAdmissions.WaitAsync(ct).ConfigureAwait(false);
        var admissionHeld = true;
        try
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(spoolDirectory);
            else
                Directory.CreateDirectory(spoolDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Storage sinks retain arrival order, which can include late provider events. Produce
            // fixed-size sorted runs while opening only one physical source partition at a time.
            var chunk = new List<ReplayRecord>(_sortRunRecordLimit);
            for (var fileIndex = 0; fileIndex < files.Count; fileIndex++)
            {
                ct.ThrowIfCancellationRequested();
                await foreach (var record in ReadFileAsync(files[fileIndex], ct).ConfigureAwait(false))
                {
                    // Validate every source record before filtering by the requested symbols.
                    if (_symbolOrder is not null && !_symbolOrder.ContainsKey(record.Event.EffectiveSymbol))
                        continue;
                    // Out-of-window records are validated like any other but never spooled.
                    if (!IsInWindow(record.Event))
                        continue;
                    chunk.Add(record with { FileIndex = fileIndex });
                    if (chunk.Count == _sortRunRecordLimit)
                        await FlushRunAsync(chunk, runs, spoolDirectory, ct).ConfigureAwait(false);
                }
            }

            if (chunk.Count > 0)
                await FlushRunAsync(chunk, runs, spoolDirectory, ct).ConfigureAwait(false);

            if (runs.Count == 0)
                yield break;

            // Collapse to one run before yielding. No input handle survives a merge pass, and every
            // pass has a bounded fan-in reserved by the replay-level admission above.
            while (runs.Count > 1)
            {
                var nextRuns = new List<string>();
                for (var offset = 0; offset < runs.Count; offset += _maxMergeReaders)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = runs.Skip(offset).Take(_maxMergeReaders).ToArray();
                    var output = Path.Combine(spoolDirectory, $"merge-{Guid.NewGuid():N}.jsonl");
                    await WriteMergedRunAsync(batch, output, ct).ConfigureAwait(false);
                    nextRuns.Add(output);
                    foreach (var consumedRun in batch)
                        File.Delete(consumedRun);
                }

                runs = nextRuns;
            }

            // Retain one final run, load a bounded page by byte offset, close its handle and
            // release admission before yielding. Do not duplicate the run into page files.
            ReplayIoAdmissions.Release();
            admissionHeld = false;

            long pageOffset = 0;
            while (true)
            {
                var page = await ReadSpoolPageAsync(runs[0], pageOffset, ct).ConfigureAwait(false);
                if (page.Records.Count == 0)
                    break;
                pageOffset = page.NextOffset;
                foreach (var evt in page.Records)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return evt;
                }
            }

            replayCompleted = true;
        }
        finally
        {
            try
            {
                if (Directory.Exists(spoolDirectory))
                    Directory.Delete(spoolDirectory, recursive: true);
            }
            catch (IOException) when (!replayCompleted)
            {
                // Preserve the cancellation, parse failure, or early-disposal result. The unique
                // temp directory is best-effort cleanup on an abnormal path.
            }
            catch (UnauthorizedAccessException) when (!replayCompleted)
            {
                // Preserve the primary abnormal result rather than masking it with cleanup noise.
            }
            finally
            {
                if (admissionHeld)
                    ReplayIoAdmissions.Release();
            }
        }
    }

    private static async Task<(IReadOnlyList<MarketEvent> Records, long NextOffset)> ReadSpoolPageAsync(
        string path, long offset, CancellationToken ct)
    {
        await ReplayIoAdmissions.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: SpoolBufferSize, useAsync: true);
            stream.Position = offset;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            var records = new List<MarketEvent>(ReplayPageRecordLimit);
            while (records.Count < ReplayPageRecordLimit &&
                   await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                records.Add(ParseSpoolEvent(line, path));
                // Writers use BOM-free UTF-8 and LF. StreamReader.Position includes read-ahead.
                offset += Encoding.UTF8.GetByteCount(line) + 1L;
            }
            return (records, offset);
        }
        finally
        {
            ReplayIoAdmissions.Release();
        }
    }

    private static StreamWriter CreateSpoolWriter(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = SpoolBufferSize,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new StreamWriter(new FileStream(path, options), new UTF8Encoding(false)) { NewLine = "\n" };
    }

    private async Task FlushRunAsync(
        List<ReplayRecord> chunk,
        List<string> runs,
        string spoolDirectory,
        CancellationToken ct)
    {
        chunk.Sort(CompareRecords);
        var path = Path.Combine(spoolDirectory, $"run-{runs.Count:D8}-{Guid.NewGuid():N}.jsonl");
        await WriteRunAsync(chunk, path, ct).ConfigureAwait(false);
        runs.Add(path);
        chunk.Clear();
    }

    private async Task WriteMergedRunAsync(
        IReadOnlyList<string> inputRuns,
        string output,
        CancellationToken ct)
    {
        // Merge passes order by the spooled sort key and copy each line verbatim. The event JSON
        // was produced once when its sorted run was written and is parsed again only on read-back.
        await using var writer = CreateSpoolWriter(output);
        await foreach (var line in MergeRunsAsync(inputRuns, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
    }

    private async Task WriteRunAsync(
        IReadOnlyList<ReplayRecord> records,
        string output,
        CancellationToken ct)
    {
        await using var writer = CreateSpoolWriter(output);
        foreach (var record in records)
            await WriteSpoolRecordAsync(writer, record, ct).ConfigureAwait(false);
    }

    private async ValueTask WriteSpoolRecordAsync(
        StreamWriter writer,
        ReplayRecord record,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Spool line: utcTicks, symbol rank, file index, line number, then the event JSON. The
        // prefix is the complete sort key, so merge passes never deserialize the event.
        var json = JsonSerializer.Serialize(record.Event, MarketDataJsonContext.HighPerformanceOptions);
        var line = string.Concat(
            string.Join('\t',
                record.Event.Timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture),
                SymbolRank(record.Event).ToString(CultureInfo.InvariantCulture),
                record.FileIndex.ToString(CultureInfo.InvariantCulture),
                record.LineNumber.ToString(CultureInfo.InvariantCulture)),
            "\t",
            json);
        await writer.WriteLineAsync(line.AsMemory(), ct)
            .ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<string> MergeRunsAsync(
        IReadOnlyList<string> runs,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (runs.Count == 0)
            yield break;

        var enumerators = new IAsyncEnumerator<SpoolLine>?[runs.Count];
        var heap = new PriorityQueue<int, SpoolLine>(runs.Count, SpoolLineComparer.Instance);
        try
        {
            for (var index = 0; index < runs.Count; index++)
            {
                var enumerator = ReadSpoolRunAsync(runs[index], ct).GetAsyncEnumerator(ct);
                enumerators[index] = enumerator;
                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                    heap.Enqueue(index, enumerator.Current);
            }

            while (heap.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var index = heap.Dequeue();
                var enumerator = enumerators[index]!;
                yield return enumerator.Current.Line;
                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                    heap.Enqueue(index, enumerator.Current);
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
            {
                if (enumerator is not null)
                    await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async IAsyncEnumerable<SpoolLine> ReadSpoolRunAsync(
        string path,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: SpoolBufferSize,
            useAsync: true);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var key = ParseSpoolKey(line, path, out _);
            yield return new SpoolLine(key, line);
        }
    }

    private static SpoolKey ParseSpoolKey(string line, string path, out int jsonStart)
    {
        var span = line.AsSpan();
        Span<Range> fields = stackalloc Range[5];
        if (span.Split(fields, '\t') != 5)
            throw new InvalidDataException($"Malformed replay spool record in '{path}'.");

        if (!long.TryParse(span[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture, out var utcTicks) ||
            !int.TryParse(span[fields[1]], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rank) ||
            !int.TryParse(span[fields[2]], NumberStyles.None, CultureInfo.InvariantCulture, out var fileIndex) ||
            !long.TryParse(span[fields[3]], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber) ||
            fileIndex < 0 ||
            lineNumber <= 0)
        {
            throw new InvalidDataException($"Malformed replay spool position in '{path}'.");
        }

        jsonStart = fields[4].Start.GetOffset(line.Length);
        return new SpoolKey(utcTicks, rank, fileIndex, lineNumber);
    }

    private static MarketEvent ParseSpoolEvent(string line, string path)
    {
        ParseSpoolKey(line, path, out var jsonStart);
        MarketEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<MarketEvent>(
                line.AsSpan(jsonStart),
                MarketDataJsonContext.HighPerformanceOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed replay spool event in '{path}'.", ex);
        }

        return evt ?? throw new InvalidDataException($"Null replay spool event in '{path}'.");
    }

    private static bool HasMatchingPayload(MarketEvent evt) => evt.Type switch
    {
        MarketEventType.Trade => evt.Payload is Trade,
        MarketEventType.L2Snapshot or MarketEventType.Depth => evt.Payload is LOBSnapshot or L2SnapshotPayload,
        MarketEventType.BboQuote or MarketEventType.Quote => evt.Payload is BboQuotePayload,
        MarketEventType.OrderFlow => evt.Payload is OrderFlowStatistics,
        MarketEventType.Integrity => evt.Payload is IntegrityEvent or DepthIntegrityEvent,
        MarketEventType.Heartbeat => evt.Payload is Contracts.Domain.Events.MarketEventPayload.HeartbeatPayload,
        MarketEventType.HistoricalBar => evt.Payload is HistoricalBar,
        MarketEventType.HistoricalQuote => evt.Payload is HistoricalQuote,
        MarketEventType.HistoricalTrade => evt.Payload is HistoricalTrade,
        MarketEventType.HistoricalAuction => evt.Payload is HistoricalAuction,
        MarketEventType.AggregateBar => evt.Payload is AggregateBarPayload,
        MarketEventType.OptionQuote => evt.Payload is OptionQuote,
        MarketEventType.OptionTrade => evt.Payload is OptionTrade,
        MarketEventType.OptionGreeks => evt.Payload is GreeksSnapshot,
        MarketEventType.OptionChain => evt.Payload is OptionChainSnapshot,
        MarketEventType.OpenInterest => evt.Payload is OpenInterestUpdate,
        MarketEventType.OrderAdd => evt.Payload is OrderAdd,
        MarketEventType.OrderModify => evt.Payload is OrderModify,
        MarketEventType.OrderCancel => evt.Payload is OrderCancel,
        MarketEventType.OrderExecute => evt.Payload is OrderExecute,
        MarketEventType.OrderReplace => evt.Payload is OrderReplace,
        _ => false
    };

    /// <summary>
    /// Requires the persisted envelope fields (case-insensitive, as the serializer binds them) on an
    /// object root, then deserializes the same UTF-8 once. Non-object roots are left to the
    /// serializer, which rejects them or yields null exactly as before.
    /// </summary>
    private static MarketEvent? ParseSourceEvent(string line)
    {
        var maxBytes = StrictUtf8.GetMaxByteCount(line.Length);
        byte[]? rented = null;
        var buffer = maxBytes <= 4096
            ? stackalloc byte[4096]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var utf8 = buffer[..StrictUtf8.GetBytes(line, buffer)];
            RequireEnvelopeFields(utf8);
            return JsonSerializer.Deserialize<MarketEvent>(utf8, MarketDataJsonContext.HighPerformanceOptions);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void RequireEnvelopeFields(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return;

        var seen = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            seen |= RequiredEnvelopeFieldBit(ref reader);
            reader.Read();
            reader.Skip();
        }

        if (seen != (1 << RequiredEnvelopeFields.Length) - 1)
            throw new JsonException("Missing required persisted event fields.");
    }

    private static int RequiredEnvelopeFieldBit(ref Utf8JsonReader reader)
    {
        var raw = reader.ValueSpan;
        // ASCII names compare byte-wise; escaped or non-ASCII names use the same OrdinalIgnoreCase
        // comparison the previous HashSet applied, so no spelling changes acceptance.
        string? name = reader.ValueIsEscaped || !Ascii.IsValid(raw) ? reader.GetString() : null;
        for (var index = 0; index < RequiredEnvelopeFields.Length; index++)
        {
            var match = name is null
                ? Ascii.EqualsIgnoreCase(raw, RequiredEnvelopeFieldsUtf8[index])
                : string.Equals(name, RequiredEnvelopeFields[index], StringComparison.OrdinalIgnoreCase);
            if (match)
                return 1 << index;
        }

        return 0;
    }

    private static async IAsyncEnumerable<ReplayRecord> ReadFileAsync(
        string file,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var gate = SourceReadGates[(uint)comparer.GetHashCode(Path.GetFullPath(JsonlArchiveFiles.LogicalPath(file))) % (uint)SourceReadGates.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var fs = await JsonlArchiveFiles.OpenReadAsync(file, ct, FileShare.None)
                .ConfigureAwait(false);
            // Closed-capture lease: an active sink returns IOException instead of exposing a partial
            // tail to the parser. No source lease survives sort preparation or a public replay yield.
            var sourceFile = fs.Name;
            var stream = CompressedJsonlStream.Decompress(fs, sourceFile);
            using var reader = new StreamReader(stream);
            long lineNumber = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    yield break;

                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                MarketEvent? evt;
                try
                {
                    evt = ParseSourceEvent(line);
                    if (evt is not null && (evt.Timestamp == default || string.IsNullOrWhiteSpace(evt.Symbol) ||
                        evt.CanonicalSymbol is not null && string.IsNullOrWhiteSpace(evt.CanonicalSymbol) ||
                        evt.Type == MarketEventType.Unknown || !Enum.IsDefined(evt.Type) ||
                        evt.SchemaVersion != 1 || !HasMatchingPayload(evt)))
                        throw new JsonException("Invalid persisted event timestamp, symbol, type, schema version, or payload.");
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
                {
                    throw new InvalidDataException(
                        $"Malformed JSONL record in replay file '{sourceFile}' at line {lineNumber}.",
                        ex);
                }

                if (evt is null)
                {
                    throw new InvalidDataException(
                        $"Null JSONL record in replay file '{sourceFile}' at line {lineNumber}.");
                }

                yield return new ReplayRecord(evt, lineNumber, FileIndex: 0);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsInWindow(MarketEvent evt)
    {
        if (_fromUtcDate is null && _toUtcDate is null)
            return true;
        var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
        return (_fromUtcDate is not { } from || date >= from) && (_toUtcDate is not { } to || date <= to);
    }

    private int CompareRecords(ReplayRecord left, ReplayRecord right) =>
        new SpoolKey(left.Event.Timestamp.UtcTicks, SymbolRank(left.Event), left.FileIndex, left.LineNumber)
            .CompareTo(new SpoolKey(right.Event.Timestamp.UtcTicks, SymbolRank(right.Event), right.FileIndex, right.LineNumber));

    // Without a rank map every rank is zero, so ordering falls through to file and line position.
    private int SymbolRank(MarketEvent evt) => _symbolOrder is null ? 0 : _symbolOrder[evt.EffectiveSymbol];

    private readonly record struct ReplayRecord(MarketEvent Event, long LineNumber, int FileIndex);

    /// <summary>Replay order: UTC timestamp, requested symbol rank, source file, source line.</summary>
    private readonly record struct SpoolKey(long UtcTicks, int SymbolRank, int FileIndex, long LineNumber)
        : IComparable<SpoolKey>
    {
        public int CompareTo(SpoolKey other)
        {
            var comparison = UtcTicks.CompareTo(other.UtcTicks);
            if (comparison != 0)
                return comparison;
            comparison = SymbolRank.CompareTo(other.SymbolRank);
            if (comparison != 0)
                return comparison;
            comparison = FileIndex.CompareTo(other.FileIndex);
            return comparison != 0 ? comparison : LineNumber.CompareTo(other.LineNumber);
        }
    }

    private readonly record struct SpoolLine(SpoolKey Key, string Line);

    private sealed class SpoolLineComparer : IComparer<SpoolLine>
    {
        public static readonly SpoolLineComparer Instance = new();

        public int Compare(SpoolLine x, SpoolLine y) => x.Key.CompareTo(y.Key);
    }
}
