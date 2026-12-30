using System.Buffers;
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
    // A chunk this full is spooled at a source-file boundary that would break its order, so a file
    // already in replay order stays one sorted segment. Smaller chunks keep filling: many short
    // files must not become as many segments.
    private const int MinFileBoundaryChunkDivisor = 16;
    internal const int MaxConcurrentReplaySorts = MaxReplayIoHandles / MaxOpenHandlesPerSort;
    internal const int ReplayPageRecordLimit = 128;

    // Spool buffers match the 64 KiB source-archive buffer. On Linux each async file refill is a
    // thread-pool hop, so 4 KiB buffers (about ten events) dominated merge and page reads. Worst
    // case is MaxReplayIoHandles * 64 KiB = 8 MiB of buffers across all admitted sorts, plus the
    // retained merge buffers bounded in JsonlReplayer.Spool.cs.
    private const int SpoolBufferSize = 64 * 1024;

    // Admission is taken atomically for each complete external-sort preparation. A merge reads all
    // its segments through one input handle, so an admitted sort stays far below the 16 input
    // readers + 1 output writer the budget reserves. Page loads use the same gate and release it
    // before any event is yielded.
    private static readonly SemaphoreSlim ReplayIoAdmissions = new(
        MaxConcurrentReplaySorts,
        MaxConcurrentReplaySorts);

    // Same-process replay readers serialize before taking an exclusive source lease. Bounded
    // stripes avoid retaining a semaphore for each historical path.
    private static readonly SemaphoreSlim[] SourceReadGates = Enumerable.Range(0, 64)
        .Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly string[] RequiredEnvelopeFields = ["timestamp", "symbol", "type", "schemaVersion", "payload"];
    private static readonly int PayloadField = 1 << Array.IndexOf(RequiredEnvelopeFields, "payload");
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
    private IReadOnlySet<string>? TradePartitions { get; init; }
    private IReadOnlySet<string>? NativeOnlyPartitions { get; init; }
    private Action<string, Trade>? ObserveChartOriginal { get; init; }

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

    /// <summary>
    /// Restates trades for an interactive chart from a subset of the local archive.
    /// The names only filter independently discovered files. They grant no access to
    /// additional paths and provide no evidence of a sealed research working set.
    /// </summary>
    public static JsonlReplayer ForTradeProjection(
        string dataRoot, string symbol, IEnumerable<string> relativePaths, DateOnly? from, DateOnly? to,
        IReadOnlySet<string>? nativeOnlyPartitions = null, Action<string, Trade>? observeOriginal = null)
    {
        var symbols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [symbol] = 0 };
        return new JsonlReplayer(dataRoot, symbols, from ?? DateOnly.MinValue, to ?? DateOnly.MaxValue)
        {
            EffectiveObservations = true,
            TradePartitions = relativePaths.ToHashSet(StringComparer.Ordinal),
            NativeOnlyPartitions = nativeOnlyPartitions?.ToHashSet(StringComparer.Ordinal),
            ObserveChartOriginal = observeOriginal
        };
    }
    public DateTimeOffset? KnownBy { get; init; }

    /// <summary>For a causal simulation, release native observations no earlier than receipt.
    /// The payload retains the original source timestamp. Legacy events use their event clock.</summary>
    public bool OrderByReceipt { get; init; }

    /// <summary>
    /// Checks possible repricings in the captured daily bars before the first
    /// event is returned. The callback consumes a bounded ordered stream. Reading the
    /// original spool keeps this check and subsequent replay on the same bytes.
    /// </summary>
    public Func<IAsyncEnumerable<MarketEvent>, CancellationToken, Task>? InspectAdjustedVersionsAsync { get; init; }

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
        SpoolRunWriter? spoolWriter = null;
        SpoolPageReader? pages = null;
        var lifecycle = EffectiveObservations ? new TradeLifecycle() : null;
        // Receipt-order output still emits the original amendments. Its index
        // below is only used to check the provenance of legacy flow summaries.
        var amendmentEvidence = lifecycle;
        var history = EffectiveObservations ? new HistoricalReplay() : null;
        LegacyPriceReports? priceReports = null;
        var originals = EffectiveObservations || OrderByReceipt
            ? new NativeTradeIndex(verifyDuplicateContent: TradePartitions is not null) : null;
        var replayCompleted = false;
        var hasAdjustedBars = false;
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
            // fixed-size sorted chunks while opening only one physical source partition at a time.
            // The spool is one file: a chunk that continues the previous one in replay order extends
            // its segment, so ordered sources need no merge pass and often no sort.
            spoolWriter = new SpoolRunWriter(NewSpoolPath(spoolDirectory, "run"));
            var chunk = new SortChunk(_sortRunRecordLimit);
            var minBoundaryChunk = Math.Max(1, _sortRunRecordLimit / MinFileBoundaryChunkDivisor);
            for (var fileIndex = 0; fileIndex < files.Count; fileIndex++)
            {
                ct.ThrowIfCancellationRequested();
                var nonDaily = IncludeNonDailyBars ? null : BackfillBarFiles.DeclaredNonDaily(files[fileIndex]);
                var nativeOnly = NativeOnlyPartitions is { Count: > 0 } adjacent &&
                    adjacent.Contains(Path.GetRelativePath(_path, files[fileIndex]));
                await foreach (var record in ReadFileAsync(files[fileIndex], ct).ConfigureAwait(false))
                {
                    // Validate every source record before filtering by the requested symbols.
                    if (_symbolOrder is not null && !_symbolOrder.ContainsKey(record.Event.EffectiveSymbol))
                        continue;
                    var item = record.Event;
                    if ((OrderByReceipt || KnownBy.HasValue) && item.Payload is OptionQuote or OptionChainSnapshot)
                        item = WithOptionReceipt(item);
                    if (KnownBy is { } cutoff && (item.ReceivedAtUtc == default || item.ReceivedAtUtc > cutoff))
                        continue;
                    // A previous adapter could publish both a price-only print and
                    // its derived flow. The summary can be in a different file.
                    if (originals is not null && item.Payload is Trade oldPrint &&
                        NativeTradeIndex.IsPriceReport(item.Source, oldPrint))
                    {
                        (priceReports ??= new()).Observe(item, oldPrint);
                        continue;
                    }
                    // A same-session correction can be stored on the next UTC date.
                    if (originals is not null && item.Payload is TradeAmendment change)
                    {
                        (amendmentEvidence ??= new()).Add(item.Source, change, item.ReceivedAtUtc, item.ReceivedAtMonotonic);
                        if (LegacyPriceReports.IsLegacyCorrection(item.Source, change))
                            (priceReports ??= new()).ObserveCorrection(item, change);
                        if (lifecycle is not null)
                            continue;
                    }
                    if (TradePartitions is not null && (item.Payload is not Trade trade || nativeOnly && trade.Origin is null))
                        continue;
                    // Every restated trade view uses the execution day. Some
                    // legacy envelopes used the receipt (even across midnight).
                    // Leave raw and receipt-ordered replays on their own clocks.
                    if (EffectiveObservations && item.Payload is Trade fill && item.Timestamp != fill.Timestamp)
                        item = item with { Timestamp = fill.Timestamp };
                    if (originals is not null && item.Payload is
                        AggregateBarPayload { IsPartial: true } or HistoricalBar { AggregateWindow.IsPartial: true })
                        continue;
                    if (originals is not null && AggregateRevision.IsStreaming(item) && item.Payload is AggregateBarPayload bar)
                        item = item with { Timestamp = bar.EndTime };
                    if (OrderByReceipt && item.ReceivedAtUtc > item.Timestamp &&
                        (item.Payload is Trade { Origin: not null } or BboQuotePayload { Origin: not null } or TradeAmendment or
                            HistoricalTrade { Origin: not null } or HistoricalQuote { Feed: not null } or EquityPriceReport or
                            OptionQuote or OptionChainSnapshot or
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
                    hasAdjustedBars |= InspectAdjustedVersionsAsync is not null && HistoricalBarVersions.RequiresSeriesEvidence(item);
                    var next = new ReplayRecord(SortKey(item, fileIndex, record.LineNumber), item);
                    if (chunk.Count >= minBoundaryChunk && chunk.StartsNewFileOutOfOrder(next.Key))
                        await FlushChunkAsync(chunk, spoolWriter, ct).ConfigureAwait(false);
                    chunk.Add(next);
                    if (chunk.Count == _sortRunRecordLimit)
                        await FlushChunkAsync(chunk, spoolWriter, ct).ConfigureAwait(false);
                }
            }

            NonDailyBarsExcluded = excluded
                .Select(static pair => new NonDailyBarExclusion(pair.Key.Symbol, pair.Key.Granularity, pair.Value))
                .OrderBy(static row => row.Symbol, StringComparer.Ordinal).ThenBy(static row => row.Granularity).ToArray();
            LogExclusions(NonDailyBarsExcluded);

            await FlushChunkAsync(chunk, spoolWriter, ct).ConfigureAwait(false);
            var spool = await spoolWriter.CompleteAsync(ct).ConfigureAwait(false);

            if (spool.Segments.Count == 0)
                yield break;

            pages = await PreparePagesAsync(spool, spoolDirectory, ct).ConfigureAwait(false);

            // Retain one private spool file, load a bounded page from it, close its handle and
            // release admission before yielding. Do not duplicate the spool into page files.
            ReplayIoAdmissions.Release();
            admissionHeld = false;

            if (hasAdjustedBars && InspectAdjustedVersionsAsync is { } inspect)
            {
                await inspect(ReadAdjustedAsync(pages, ct), ct).ConfigureAwait(false);
                pages.Rewind();
            }

            if (priceReports is { HasCorrections: true })
            {
                await priceReports.LinkOriginalsAsync(pages, amendmentEvidence!, ct).ConfigureAwait(false);
                pages.Rewind();
            }

            // The existing external sort puts all publications with the same economic
            // timestamp together, including those straddling a page boundary.
            List<MarketEvent>? pending = null;
            var clocks = EffectiveObservations ? new List<MarketEvent>() : null;
            while (true)
            {
                var page = await pages.ReadPageAsync(ct).ConfigureAwait(false);
                foreach (var evt in clocks is null ? page : InExecutionOrder(page, clocks, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (originals is not null && evt.Payload is Trade print && !originals.Add(evt.Source, print))
                        continue;
                    if (priceReports is not null && evt.Payload is OrderFlowStatistics flow &&
                        priceReports.Affects(evt, flow))
                        continue;
                    if (lifecycle is null)
                    {
                        yield return evt;
                        continue;
                    }
                    if (pending is { Count: > 0 } && pending[0].Timestamp != evt.Timestamp)
                    {
                        foreach (var selected in SelectWindow(pending, history!, ct))
                            yield return selected;
                        pending.Clear();
                    }

                    var item = evt;
                    if (evt.Payload is Trade trade)
                    {
                        // Even a subsequently cancelled execution establishes that
                        // its feed covered this bucket. Validate before retiring it.
                        ObserveChartOriginal?.Invoke(evt.Source, trade);
                        var resolution = lifecycle.Resolve(evt.Source, trade);
                        if (TradePartitions is not null && resolution.Status == TradeDisposition.Unresolved)
                            throw new InvalidDataException("A retained trade amendment could not be resolved.");
                        if (resolution.Effective is null)
                            continue;
                        item = evt with { Payload = resolution.Effective };
                    }
                    if (pending is { Count: > 0 } || AggregateRevision.IsStreaming(item) || item.Payload is HistoricalTrade)
                        (pending ??= []).Add(item);
                    else
                        yield return item;
                }
                if (page.Count == 0)
                    break;
            }
            if (pending is { Count: > 0 })
                foreach (var selected in SelectWindow(pending, history!, ct))
                    yield return selected;

            replayCompleted = true;
        }
        finally
        {
            pages?.Dispose();
            try
            {
                if (spoolWriter is not null)
                    await spoolWriter.DisposeAsync().ConfigureAwait(false);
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
            if (TradePartitions is not null)
                throw new InvalidDataException("The requested trade archive disappeared before replay.");
            if (VerifiedPartitions is not null)
                throw new InvalidDataException("The sealed data root disappeared before replay.");
            return [];
        }

        IReadOnlyList<string> files = JsonlArchiveFiles.Exists(_path)
            ? [_path]
            : JsonlArchiveFiles.Enumerate(_path)
                .OrderBy(static file => file, StringComparer.Ordinal)
                .ToArray();

        if (TradePartitions is { } selected)
        {
            files = files.Where(file => selected.Contains(Path.GetRelativePath(_path, file))).ToArray();
            if (files.Count != selected.Select(JsonlArchiveFiles.LogicalPath).Distinct(StringComparer.Ordinal).Count())
                throw new InvalidDataException("A requested trade partition disappeared before replay.");
        }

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

    private static bool HasMatchingPayload(MarketEvent evt) => evt.Type switch
    {
        MarketEventType.Trade => evt.Payload is Trade,
        MarketEventType.TradeAmendment => evt.Payload is TradeAmendment,
        MarketEventType.EquityPriceReport => evt.Payload is EquityPriceReport,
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
    private MarketEvent? ParseSourceEvent(string line)
    {
        var maxBytes = StrictUtf8.GetMaxByteCount(line.Length);
        byte[]? rented = null;
        var buffer = maxBytes <= 4096
            ? stackalloc byte[4096]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var utf8 = buffer[..StrictUtf8.GetBytes(line, buffer)];
            if (!HasEnvelopeFields(utf8, validateSizes: EffectiveObservations || OrderByReceipt))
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

    private static bool HasEnvelopeFields(ReadOnlySpan<byte> utf8, bool validateSizes)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return true;

        var seen = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var field = RequiredEnvelopeFieldBit(ref reader);
            seen |= field;
            reader.Read();
            if (validateSizes && field == PayloadField && reader.TokenType == JsonTokenType.StartObject)
                ValidateQuantity(ref reader);
            else
                reader.Skip();
        }

        return seen == (1 << RequiredEnvelopeFields.Length) - 1;
    }

    private static void ValidateQuantity(ref Utf8JsonReader reader)
    {
        var quantity = new StoredTradeQuantity();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var size = StoredTradeQuantity.IsField(ref reader);
            reader.Read();
            if (size)
            {
                quantity.Read(ref reader);
                if (quantity.Invalid)
                    throw new JsonException("A stored trade has an invalid exact quantity.");
            }
            reader.Skip();
        }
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

    private async IAsyncEnumerable<(MarketEvent Event, long LineNumber)> ReadFileAsync(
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

                yield return (evt, lineNumber);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async IAsyncEnumerable<MarketEvent> ReadAdjustedAsync(SpoolPageReader pages,
        [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            var page = await pages.ReadPageAsync(ct).ConfigureAwait(false);
            if (page.Count == 0)
                yield break;
            foreach (var item in page)
                if (HistoricalBarVersions.RequiresSeriesEvidence(item))
                    yield return item;
        }
    }

    /// <summary>
    /// Event-time ordering puts every copy of an execution together, including
    /// invalidations across files and pages. Raw replay bypasses this selection.
    /// </summary>
    private sealed class HistoricalReplay
    {
        private readonly Dictionary<(string Source, string Symbol), HistoricalTradeIndex> _series = [];
        private readonly List<(MarketEvent Item, HistoricalTradeIndex Index, int Group)> _candidates = [];
        private readonly HashSet<HistoricalTradeIndex> _changed = [];
        private DateOnly _utcDate;

        public void Select(List<MarketEvent> window, HashSet<MarketEvent> selected, CancellationToken ct)
        {
            var day = DateOnly.FromDateTime(window[0].Timestamp.UtcDateTime);
            if (_utcDate != day)
            {
                foreach (var series in _series.Values)
                    series.AdvanceToUtcDate(day);
                _utcDate = day;
            }

            foreach (var item in window)
            {
                if (item.Payload is not HistoricalTrade trade)
                    continue;
                if (trade.Timestamp != item.Timestamp)
                    throw new InvalidDataException("Historical trade timestamps disagree.");
                var key = (item.Source.ToUpperInvariant(), item.EffectiveSymbol.ToUpperInvariant());
                if (!_series.TryGetValue(key, out var index))
                    _series.Add(key, index = new());
                if (index.Add(item.Source, trade, out var group))
                {
                    _candidates.Add((item, index, group));
                    _changed.Add(index);
                }
            }
            foreach (var index in _changed)
                index.Verify(ct);
            foreach (var (item, index, group) in _candidates)
                if (index.IsActive(group))
                    selected.Add(item);
            _changed.Clear();
            _candidates.Clear();
        }
    }

    private static IEnumerable<MarketEvent> SelectWindow(List<MarketEvent> window, HistoricalReplay history, CancellationToken ct)
    {
        var latest = AggregateRevision.Current(window.Where(AggregateRevision.IsStreaming)).ToHashSet<MarketEvent>(ReferenceEqualityComparer.Instance);
        if (window.Any(item => item.Payload is HistoricalTrade))
            history.Select(window, latest, ct);
        return window.Where(item => (item.Payload is not HistoricalTrade && !AggregateRevision.IsStreaming(item)) || latest.Remove(item));
    }

    private bool IsInWindow(MarketEvent evt)
    {
        if (_fromUtcDate is null && _toUtcDate is null)
            return true;
        var date = DateOnly.FromDateTime(evt.Timestamp.UtcDateTime);
        return (_fromUtcDate is not { } from || date >= from) && (_toUtcDate is not { } to || date <= to);
    }

    private SpoolKey SortKey(MarketEvent evt, int fileIndex, long lineNumber) =>
        new(evt.Timestamp.UtcTicks, OrderByReceipt ? (byte)0 : SourceRemainder(evt), SymbolRank(evt),
            EffectiveObservations && evt.Payload is Trade trade && (TradePartitions is not null || trade.Origin is not null)
                ? NativeTradeIndex.TimestampOrder(evt, trade)
                : (0L, 0L, OrderByReceipt && evt.ReceivedAtUtc != default ? evt.ReceivedAtMonotonic : 0L),
            fileIndex, lineNumber);

    // Some archives predate envelope receipts for option collections. An
    // unchanged BBO cannot backdate independent valuation or reference data.
    private static MarketEvent WithOptionReceipt(MarketEvent item)
    {
        var received = item.ReceivedAtUtc;
        void Include(DateTimeOffset? time)
        {
            if (time is { } known && known > received)
                received = known;
        }
        void IncludeQuote(OptionQuote quote)
        {
            if (quote.Observation is not { } observation)
                return;
            Include(observation.ReceiptTimestamp);
            Include(observation.ContractReceiptTimestamp);
            Include(observation.Underlying.ReceiptTimestamp);
            Include(observation.Quote.ReceiptTimestamp);
            Include(observation.Trade?.ReceiptTimestamp);
            Include(observation.Day?.ReceiptTimestamp);
        }
        if (item.Payload is OptionQuote quote)
            IncludeQuote(quote);
        else if (item.Payload is OptionChainSnapshot chain)
        {
            Include(chain.Observation?.ReceiptTimestamp);
            Include(chain.Observation?.Underlying?.ReceiptTimestamp);
            foreach (var member in chain.Calls.Concat(chain.Puts))
                IncludeQuote(member);
        }
        return received > item.ReceivedAtUtc
            ? item with { ReceivedAtUtc = received.ToUniversalTime(), ReceivedAtMonotonic = 0 }
            : item;
    }

    // The last tick can continue on the next page. Reconcile legacy copies before
    // the redelivery guard runs, then keep the original relative order of exact ties.
    // Receipt-driven and raw stream readers never enter this path.
    private static IEnumerable<MarketEvent> InExecutionOrder(
        IReadOnlyList<MarketEvent> page, List<MarketEvent> tick, CancellationToken ct)
    {
        foreach (var item in page)
        {
            if (tick.Count > 0 && tick[0].Timestamp != item.Timestamp)
            {
                if (tick.Count == 1)
                    yield return tick[0];
                else
                    foreach (var ordered in OrderTick(tick, ct))
                        yield return ordered;
                tick.Clear();
            }
            if (tick.Count > 0 || (item.Source == Meridian.Contracts.Domain.MarketDataSources.Alpaca &&
                item.Payload is Trade { Origin: not null } or BboQuotePayload { Origin.NanosecondRemainder: > 0 }))
                tick.Add(item);
            else
                yield return item;
        }
        if (page.Count == 0 && tick.Count > 0)
            foreach (var ordered in OrderTick(tick, ct))
                yield return ordered;

        static IEnumerable<MarketEvent> OrderTick(List<MarketEvent> rows, CancellationToken ct)
        {
            if (rows.Count == 1)
                return rows;
            NativeTradeIndex.ReconcileExecutionClocks(rows, ct);
            return rows.OrderBy(static item => item.Payload switch
            {
                Trade trade when trade.Timestamp == item.Timestamp => trade.Origin?.NanosecondRemainder ?? 0,
                BboQuotePayload quote when quote.Timestamp == item.Timestamp => quote.Origin?.NanosecondRemainder ?? 0,
                _ => SourceRemainder(item)
            });
        }
    }

    private static byte SourceRemainder(MarketEvent evt) => evt.Payload switch
    {
        HistoricalTrade trade when trade.Timestamp == evt.Timestamp => trade.SourceNanosecondRemainder,
        EquityPriceReport report when report.Timestamp == evt.Timestamp => report.NanosecondRemainder,
        HistoricalQuote quote when quote.Timestamp == evt.Timestamp => quote.NanosecondRemainder,
        _ => 0
    };

    // Without a rank map every rank is zero, so ordering falls through to file and line position.
    private int SymbolRank(MarketEvent evt) => _symbolOrder is null ? 0 : _symbolOrder[evt.EffectiveSymbol];
}
