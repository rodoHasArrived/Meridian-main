using System.Globalization;
using Meridian.Contracts.Integrity;
using System.Text;
using System.Text.Json;
using Meridian.Storage.Replay;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Export;

/// <summary>
/// Simple format export methods (CSV, JSONL, Lean, SQL).
/// Complex formats are in separate partials: Parquet, Xlsx, Arrow.
/// </summary>
public sealed partial class AnalysisExportService
{
    private async Task<List<ExportedFile>> ExportToCsvAsync(
        List<SourceFile> sourceFiles,
        ExportRequest request,
        ExportProfile profile,
        OutputArtifactSnapshot? outputSnapshot,
        CancellationToken ct)
    {
        if (string.Equals(profile.TargetTool, "PostgreSQL", StringComparison.OrdinalIgnoreCase))
            return await ExportToSqlAsync(sourceFiles, request, profile, outputSnapshot, ct).ConfigureAwait(false);

        var exportedFiles = new List<ExportedFile>();
        var hasFeatures = request.Features is not null && HasAnyFeature(request.Features);

        foreach (var group in GroupBySymbolIfRequired(sourceFiles, profile.SplitBySymbol))
        {
            var symbol = group.Key ?? "combined";
            var outputPath = Path.Combine(
                request.OutputDirectory,
                $"{symbol}_{DateTime.UtcNow:yyyyMMdd}.csv");

            if (hasFeatures)
            {
                // Buffer all records for feature computation (requires full series)
                var allRecords = new List<Dictionary<string, object?>>();
                foreach (var sourceFile in group)
                {
                    await foreach (var record in ReadJsonlRecordsAsync(sourceFile.ReadPath, ct))
                    {
                        allRecords.Add(record);
                    }
                }

                allRecords = EnrichWithFeatures(allRecords, request.Features!);
                var transformedRecords = allRecords
                    .Select(record => TransformRecordForProfile(record, profile))
                    .ToList();
                var columns = GetCsvColumns(transformedRecords, profile);

                await using (var writer = new StreamWriter(outputPath, false, Encoding.UTF8))
                {
                    if (transformedRecords.Count > 0)
                    {
                        await writer.WriteLineAsync(string.Join(",", columns.Select(EscapeCsvValue)));
                        foreach (var record in transformedRecords)
                        {
                            RequireHistoricalBasisColumns(record, columns);
                            var values = columns.Select(column => EscapeCsvValue(GetCsvValue(record, column)));
                            await writer.WriteLineAsync(string.Join(",", values));
                        }
                    }
                }

                _log.Information("Enriched {Count} records with features for {Symbol}", transformedRecords.Count, symbol);

                var enrichedInfo = new FileInfo(outputPath);
                exportedFiles.Add(new ExportedFile
                {
                    Path = outputPath,
                    RelativePath = Path.GetFileName(outputPath),
                    Symbol = symbol,
                    Format = "csv",
                    SizeBytes = enrichedInfo.Length,
                    RecordCount = transformedRecords.Count,
                    ChecksumSha256 = await ComputeChecksumAsync(outputPath, ct)
                });
            }
            else
            {
                // Streaming export without features (no memory buffering needed)
                var recordCount = 0L;
                string[]? columns = null;

                await using (var writer = new StreamWriter(outputPath, false, Encoding.UTF8))
                {
                    foreach (var sourceFile in group)
                    {
                        await foreach (var record in ReadJsonlRecordsAsync(sourceFile.ReadPath, ct))
                        {
                            var transformedRecord = TransformRecordForProfile(record, profile);

                            if (columns is null)
                            {
                                columns = GetCsvColumns(new[] { transformedRecord }, profile);
                                await writer.WriteLineAsync(string.Join(",", columns.Select(EscapeCsvValue)));
                            }

                            RequireHistoricalBasisColumns(transformedRecord, columns);
                            var values = columns.Select(column => EscapeCsvValue(GetCsvValue(transformedRecord, column)));
                            await writer.WriteLineAsync(string.Join(",", values));
                            recordCount++;
                        }
                    }
                }

                var fileInfo = new FileInfo(outputPath);
                exportedFiles.Add(new ExportedFile
                {
                    Path = outputPath,
                    RelativePath = Path.GetFileName(outputPath),
                    Symbol = symbol,
                    Format = "csv",
                    SizeBytes = fileInfo.Length,
                    RecordCount = recordCount,
                    ChecksumSha256 = await ComputeChecksumAsync(outputPath, ct)
                });
            }
        }

        return exportedFiles;
    }

