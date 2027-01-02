using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using Meridian.Core.Logging;
using Meridian.Core.Serialization;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Domain.Models;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Services;
using Parquet;
using Meridian.Storage.Columnar;
using Parquet.Schema;
using Serilog;
using Meridian.Core.Monitoring;

namespace Meridian.Storage.Sinks;

/// <summary>
/// Apache Parquet storage sink for high-performance columnar storage.
/// Provides 10-20x better compression than JSONL and optimized for analytics.
///
/// The WAL-backed JSONL composite publishes one immutable part per populated file per
/// checkpoint. Standalone writers still append to an hourly part. Both publish a complete
/// footer by atomic rename. Hourly compaction and disposal merge the parts into the day file.
/// Part files use a non-<c>.parquet</c> extension, so query, export, retention and tier services
/// see only day files; a day file therefore trails the newest rows by up to about an hour, while
/// JSONL stays the real-time copy. See <c>ParquetStorageSink.Compaction.cs</c>.
///
/// Based on: https://github.com/aloneguid/parquet-dotnet (MIT)
/// Reference: docs/open-source-references.md #20
/// </summary>
[StorageSink("parquet", "Apache Parquet Storage",
    Description = "Writes market events to columnar Parquet files for high-performance analytics.")]
public sealed partial class ParquetStorageSink : IReclaimableStorageSink, IRecoveredEventSink
{
    private readonly ILogger _log = LoggingSetup.ForContext<ParquetStorageSink>();
    private readonly StorageOptions _options;
    private readonly ResearchWorkingSetSealedPartitions _seals;
    private readonly ParquetStorageOptions _parquetOptions;
    private readonly int _initialStandaloneCapacity;
    private readonly IStoragePolicy _policy;
    private readonly Func<string, Func<Stream, Task>, CancellationToken, Task> _writeAtomicallyAsync;
    private readonly ConcurrentDictionary<string, MarketEventBuffer> _buffers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Task _flushLoopTask;
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly TimeProvider _clock;
    private int _disposed;

    private static readonly IReadOnlyList<OrderBookLevel> EmptyBookLevels = Array.Empty<OrderBookLevel>();

    // Trade event schema
    private static readonly ParquetSchema TradeSchema = new(
        new DataField<DateTime>("Timestamp"),
        new DataField<string>("Symbol"),
        new DataField<decimal>("Price"),
        new DataField<long>("Size"),
        new DataField<string>("AggressorSide"),
        new DataField<long>("SequenceNumber"),
        new DataField<string>("Venue"),
        new DataField<string>("Source")
    );

    // Quote event schema v3. A one-sided quote has no spread; earlier files store it as zero.
    private static readonly ParquetSchema QuoteSchema = new(
        new DataField<DateTime>("Timestamp"),
        new DataField<string>("Symbol"),
        new DataField<decimal>("BidPrice"),
        new DataField<long>("BidSize"),
        new DataField<decimal>("AskPrice"),
        new DataField<long>("AskSize"),
        new DataField<decimal?>("Spread"),
        new DataField<long>("SequenceNumber"),
        new DataField<string>("Source")
    );

    // L2 snapshot schema v3. An empty side has no best price; earlier files store it as zero.
    private static readonly ParquetSchema L2Schema = new(
        new DataField<DateTime>("Timestamp"),
        new DataField<string>("Symbol"),
        new DataField<int>("BidLevels"),
        new DataField<int>("AskLevels"),
        new DataField<decimal?>("BestBid"),
        new DataField<decimal?>("BestAsk"),
        new DataField<decimal?>("Spread"),
        new DataField<long>("SequenceNumber"),
        new DataField<string>("Source"),
        new DataField<string>("BidsJson"),
        new DataField<string>("AsksJson")
    );

    // Historical bar schema v2. Separate file names preserve retained v1 files without
    // quarantining them merely because they lack the new price-basis columns.
    private static readonly ParquetSchema BarSchema = new(
        new DataField<DateTime>("Timestamp"),
        new DataField<string>("Symbol"),
        new DataField<decimal>("Open"),
        new DataField<decimal>("High"),
        new DataField<decimal>("Low"),
        new DataField<decimal>("Close"),
        new DataField<decimal>("Volume"),
        new DataField<long>("SequenceNumber"),
        new DataField<string>("Source"),
        new DataField<string>("PriceBasis"),
        new DataField<bool?>("IsAdjusted")
    );

