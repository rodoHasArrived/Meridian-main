using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;

namespace Meridian.Storage.Backfill;

/// <summary>Why a planned import cannot be applied as previewed.</summary>
public enum HistoricalBarImportBlocker
{
    /// <summary>The incoming price basis differs from the basis of the stored series.</summary>
    PriceBasisConflict,

    /// <summary>The stored series already mixes price bases, so no basis can be appended safely.</summary>
    MixedStoredPriceBasis,

    /// <summary>Some overlapping sessions carry different values and the import was not limited to new sessions.</summary>
    UnresolvedRevisions,

    /// <summary>
    /// An adjusted series' overlapping sessions all differ by one common factor: the source has
    /// re-based the series (typically after a split or dividend). Appending new sessions on the new
    /// scale to stored sessions on the old scale would create an artificial price jump.
    /// </summary>
    ProbableAdjustmentRebase,

    /// <summary>The file names a symbol other than the one being imported.</summary>
    SymbolMismatch
}

/// <summary>Open, high, low, close and volume of one stored or incoming session.</summary>
public readonly record struct HistoricalBarValues(decimal Open, decimal High, decimal Low, decimal Close, long Volume)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VolumeAvailability VolumeStatus { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    internal bool SamePrices(HistoricalBarValues other) =>
        Open == other.Open && High == other.High && Low == other.Low && Close == other.Close;

    internal static HistoricalBarValues From(HistoricalBar bar) => new(bar.Open, bar.High, bar.Low, bar.Close, bar.Volume)
    { VolumeStatus = bar.VolumeStatus, ExactVolume = bar.ExactVolume };
}

/// <summary>A session the source now reports differently from the stored bar.</summary>
/// <param name="SessionDate">The session.</param>
/// <param name="Stored">The values already in the store, which the import never changes.</param>
/// <param name="Incoming">The values the file reports.</param>
public sealed record HistoricalBarRevision(DateOnly SessionDate, HistoricalBarValues Stored, HistoricalBarValues Incoming);

/// <summary>
/// Read-only preview of an incremental daily-bar import: what is new, what the store already
/// holds identically, what the source has revised, and whether the import can be applied.
/// </summary>
/// <remarks>
/// <see cref="PlanHash"/> binds the preview to the file's bytes, the stored series' content and the
/// import options. Applying requires the same hash, so a preview can never authorise a different
/// file, a changed store or different options.
/// </remarks>
public sealed record HistoricalBarImportPlan
{
    /// <summary>Contract identity of the plan and receipt documents.</summary>
    public const string Schema = "meridian.historical-bar-import/v1";

    public string SchemaVersion { get; init; } = Schema;
    public required string Symbol { get; init; }
    public required string Source { get; init; }
    public required HistoricalPriceBasis PriceBasis { get; init; }
    public required bool PriceBasisDeclaredByFile { get; init; }
    public required string SourceContentSha256 { get; init; }
    public required string StoredSeriesSha256 { get; init; }
    public required bool AcceptNewSessionsOnly { get; init; }
    public required int IncomingSessions { get; init; }
    public required int NewSessions { get; init; }
    public required int IdenticalSessions { get; init; }
    public required int RevisedSessions { get; init; }
    public DateOnly? FirstNewSession { get; init; }
    public DateOnly? LastNewSession { get; init; }

    /// <summary>New sessions that fall between the stored first and last session (gap fills).</summary>
    public required int NewSessionsInsideStoredRange { get; init; }
    public required int StoredSessions { get; init; }
    public DateOnly? StoredFirstSession { get; init; }
    public DateOnly? StoredLastSession { get; init; }
    public required IReadOnlyList<HistoricalPriceBasis> StoredPriceBases { get; init; }
    public required IReadOnlyList<HistoricalBarRevision> Revisions { get; init; }

