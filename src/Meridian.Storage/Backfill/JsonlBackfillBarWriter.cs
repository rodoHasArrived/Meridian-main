using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Backfill;

/// <summary>
/// Writes backfill batches through the shared JSONL naming policy and atomic append primitive.
/// Bars are stored as market events, the record replay and backtests read. Earlier versions stored
/// bare bars; <see cref="StoredMarketEventJson"/> still reads those files in place.
/// </summary>
/// <remarks>
/// Downloading a session again never replaces a stored bar. A bar that repeats the values its source
/// reported last is skipped, and one with other values is added as a new version carrying the time it
/// was received; <see cref="HistoricalBarVersions"/> chooses between them on read. A partition that
/// maintenance has compressed is extended in place.
/// </remarks>
public sealed class JsonlBackfillBarWriter(string dataRoot, TimeProvider? timeProvider = null) : IBackfillBarWriter
{
    /// <inheritdoc/>
    public bool HasPendingAdjustment(string symbol, DateOnly to, Func<string, string?, HistoricalPriceBasis, bool> serves,
        CancellationToken ct = default) =>
        new SeriesDownloads(dataRoot).PendingRefresh(symbol, to, part =>
            serves(part.Source, part.Feed, part.PriceBasis), ct) is not null;

    private static readonly TimeSpan WriterLockTimeout = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<string> WriteAsync(
        DataGranularity granularity,
        IReadOnlyList<HistoricalBar> bars,
        string fallbackSource,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count == 0)
            throw new ArgumentException("A historical bar batch must not be empty.", nameof(bars));

        ct.ThrowIfCancellationRequested();
        var receivedAt = _clock.GetUtcNow();
        var events = bars.Select(bar => ToEvent(bar, fallbackSource) with { ReceivedAtUtc = receivedAt }).ToArray();
        var path = GetPath(granularity, events[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // The live sink's order: fence and shared writer lock, which hold off compression, then the
        // append lease, which holds off other writers while stored versions are compared and extended.
        using var fence = await JsonlWriteFence.EnterWriteAsync(path, ct).ConfigureAwait(false);
        await using var writerLock = await JsonlWriterLock.AcquireSharedAsync(path, WriterLockTimeout, ct).ConfigureAwait(false);
        await using var append = await JsonlSourceAppendLease.EnterAsync(path, ct).ConfigureAwait(false);

        // An intraday bar carries only its session date, so several bars of one session are not versions.
        if (granularity is DataGranularity.Daily or DataGranularity.Weekly or DataGranularity.Monthly
            && JsonlArchiveFiles.Exists(path))
        {
            var stored = await ReadStoredAsync(path, ct).ConfigureAwait(false);
            events = events.Where(evt => !HistoricalBarVersions.RepeatsLatest(stored, evt)).ToArray();
        }

        if (events.Length == 0)
            return PublishedPath(path);

        var lines = events.Select(evt => StoredMarketEventWriter.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions)).ToArray();
        if (!await PublishedJsonlArchive.TryAppendAsync(path, stream => WriteLinesAsync(stream, lines), logger: null, checksumFault: null, ct).ConfigureAwait(false))
            await AtomicFileWriter.AppendLinesAsync(path, lines, ct).ConfigureAwait(false);
        return PublishedPath(path);
    }

    /// <inheritdoc />
    public Task RecordDownloadAsync(
        string downloadId, DateOnly from, DateOnly to, IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        return new SeriesDownloads(dataRoot).RecordAsync(downloadId, from, to, _clock.GetUtcNow(), bars.Select(bar => ToEvent(bar, fallbackSource)), ct);
    }

    /// <inheritdoc />
    public Task RecordDownloadAsync(
        string downloadId, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default) =>
        new SeriesDownloads(dataRoot).RecordAsync(downloadId, from, to, startedAtUtc, _clock.GetUtcNow(),
            bars.Select(bar => ToEvent(bar, fallbackSource)), ct);

    /// <inheritdoc />
    public Task<DailyRefreshOutcome> RecordDailyWindowsAsync(
        string downloadId, DateOnly from, DateOnly to, DateOnly jobFrom, DateOnly jobTo, DateTimeOffset startedAtUtc,
        IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default) =>
        new SeriesDownloads(dataRoot).RecordClosedDailyAsync(downloadId, from, to, startedAtUtc, _clock.GetUtcNow(),
            bars.Select(bar => ToEvent(bar, fallbackSource)), new DailyRefreshScope(jobFrom, jobTo), ct);

    /// <inheritdoc />
    public Task RecordIncompleteDownloadAsync(
        string downloadId, string symbol, DateOnly from, DateOnly to, DateTimeOffset startedAtUtc,
        IReadOnlyList<HistoricalBar> bars, string fallbackSource, CancellationToken ct = default) =>
        new SeriesDownloads(dataRoot).RecordIncompleteAsync(downloadId, symbol, from, to, startedAtUtc,
            _clock.GetUtcNow(), bars.Select(bar => ToEvent(bar, fallbackSource)), ct);

    private static MarketEvent ToEvent(HistoricalBar bar, string fallbackSource) => MarketEvent.HistoricalBar(
        bar.ToTimestampUtc(), bar.Symbol, bar,
        string.IsNullOrWhiteSpace(bar.Source) || string.Equals(bar.Source, "composite", StringComparison.OrdinalIgnoreCase)
            ? fallbackSource
            : bar.Source,
        bar.SequenceNumber);

    private static string PublishedPath(string path) => File.Exists(path) || !File.Exists(path + ".gz") ? path : path + ".gz";

    private static async Task WriteLinesAsync(Stream stream, IReadOnlyList<string> lines)
    {
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
        foreach (var line in lines)
            await writer.WriteLineAsync(line).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<MarketEvent>> ReadStoredAsync(string path, CancellationToken ct)
    {
        var stored = new List<MarketEvent>();
        // Refuses a partition whose plain and compressed copies differ, before anything is added.
        await using var file = await JsonlArchiveFiles.OpenReadAsync(path, ct).ConfigureAwait(false);
        await using var content = file.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionMode.Decompress) : (Stream)file;
        using var reader = new StreamReader(content);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                if (StoredMarketEventJson.Deserialize(line) is { } evt)
                    stored.Add(evt);
            }
            catch (JsonException)
            {
                // A damaged line cannot show that a bar is already stored. Replay reports the damage.
            }
        }

        return stored;
    }

    internal string GetPath(DataGranularity granularity, HistoricalBar bar, string source) => GetPath(granularity,
        MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source, bar.SequenceNumber));

    private string GetPath(DataGranularity granularity, MarketEvent evt) => new JsonlStoragePolicy(new StorageOptions
    {
        RootPath = dataRoot,
        NamingConvention = FileNamingConvention.BySymbol,
        DatePartition = DatePartition.Daily,
        FilePrefix = BackfillBarFiles.Prefix(granularity)
    }).GetPath(evt);
}