    public ParquetStorageSink(
        StorageOptions options,
        ParquetStorageOptions? parquetOptions = null,
        IStoragePolicy? policy = null)
        : this(options, parquetOptions, WriteAtomicallyAsync, policy)
    {
    }

    internal ParquetStorageSink(
        StorageOptions options,
        ParquetStorageOptions? parquetOptions,
        Func<string, Func<Stream, Task>, CancellationToken, Task> writeAtomicallyAsync,
        IStoragePolicy? policy = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _seals = new(options);
        _parquetOptions = parquetOptions ?? ParquetStorageOptions.Default;
        _initialStandaloneCapacity = InitialStandaloneCapacity(_parquetOptions.BufferSize);
        // Directory layout is owned by the shared storage policy so a composite JSONL + Parquet sink
        // converges on one directory tree for every naming convention. Falling back to a policy built
        // from the same options keeps existing single-argument construction (and tests) working.
        _policy = policy ?? new JsonlStoragePolicy(_options);
        _writeAtomicallyAsync = writeAtomicallyAsync ?? throw new ArgumentNullException(nameof(writeAtomicallyAsync));
        _clock = timeProvider ?? TimeProvider.System;

        _flushLoopTask = RunPeriodicFlushLoopAsync(_disposalCts.Token);

        _log.Information("ParquetStorageSink initialized with buffer size {BufferSize}, flush interval {FlushInterval}s",
            _parquetOptions.BufferSize, _parquetOptions.FlushInterval.TotalSeconds);
    }

    private static int InitialStandaloneCapacity(int threshold)
    {
        // Each path reserves two lists and retires them after an emptying flush.
        // Round up at each halving so List<T> doubling grows a dense path close to
        // its target. A fixed 256 would grow to 16,384 slots for 10,000 events.
        while (threshold > 256)
            threshold = 1 + (threshold - 1) / 2;
        return threshold;
    }