    /// <summary>Common incoming/stored close ratio when every price revision shares one; otherwise null.</summary>
    public decimal? CommonRevisionCloseRatio { get; init; }
    public required int OhlcDefaultedFromCloseSessions { get; init; }
    public string? FileSymbol { get; init; }
    public required IReadOnlyList<string> IgnoredColumns { get; init; }
    public required IReadOnlyList<HistoricalBarImportBlocker> Blockers { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required string PlanHash { get; init; }

    /// <summary>True when nothing blocks the import. A plan with no new sessions applies as a no-op.</summary>
    [JsonIgnore]
    public bool CanApply => Blockers.Count == 0;
}

/// <summary>Retained evidence of one applied incremental import.</summary>
/// <param name="ReceiptId">Unique receipt identity.</param>
/// <param name="AppliedAtUtc">When the bars were written.</param>
/// <param name="Plan">The plan that was applied, including revisions left unapplied.</param>
/// <param name="WrittenSessions">Sessions written; zero when the store already held every session.</param>
/// <param name="WrittenPath">JSONL file the sessions were written to, or null when nothing was written.</param>
/// <param name="ReceiptPath">Where this receipt is retained, or null when nothing was written.</param>
public sealed record HistoricalBarImportReceipt(
    Guid ReceiptId,
    DateTimeOffset AppliedAtUtc,
    HistoricalBarImportPlan Plan,
    int WrittenSessions,
    string? WrittenPath,
    string? ReceiptPath);

/// <summary>
/// Plans and applies incremental CSV daily-bar imports into a store that may already hold bars for
/// the symbol, so a user can extend a series with each new vendor download instead of deleting and
/// reloading it.
/// </summary>
/// <remarks>
/// <para>
/// Sessions are compared with the stored series by value: identical sessions are skipped (so a
/// repeated or overlapping file never duplicates a session), new sessions are written, and revised
/// sessions are never applied. Stored bars are not rewritten, so a correction is reported with both
/// values rather than silently replacing evidence. An import that revises stored sessions is
/// blocked unless the caller limits it to new sessions; the revisions are then retained in the
/// receipt as unapplied.
/// </para>
/// <para>
/// The price basis must match the stored series. For adjusted series, revisions that all share
/// one close ratio indicate the source re-based its history; appending is then refused even for new
/// sessions only, because old- and new-scale sessions in one series fabricate a price move.
/// </para>
/// <para>
/// Applying is serialised per symbol by an exclusive lock file, re-plans under the lock and
/// requires the previewed <see cref="HistoricalBarImportPlan.PlanHash"/>. Bars are written before
/// the receipt; if a run stops between the two, re-planning finds the written sessions identical
/// and applies nothing, so a retry cannot duplicate sessions.
/// </para>
/// </remarks>
public static class HistoricalBarIncrementalImport
{
    private const string FilePrefix = "bars_csv";
    private const string ReceiptFolder = "_import-receipts";
    private const decimal RebaseRatioTolerance = 0.000001m;

    /// <summary>Builds a read-only plan. Nothing is written.</summary>
    /// <exception cref="FormatException">The file cannot be parsed.</exception>
    public static async Task<HistoricalBarImportPlan> PlanAsync(
        string csvPath,
        string dataRoot,
        string symbol,
        string source = "csv-import",
        HistoricalPriceBasis priceBasis = HistoricalPriceBasis.Unknown,
        bool acceptNewSessionsOnly = false,
        CancellationToken ct = default)
    {
        var (plan, _, _) = await BuildAsync(csvPath, dataRoot, symbol, source, priceBasis, acceptNewSessionsOnly, ct)
            .ConfigureAwait(false);
        return plan;
    }

    /// <summary>
    /// Applies a previewed plan: writes only the new sessions and retains a receipt.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The file, the stored series or the options changed since the preview; the plan is blocked;
    /// another import for the symbol is running; or the destination file already exists.
    /// </exception>
    public static async Task<HistoricalBarImportReceipt> ApplyAsync(
        string csvPath,
        string dataRoot,
        string symbol,
        string expectedPlanHash,
        string source = "csv-import",
        HistoricalPriceBasis priceBasis = HistoricalPriceBasis.Unknown,
        bool acceptNewSessionsOnly = false,
        TimeProvider? timeProvider = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPlanHash);
        var clock = timeProvider ?? TimeProvider.System;
        var policy = CreatePolicy(dataRoot);
        var receiptDirectory = ReceiptDirectory(dataRoot, policy, symbol);
        Directory.CreateDirectory(receiptDirectory);

