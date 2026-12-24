using System.IO.Compression;
using System.Text.Json;
using Meridian.Contracts.Operations;

namespace Meridian.Application.Setup;

/// <summary>What the data directory holds that a backtest could read.</summary>
public enum SetupPriceHistoryState
{
    /// <summary>At least one instrument has stored daily bars a backtest can replay.</summary>
    DailyBarsStored,
    /// <summary>Market data files exist, but none of it is bars a backtest can replay.</summary>
    OtherMarketDataOnly,
    /// <summary>The data directory holds no market data files.</summary>
    Empty,
    /// <summary>The directory could not be read completely, so nothing can be concluded.</summary>
    Unknown
}

/// <summary>A historical source the running host can load bars from now.</summary>
public sealed record SetupHistoricalSourceEvidence(string ProviderId, string DisplayName, bool IsSimulated);

/// <summary>
/// Stored price history found under the data directory. It says bars exist, not that they cover
/// any particular backtest window; that is checked by the run itself.
/// </summary>
/// <param name="State">What was found.</param>
/// <param name="SymbolCount">Instruments with daily bars; a lower bound when <paramref name="IsPartial"/>.</param>
/// <param name="ExampleSymbols">The first few of those instruments, in name order.</param>
/// <param name="BarSources">Sources named by the bars that were sampled, one bar per sampled instrument.</param>
/// <param name="UnreplayableSymbols">
/// The first few instruments with stored bars whose backtest would fail, because files stored by a
/// scheduled backfill are among those it reads.
/// </param>
/// <param name="IsPartial">The inspection stopped at its limit, so more may be stored.</param>
/// <param name="HistoricalSources">
/// Sources the running host can load history from, or <see langword="null"/> when no running host
/// reported them.
/// </param>
public sealed record SetupPriceHistoryEvidence(
    SetupPriceHistoryState State,
    int SymbolCount,
    IReadOnlyList<string> ExampleSymbols,
    IReadOnlyList<string> BarSources,
    IReadOnlyList<string>? UnreplayableSymbols = null,
    bool IsPartial = false,
    IReadOnlyList<SetupHistoricalSourceEvidence>? HistoricalSources = null)
{
    public static SetupPriceHistoryEvidence Unknown { get; } = new(SetupPriceHistoryState.Unknown, 0, [], []);

    /// <summary>At least one sampled bar was generated rather than observed.</summary>
    public bool HasSimulatedBars => BarSources.Any(DataProvenanceExtensions.IsSimulatedOriginToken);
}

/// <summary>
/// Looks for stored bars a backtest could replay. Read-only and bounded, because the workstations
/// evaluate setup readiness when an operator changes page: it lists market data file names up to a
/// limit and reads the first record of a few files, never whole files.
/// </summary>
/// <remarks>
/// <para>Every layout <c>JsonlStoragePolicy</c> writes is recognised, because the configured naming
/// convention can change while earlier files stay where they are.</para>
/// <para>Deployment-scheduled backfills (<c>JsonlBackfillBarWriter</c>) store bare bars in
/// <c>{root}/{symbol}/HistoricalBar/bar_*</c>. <c>JsonlReplayer</c> rejects those as malformed, and
/// validates every record it reads before it filters by symbol. The engine reads only
/// <c>{root}/{symbol}</c> when that directory exists and the whole root otherwise, so one such file
/// breaks its own instrument and every instrument without a directory of its own.</para>
/// </remarks>
internal static class SetupPriceHistoryInspector
{
    private const string BarType = "HistoricalBar";
    private const string ScheduledBackfillPrefix = "bar_";
    private const int DefaultEntryLimit = 20_000;
    private const int SampledSymbols = 25;
    private const int ExampleCount = 5;
    private const int MaximumSampleLineLength = 16 * 1024;

