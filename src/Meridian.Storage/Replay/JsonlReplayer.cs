using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using System.Text.Json;
using Meridian.Core.Logging;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;

namespace Meridian.Storage.Replay;

/// <summary>
/// Reads previously captured JSONL events (optionally compressed) from a file or directory and
/// replays them as <see cref="MarketEvent"/> objects in deterministic timestamp order.
/// </summary>
public sealed partial class JsonlReplayer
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

    /// <summary>
    /// Opt-in financial projection. The ordinary reader always preserves raw evidence.
    /// Edges are collected in the existing validation pass, so a later correction can
    /// resolve an earlier trade without loading the tape into memory. To reconstruct
    /// knowledge at a cutoff, only observations with a proven receipt time qualify.
    /// </summary>
    public bool EffectiveObservations { get; init; }
    public DateTimeOffset? KnownBy { get; init; }

    /// <summary>For a causal simulation, release native observations no earlier than receipt.
    /// The payload retains the original source timestamp. Legacy events use their event clock.</summary>
    public bool OrderByReceipt { get; init; }

    /// <summary>A sealed read uses only the exact scope checked before strategy initialization.</summary>
    public IReadOnlyList<ResearchWorkingSetEntry>? VerifiedPartitions { get; init; }

    /// <summary>
    /// Also replays <see cref="HistoricalBar"/> records from files whose name declares a non-daily
    /// granularity (<c>bar_weekly_*</c>, <c>bar_1min_*</c>). The payload has no granularity, so
    /// callers would take them for daily bars; only raw inspection should set this.
    /// </summary>
    public bool IncludeNonDailyBars { get; init; }

    /// <summary>
    /// In-scope bars the last read left out because their file is not daily. Complete before the
    /// first event is returned; every exclusion is also logged.
    /// </summary>
    public IReadOnlyList<NonDailyBarExclusion> NonDailyBarsExcluded { get; private set; } = [];

    public async IAsyncEnumerable<MarketEvent> ReadEventsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (OrderByReceipt && EffectiveObservations)
            throw new InvalidOperationException("Choose either receipt-order replay or a restated financial projection.");
        var files = await ResolveSourceFilesAsync(ct).ConfigureAwait(false);
        if (files.Count == 0)
            yield break;

        var spoolDirectory = Path.Combine(_spoolRoot, $"meridian-replay-sort-{Guid.NewGuid():N}");
        var runs = new List<string>();
        var lifecycle = EffectiveObservations ? new TradeLifecycle() : null;
        var originals = EffectiveObservations || OrderByReceipt ? new NativeTradeIndex() : null;
        var replayCompleted = false;
        var excluded = new Dictionary<(string Symbol, DataGranularity Granularity), long>();
        NonDailyBarsExcluded = [];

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
                var nonDaily = IncludeNonDailyBars ? null : BackfillBarFiles.DeclaredNonDaily(files[fileIndex]);
                await foreach (var record in ReadFileAsync(files[fileIndex], ct).ConfigureAwait(false))
                {
                    // Validate every source record before filtering by the requested symbols.
                    if (_symbolOrder is not null && !_symbolOrder.ContainsKey(record.Event.EffectiveSymbol))
                        continue;
                    var item = record.Event;
                    if (KnownBy is { } cutoff && (item.ReceivedAtUtc == default || item.ReceivedAtUtc > cutoff))
                        continue;
                    // A same-session correction can be stored on the next UTC date.
                    if (lifecycle is not null && item.Payload is TradeAmendment change)
                    {
                        lifecycle.Add(item.Source, change, item.ReceivedAtUtc);
                        continue;
                    }
                    if (originals is not null && item.Payload is AggregateBarPayload { IsPartial: true })
                        continue;
                    if (originals is not null && AggregateRevision.IsStreaming(item) && item.Payload is AggregateBarPayload bar)
                        item = item with { Timestamp = bar.EndTime };
                    if (OrderByReceipt && item.ReceivedAtUtc > item.Timestamp &&
                        (item.Payload is Trade { Origin: not null } or BboQuotePayload { Origin: not null } or TradeAmendment or
                            OrderFlowStatistics { CauseId: not null } ||
                            AggregateRevision.IsStreaming(item) && item.Payload is AggregateBarPayload { Feed: not null }))
                        item = item with { Timestamp = item.ReceivedAtUtc };
                    if (!IsInWindow(item))
                        continue;
                    if (nonDaily is { } granularity && item.Payload is HistoricalBar)
                    {
                        var key = (item.EffectiveSymbol.ToUpperInvariant(), granularity);
                        excluded[key] = excluded.GetValueOrDefault(key) + 1;
                        continue;
                    }
                    chunk.Add(record with { Event = item, FileIndex = fileIndex });
                    if (chunk.Count == _sortRunRecordLimit)
                        await FlushRunAsync(chunk, runs, spoolDirectory, ct).ConfigureAwait(false);
                }
            }

            NonDailyBarsExcluded = excluded
                .Select(static pair => new NonDailyBarExclusion(pair.Key.Symbol, pair.Key.Granularity, pair.Value))
                .OrderBy(static row => row.Symbol, StringComparer.Ordinal).ThenBy(static row => row.Granularity).ToArray();
            LogExclusions(NonDailyBarsExcluded);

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

            // The existing external sort puts all publications with the same economic
            // timestamp together, including those straddling a page boundary.
            List<MarketEvent>? pending = null;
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
                    if (originals is not null && evt.Payload is Trade print && !originals.Add(evt.Source, print))
                        continue;
                    if (lifecycle is null)
                    {
                        yield return evt;
                        continue;
                    }
                    if (pending is { Count: > 0 } && pending[0].Timestamp != evt.Timestamp)
                    {
                        foreach (var selected in SelectWindow(pending))
                            yield return selected;
                        pending.Clear();
                    }

                    var item = evt;
                    if (evt.Payload is Trade trade)
                    {
                        var resolution = lifecycle.Resolve(evt.Source, trade);
                        if (resolution.Effective is null)
                            continue;
                        item = evt with { Payload = resolution.Effective };
                    }
                    if (pending is { Count: > 0 } || AggregateRevision.IsStreaming(item))
                        (pending ??= []).Add(item);
                    else
                        yield return item;
                }
            }
            if (pending is { Count: > 0 })
                foreach (var selected in SelectWindow(pending))
                    yield return selected;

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

    /// <summary>
    /// Physical source files in replay order, after the sealed-set and tier-copy checks.
    /// </summary>
    private async Task<IReadOnlyList<string>> ResolveSourceFilesAsync(CancellationToken ct)
    {
        if (!JsonlArchiveFiles.Exists(_path) && !Directory.Exists(_path))
        {
            if (VerifiedPartitions is not null)
                throw new InvalidDataException("The sealed data root disappeared before replay.");
            return [];
        }

        IReadOnlyList<string> files = JsonlArchiveFiles.Exists(_path)
            ? [_path]
            : JsonlArchiveFiles.Enumerate(_path)
                .OrderBy(static file => file, StringComparer.Ordinal)
                .ToArray();

        if (VerifiedPartitions is { } verified)
        {
            // Match relative names before opening anything. The manifest cannot supply
            // an arbitrary path, and a newly rotated partition is outside this replay.
            var scope = verified.Where(p => JsonlArchiveFiles.IsCanonicalArchivePath(p.RelativePath))
                .ToDictionary(p => p.RelativePath, StringComparer.Ordinal);
            files = files.Where(path => scope.ContainsKey(Path.GetRelativePath(_path, path).Replace('\\', '/'))).ToArray();
            if (files.Count != scope.Keys.Select(JsonlArchiveFiles.LogicalPath).Distinct(StringComparer.Ordinal).Count())
                throw new InvalidDataException("A verified research partition disappeared before replay.");
            foreach (var path in files)
            {
                var entry = scope[Path.GetRelativePath(_path, path).Replace('\\', '/')];
                var (length, digest) = await FileResearchWorkingSetStore.HashAsync(path, ct).ConfigureAwait(false);
                if (length != entry.SizeBytes || !Meridian.Contracts.Integrity.Sha256Digest.FixedEquals(digest, entry.Sha256))
                    throw new InvalidDataException("A verified research partition changed before replay.");
            }
        }

        // A partition copied between tiers (a verified copy that kept its source, or a retrieved
        // archive) would otherwise be read once per tier. Receipts say which files are copies.
        if (files.Count > 1)
            files = await Meridian.Storage.Lifecycle.MarketDataTierCopyFilter.ExcludeRedundantCopiesAsync(_path, files, ct).ConfigureAwait(false);

        return files;
    }

    private void LogExclusions(IReadOnlyList<NonDailyBarExclusion> exclusions)
    {
        foreach (var row in exclusions)
        {
            LoggingSetup.ForContext<JsonlReplayer>().Warning(
                "Left {Bars} {Granularity} bars of {Symbol} out of replay of {Path}: they are not daily bars",
                row.Bars, row.Granularity, row.Symbol, _path);
        }
    }

    private static async Task<(IReadOnlyList<MarketEvent> Records, long NextOffset)> ReadSpoolPageAsync(
        string path, long offset, CancellationToken ct)
    {
        await ReplayIoAdmissions.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Unbuffered: the line reader's pooled buffer is the only read buffer, so a page load
            // allocates no stream buffer and decodes no UTF-16 line before deserializing.
            await using var reader = new SpoolLineReader(path, offset);
            var records = new List<MarketEvent>(ReplayPageRecordLimit);
            while (records.Count < ReplayPageRecordLimit &&
                   await reader.MoveNextAsync(ct).ConfigureAwait(false))
            {
                records.Add(ParseSpoolEvent(reader.Line.Span, path));
            }
            return (records, offset + reader.BytesConsumed);
        }
        finally
        {
            ReplayIoAdmissions.Release();
        }
    }

    private static FileStream CreateSpoolStream(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            // SpoolRunWriter batches whole lines into its own pooled buffer.
            BufferSize = 0,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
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

    private static async Task WriteMergedRunAsync(
        IReadOnlyList<string> inputRuns,
        string output,
        CancellationToken ct)
    {
        // Merge passes order by the spooled sort key and copy each line's bytes verbatim. The event
        // JSON was produced once when its sorted run was written and is parsed again only on read-back.
        await using var writer = new SpoolRunWriter(CreateSpoolStream(output));
        var readers = new SpoolLineReader?[inputRuns.Count];
        var heap = new PriorityQueue<int, SpoolKey>(inputRuns.Count);
        try
        {
            for (var index = 0; index < inputRuns.Count; index++)
            {
                var reader = new SpoolLineReader(inputRuns[index], offset: 0);
                readers[index] = reader;
                if (await reader.MoveNextAsync(ct).ConfigureAwait(false))
                    heap.Enqueue(index, ParseSpoolKey(reader.Line.Span, inputRuns[index], out _));
            }

            while (heap.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var index = heap.Dequeue();
                var reader = readers[index]!;
                await writer.WriteLineAsync(reader.Line, ct).ConfigureAwait(false);
                if (await reader.MoveNextAsync(ct).ConfigureAwait(false))
                    heap.Enqueue(index, ParseSpoolKey(reader.Line.Span, inputRuns[index], out _));
            }
        }
        finally
        {
            foreach (var reader in readers)
            {
                if (reader is not null)
                    await reader.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task WriteRunAsync(
        IReadOnlyList<ReplayRecord> records,
        string output,
        CancellationToken ct)
    {
        await using var writer = new SpoolRunWriter(CreateSpoolStream(output));
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            // Spool line: UTC ticks, symbol rank, receipt order, file index, line, then event JSON. The
            // prefix is the complete sort key, so merge passes never deserialize the event.
            await writer.WriteRecordAsync(
                SortKey(record),
                record.Event,
                ct).ConfigureAwait(false);
        }
    }

    private static SpoolKey ParseSpoolKey(ReadOnlySpan<byte> line, string path, out int jsonStart)
    {
        // Five tab-separated key fields, then the event JSON (which never contains a raw tab).
        Span<Range> fields = stackalloc Range[5];
        var position = 0;
        for (var field = 0; field < fields.Length; field++)
        {
            var tab = line[position..].IndexOf((byte)'\t');
            if (tab < 0)
                throw new InvalidDataException($"Malformed replay spool record in '{path}'.");
            fields[field] = new Range(position, position + tab);
            position += tab + 1;
        }

        if (!long.TryParse(line[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture, out var utcTicks) ||
            !int.TryParse(line[fields[1]], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rank) ||
            !long.TryParse(line[fields[2]], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var receiptOrder) ||
            !int.TryParse(line[fields[3]], NumberStyles.None, CultureInfo.InvariantCulture, out var fileIndex) ||
            !long.TryParse(line[fields[4]], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber) ||
            fileIndex < 0 ||
            lineNumber <= 0)
        {
            throw new InvalidDataException($"Malformed replay spool position in '{path}'.");
        }

        jsonStart = position;
        return new SpoolKey(utcTicks, rank, receiptOrder, fileIndex, lineNumber);
    }

    private static MarketEvent ParseSpoolEvent(ReadOnlySpan<byte> line, string path)
    {
        ParseSpoolKey(line, path, out var jsonStart);
        MarketEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<MarketEvent>(
                line[jsonStart..],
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
        MarketEventType.TradeAmendment => evt.Payload is TradeAmendment,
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
            if (!HasEnvelopeFields(utf8))
            {
                // Scheduled backfills used to store bars without an envelope. Those files are read as
                // they are; anything else without the envelope stays malformed.
                return StoredMarketEventJson.TryReadBareBar(utf8.ToArray(), out var bar)
                    ? bar
                    : throw new JsonException("Missing required persisted event fields.");
            }

            return JsonSerializer.Deserialize<MarketEvent>(utf8, MarketDataJsonContext.HighPerformanceOptions);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool HasEnvelopeFields(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return true;

        var seen = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            seen |= RequiredEnvelopeFieldBit(ref reader);
            reader.Read();
            reader.Skip();
        }

        return seen == (1 << RequiredEnvelopeFields.Length) - 1;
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

    private async IAsyncEnumerable<ReplayRecord> ReadFileAsync(
        string file,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var gate = SourceReadGates[(uint)comparer.GetHashCode(Path.GetFullPath(JsonlArchiveFiles.LogicalPath(file))) % (uint)SourceReadGates.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A partial tail never reaches the parser: an unknown writer is refused, and a file the live
            // sink holds ends at its last complete line. No source lease survives sort preparation or a
            // public replay yield.
            var sealedLength = VerifiedPartitions?.Single(entry => string.Equals(
                entry.RelativePath, Path.GetRelativePath(_path, file).Replace('\\', '/'), StringComparison.Ordinal)).SizeBytes;
            await using var capture = await JsonlCapture.OpenAsync(file, ct, sealedLength).ConfigureAwait(false);
            var sourceFile = capture.Name;
            using var reader = new StreamReader(capture.Content);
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

    private static IEnumerable<MarketEvent> SelectWindow(List<MarketEvent> window)
    {
        var latest = AggregateRevision.Current(window.Where(AggregateRevision.IsStreaming)).ToHashSet(ReferenceEqualityComparer.Instance);
        return window.Where(item => !AggregateRevision.IsStreaming(item) || latest.Remove(item));
    }

    private bool IsInWindow(MarketEvent evt)
    {
        if (_fromUtcDate is null && _toUtcDate is null)
            return true;
        var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
        return (_fromUtcDate is not { } from || date >= from) && (_toUtcDate is not { } to || date <= to);
    }

    private SpoolKey SortKey(ReplayRecord record) =>
        new(record.Event.Timestamp.UtcTicks, SymbolRank(record.Event),
            OrderByReceipt && record.Event.ReceivedAtUtc != default ? record.Event.ReceivedAtMonotonic : 0,
            record.FileIndex, record.LineNumber);

    private int CompareRecords(ReplayRecord left, ReplayRecord right) =>
        SortKey(left).CompareTo(SortKey(right));

    // Without a rank map every rank is zero, so ordering falls through to file and line position.
    private int SymbolRank(MarketEvent evt) => _symbolOrder is null ? 0 : _symbolOrder[evt.EffectiveSymbol];

    private readonly record struct ReplayRecord(MarketEvent Event, long LineNumber, int FileIndex);

    /// <summary>Replay order: UTC timestamp, requested symbol rank, optional receipt order, source file, source line.</summary>
    private readonly record struct SpoolKey(long UtcTicks, int SymbolRank, long ReceiptOrder, int FileIndex, long LineNumber)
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
            comparison = ReceiptOrder.CompareTo(other.ReceiptOrder);
            if (comparison != 0)
                return comparison;
            comparison = FileIndex.CompareTo(other.FileIndex);
            return comparison != 0 ? comparison : LineNumber.CompareTo(other.LineNumber);
        }
    }

    /// <summary>
    /// Writes spool lines as UTF-8 into a pooled buffer and hands the file whole 64 KiB batches.
    /// The event JSON is serialized straight to UTF-8 with the same options, so no UTF-16 copy of
    /// the line is built.
    /// </summary>
    private sealed class SpoolRunWriter : IBufferWriter<byte>, IAsyncDisposable
    {
        private static readonly JsonWriterOptions JsonOptions = new()
        {
            // HighPerformanceOptions is compact and uses the default encoder. A spool line must
            // never contain a raw newline, so indentation is fixed off here.
            Encoder = MarketDataJsonContext.HighPerformanceOptions.Encoder,
            Indented = false,
            SkipValidation = true
        };

        private readonly FileStream _stream;
        private readonly Utf8JsonWriter _json;
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(SpoolBufferSize * 2);
        private int _written;

        public SpoolRunWriter(FileStream stream)
        {
            _stream = stream;
            _json = new Utf8JsonWriter(this, JsonOptions);
        }

        public async ValueTask WriteRecordAsync(SpoolKey key, MarketEvent evt, CancellationToken ct)
        {
            WriteNumber(key.UtcTicks);
            WriteByte((byte)'\t');
            WriteNumber(key.SymbolRank);
            WriteByte((byte)'\t');
            WriteNumber(key.ReceiptOrder);
            WriteByte((byte)'\t');
            WriteNumber(key.FileIndex);
            WriteByte((byte)'\t');
            WriteNumber(key.LineNumber);
            WriteByte((byte)'\t');
            JsonSerializer.Serialize(_json, evt, MarketDataJsonContext.HighPerformanceOptions);
            _json.Flush();
            _json.Reset();
            WriteByte((byte)'\n');
            if (_written >= SpoolBufferSize)
                await FlushAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct)
        {
            line.Span.CopyTo(GetSpan(line.Length + 1));
            Advance(line.Length);
            WriteByte((byte)'\n');
            if (_written >= SpoolBufferSize)
                await FlushAsync(ct).ConfigureAwait(false);
        }

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(_written);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_written > 0)
                    await FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await _json.DisposeAsync().ConfigureAwait(false);
                await _stream.DisposeAsync().ConfigureAwait(false);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
            }
        }

        private async ValueTask FlushAsync(CancellationToken ct)
        {
            await _stream.WriteAsync(_buffer.AsMemory(0, _written), ct).ConfigureAwait(false);
            _written = 0;
        }

        private void WriteNumber(long value)
        {
            if (!value.TryFormat(GetSpan(20), out var count, default, CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Replay spool key field did not fit its buffer.");
            Advance(count);
        }

        private void WriteByte(byte value)
        {
            GetSpan(1)[0] = value;
            Advance(1);
        }

        private void Ensure(int sizeHint)
        {
            var required = _written + Math.Max(sizeHint, 1);
            if (required <= _buffer.Length)
                return;
            var larger = ArrayPool<byte>.Shared.Rent(Math.Max(required, _buffer.Length * 2));
            _buffer.AsSpan(0, _written).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
    }

    /// <summary>
    /// Reads LF-terminated spool lines as UTF-8 from a byte offset, through one pooled buffer.
    /// <see cref="Line"/> is valid until the next <see cref="MoveNextAsync"/>. Writers emit only
    /// digits, tabs and compact JSON, which escapes control characters, so LF is the only line
    /// terminator that can occur. A final line without LF is still returned, as
    /// <see cref="StreamReader.ReadLineAsync(CancellationToken)"/> did.
    /// </summary>
    private sealed class SpoolLineReader : IAsyncDisposable
    {
        private readonly FileStream _stream;
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(SpoolBufferSize);
        private int _next;
        private int _end;
        private bool _eof;

        public SpoolLineReader(string path, long offset)
        {
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 0, useAsync: true);
            _stream.Position = offset;
        }

        public ReadOnlyMemory<byte> Line { get; private set; }

        /// <summary>Bytes consumed from the starting offset, including each line's LF.</summary>
        public long BytesConsumed { get; private set; }

        public async ValueTask<bool> MoveNextAsync(CancellationToken ct)
        {
            var scanned = 0;
            while (true)
            {
                var pending = _buffer.AsSpan(_next + scanned, _end - _next - scanned);
                var newline = pending.IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    var length = scanned + newline;
                    Line = _buffer.AsMemory(_next, length);
                    _next += length + 1;
                    BytesConsumed += length + 1;
                    return true;
                }

                scanned = _end - _next;
                if (_eof)
                {
                    if (scanned == 0)
                    {
                        Line = default;
                        return false;
                    }

                    Line = _buffer.AsMemory(_next, scanned);
                    _next = _end;
                    BytesConsumed += scanned;
                    return true;
                }

                if (_next > 0)
                {
                    // Keep the partial line and refill behind it.
                    _buffer.AsSpan(_next, scanned).CopyTo(_buffer);
                    _next = 0;
                    _end = scanned;
                }
                else if (_end == _buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                    _buffer.AsSpan(0, _end).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = larger;
                }

                var read = await _stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
                if (read == 0)
                    _eof = true;
                else
                    _end += read;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
            Line = default;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }
}