        FileStream importLock;
        try
        {
            importLock = new FileStream(
                Path.Combine(receiptDirectory, ".import.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Another bar import for {symbol.Trim().ToUpperInvariant()} is in progress; retry when it finishes.", ex);
        }

        await using (importLock.ConfigureAwait(false))
        {
            var (plan, newBars, _) = await BuildAsync(csvPath, dataRoot, symbol, source, priceBasis, acceptNewSessionsOnly, ct)
                .ConfigureAwait(false);
            if (!string.Equals(plan.PlanHash, expectedPlanHash.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The file, the stored series or the import options changed since the preview " +
                    $"(previewed {expectedPlanHash.Trim()}, now {plan.PlanHash}). Preview again before applying.");
            }

            if (!plan.CanApply)
            {
                throw new InvalidOperationException(
                    $"The import is blocked: {string.Join(", ", plan.Blockers)}. Nothing was written.");
            }

            if (newBars.Count == 0)
                return new HistoricalBarImportReceipt(Guid.NewGuid(), clock.GetUtcNow(), plan, 0, null, null);

            var events = newBars
                .Select(bar => MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, bar.SequenceNumber))
                .ToArray();
            var path = policy.GetPath(events[0]);
            if (JsonlArchiveFiles.Exists(path) || File.Exists(path))
            {
                throw new InvalidOperationException(
                    $"'{path}' already exists. Nothing was written; inspect the stored series before importing again.");
            }

            ct.ThrowIfCancellationRequested();
            var lines = events.Select(evt => StoredMarketEventWriter.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions));
            await AtomicFileWriter.AppendLinesAsync(path, lines, ct).ConfigureAwait(false);