    private static Dictionary<string, object?> TransformRecordForProfile(
        Dictionary<string, object?> record,
        ExportProfile profile)
    {
        var exclude = profile.ExcludeFields is { Length: > 0 }
            ? new HashSet<string>(profile.ExcludeFields, StringComparer.OrdinalIgnoreCase)
            : null;
        var transformed = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (profile.IncludeFields is { Length: > 0 })
        {
            foreach (var field in profile.IncludeFields)
            {
                if (exclude?.Contains(field) == true)
                    continue;

                if (record.TryGetValue(field, out var value))
                    transformed[field] = TransformFieldValue(field, value, profile);
            }

            PreserveHistoricalPriceBasis(record, transformed);
            return transformed;
        }

        foreach (var (key, value) in record)
        {
            if (exclude?.Contains(key) == true)
                continue;

            transformed[key] = TransformFieldValue(key, value, profile);
        }

        PreserveHistoricalPriceBasis(record, transformed);
        return transformed;
    }

    private static string[] GetCsvColumns(
        IEnumerable<Dictionary<string, object?>> records,
        ExportProfile profile)
    {
        if (profile.IncludeFields is { Length: > 0 })
        {
            return PreserveHistoricalBasisColumns(profile.IncludeFields
                .Where(field => profile.ExcludeFields?.Contains(field, StringComparer.OrdinalIgnoreCase) != true), records)
                .ToArray();
        }

        return PreserveHistoricalBasisColumns(records.FirstOrDefault()?.Keys.ToArray() ?? [], records).ToArray();
    }

    private static object? TransformFieldValue(string key, object? value, ExportProfile profile)
    {
        if (!key.Equals("Timestamp", StringComparison.OrdinalIgnoreCase) || value is null)
            return value;

        if (!TryParseTimestamp(value, out var timestamp))
            return value;

        return profile.TimestampSettings.Format switch
        {
            TimestampFormat.Iso8601 => timestamp.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
            TimestampFormat.UnixSeconds => timestamp.ToUnixTimeSeconds(),
            TimestampFormat.UnixMilliseconds => timestamp.ToUnixTimeMilliseconds(),
            TimestampFormat.UnixNanoseconds => ToUnixNanoseconds(timestamp),
            TimestampFormat.ExcelSerial => timestamp.UtcDateTime.ToOADate(),
            _ => value
        };
    }