    public async ValueTask AppendAsync(MarketEvent evt, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ParquetStorageSink));

        EventSchemaValidator.Validate(evt);

        var bufferKey = GetBufferKey(evt);
        MarketEventBuffer buffer;
        do
        {
            // A checkpoint retires each drained buffer. Avoid reserving two full
            // 10,000-row lists per symbol for windows with only a few dozen rows.
            var capacity = _windowId is null ? _initialStandaloneCapacity : Math.Min(128, _parquetOptions.BufferSize);
            buffer = _buffers.GetOrAdd(bufferKey, static (_, size) => new MarketEventBuffer(size), capacity);
        }
        while (!buffer.TryAdd(evt));

        // Flush if buffer is full
        if (_windowId is null && buffer.ShouldFlush(_parquetOptions.BufferSize))
        {
            try
            {
                await FlushSingleBufferAsync(bufferKey, buffer, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The event is buffered, so this append was accepted. Failing it would make the
                // caller deliver the event again and store it twice, as in JsonlStorageSink. The
                // next FlushAsync retries the batch and reports a failure that persists.
                _log.Warning(ex, "Size-triggered Parquet flush for {BufferKey} failed; the batch stays buffered for the next flush", bufferKey);
            }
        }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        await FlushAllBuffersAsync(ct);
    }

    /// <inheritdoc />
    public async Task<bool> ReclaimUnflushedAsync(
        Func<MarketEvent, CancellationToken, Task> takeOver, CancellationToken ct = default)
    {
        // The gate keeps the periodic flush from storing an event while it changes hands.
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var (bufferKey, buffer) in _buffers)
            {
                var events = buffer.DrainAll();
                var taken = 0;
                try
                {
                    for (; taken < events.Count; taken++)
                        await takeOver(events[taken], ct).ConfigureAwait(false);
                }
                catch
                {
                    buffer.RestoreToFront(events.Skip(taken).ToArray());
                    throw;
                }

                if (buffer.TryRetireWhenEmpty())
                    _buffers.TryRemove(new KeyValuePair<string, MarketEventBuffer>(bufferKey, buffer));
            }

            // Rows leave the buffer only once their file has been published.
            return true;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async Task RunPeriodicFlushLoopAsync(CancellationToken ct)
    {
        using var periodicTimer = new PeriodicTimer(_parquetOptions.FlushInterval);

        try
        {
            while (await periodicTimer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_windowId is null)
                    await FlushAllBuffersSafelyAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disposal in progress, stop flushing
        }
    }

    private async Task FlushAllBuffersSafelyAsync(CancellationToken ct)
    {
        try
        {
            await FlushAllBuffersAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disposal in progress, stop flushing
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Periodic Parquet flush failed — {BufferCount} buffers may contain unflushed data", _buffers.Count);
        }
    }

    private async Task FlushAllBuffersAsync(CancellationToken ct = default)
    {
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteBuffersAndCompactAsync(includeOpenParts: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    // One file that cannot be written must not hold back the others. Its rows return to their
    // buffer, every other row is stored and closed parts are still merged, and the flush then fails
    // so that nothing treats the returned rows as stored. The caller holds _flushGate.
    private async Task WriteBuffersAndCompactAsync(bool includeOpenParts, CancellationToken ct)
    {
        List<Exception>? failures = null;
        foreach (var kvp in _buffers)
        {
            if (kvp.Value.Count > 0)
            {
                try
                {
                    await FlushBufferCoreAsync(kvp.Key, kvp.Value, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    (failures ??= []).Add(ex);
                }
            }
        }

        // Parts hold only durable rows, so merging them does not depend on the buffers above.
        await CompactPartsAsync(includeOpenParts, ct).ConfigureAwait(false);

        if (failures is [var only])
            ExceptionDispatchInfo.Throw(only);
        if (failures is not null)
            throw new AggregateException("Several Parquet buffers could not be written.", failures);
    }

    private async Task FlushSingleBufferAsync(string bufferKey, MarketEventBuffer buffer, CancellationToken ct)
    {
        await _flushGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FlushBufferCoreAsync(bufferKey, buffer, ct).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async Task FlushBufferCoreAsync(string bufferKey, MarketEventBuffer buffer, CancellationToken ct)
    {
        // DrainAll() uses a swap-buffer strategy — no copy allocation.
        // Flushes are serialised by _flushGate so the returned list is not cleared
        // before this method returns.
        var events = buffer.DrainAll();
        if (events.Count == 0)
            return;

        try
        {
            // Streaming rows land in the current hour's part file for this day file; compaction
            // merges the part into the day file once the hour closes. Historical bars arrive as
            // backfill batches rather than a 5-second stream, so they append to the day file
            // directly, where the bar schema's legacy-file handling applies.
            var eventType = events[0].Type;
            var dayPath = GetFilePath(events[0]);
            var appendToDay = eventType == MarketEventType.HistoricalBar;
            Directory.CreateDirectory(Path.GetDirectoryName(dayPath)!);
            // Take the logical day lock before the seal lease. A concurrent seal can redirect
            // both writers to a new destination while they are waiting for the day.
            await using var partition = appendToDay
                ? await ArchiveAppendLock.AcquireAsync(dayPath, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false)
                : null;
            var path = _windowId is not null
                ? PrepareWindowWrite(dayPath, events, appendToDay)
                : appendToDay ? dayPath : GetPartPath(dayPath);

            switch (eventType)
            {
                case MarketEventType.Trade when !RetainEnvelope(events[0]):
                    await WriteTradesAsync(path, events, ct);
                    break;
                case MarketEventType.BboQuote when !RetainEnvelope(events[0]):
                    await WriteQuotesAsync(path, events, ct);
                    break;
                case MarketEventType.L2Snapshot:
                    await WriteL2SnapshotsAsync(path, events, ct);
                    break;
                case MarketEventType.HistoricalBar:
                    await using (var lease = await _seals.EnterWriteAsync(ct).ConfigureAwait(false))
                    {
                        var destination = await _seals.WritablePathAsync(path, ct).ConfigureAwait(false);
                        if (RetainEnvelope(events[0]))
                            await WriteGenericEventsAsync(destination, events, ct).ConfigureAwait(false);
                        else
                            await WriteBarsAsync(destination, events, ct).ConfigureAwait(false);
                    }
                    break;
                default:
                    // Write as generic event
                    await WriteGenericEventsAsync(path, events, ct);
                    break;
            }

            if (_windowId is not null && !appendToDay)
                _windowParts.Enqueue((CurrentHourKey(), path, dayPath));

            _log.Debug("Flushed {Count} events to Parquet part file: {Path}", events.Count, path);
            if (buffer.TryRetireWhenEmpty())
                _buffers.TryRemove(new KeyValuePair<string, MarketEventBuffer>(bufferKey, buffer));
        }
        catch (Exception ex)
        {
            buffer.RestoreToFront(events);
            _log.Error(ex, "Failed to flush {Count} events to Parquet for {BufferKey}; buffered events were restored for retry", events.Count, bufferKey);
            throw;
        }
    }

    private async Task WriteTradesAsync(string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        // Count valid trades first to size arrays exactly
        var count = 0;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Payload is Trade)
                count++;
        }

        if (count == 0)
            return;

        // Single-pass: build all column arrays simultaneously
        var timestamps = new DateTime[count];
        var symbols = new string[count];
        var prices = new decimal[count];
        var sizes = new long[count];
        var aggressors = new string[count];
        var sequences = new long[count];
        var venues = new string[count];
        var sources = new string[count];

        var idx = 0;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Payload is not Trade trade)
                continue;
            var evt = events[i];
            timestamps[idx] = evt.Timestamp.UtcDateTime;
            symbols[idx] = evt.EffectiveSymbol;
            prices[idx] = trade.Price;
            sizes[idx] = trade.Size;
            aggressors[idx] = trade.Aggressor.ToString();
            sequences[idx] = trade.SequenceNumber;
            venues[idx] = trade.Venue ?? "UNKNOWN";
            sources[idx] = evt.Source;
            idx++;
        }

        await WriteRowGroupAtomicallyAsync(path, TradeSchema, new[]
        {
            new ParquetDataColumn(TradeSchema.DataFields[0], timestamps),
            new ParquetDataColumn(TradeSchema.DataFields[1], symbols),
            new ParquetDataColumn(TradeSchema.DataFields[2], prices),
            new ParquetDataColumn(TradeSchema.DataFields[3], sizes),
            new ParquetDataColumn(TradeSchema.DataFields[4], aggressors),
            new ParquetDataColumn(TradeSchema.DataFields[5], sequences),
            new ParquetDataColumn(TradeSchema.DataFields[6], venues),
            new ParquetDataColumn(TradeSchema.DataFields[7], sources),
        }, ct);
    }

    private async Task WriteQuotesAsync(string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        var count = 0;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Payload is BboQuotePayload)
                count++;
        }

        if (count == 0)
            return;

        var timestamps = new DateTime[count];
        var symbols = new string[count];
        var bidPrices = new decimal[count];
        var bidSizes = new long[count];
        var askPrices = new decimal[count];
        var askSizes = new long[count];
        var spreads = new decimal?[count];
        var sequences = new long[count];
        var sources = new string[count];

        var idx = 0;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Payload is not BboQuotePayload quote)
                continue;
            var evt = events[i];
            timestamps[idx] = evt.Timestamp.UtcDateTime;
            symbols[idx] = evt.EffectiveSymbol;
            bidPrices[idx] = quote.BidPrice;
            bidSizes[idx] = quote.BidSize;
            askPrices[idx] = quote.AskPrice;
            askSizes[idx] = quote.AskSize;
            spreads[idx] = quote.Spread;
            sequences[idx] = quote.SequenceNumber;
            sources[idx] = evt.Source;
            idx++;
        }

        await WriteRowGroupAtomicallyAsync(path, QuoteSchema, new[]
        {
            new ParquetDataColumn(QuoteSchema.DataFields[0], timestamps),
            new ParquetDataColumn(QuoteSchema.DataFields[1], symbols),
            new ParquetDataColumn(QuoteSchema.DataFields[2], bidPrices),
            new ParquetDataColumn(QuoteSchema.DataFields[3], bidSizes),
            new ParquetDataColumn(QuoteSchema.DataFields[4], askPrices),
            new ParquetDataColumn(QuoteSchema.DataFields[5], askSizes),
            new ParquetDataColumn(QuoteSchema.DataFields[6], spreads),
            new ParquetDataColumn(QuoteSchema.DataFields[7], sequences),
            new ParquetDataColumn(QuoteSchema.DataFields[8], sources),
        }, ct);
    }

    private async Task WriteL2SnapshotsAsync(string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        var snapshots = events
            .Select(e => (Event: e, Data: ExtractL2Data(e)))
            .Where(x => x.Data.Snapshot is not null)
            .Select(x => (x.Event, Snapshot: x.Data.Snapshot!, x.Data.SequenceNumber))
            .ToList();

        if (snapshots.Count is 0)
            return;

        var count = snapshots.Count;
        var timestamps = new DateTime[count];
        var symbols = new string[count];
        var bidCounts = new int[count];
        var askCounts = new int[count];
        var bestBids = new decimal?[count];
        var bestAsks = new decimal?[count];
        var spreads = new decimal?[count];
        var seqNums = new long[count];
        var sources = new string[count];
        var bidsJson = new string[count];
        var asksJson = new string[count];

        for (var i = 0; i < count; i++)
        {
            var (evt, snap, seq) = snapshots[i];
            timestamps[i] = evt.Timestamp.UtcDateTime;
            symbols[i] = evt.EffectiveSymbol;
            bidCounts[i] = snap.Bids?.Count ?? 0;
            askCounts[i] = snap.Asks?.Count ?? 0;
            bestBids[i] = snap.Bids is { Count: > 0 } bids ? bids[0].Price : null;
            bestAsks[i] = snap.Asks is { Count: > 0 } asks ? asks[0].Price : null;
            spreads[i] = ComputeSpread(snap);
            seqNums[i] = seq;
            sources[i] = evt.Source;
            bidsJson[i] = JsonSerializer.Serialize(snap.Bids ?? EmptyBookLevels, MarketDataJsonContext.HighPerformanceOptions);
            asksJson[i] = JsonSerializer.Serialize(snap.Asks ?? EmptyBookLevels, MarketDataJsonContext.HighPerformanceOptions);
        }

        await WriteRowGroupAtomicallyAsync(path, L2Schema, new[]
        {
            new ParquetDataColumn(L2Schema.DataFields[0], timestamps),
            new ParquetDataColumn(L2Schema.DataFields[1], symbols),
            new ParquetDataColumn(L2Schema.DataFields[2], bidCounts),
            new ParquetDataColumn(L2Schema.DataFields[3], askCounts),
            new ParquetDataColumn(L2Schema.DataFields[4], bestBids),
            new ParquetDataColumn(L2Schema.DataFields[5], bestAsks),
            new ParquetDataColumn(L2Schema.DataFields[6], spreads),
            new ParquetDataColumn(L2Schema.DataFields[7], seqNums),
            new ParquetDataColumn(L2Schema.DataFields[8], sources),
            new ParquetDataColumn(L2Schema.DataFields[9], bidsJson),
            new ParquetDataColumn(L2Schema.DataFields[10], asksJson),
        }, ct);
    }

    private static (LOBSnapshot? Snapshot, long SequenceNumber) ExtractL2Data(MarketEvent evt) => evt.Payload switch
    {
        L2SnapshotPayload l2 => (l2.Snapshot, l2.SequenceNumber),
        LOBSnapshot lob => (lob, lob.SequenceNumber),
        _ => (null, 0)
    };

    private static decimal? ComputeSpread(LOBSnapshot snap)
    {
        var bestBid = snap.Bids?.FirstOrDefault()?.Price ?? 0;
        var bestAsk = snap.Asks?.FirstOrDefault()?.Price ?? 0;
        return bestBid > 0 && bestAsk > 0 ? bestAsk - bestBid : null;
    }

    private async Task WriteBarsAsync(string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        var count = 0;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Payload is HistoricalBar)
                count++;
        }

        if (count == 0)
            return;

        var timestamps = new DateTime[count];
        var symbols = new string[count];
        var opens = new decimal[count];
        var highs = new decimal[count];
        var lows = new decimal[count];
        var closes = new decimal[count];
        var volumes = new decimal[count];
        var sequences = new long[count];
        var sources = new string[count];
        var priceBases = new string[count];
        var isAdjusted = new bool?[count];

        var idx = 0;
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Payload is not HistoricalBar bar)
                continue;
            var evt = events[i];
            timestamps[idx] = evt.Timestamp.UtcDateTime;
            symbols[idx] = evt.EffectiveSymbol;
            opens[idx] = bar.Open;
            highs[idx] = bar.High;
            lows[idx] = bar.Low;
            closes[idx] = bar.Close;
            // RetainEnvelope already checked the scale and range of every bar in this buffer.
            volumes[idx] = bar.Quantity;
            sequences[idx] = bar.SequenceNumber;
            sources[idx] = evt.Source;
            priceBases[idx] = bar.PriceBasis.ToString();
            isAdjusted[idx] = bar.IsAdjusted;
            idx++;
        }

        await WriteRowGroupAtomicallyAsync(path, BarSchema, new[]
        {
            new ParquetDataColumn(BarSchema.DataFields[0], timestamps),
            new ParquetDataColumn(BarSchema.DataFields[1], symbols),
            new ParquetDataColumn(BarSchema.DataFields[2], opens),
            new ParquetDataColumn(BarSchema.DataFields[3], highs),
            new ParquetDataColumn(BarSchema.DataFields[4], lows),
            new ParquetDataColumn(BarSchema.DataFields[5], closes),
            new ParquetDataColumn(BarSchema.DataFields[6], volumes),
            new ParquetDataColumn(BarSchema.DataFields[7], sequences),
            new ParquetDataColumn(BarSchema.DataFields[8], sources),
            new ParquetDataColumn(BarSchema.DataFields[9], priceBases),
            new ParquetDataColumn(BarSchema.DataFields[10], isAdjusted),
        }, ct);
    }

    // Generic (non-specialised) events are written as JSON strings in a simple schema
    private static readonly ParquetSchema GenericSchema = new(
        new DataField<DateTime>("Timestamp"),
        new DataField<string>("Symbol"),
        new DataField<string>("Type"),
        new DataField<string>("PayloadJson"),
        new DataField<long>("Sequence"),
        new DataField<string>("Source")
    );

    private async Task WriteGenericEventsAsync(string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        var count = events.Count;
        var timestamps = new DateTime[count];
        var symbols = new string[count];
        var types = new string[count];
        var payloads = new string[count];
        var sequences = new long[count];
        var sources = new string[count];

        for (var i = 0; i < count; i++)
        {
            var e = events[i];
            timestamps[i] = e.Timestamp.UtcDateTime;
            symbols[i] = e.EffectiveSymbol;
            types[i] = e.Type.ToString();
            payloads[i] = StoredMarketEventWriter.Serialize(e);
            sequences[i] = e.Sequence;
            sources[i] = e.Source;
        }

        await WriteRowGroupAtomicallyAsync(path, GenericSchema, new[]
        {
            new ParquetDataColumn(GenericSchema.DataFields[0], timestamps),
            new ParquetDataColumn(GenericSchema.DataFields[1], symbols),
            new ParquetDataColumn(GenericSchema.DataFields[2], types),
            new ParquetDataColumn(GenericSchema.DataFields[3], payloads),
            new ParquetDataColumn(GenericSchema.DataFields[4], sequences),
            new ParquetDataColumn(GenericSchema.DataFields[5], sources),
        }, ct);
    }

    /// <summary>
    /// Writes Parquet data atomically using the shared <see cref="AtomicFileWriter"/> durable
    /// write path (temp file, fsync, rename, directory fsync). Prevents partially written or
    /// non-durable files from appearing at the destination on crash or I/O error.
    /// </summary>
    private static Task WriteAtomicallyAsync(string path, Func<Stream, Task> writeAsync, CancellationToken ct = default)
    {
        return AtomicFileWriter.WriteStreamAsync(path, writeAsync, ct);
    }

    /// <summary>
    /// Publishes one row group. A checkpoint part always has a new path. Only standalone
    /// hourly parts and historical day files can require copying an existing file.
    /// A readable incompatible file stays in place. The batch remains queued for retry.
    /// </summary>
    private async Task WriteRowGroupAtomicallyAsync(
        string path,
        ParquetSchema schema,
        IReadOnlyList<ParquetDataColumn> columns,
        CancellationToken ct)
    {
        var appendToExisting = File.Exists(path) && await CanAppendToExistingFileAsync(path, schema, ct).ConfigureAwait(false);

        var metadata = path.EndsWith(PartFileExtension, StringComparison.Ordinal)
            ? _windowMetadata
            : await DayMetadataAsync(path, appendToExisting, ct).ConfigureAwait(false);
        await _writeAtomicallyAsync(path, async tempStream =>
        {
            if (appendToExisting)
            {
                await using (var existing = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 65536,
                    FileOptions.Asynchronous))
                {
                    await existing.CopyToAsync(tempStream, 65536, ct).ConfigureAwait(false);
                }
            }

            // Honour the configured compression method (previously ignored, so every file was written
            // with the Parquet default regardless of ParquetStorageOptions.CompressionMethod).
            await using var groupWriter = await ParquetWriter.CreateAsync(
                schema,
                tempStream,
                new ParquetOptions { CompressionMethod = _parquetOptions.CompressionMethod },
                append: appendToExisting,
                cancellationToken: ct).ConfigureAwait(false);
            if (metadata is { Count: > 0 })
                groupWriter.CustomMetadata = metadata;
            using var rowGroupWriter = groupWriter.CreateRowGroup();

            foreach (var column in columns)
            {
                await rowGroupWriter.WriteColumnAsync(column, ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates that the existing file at <paramref name="path"/> is a readable Parquet file
    /// whose schema matches the row group about to be appended. A different schema is valid history.
    /// Only an unreadable file can enter the existing quarantine path.
    /// </summary>
    private async Task<bool> CanAppendToExistingFileAsync(string path, ParquetSchema schema, CancellationToken ct)
    {
        ParquetSchema retained;
        try
        {
            retained = await ReadParquetFileAsync(
                path, static (reader, _) => Task.FromResult(reader.Schema), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ParquetFileUnavailableException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Existing Parquet file {Path} is unreadable; quarantining it before writing a fresh file", path);
            QuarantineExistingFile(path);
            return false;
        }

        if (!retained.Equals(schema))
            throw new InvalidDataException($"Parquet schema mismatch at '{path}'. Preserve the existing file and use a compatible writer or a versioned path.");

        return true;
    }

    /// <summary>
    /// Reads a Parquet file, telling a damaged file from one the host cannot read right now. The
    /// Parquet reader reports both as <see cref="IOException"/>, and quarantining a healthy file
    /// removes its rows from every query. After such a failure the bytes are read into memory and
    /// parsed there, where no device can fail: a second failure is about the content.
    /// </summary>
    /// <exception cref="ParquetFileUnavailableException">
    /// The bytes could not be read, or there was no memory to examine them.
    /// </exception>
    internal static async Task<T> ReadParquetFileAsync<T>(
        string path, Func<ParquetReader, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            try
            {
                await using var stream = OpenRead();
                return await ParseAsync(stream).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
            {
                using var bytes = new MemoryStream();
                try
                {
                    await using var stream = OpenRead();
                    if (stream.Length > Array.MaxLength)
                        throw new ParquetFileUnavailableException(path, ex);
                    bytes.Capacity = (int)stream.Length;
                    await stream.CopyToAsync(bytes, ct).ConfigureAwait(false);
                }
                catch (Exception unreadable) when (unreadable is (IOException or UnauthorizedAccessException) and not ParquetFileUnavailableException)
                {
                    throw new ParquetFileUnavailableException(path, unreadable);
                }

                EnsureFooterFits(path, bytes);
                bytes.Position = 0;
                return await ParseAsync(bytes).ConfigureAwait(false);
            }
        }
        catch (OutOfMemoryException ex)
        {
            throw new ParquetFileUnavailableException(path, ex);
        }

        FileStream OpenRead() => new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536, FileOptions.Asynchronous);

        async Task<T> ParseAsync(Stream stream)
        {
            await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return await read(reader, ct).ConfigureAwait(false);
        }
    }

    // A file ends with its footer length and "PAR1". A length larger than the file makes the parser
    // allocate or seek by it, which looks like a full memory or a failing device.
    private static void EnsureFooterFits(string path, MemoryStream bytes)
    {
        const int frameBytes = 12; // "PAR1", the footer length and "PAR1"
        var content = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
        if (content.Length < frameBytes || !content[^4..].SequenceEqual("PAR1"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(content[^8..^4]) > content.Length - frameBytes)
        {
            throw new InvalidDataException($"Parquet file '{path}' has a damaged footer.");
        }
    }

    /// <summary>A Parquet file that exists but whose bytes the host cannot read. Its content is not in doubt.</summary>
    internal sealed class ParquetFileUnavailableException(string path, Exception inner)
        : IOException($"Parquet file '{path}' cannot be read right now; it is left in place.", inner);

    private void QuarantineExistingFile(string path)
    {
        var quarantinePath = $"{path}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Move(path, quarantinePath);
            _log.Error("Quarantined incompatible Parquet file to {QuarantinePath}; a fresh file will be written at {Path}", quarantinePath, path);
        }
        catch (Exception ex)
        {
            // If the quarantine move fails, refuse to continue — overwriting the existing
            // file would destroy data that could not be preserved. The flush restores the
            // buffered events and retries later.
            throw new IOException($"Failed to quarantine incompatible Parquet file '{path}'.", ex);
        }
    }

    private string GetBufferKey(MarketEvent evt)
    {
        // Key each buffer by its full destination path so every event in a buffer maps to exactly
        // one output file. Keying only by symbol/type/date would co-mingle events the policy routes
        // to different directories (BySource/ByAssetClass/Hierarchical/Canonical); the flush writes
        // the whole drained buffer to GetFilePath(events[0]), so those events would be misplaced
        // into the first event's directory and diverge from the JSONL layout.
        return GetFilePath(evt);
    }

    // Keep legacy typed files readable. The versioned generic schema carries the
    // complete envelope, including decimal evidence, native clocks and venue rows.
    private static bool RetainEnvelope(MarketEvent evt) =>
        evt.Payload is Trade { Origin: not null } or Trade { ExactSize: not null } or BboQuotePayload { Origin: not null } ||
        evt.Payload is HistoricalBar bar &&
            (bar.VolumeStatus != VolumeAvailability.Available ||
             bar.AggregateWindow is { } window && window.MeasurementIdentitySuffix().Length > 0 ||
             !FitsBarColumn(bar.Open) || !FitsBarColumn(bar.High) || !FitsBarColumn(bar.Low) ||
             !FitsBarColumn(bar.Close) || !FitsBarColumn(bar.Quantity));

    // Parquet.Net writes the v2 bar amounts as DECIMAL(38,18). Choose the
    // existing envelope file before buffering so mixed batches stay lossless.
    private static bool FitsBarColumn(decimal value) =>
        value is > -1e20m and < 1e20m && (value.Scale <= 18 || decimal.Round(value, 18) == value);

    private string GetFilePath(MarketEvent evt)
    {
        var date = evt.Timestamp.UtcDateTime.Date;
        var version = evt.Type switch
        {
            MarketEventType.HistoricalBar => RetainEnvelope(evt) ? "_v3" : "_v2",
            // Version 2 of a quote is the envelope file. A changed typed schema needs a name of its
            // own: under the old one, the day's file would be quarantined as incompatible.
            MarketEventType.BboQuote => RetainEnvelope(evt) ? "_v2" : "_v3",
            MarketEventType.L2Snapshot => "_v3",
            _ => RetainEnvelope(evt) ? "_v2" : string.Empty
        };
        var typeName = evt.Type.ToString().ToLowerInvariant() + version;
        // Encode the symbol as a single safe path segment: a raw "BRK/B" would create a
        // subfolder and "../" could escape the storage root. Plain ASCII symbols keep their
        // existing spelling; case is preserved so existing file names do not change.
        var symbolSegment = StoragePathSegmentCodec.Encode(evt.EffectiveSymbol);
        var fileName = $"{symbolSegment}_{typeName}_{date:yyyyMMdd}.parquet";

        // Delegate the directory layout to the shared storage policy so every naming convention is
        // honored identically to the JSONL sink. Previously only BySymbol/ByDate/ByType were handled
        // and the remaining conventions (BySource, ByAssetClass, Hierarchical, Canonical) silently
        // collapsed to a flat root, diverging from a co-located JSONL sink. The Parquet-specific
        // file name and .parquet extension are retained; only the directory comes from the policy.
        var directory = Path.GetDirectoryName(_policy.GetPath(evt));
        return string.IsNullOrEmpty(directory)
            ? Path.Combine(_options.RootPath, fileName)
            : Path.Combine(directory, fileName);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 1. Signal cancellation to stop the background flush loop
        _disposalCts.Cancel();

        // 2. Await the background loop so no fire-and-forget flush remains detached from disposal
        await _flushLoopTask.ConfigureAwait(false);

        // 3. Final flush — guaranteed no concurrent background flushes after loop completion
        try
        {
            await _flushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Shutdown leaves only day files: merge the still-open hour's parts too.
                await WriteBuffersAndCompactAsync(includeOpenParts: true, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _flushGate.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Final buffer flush during disposal failed");
        }

        _buffers.Clear();
        _flushGate.Dispose();
        _disposalCts.Dispose();

        _log.Information("ParquetStorageSink disposed");
    }
}

/// <summary>
/// Configuration options for Parquet storage.
/// </summary>
public sealed class ParquetStorageOptions
{
    /// <summary>
    /// Number of events to buffer before writing to disk.
    /// </summary>
    public int BufferSize { get; init; } = 10000;

    /// <summary>
    /// Maximum time between flushes.
    /// </summary>
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Compression method for Parquet files.
    /// </summary>
    public CompressionMethod CompressionMethod { get; init; } = CompressionMethod.Snappy;

    public static ParquetStorageOptions Default => new();

    public static ParquetStorageOptions HighCompression => new()
    {
        CompressionMethod = CompressionMethod.Gzip,
        BufferSize = 50000
    };

    public static ParquetStorageOptions LowLatency => new()
    {
        BufferSize = 1000,
        FlushInterval = TimeSpan.FromSeconds(5),
        CompressionMethod = CompressionMethod.None
    };
}
