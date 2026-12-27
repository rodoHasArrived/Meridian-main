using System.Text.Json;
using Meridian.Contracts.Domain.Enums;
using Meridian.Storage.Columnar;
using Meridian.Storage.Policies;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Meridian.Storage.Export;

/// <summary>
/// Parquet format export and type conversion helpers.
/// </summary>
public sealed partial class AnalysisExportService
{
    private async Task<List<ExportedFile>> ExportToParquetAsync(
        List<SourceFile> sourceFiles,
        ExportRequest request,
        ExportProfile profile,
        OutputArtifactSnapshot? outputSnapshot,
        CancellationToken ct)
    {
        var exportedFiles = new List<ExportedFile>();

        foreach (var group in sourceFiles.GroupBy(file => (
                     Symbol: profile.SplitBySymbol ? file.Symbol?.ToUpperInvariant() : "combined",
                     Event: CanonicalEvent(file.EventType))))
        {
            var (symbol, eventType) = group.Key;
            if (string.IsNullOrWhiteSpace(symbol))
                throw new InvalidDataException("Unsupported Parquet symbol identity.");
            var outputPath = Path.Combine(
                request.OutputDirectory,
                $"{StoragePathSegmentCodec.Encode(symbol)}_{eventType}_{DateTime.UtcNow:yyyyMMdd}.parquet");
            EnsureExportArtifactMayBeWritten(outputPath, request.OverwriteExisting);
            var stagedPath = CreateExportArtifactStagingPath(outputPath);

            try
            {
                // Collect all records first to determine schema
                var records = new List<Dictionary<string, object?>>();

                var members = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var sourceFile in group)
                {
                    await foreach (var record in ReadJsonlRecordsAsync(sourceFile.ReadPath, ct, ExportFormat.Parquet))
                    {
                        ValidateMembership(record, sourceFile.Symbol, eventType);
                        members.Add(sourceFile.Symbol!.ToUpperInvariant());
                        if (!profile.SplitBySymbol)
                        {
                            record.TryAdd("Symbol", sourceFile.Symbol);
                            record["EffectiveSymbol"] = sourceFile.Symbol;
                        }
                        records.Add(record);
                    }
                }

                if (records.Count == 0)
                    continue;
                var membership = members.ToArray();
                await WriteParquetFileAsync(stagedPath, records, new Dictionary<string, string>
                {
                    ["meridian.symbol"] = symbol,
                    ["meridian.symbols"] = JsonSerializer.Serialize(membership),
                    ["meridian.splitBySymbol"] = profile.SplitBySymbol ? "true" : "false",
                    ["meridian.eventType"] = eventType,
                    ["meridian.parquetProfile"] = "exact-v1"
                }, ct);

                var sizeBytes = new FileInfo(stagedPath).Length;
                var checksum = await ComputeChecksumAsync(stagedPath, ct);
                ct.ThrowIfCancellationRequested();
                CommitStagedExportArtifact(
                    stagedPath,
                    outputPath,
                    request.OverwriteExisting,
                    outputSnapshot);

                exportedFiles.Add(new ExportedFile
                {
                    Path = outputPath,
                    RelativePath = Path.GetFileName(outputPath),
                    Symbol = symbol,
                    MemberSymbols = membership,
                    EventType = eventType,
                    Format = "parquet",
                    SizeBytes = sizeBytes,
                    RecordCount = records.Count,
                    ChecksumSha256 = checksum
                });
            }
            finally
            {
                DeleteStagedExportArtifact(stagedPath);
            }
        }