    internal static bool TryParseTimestamp(object value, out DateTimeOffset timestamp)
    {
        switch (value)
        {
            case DateTimeOffset dto:
                timestamp = dto;
                return true;
            case DateTime dt:
                timestamp = new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                    : dt).ToUniversalTime();
                return true;
            case string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed):
                timestamp = parsed;
                return true;
            default:
                timestamp = default;
                return false;
        }
    }

    private static long ToUnixNanoseconds(DateTimeOffset timestamp)
    {
        var delta = timestamp.UtcDateTime - DateTime.UnixEpoch;
        return checked(delta.Ticks * 100L);
    }

    private static string GetCsvValue(Dictionary<string, object?> record, string column)
    {
        if (!record.TryGetValue(column, out var value) || value is null)
            return string.Empty;

        return value switch
        {
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static bool HasAnyFeature(FeatureSettings f) =>
        f.IncludeReturns || f.IncludeRollingStats ||
        f.IncludeTechnicalIndicators || f.IncludeMicrostructure;

    private async Task<List<ExportedFile>> ExportToJsonlAsync(
        List<SourceFile> sourceFiles,
        ExportRequest request,
        ExportProfile profile,
        CancellationToken ct)
    {
        var exportedFiles = new List<ExportedFile>();

        foreach (var sourceFile in sourceFiles)
        {
            var outputFileName = Path.GetFileName(sourceFile.Path);
            var decompress = sourceFile.IsCompressed &&
                             profile.Compression.Type == CompressionType.None;
            if (decompress)
                outputFileName = RemoveCompressionSuffix(outputFileName);

            var outputPath = Path.Combine(request.OutputDirectory, outputFileName);

            // Copy and optionally decompress
            if (decompress)
            {
                await using var source = File.OpenRead(sourceFile.ReadPath);
                using var content = CompressedJsonlStream.Decompress(source, sourceFile.ReadPath);
                await using var output = File.Create(outputPath);
                await content.CopyToAsync(output, ct);
            }
            else
            {
                File.Copy(sourceFile.ReadPath, outputPath, request.OverwriteExisting);
            }

            var recordCount = await CountRecordsAsync(outputPath, ct);
            var fileInfo = new FileInfo(outputPath);

            exportedFiles.Add(new ExportedFile
            {
                Path = outputPath,
                RelativePath = Path.GetFileName(outputPath),
                Symbol = sourceFile.Symbol,
                EventType = sourceFile.EventType,
                Format = "jsonl",
                SizeBytes = fileInfo.Length,
                RecordCount = recordCount,
                ChecksumSha256 = await ComputeChecksumAsync(outputPath, ct)
            });
        }

        return exportedFiles;
    }

    private static string RemoveCompressionSuffix(string fileName)
    {
        foreach (var suffix in new[] { ".gzip", ".zst", ".lz4", ".gz", ".br" })
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return fileName[..^suffix.Length];
        }

        return fileName;
    }

    private async Task<List<ExportedFile>> ExportToLeanAsync(
        List<SourceFile> sourceFiles,
        ExportRequest request,
        ExportProfile profile,
        OutputArtifactSnapshot? outputSnapshot,
        CancellationToken ct)
    {
        var exportedFiles = new List<ExportedFile>();
        var lifecycle = new TradeLifecycle();
        foreach (var file in sourceFiles.Where(f => string.Equals(f.EventType, "TradeAmendment", StringComparison.OrdinalIgnoreCase)))
        {
            await foreach (var row in ReadLeanRowsAsync(file, historical: false, ct))
            {
                if (row.Event?.Payload is not TradeAmendment amendment)
                    throw new InvalidDataException("An amendment partition contained a different payload.");
                lifecycle.Add(row.Event.Source, amendment, row.Event.ReceivedAtUtc);
            }
        }

        // Rotations, monthly and unpartitioned archives can all contribute to a day.
        // Stage by observation time with one open writer, then commit one ZIP per UTC day.
        var groups = sourceFiles.Where(f => f.EventType?.ToLowerInvariant() is "trade" or "historicaltrade")
            .GroupBy(f => (Symbol: f.Symbol?.ToLowerInvariant() ?? "unknown", Type: f.EventType!.ToLowerInvariant()));
        foreach (var group in groups)
        {
            var (symbol, eventType) = group.Key;
            var history = eventType == "historicaltrade" ? new LeanHistory(symbol) : null;
            var scratch = Directory.CreateTempSubdirectory("meridian-lean-");
            try
            {
                var days = await StageLeanDaysAsync(group, request, scratch.FullName, ct);
                foreach (var day in days)
                {
                    long count;
                    var directory = Path.Combine(request.OutputDirectory, "equity", "usa", "tick", StoragePathSegmentCodec.Encode(symbol));
                    Directory.CreateDirectory(directory);
                    var name = FormattableString.Invariant($"{day:yyyyMMdd}_{eventType}");
                    var zipPath = Path.Combine(directory, name + ".zip");
                    var staged = CreateExportArtifactStagingPath(zipPath);
                    try
                    {
                        await using (var zip = File.Create(staged))
                        using (var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create))
                        await using (var writer = new StreamWriter(archive.CreateEntry(name + ".csv").Open(), new UTF8Encoding(false)))
                        {
                            var daily = new SourceFile { Path = LeanDayFile(scratch.FullName, day) };
                            count = history is null
                                ? await WriteLeanDayAsync(daily, day, writer, lifecycle, ct)
                                : await history.WriteAsync(daily, DateOnly.FromDateTime(day), writer, ct);
                        }
                        ct.ThrowIfCancellationRequested();
                        CommitStagedExportArtifact(staged, zipPath, request.OverwriteExisting, outputSnapshot);
                    }
                    finally
                    {
                        DeleteStagedExportArtifact(staged);
                    }
                    exportedFiles.Add(new ExportedFile
                    {
                        Path = zipPath,
                        RelativePath = Path.GetRelativePath(request.OutputDirectory, zipPath),
                        Symbol = symbol,
                        EventType = eventType,
                        Format = "lean",
                        SizeBytes = new FileInfo(zipPath).Length,
                        RecordCount = count
                    });
                }
            }
            finally
            {
                scratch.Delete(recursive: true);
            }
        }
        if (exportedFiles.Count == 0)
            throw new InvalidDataException("No trade observations in the requested UTC date range.");
        return exportedFiles;
    }

    /// <summary>UTC ZIP boundaries and provider trade dates need not coincide.</summary>
    private sealed class LeanHistory(string symbol)
    {
        private readonly HistoricalTradeIndex _index = new();
        private bool? _typed;
        private readonly record struct Row(DateTimeOffset Time, byte Remainder, int Group, decimal Price, decimal Quantity);

        public static MarketEvent? ReadFlatTrade(JsonElement root)
        {
            // Old flat timestamp/price/size rows have no source identity. Never
            // route a serialized HistoricalTrade through that compatibility path.
            if (!root.EnumerateObject().Any(p => p.Name.ToLowerInvariant() is
                "tradeid" or "tradeidsource" or "origin" or "arrivalid" or "nanosecondremainder" or "providerupdate" or "feed"))
                return null;
            if (!root.TryGetProperty("source", out _) && !root.TryGetProperty("Source", out _))
                throw new InvalidDataException("A historical trade with identity fields must declare its provider.");
            var trade = root.Deserialize<HistoricalTrade>(MarketDataJsonContext.HighPerformanceOptions)
                ?? throw new InvalidDataException("Missing historical trade payload.");
            return new(trade.Timestamp, trade.Symbol, MarketEventType.HistoricalTrade, trade, trade.SequenceNumber, trade.Source);
        }

        public async Task<long> WriteAsync(SourceFile file, DateOnly day, StreamWriter writer, CancellationToken ct)
        {
            _index.AdvanceToUtcDate(day);
            var rows = new List<Row>();
            long count = 0;
            await foreach (var (at, price, quantity, item) in ReadLeanRowsAsync(file, historical: true, ct))
            {
                _typed ??= item is not null;
                if (_typed != (item is not null))
                    throw new InvalidDataException("Unattributed rows cannot be merged with historical trades.");
                if (item is null)
                {
                    if (price <= 0 || quantity <= 0)
                        throw new InvalidDataException("A trade must have positive price and quantity.");
                    var line = FormattableString.Invariant($"{at},{price:G29},{quantity:G29}");
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    count++;
                    continue;
                }

                if (item.Type != MarketEventType.HistoricalTrade || item.Payload is not HistoricalTrade trade ||
                    trade.Timestamp != item.Timestamp || DateOnly.FromDateTime(trade.Timestamp.UtcDateTime) != day ||
                    !string.Equals(symbol, item.EffectiveSymbol, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unexpected observation in a historical trade partition.");
                if (_index.Add(item.Source, trade, out var group))
                    rows.Add(new(trade.Timestamp, trade.SourceNanosecondRemainder, group, trade.Price, trade.Quantity));
            }

            // A later file can invalidate the original print. Stage only a single
            // UTC day's measurements, preserving source order for exact ties.
            _index.Verify(ct);
            rows.Sort(static (left, right) => (left.Time, left.Remainder, left.Group)
                .CompareTo((right.Time, right.Remainder, right.Group)));
            foreach (var row in rows)
            {
                if (!_index.IsActive(row.Group))
                    continue;
                var stamp = LeanTimestamp(row.Time, row.Remainder);
                var line = FormattableString.Invariant($"{stamp},{row.Price:G29},{row.Quantity:G29}");
                await writer.WriteLineAsync(line.AsMemory(), ct);
                count++;
            }
            return count;
        }
    }

    private static string LeanDayFile(string root, DateTime date) =>
        Path.Combine(root, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl");

    private static async Task<SortedSet<DateTime>> StageLeanDaysAsync(IEnumerable<SourceFile> files, ExportRequest request,
        string root, CancellationToken ct)
    {
        var days = new SortedSet<DateTime>();
        DateTime? active = null;
        StreamWriter? writer = null;
        try
        {
            foreach (var file in files)
            {
                var executionTime = string.Equals(file.EventType, "Trade", StringComparison.OrdinalIgnoreCase);
                await foreach (var (day, line) in ReadDatedObservationsAsync(file, request, ct, executionTime))
                {
                    if (writer is null || day != active)
                    {
                        if (writer is not null)
                            await writer.DisposeAsync();
                        writer = new StreamWriter(LeanDayFile(root, day), append: true, new UTF8Encoding(false));
                        active = day;
                        days.Add(day);
                    }
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                }
            }
            return days;
        }
        finally
        {
            if (writer is not null)
                await writer.DisposeAsync();
        }
    }

    private static string LeanTimestamp(DateTimeOffset time, byte remainder) => remainder == 0
        ? FormattableString.Invariant($"{time.UtcDateTime:O}")
        : FormattableString.Invariant($"{time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.fffffff}{remainder:00}Z");

    private static async Task<long> WriteLeanDayAsync(SourceFile file, DateTime date, StreamWriter writer, TradeLifecycle lifecycle,
        CancellationToken ct)
    {
        // Rotations can arrive in arbitrary order. Complete clocks, verify all
        // affected identities and order the day before writing any rows.
        var day = new RestatedTradeDay<(string At, decimal Price, decimal Quantity)>(lifecycle,
            static t => (LeanTimestamp(t.Timestamp, t.Origin?.NanosecondRemainder ?? 0), t.Price, t.Quantity));
        await foreach (var (at, rawPrice, rawQuantity, item) in ReadLeanRowsAsync(file, historical: false, ct))
        {
            if (item is { Payload: Trade trade } && trade.Timestamp.UtcDateTime.Date != date)
                throw new InvalidDataException("A trade execution is outside its staged UTC day.");
            if (item is not null)
                day.Add(item);
            else if (TryParseTimestamp(at, out var time))
                day.AddUnidentified(time, (at, rawPrice, rawQuantity));
            else
                throw new InvalidDataException("A flat trade requires a valid timestamp.");
        }

        long count = 0;
        foreach (var (at, price, quantity) in day.InExecutionOrder(ct))
        {
            if (price <= 0 || quantity <= 0)
                throw new InvalidDataException("A trade must have positive price and quantity.");
            var line = FormattableString.Invariant($"{at},{price:G29},{quantity:G29}");
            await writer.WriteLineAsync(line.AsMemory(), ct);
            count++;
        }
        return count;
    }

    private static async IAsyncEnumerable<(DateTime Day, string Line)> ReadDatedObservationsAsync(
        SourceFile file, ExportRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        bool executionTime = false)
    {
        await using var source = File.OpenRead(file.ReadPath);
        using var reader = new StreamReader(CompressedJsonlStream.Decompress(source, file.ReadPath), new UTF8Encoding(false, true));
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (InObservationWindow(doc.RootElement, request, executionTime, out var day))
                yield return (day, line);
        }
    }

    // Some older trade envelopes are partitioned by arrival. Use the same
    // execution day for Lean preflight, preview, staging and the final ZIP.
    internal static bool InObservationWindow(JsonElement row, ExportRequest request, bool executionTime, out DateTime day)
    {
        if (executionTime && row.ValueKind == JsonValueKind.Object &&
            (row.TryGetProperty("payload", out var trade) || row.TryGetProperty("Payload", out trade)))
            row = trade;
        if (row.ValueKind != JsonValueKind.Object ||
            !row.TryGetProperty("timestamp", out var at) && !row.TryGetProperty("Timestamp", out at))
            throw new InvalidDataException("Export requires an observation with a timestamp.");
        day = ObservationDate(at.ToString());
        return day >= request.StartDate.Date && day <= request.EndDate.Date;
    }

    private static DateTime ObservationDate(string timestamp)
    {
        if (timestamp.Length >= 10 && timestamp[4] == '-' && timestamp[7] == '-' &&
            TryParseTimestamp(timestamp, out var time))
            return time.UtcDateTime.Date;
        throw new InvalidDataException("Date-scoped observation exports require an ISO timestamp with a known UTC day.");
    }

    private static async IAsyncEnumerable<(string Timestamp, decimal Price, decimal Quantity, MarketEvent? Event)> ReadLeanRowsAsync(
        SourceFile file, bool historical, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var input = File.OpenRead(file.ReadPath);
        using var reader = new StreamReader(CompressedJsonlStream.Decompress(input, file.ReadPath), new UTF8Encoding(false, true));
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            JsonElement Property(string name, string legacy) => root.TryGetProperty(name, out var value) ? value : root.GetProperty(legacy);
            var timestamp = Property("timestamp", "Timestamp").ToString();
            if (root.TryGetProperty("payload", out _) || root.TryGetProperty("Payload", out _))
            {
                var item = root.Deserialize<MarketEvent>(MarketDataJsonContext.HighPerformanceOptions)
                    ?? throw new InvalidDataException("Missing trade envelope.");
                yield return (timestamp, 0, 0, item);
                continue;
            }
            if (historical && LeanHistory.ReadFlatTrade(root) is { } historicalEvent)
            {
                yield return (timestamp, 0, 0, historicalEvent);
                continue;
            }

            var size = (root.TryGetProperty("exactSize", out var exact) || root.TryGetProperty("ExactSize", out exact)) &&
                exact.ValueKind != JsonValueKind.Null ? exact : Property("size", "Size");
            yield return (timestamp, Property("price", "Price").GetDecimal(), size.GetDecimal(), null);
        }
    }

    // A single versioned archive table works across mixed schemas. Preserve the exact
    // input line for replay. Cast from JSON directly to NUMERIC, never through double.
    internal const string ObservationDdl = """
        CREATE TABLE IF NOT EXISTS meridian_observation_v2 (
            line_sha256 text PRIMARY KEY CHECK (line_sha256 ~ '^[a-f0-9]{64}$'),
            event_json text NOT NULL CHECK (jsonb_typeof(event_json::jsonb) = 'object'),
            CHECK (line_sha256 = encode(sha256(convert_to(event_json, 'UTF8')), 'hex'))
        );
        CREATE OR REPLACE VIEW meridian_observation_measurements_v2 AS
        WITH raw AS (SELECT line_sha256, event_json::jsonb AS envelope FROM meridian_observation_v2),
          unpacked AS (
            SELECT *, COALESCE(envelope->'payload', envelope->'Payload', envelope) AS p,
                COALESCE(envelope->>'timestamp', envelope->>'Timestamp') AS observed FROM raw
          ), quantities AS (
            SELECT *, COALESCE(p->>'exactSize', p->>'ExactSize', p->>'exactVolume', p->>'ExactVolume')::numeric AS exact_quantity,
                COALESCE(p->>'size', p->>'Size', p->>'volume', p->>'Volume')::numeric AS legacy_quantity FROM unpacked
          )
        SELECT line_sha256, COALESCE(envelope->>'symbol', envelope->>'Symbol') AS symbol,
            COALESCE(envelope->>'source', envelope->>'Source') AS source,
            COALESCE(envelope->>'type', envelope->>'Type') AS event_type,
            CASE WHEN observed ~* '(Z|[T ][0-9:.]+[+-][0-9]{2}(:?[0-9]{2})?)$'
                THEN observed::timestamptz
                ELSE observed::timestamp AT TIME ZONE 'UTC' END AS event_time,
            COALESCE(p->>'price', p->>'Price')::numeric AS price,
            COALESCE(p->>'close', p->>'Close')::numeric AS close,
            legacy_quantity, exact_quantity, COALESCE(exact_quantity, legacy_quantity) AS quantity,
            COALESCE(p->>'exactAccumulatedVolume', p->>'ExactAccumulatedVolume')::numeric AS exact_accumulated_volume,
            COALESCE(p->'origin', p->'Origin') AS origin, envelope
        FROM quantities;
        """;

    private async Task<List<ExportedFile>> ExportToSqlAsync(
        List<SourceFile> sourceFiles, ExportRequest request, ExportProfile profile, OutputArtifactSnapshot? outputSnapshot,
        CancellationToken ct)
    {
        if (profile.IncludeFields is { Length: > 0 } || profile.ExcludeFields is { Length: > 0 } ||
            request.Features is not null && HasAnyFeature(request.Features))
            throw new InvalidOperationException("PostgreSQL evidence export requires whole observations without transformations.");

        var csv = profile.Format == ExportFormat.Csv;
        var name = csv ? "observations.csv" : "observations.sql";
        var path = Path.Combine(request.OutputDirectory, name);
        var ddl = Path.Combine(request.OutputDirectory, "create_tables.sql");
        EnsureExportArtifactMayBeWritten(ddl, request.OverwriteExisting);
        EnsureExportArtifactMayBeWritten(path, request.OverwriteExisting);
        var stagedDdl = CreateExportArtifactStagingPath(ddl);
        var stagedRows = CreateExportArtifactStagingPath(path);
        long count = 0;
        try
        {
            await File.WriteAllTextAsync(stagedDdl, ObservationDdl, ct).ConfigureAwait(false);
            await using (var writer = new StreamWriter(stagedRows, false, new UTF8Encoding(false)))
            {
                await writer.WriteLineAsync(csv ? "line_sha256,event_json" : "SET standard_conforming_strings = on;");
                foreach (var sourceFile in sourceFiles)
                {
                    await foreach (var (_, line) in ReadDatedObservationsAsync(sourceFile, request, ct))
                    {
                        var digest = Sha256Digest.ComputeUtf8(line);
                        var row = csv
                            ? $"{digest},\"{line.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
                            : $"INSERT INTO meridian_observation_v2 VALUES ('{digest}', '{line.Replace("'", "''", StringComparison.Ordinal)}') ON CONFLICT DO NOTHING;";
                        await writer.WriteLineAsync(row.AsMemory(), ct);
                        count++;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            if (count == 0)
                throw new InvalidDataException("No observations in the requested UTC date range.");
            CommitStagedExportArtifact(stagedDdl, ddl, request.OverwriteExisting, outputSnapshot);
            CommitStagedExportArtifact(stagedRows, path, request.OverwriteExisting, outputSnapshot);
        }
        finally
        {
            DeleteStagedExportArtifact(stagedRows);
            DeleteStagedExportArtifact(stagedDdl);
        }
        return [new ExportedFile
        {
            Path = path, RelativePath = name, Format = csv ? "csv" : "sql",
            MemberSymbols = sourceFiles.Select(f => f.Symbol).OfType<string>().Distinct().ToArray(),
            RecordCount = count, SizeBytes = new FileInfo(path).Length,
            ChecksumSha256 = await ComputeChecksumAsync(path, ct).ConfigureAwait(false)
        }];
    }
}