            var appliedAt = clock.GetUtcNow();
            var receiptId = Guid.NewGuid();
            var receiptPath = Path.Combine(
                receiptDirectory,
                $"{appliedAt:yyyyMMddTHHmmssfffZ}-{plan.PlanHash[..12]}.json");
            var receipt = new HistoricalBarImportReceipt(receiptId, appliedAt, plan, newBars.Count, path, receiptPath);
            var json = JsonSerializer.Serialize(receipt, HistoricalBarImportJsonContext.Default.HistoricalBarImportReceipt);
            await AtomicFileWriter.WriteAsync(receiptPath, json, unixCreateMode: null, ct).ConfigureAwait(false);
            return receipt;
        }
    }

    /// <summary>Reads the retained receipts for a symbol, oldest first.</summary>
    public static async Task<IReadOnlyList<HistoricalBarImportReceipt>> ReadReceiptsAsync(
        string dataRoot, string symbol, CancellationToken ct = default)
    {
        var directory = ReceiptDirectory(dataRoot, CreatePolicy(dataRoot), symbol);
        if (!Directory.Exists(directory))
            return [];

        var receipts = new List<HistoricalBarImportReceipt>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            await using var stream = File.OpenRead(file);
            var receipt = await JsonSerializer
                .DeserializeAsync(stream, HistoricalBarImportJsonContext.Default.HistoricalBarImportReceipt, ct)
                .ConfigureAwait(false);
            if (receipt is not null)
                receipts.Add(receipt);
        }

        return receipts;
    }

    private static async Task<(HistoricalBarImportPlan Plan, IReadOnlyList<HistoricalBar> NewBars, string BarDirectory)> BuildAsync(
        string csvPath,
        string dataRoot,
        string symbol,
        string source,
        HistoricalPriceBasis priceBasis,
        bool acceptNewSessionsOnly,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csvPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var bytes = await File.ReadAllBytesAsync(csvPath, ct).ConfigureAwait(false);
        var sourceHash = Sha256Digest.Compute(bytes);
        CsvHistoricalBarParseResult parsed;
        using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            parsed = CsvHistoricalBarImporter.ParseDetailed(reader, symbol, source, priceBasis);
        }

        var incoming = parsed.Bars;
        var policy = CreatePolicy(dataRoot);
        var probe = MarketEvent.HistoricalBar(incoming[0].ToTimestampUtc(), incoming[0].Symbol, incoming[0], source, 0);
        var barDirectory = Path.GetDirectoryName(policy.GetPath(probe))!;
        var (stored, excluded) = await ReadStoredAsync(dataRoot, barDirectory, ct).ConfigureAwait(false);
        var storedHash = HashStored(stored);

        var storedByDate = stored
            .GroupBy(bar => bar.SessionDate)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var newBars = new List<HistoricalBar>();
        var revisions = new List<HistoricalBarRevision>();
        var warnings = new List<string>();
        var identical = 0;
        foreach (var bar in incoming)
        {
            if (!storedByDate.TryGetValue(bar.SessionDate, out var existing))
            {
                newBars.Add(bar);
                continue;
            }

            var values = HistoricalBarValues.From(bar);
            if (existing.Any(candidate => HistoricalBarValues.From(candidate) == values))
            {
                identical++;
                continue;
            }

            var storedBar = existing.FirstOrDefault(candidate => HistoricalBarValues.From(candidate).SamePrices(values)) ?? existing[0];
            revisions.Add(new HistoricalBarRevision(bar.SessionDate, HistoricalBarValues.From(storedBar), values));
            if (storedBar.TradedQuantity is null)
                warnings.Add($"Volume on {bar.SessionDate:yyyy-MM-dd} was {storedBar.VolumeStatus} in storage.");
            else if (storedBar.ExactVolume.HasValue || bar.ExactVolume.HasValue)
                warnings.Add(FormattableString.Invariant(
                    $"Volume on {bar.SessionDate:yyyy-MM-dd} was {storedBar.Quantity:G29} in storage and {bar.Quantity:G29} in the file."));
        }

        var storedBases = stored.Select(bar => bar.PriceBasis).Distinct().Order().ToArray();
        var storedFirst = stored.Count == 0 ? (DateOnly?)null : stored.Min(bar => bar.SessionDate);
        var storedLast = stored.Count == 0 ? (DateOnly?)null : stored.Max(bar => bar.SessionDate);
        var blockers = new List<HistoricalBarImportBlocker>();
        var effectiveBasis = parsed.PriceBasis;

        if (storedBases.Length > 1)
            blockers.Add(HistoricalBarImportBlocker.MixedStoredPriceBasis);
        else if (storedBases.Length == 1 && storedBases[0] != effectiveBasis)
            blockers.Add(HistoricalBarImportBlocker.PriceBasisConflict);

        var commonRatio = CommonCloseRatio(revisions);
        if (revisions.Count > 0)
        {
            var adjusted = effectiveBasis is not (HistoricalPriceBasis.Raw or HistoricalPriceBasis.Unknown);
            if (adjusted && commonRatio is { } ratio && ratio != 1m)
                blockers.Add(HistoricalBarImportBlocker.ProbableAdjustmentRebase);
            else if (!acceptNewSessionsOnly)
                blockers.Add(HistoricalBarImportBlocker.UnresolvedRevisions);
        }

        if (parsed.FileSymbol is { } fileSymbol &&
            !string.Equals(fileSymbol, incoming[0].Symbol, StringComparison.OrdinalIgnoreCase))
        {
            blockers.Add(HistoricalBarImportBlocker.SymbolMismatch);
        }

        if (effectiveBasis == HistoricalPriceBasis.Unknown)
            warnings.Add("Price basis is unknown; raw-price corporate-action replay will not accept these bars.");
        if (parsed.OhlcDefaultedFromCloseSessions > 0)
            warnings.Add($"{parsed.OhlcDefaultedFromCloseSessions} session(s) had open, high or low missing and took them from the close.");
        if (revisions.Count > 0 && acceptNewSessionsOnly)
            warnings.Add($"{revisions.Count} revised session(s) will not be applied; stored values are kept and both values are retained in the receipt.");
        if (parsed.IgnoredColumns.Count > 0)
            warnings.Add($"Columns not read: {string.Join(", ", parsed.IgnoredColumns)}.");

        if (excluded > 0)
            warnings.Add($"{excluded} stored bar(s) are not daily and were not compared.");

        var newInsideRange = storedFirst is { } first && storedLast is { } last
            ? newBars.Count(bar => bar.SessionDate > first && bar.SessionDate < last)
            : 0;
        var planHash = Sha256Digest.ComputeUtf8(string.Join('\n',
            HistoricalBarImportPlan.Schema,
            incoming[0].Symbol,
            source,
            effectiveBasis.ToString(),
            sourceHash,
            storedHash,
            acceptNewSessionsOnly ? "new-sessions-only" : "all-sessions"));

        var plan = new HistoricalBarImportPlan
        {
            Symbol = incoming[0].Symbol,
            Source = source,
            PriceBasis = effectiveBasis,
            PriceBasisDeclaredByFile = parsed.BasisDeclaredByFile,
            SourceContentSha256 = sourceHash,
            StoredSeriesSha256 = storedHash,
            AcceptNewSessionsOnly = acceptNewSessionsOnly,
            IncomingSessions = incoming.Count,
            NewSessions = newBars.Count,
            IdenticalSessions = identical,
            RevisedSessions = revisions.Count,
            FirstNewSession = newBars.Count == 0 ? null : newBars[0].SessionDate,
            LastNewSession = newBars.Count == 0 ? null : newBars[^1].SessionDate,
            NewSessionsInsideStoredRange = newInsideRange,
            StoredSessions = storedByDate.Count,
            StoredFirstSession = storedFirst,
            StoredLastSession = storedLast,
            StoredPriceBases = storedBases,
            Revisions = revisions,
            CommonRevisionCloseRatio = commonRatio,
            OhlcDefaultedFromCloseSessions = parsed.OhlcDefaultedFromCloseSessions,
            FileSymbol = parsed.FileSymbol,
            IgnoredColumns = parsed.IgnoredColumns,
            Blockers = blockers,
            Warnings = warnings,
            PlanHash = planHash
        };
        return (plan, newBars, barDirectory);
    }

    private static async Task<(IReadOnlyList<HistoricalBar> Bars, long NonDailyExcluded)> ReadStoredAsync(
        string dataRoot, string barDirectory, CancellationToken ct)
    {
        if (!Directory.Exists(barDirectory))
            return ([], 0);

        var bars = new List<HistoricalBar>();
        var replayer = new JsonlReplayer(barDirectory);
        var downloads = new SeriesDownloads(dataRoot, DateTimeOffset.UtcNow);
        var stored = new List<MarketEvent>();
        await foreach (var evt in replayer.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            if (evt.Payload is HistoricalBar)
                stored.Add(evt);
        }
        bars.AddRange((await HistoricalBarVersions.SelectAsync(stored, downloads, ct).ConfigureAwait(false))
            .Select(static evt => (HistoricalBar)evt.Payload));

        return (bars, replayer.NonDailyBarsExcluded.Sum(row => row.Bars));
    }

    private static string HashStored(IReadOnlyList<HistoricalBar> stored)
    {
        var builder = new StringBuilder();
        foreach (var bar in stored
            .OrderBy(bar => bar.SessionDate)
            .ThenBy(bar => bar.Source, StringComparer.Ordinal)
            .ThenBy(bar => bar.SequenceNumber))
        {
            builder.Append(bar.SessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.Open.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.High.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.Low.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.Close.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.Volume.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(bar.PriceBasis).Append('|')
                .Append(bar.Source).Append(bar.MeasurementIdentitySuffix()).Append('\n');
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    private static decimal? CommonCloseRatio(IReadOnlyList<HistoricalBarRevision> revisions)
    {
        decimal? first = null;
        foreach (var revision in revisions)
        {
            // Quantity-only revisions belong in the receipt. Their unchanged
            // prices must not mask a rebase in the other sessions.
            if (revision.Stored.SamePrices(revision.Incoming))
                continue;
            if (revision.Stored.Close == 0m)
                return null;

            var ratio = revision.Incoming.Close / revision.Stored.Close;
            first ??= ratio;
            if (Math.Abs(ratio - first.Value) > RebaseRatioTolerance * Math.Abs(first.Value))
                return null;
        }

        return first.HasValue ? Math.Round(first.Value, 10) : null;
    }

    private static JsonlStoragePolicy CreatePolicy(string dataRoot) => new(new StorageOptions
    {
        RootPath = dataRoot,
        NamingConvention = FileNamingConvention.BySymbol,
        DatePartition = DatePartition.Daily,
        FilePrefix = FilePrefix
    });

    private static string ReceiptDirectory(string dataRoot, JsonlStoragePolicy policy, string symbol)
    {
        // Name the folder after the store's own (sanitised) symbol folder so a symbol can never
        // address a path outside the receipt root.
        var normalized = symbol.Trim().ToUpperInvariant();
        var probeBar = new HistoricalBar(normalized, new DateOnly(2000, 1, 3), 1m, 1m, 1m, 1m, 0, "probe");
        var probe = MarketEvent.HistoricalBar(probeBar.ToTimestampUtc(), normalized, probeBar, "probe", 0);
        var symbolFolder = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(policy.GetPath(probe)))!);
        return Path.Combine(dataRoot, ReceiptFolder, "historical-bars", symbolFolder);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(HistoricalBarImportReceipt))]
[JsonSerializable(typeof(HistoricalBarImportPlan))]
internal sealed partial class HistoricalBarImportJsonContext : JsonSerializerContext;