        return exportedFiles;
    }

    private static string CanonicalEvent(string? name)
    {
        if (!Enum.TryParse<MarketEventType>(name, true, out var type) ||
            type == MarketEventType.Unknown || !Enum.IsDefined(type) ||
            !type.ToString().Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported or missing Parquet event identity '{name}'.");
        return type.ToString();
    }

    private static void ValidateMembership(Dictionary<string, object?> record, string? symbol, string eventType)
    {
        var declaredSymbol = record.GetValueOrDefault("CanonicalSymbol")
            ?? (record.TryGetValue("Symbol", out var rawSymbol) ? rawSymbol : symbol);
        if (string.IsNullOrWhiteSpace(symbol) ||
            !symbol.Equals(declaredSymbol as string, StringComparison.OrdinalIgnoreCase) ||
            (record.TryGetValue("EffectiveSymbol", out var effectiveSymbol) &&
                !symbol.Equals(effectiveSymbol as string, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Conflicting or missing Parquet symbol for '{symbol}'.");

        if (record.TryGetValue("Payload", out var payload) && payload is JsonElement envelope)
        {
            if (envelope.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Unsupported Parquet event payload.");
            foreach (var property in envelope.EnumerateObject())
            {
                if (!property.Name.Equals("kind", StringComparison.OrdinalIgnoreCase))
                    continue;
                var kind = property.Value.GetString() switch
                {
                    "bbo" => "BboQuote",
                    "l2" or "l2payload" => "L2Snapshot",
                    "depth_integrity" => "Integrity",
                    "greeks" => "OptionGreeks",
                    var text => text?.Replace("_", "")
                };
                if (!eventType.Equals(kind, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Conflicting Parquet event payload for {symbol} {eventType}.");
            }
            record["Payload"] = envelope.GetRawText();
        }

        foreach (var name in new[] { "Type", "EventType" })
        {
            if (!record.TryGetValue(name, out var value))
                continue;
            var matches = value switch
            {
                string text => eventType.Equals(text, StringComparison.OrdinalIgnoreCase),
                ExactNumber number => number.Scale == 0 &&
                    number.Coefficient == (byte)Enum.Parse<MarketEventType>(eventType),
                _ => false
            };
            if (!matches)
                throw new InvalidDataException($"Conflicting Parquet event identity in '{name}' for {symbol} {eventType}.");
        }
    }

    private static async Task WriteParquetFileAsync(
        string path, List<Dictionary<string, object?>> records, Dictionary<string, string> metadata, CancellationToken ct)
    {
        // Keep the existing historical bar contract even when optional columns arrive late.
        var basisColumns = PreserveHistoricalBasisColumns(records[0].Keys, records);
        foreach (var record in records)
            RequireHistoricalBasisColumns(record, basisColumns);

        var columns = new List<ParquetDataColumn>();
        foreach (var name in records.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var values = records.Select(r => r.GetValueOrDefault(name)).ToArray();
            columns.Add(BuildParquetColumn(name, values, basisColumns.Contains("PriceBasis", StringComparer.OrdinalIgnoreCase)));
        }

        if (columns.Count == 0)
            throw new InvalidDataException("Parquet requires at least one typed column.");

        var schema = new ParquetSchema(columns.Select(c => c.Field).ToArray());
        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream,
            new ParquetOptions { UseBigDecimal = true }, cancellationToken: ct);
        writer.CustomMetadata = metadata;
        using var group = writer.CreateRowGroup();
        foreach (var column in columns)
            await group.WriteColumnAsync(column, ct);
    }

    private static ParquetDataColumn BuildParquetColumn(string name, object?[] values, bool hasBasis)
    {
        var present = values.OfType<object>().ToArray();
        if (present.Length == 0)
        {
            if (name.Equals("CanonicalSymbol", StringComparison.OrdinalIgnoreCase))
                return new(new DataField<string>(name, nullable: true), new string?[values.Length]);
            if (!(hasBasis && name.Equals("IsAdjusted", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Parquet column '{name}' has only nulls and no declared type.");
        }
        if (present.All(v => v is bool))
            return new(new DataField<bool?>(name), values.Cast<bool?>().ToArray());
        if (present.All(v => v is string))
            return new(new DataField<string>(name, nullable: true), values.Cast<string?>().ToArray());
        if (!present.All(v => v is ExactNumber))
            throw new InvalidDataException($"Parquet column '{name}' has incompatible value types.");

        var scale = present.Cast<ExactNumber>().Max(v => v.Scale);
        var field = new BigDecimalDataField(name, ExactNumber.Precision, scale, isNullable: true);
        var data = values.Select(v => v is ExactNumber number
            ? new BigDecimal(number.AtScale(scale, name), ExactNumber.Precision, scale)
            : (BigDecimal?)null).ToArray();
        return new(field, data);
    }
}