    private static readonly string[] DataExtensions = [".jsonl", ".jsonl.gz", ".jsonl.zst", ".jsonl.lz4", ".jsonl.br"];
    private static readonly string[] OtherMarketEventNames =
        ["AggregateBar", "Trade", "BboQuote", "Quote", "HistoricalTrade", "HistoricalQuote", "L2Snapshot"];
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    internal static SetupPriceHistoryEvidence Inspect(string dataRoot, CancellationToken ct = default, int entryLimit = DefaultEntryLimit)
    {
        try
        {
            if (!Directory.Exists(dataRoot))
                return new(SetupPriceHistoryState.Empty, 0, [], []);

            var budget = entryLimit;
            var partial = false;
            var sawOtherMarketData = false;
            var files = new SortedDictionary<string, StoredFile>(StringComparer.OrdinalIgnoreCase);
            var scheduled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(dataRoot, "*.jsonl*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (budget-- <= 0)
                {
                    partial = true;
                    break;
                }

                if (!DataExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var parts = Path.GetRelativePath(dataRoot, path).Split(Separators);
                if (BarSymbol(parts) is not { } symbol)
                {
                    sawOtherMarketData |= NamesOtherMarketEvent(parts);
                    continue;
                }

                if (parts[^1].StartsWith(ScheduledBackfillPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    scheduled.Add(symbol);
                    continue;
                }

                var inOwnDirectory = parts[0].Equals(symbol, StringComparison.OrdinalIgnoreCase);
                if (!files.TryGetValue(symbol, out var known) || (inOwnDirectory && !known.InOwnDirectory))
                    files[symbol] = new StoredFile(path, inOwnDirectory);
            }

            var usable = files
                .Where(entry => Directory.Exists(Path.Combine(dataRoot, entry.Key.ToUpperInvariant()))
                    ? entry.Value.InOwnDirectory && !scheduled.Contains(entry.Key)
                    : scheduled.Count == 0)
                .ToArray();
            var unreplayable = files.Keys.Concat(scheduled)
                .Except(usable.Select(entry => entry.Key), StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Take(ExampleCount)
                .ToArray();

            return new(
                usable.Length > 0 ? SetupPriceHistoryState.DailyBarsStored
                    : partial ? SetupPriceHistoryState.Unknown
                    : sawOtherMarketData || unreplayable.Length > 0 ? SetupPriceHistoryState.OtherMarketDataOnly
                    : SetupPriceHistoryState.Empty,
                usable.Length,
                usable.Take(ExampleCount).Select(entry => entry.Key).ToArray(),
                SampleSources(usable.Take(SampledSymbols).Select(entry => entry.Value.Path), ct),
                unreplayable,
                partial);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return SetupPriceHistoryEvidence.Unknown;
        }
    }

    private readonly record struct StoredFile(string Path, bool InOwnDirectory);

    /// <summary>
    /// The instrument of a stored bar file, or null when the path is not one. A type directory
    /// follows the symbol, except when files are grouped by type first; otherwise the type is in the
    /// file name, under the symbol's directory or, in the flat layout, after the symbol.
    /// Directories that start with an underscore hold Meridian's own journals and indexes.
    /// </summary>
    internal static string? BarSymbol(IReadOnlyList<string> parts)
    {
        if (parts[0].StartsWith('_'))
            return null;

        var name = parts[^1].Split('.')[0];
        for (var index = 0; index < parts.Count - 1; index++)
        {
            if (!parts[index].Equals(BarType, StringComparison.OrdinalIgnoreCase))
                continue;
            if (index > 0)
                return parts[index - 1];
            return parts.Count > 2 ? parts[1] : null;
        }

        var tokens = name.Split('_');
        var type = Array.FindIndex(tokens, token => token.Equals(BarType, StringComparison.OrdinalIgnoreCase));
        if (type < 0)
            return null;
        if (parts.Count > 1)
            return parts[^2];
        return type > 0 ? tokens[type - 1] : null;
    }

    private static bool NamesOtherMarketEvent(IReadOnlyList<string> parts) =>
        !parts[0].StartsWith('_')
        && parts.SelectMany(part => part.Split('_', '.'))
            .Any(token => OtherMarketEventNames.Contains(token, StringComparer.OrdinalIgnoreCase));

    private static IReadOnlyList<string> SampleSources(IEnumerable<string> files, CancellationToken ct)
    {
        var sources = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadSource(file) is { } source)
                sources.Add(source);
        }

        return sources.ToArray();
    }

    /// <summary>
    /// The source named by a file's first record; null when it is empty, unreadable, or uses a codec
    /// other than gzip.
    /// </summary>
    private static string? ReadSource(string file)
    {
        var gzip = file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        if (!gzip && !file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using Stream content = gzip ? new GZipStream(stream, CompressionMode.Decompress) : stream;
            using var reader = new StreamReader(content);
            var buffer = new char[MaximumSampleLineLength];
            var line = buffer.AsMemory(0, reader.ReadBlock(buffer));
            var end = line.Span.IndexOf('\n');
            if (end >= 0)
                line = line[..end];

            using var document = JsonDocument.Parse(line);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("source", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    return property.Value.GetString() is { Length: > 0 } value ? value.Trim() : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            // The bars exist; only their origin is unknown, which the planner says.
        }

        return null;
    }
}
